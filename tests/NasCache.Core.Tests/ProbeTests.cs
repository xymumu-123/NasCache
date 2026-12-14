using NasCache.Core;
using Xunit;

namespace NasCache.Core.Tests;

/// <summary>
/// 后端探测的健壮性：不能叠加、要有超时、慢后端不能拖住挂载与其它后端。
/// 这几条是 v0.3.2.2 修的实测问题——SMB 主机不可达时 Directory.Exists 能阻塞几分钟，
/// 旧实现用定时器每秒触发一次，探测调用全部堆在阻塞上，离线永远判不出来。
/// </summary>
public sealed class ProbeTests : IDisposable
{
    private readonly string _root;
    private readonly string _cache;
    private readonly string _meta;
    private readonly Log _log = new(null, LogLevel.Error, false);

    public ProbeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nascache-probe-" + Guid.NewGuid().ToString("N")[..8]);
        _cache = Path.Combine(_root, "cache");
        _meta = Path.Combine(_root, "meta");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private PoolOptions NewOptions(int backendCount = 1, int intervalMs = 200, int offlineAfterMs = 400, int timeoutMs = 200)
    {
        var options = new PoolOptions
        {
            MountPoint = "X:",
            MetadataRoot = _meta,
            Placement = PlacementPolicy.Sequential,
            ReserveBytes = 0,
            ProbeIntervalMs = intervalMs,
            OfflineAfterMs = offlineAfterMs,
            ProbeTimeoutMs = timeoutMs,
            Cache = new CacheOptions { CacheDirectory = _cache, RamCacheEnabled = false, SsdCacheSizeGb = 1 },
        };

        for (var i = 0; i < backendCount; i++)
        {
            var path = Path.Combine(_root, $"B{i}");
            Directory.CreateDirectory(path);
            options.Backends.Add(new BackendOptions { Path = path });
        }

        options.Normalize();
        return options;
    }

    [Fact]
    public void SlowProbeRunsOneAtATimeAndStillDeclaresOffline()
    {
        var options = NewOptions();
        var running = 0;
        var maxRunning = 0;

        using var router = new PoolRouter(options, _log, _ =>
        {
            var now = Interlocked.Increment(ref running);
            int seen;
            while ((seen = Volatile.Read(ref maxRunning)) < now &&
                   Interlocked.CompareExchange(ref maxRunning, now, seen) != seen)
            {
            }

            Thread.Sleep(900);
            Interlocked.Decrement(ref running);
            return true;
        }, _ => (5000, 5000));

        router.Initialize();

        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline && router.Backends[0].Online)
            Thread.Sleep(25);

        var backend = router.Backends[0];

        // 探测还没返回（900ms），但必须已经按超时判成离线，并且只起过探测、
        // 没有因为每一轮都新起一个而堆叠。
        Assert.False(backend.Online);
        Assert.True(backend.ProbeTimedOut);
        Assert.Equal(1, Volatile.Read(ref maxRunning));
    }

    [Fact]
    public void SynchronousProbeDoesNotWaitForSlowBackend()
    {
        var options = NewOptions(intervalMs: 200, offlineAfterMs: 400, timeoutMs: 200);

        using var router = new PoolRouter(options, _log, _ =>
        {
            Thread.Sleep(1500);
            return true;
        }, _ => (5000, 5000));

        router.Initialize();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        router.ProbeAll();
        watch.Stop();

        // 同步探测只等一个超时窗口，不能等到 1500ms 的探测真正返回。
        Assert.True(watch.ElapsedMilliseconds < 1200, $"ProbeAll 等了 {watch.ElapsedMilliseconds} ms，说明仍在等慢探测返回");
    }

    [Fact]
    public void MountDoesNotWaitForUnreachableBackend()
    {
        // 离线阈值放到 5 秒，保证挂载返回那一刻还没被判离线，能观察到「先按在线处理」。
        var options = NewOptions(intervalMs: 200, offlineAfterMs: 5000, timeoutMs: 200);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var router = new PoolRouter(options, _log, _ =>
        {
            Thread.Sleep(3000);
            return false;
        }, _ => (5000, 5000));
        router.Initialize();
        watch.Stop();

        // 挂载只给首轮探测 300ms 预算，不能被 3 秒的探测拖住。
        Assert.True(watch.ElapsedMilliseconds < 1500, $"Initialize 耗时 {watch.ElapsedMilliseconds} ms，说明挂载在等探测");
        Assert.True(router.Backends[0].Online, "后端在判定离线之前应按在线处理，而不是一开始就不可用");
    }

    [Fact]
    public void RecoveredBackendClearsTimeoutFlag()
    {
        var options = NewOptions();
        var slow = true;

        using var router = new PoolRouter(options, _log, _ =>
        {
            if (Volatile.Read(ref slow)) Thread.Sleep(900);
            return true;
        }, _ => (5000, 5000));

        router.Initialize();

        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline && !router.Backends[0].ProbeTimedOut)
            Thread.Sleep(25);
        Assert.True(router.Backends[0].ProbeTimedOut);

        Volatile.Write(ref slow, false);

        deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline &&
               (router.Backends[0].ProbeTimedOut || !router.Backends[0].Online))
        {
            Thread.Sleep(25);
        }

        Assert.False(router.Backends[0].ProbeTimedOut);
        Assert.True(router.Backends[0].Online);
    }

    [Fact]
    public void UnknownCapacityDoesNotBlockWrites()
    {
        // 刚挂载还没探测到容量时，TotalBytes 为 0。这不能当成「没有空间」，
        // 否则挂载后的头几秒所有创建都会以 OutOfSpace 失败。
        var unknown = new BackendCandidate("b1", ReadOnly: false, Online: true, FreeBytes: 0, TotalBytes: 0);
        Assert.True(Placement.HasRoom(unknown, reserveOverride: 10L * 1024 * 1024 * 1024));

        var full = new BackendCandidate("b1", ReadOnly: false, Online: true, FreeBytes: 100, TotalBytes: 10_000);
        Assert.False(Placement.HasRoom(full, reserveOverride: 1000));

        var roomy = new BackendCandidate("b1", ReadOnly: false, Online: true, FreeBytes: 9000, TotalBytes: 10_000);
        Assert.True(Placement.HasRoom(roomy, reserveOverride: 1000));
    }

    [Fact]
    public void ProbeTimeoutDefaultsToIntervalWithOneSecondFloor()
    {
        // 默认取探测间隔，让离线判定仍落在 OfflineAfterMs 附近；间隔太小时保底 1 秒。
        var options = NewOptions(intervalMs: 1000, offlineAfterMs: 3000, timeoutMs: 0);
        Assert.Equal(1000, options.ProbeTimeoutMs);

        var tiny = NewOptions(intervalMs: 200, offlineAfterMs: 400, timeoutMs: 0);
        Assert.Equal(1000, tiny.ProbeTimeoutMs);
    }
}
