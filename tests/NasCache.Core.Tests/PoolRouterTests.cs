using NasCache.Core;
using Xunit;

namespace NasCache.Core.Tests;

public sealed class PoolRouterTests : IDisposable
{
    private readonly string _root;
    private readonly string _backendA;
    private readonly string _backendB;
    private readonly string _cache;
    private readonly string _meta;
    private readonly Log _log = new(null, LogLevel.Error, false);

    public PoolRouterTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nascache-router-" + Guid.NewGuid().ToString("N")[..8]);
        _backendA = Path.Combine(_root, "A");
        _backendB = Path.Combine(_root, "B");
        _cache = Path.Combine(_root, "cache");
        _meta = Path.Combine(_root, "meta");
        Directory.CreateDirectory(_backendA);
        Directory.CreateDirectory(_backendB);
    }

    private PoolOptions NewOptions()
    {
        var options = new PoolOptions
        {
            MountPoint = "X:",
            MetadataRoot = _meta,
            Placement = PlacementPolicy.Sequential,
            ReserveBytes = 0,
            ProbeIntervalMs = 1000,
            OfflineAfterMs = 1000,
            Cache = new CacheOptions { CacheDirectory = _cache, RamCacheEnabled = false, SsdCacheSizeGb = 1 },
        };
        options.Backends.Add(new BackendOptions { Id = "A", Path = _backendA, Kind = BackendKind.Local });
        options.Backends.Add(new BackendOptions { Id = "B", Path = _backendB, Kind = BackendKind.Local });
        options.Normalize();
        return options;
    }

    private PoolRouter NewRouter(PoolOptions options, Func<string, bool> probe, Func<string, (long, long)> space)
    {
        var router = new PoolRouter(options, _log, probe, space);
        router.Initialize();
        return router;
    }

    [Fact]
    public void NewFileGoesToSecondBackendWhenFirstHasNoRoom()
    {
        using var router = NewRouter(NewOptions(), _ => true,
            path => path.Equals(_backendA, StringComparison.OrdinalIgnoreCase) ? (0, 5000) : (5000, 5000));

        using (var stream = router.OpenWrite(@"\docs\a.txt", FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None))
        {
            stream.WriteByte(65);
        }

        Assert.True(File.Exists(Path.Combine(_backendB, "docs", "a.txt")));
        Assert.False(File.Exists(Path.Combine(_backendA, "docs", "a.txt")));
        Assert.True(router.TryGetRecord(@"\docs\a.txt", out var record));
        Assert.Equal("B", record!.BackendId);
    }

    [Fact]
    public void ExistingFileOnOfflineBackendRefusesWriteInsteadOfFailingOver()
    {
        var options = NewOptions();

        using (var router = NewRouter(options, _ => true, _ => (5000, 5000)))
        {
            using var stream = router.OpenWrite(@"\a.txt", FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None);
            stream.WriteByte(1);
            Assert.Equal("A", router.Locate(@"\a.txt")!.Backend.Id);
        }

        // 后端 A 掉线后，写同一文件必须报错，绝不能改道到 B，否则会产生两份。
        using var down = NewRouter(options,
            path => path.Equals(_backendA, StringComparison.OrdinalIgnoreCase) ? false : true,
            _ => (5000, 5000));
        down.ProbeAll();

        var ex = Assert.Throws<PoolException>(() =>
            down.OpenWrite(@"\a.txt", FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None));
        Assert.Equal(PoolError.BackendOffline, ex.Error);
        Assert.False(File.Exists(Path.Combine(_backendB, "a.txt")));
    }

    [Fact]
    public void DeleteRemovesPhysicalFileAndIndexEntry()
    {
        using var router = NewRouter(NewOptions(), _ => true, _ => (5000, 5000));

        using (var stream = router.OpenWrite(@"\a.txt", FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None))
        {
            stream.WriteByte(1);
        }

        router.Delete(@"\a.txt");

        Assert.False(File.Exists(Path.Combine(_backendA, "a.txt")));
        Assert.False(router.TryGetRecord(@"\a.txt", out _));
    }

    [Fact]
    public void DirectoryOperationsLiveInIndexNotOnBackends()
    {
        using var router = NewRouter(NewOptions(), _ => true, _ => (5000, 5000));

        router.CreateDirectory(@"\only-virtual");

        Assert.True(router.DirectoryExists(@"\only-virtual"));
        Assert.False(Directory.Exists(Path.Combine(_backendA, "only-virtual")));
        Assert.False(Directory.Exists(Path.Combine(_backendB, "only-virtual")));
    }

    [Fact]
    public void IndexRebuildFromBackendsReproducesSameOwnership()
    {
        using var router = NewRouter(NewOptions(), _ => true, _ => (5000, 5000));

        using (var a = router.OpenWrite(@"\shared\a.txt", FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None))
        {
            a.WriteByte(1);
        }

        var reloaded = new PoolIndex(_meta);
        reloaded.RebuildFromDisk(new[] { ("A", _backendA), ("B", _backendB) });

        Assert.Equal(1, reloaded.FileCount);
        Assert.Equal("A", reloaded.TryGet(@"shared\a.txt")!.BackendId);
        Assert.True(reloaded.ContainsDirectory("shared"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* ignore */ }
    }
}
