using System.IO;
using DokanNet;
using NasCache.Core;
using DokanAccess = DokanNet.FileAccess;
using NtStatus = DokanNet.NtStatus;

namespace NasCache.App.Tests;

/// <summary>Dokan 聚合层的画像采集：只记录真实通过挂载盘的读取（文件级 + 块级），预热/校验不计入。</summary>
public sealed class ProfileHookTests : IDisposable
{
    private readonly string _root;
    private readonly string _backend;
    private readonly string _cache;
    private readonly string _meta;
    private readonly Log _log = new(null, LogLevel.Error, false);

    public ProfileHookTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nascache-profile-hook", Guid.NewGuid().ToString("N"));
        _backend = Path.Combine(_root, "B");
        _cache = Path.Combine(_root, "cache");
        _meta = Path.Combine(_root, "meta");
        Directory.CreateDirectory(_backend);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    private PoolOptions Options(Action<CacheOptions>? configure = null)
    {
        var options = new PoolOptions
        {
            MountPoint = "X:",
            MetadataRoot = _meta,
            ReserveBytes = 0,
            ProbeIntervalMs = 1000,
            OfflineAfterMs = 1000,
            Cache = new CacheOptions
            {
                CacheDirectory = _cache,
                RamCacheEnabled = false,
                SsdCacheSizeGb = 1,
                BlockSizeKb = 64,
                ValidateTtlSeconds = 0,
                StatsIntervalSeconds = 3600,
            },
        };
        options.Cache.Profile.Enabled = true;
        options.Cache.Profile.FlushIntervalSeconds = 3600;
        options.Backends.Add(new BackendOptions { Path = _backend, Kind = BackendKind.Local });
        configure?.Invoke(options.Cache);
        options.Normalize();
        return options;
    }

    private static void WriteBackendFile(string path, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    [Fact]
    public void RealReadThroughDokanIsRecordedWithProcess()
    {
        var content = new byte[40_000];
        new Random(7).NextBytes(content);
        WriteBackendFile(Path.Combine(_backend, "small.bin"), content);

        using var router = new PoolRouter(Options(), _log);
        router.Initialize();
        router.FillMissing();
        var fs = new AggregateFileSystem(router, _log);
        Assert.NotNull(router.Profile);

        var info = new MockDokanFileInfo { ProcessId = Environment.ProcessId };
        Assert.Equal(NtStatus.Success, fs.CreateFile("\\small.bin", DokanAccess.ReadData, FileShare.Read,
            FileMode.Open, FileOptions.None, FileAttributes.Normal, info));

        var buffer = new byte[16 * 1024];
        var status = fs.ReadFile("\\small.bin", buffer, out var read, 0, info);
        Assert.Equal(NtStatus.Success, status);
        Assert.Equal(16 * 1024, read);

        var profile = router.Profile!;
        var overview = profile.GetOverview();
        Assert.Equal(1, overview.Files);
        Assert.Equal(1, overview.ReadOps);
        Assert.Equal(16 * 1024, overview.ReadBytes);

        var overall = profile.Query(ProfileDimension.Overall, null, 10);
        var file = Assert.Single(overall.TopFiles);
        Assert.Equal("\\small.bin", file.Path);
        Assert.Equal(1, file.OpenCount);
        Assert.Equal(16 * 1024, file.ReadBytes);

        // 进程归属由 ProcessId 解析得到（测试宿主进程）
        var processes = profile.ListProcesses();
        var proc = Assert.Single(processes);
        Assert.Equal(1, proc.OpenCount);
        Assert.Equal(16 * 1024, proc.ReadBytes);
        Assert.EndsWith(".exe", proc.Name, StringComparison.OrdinalIgnoreCase);

        fs.CloseFile("\\small.bin", info);
    }

    [Fact]
    public void RepeatedRandomChunkReadIsRecordedAtBlockLevel()
    {
        var content = new byte[300 * 1024];
        new Random(13).NextBytes(content);
        WriteBackendFile(Path.Combine(_backend, "big.bin"), content);

        // 把整文件上限压到 64KB，使 300KB 文件走块缓存路径
        using var router = new PoolRouter(Options(o => o.MaxCacheFileSizeMb = 0.0625), _log);
        router.Initialize();
        router.FillMissing();
        var fs = new AggregateFileSystem(router, _log);
        var profile = router.Profile!;

        var info = new MockDokanFileInfo();
        Assert.Equal(NtStatus.Success, fs.CreateFile("\\big.bin", DokanAccess.ReadData, FileShare.Read,
            FileMode.Open, FileOptions.None, FileAttributes.Normal, info));

        var buffer = new byte[300 * 1024];
        // 先顺序读一遍（不进入块缓存）
        Assert.Equal(NtStatus.Success, fs.ReadFile("\\big.bin", buffer, out var first, 0, info));
        var offset = (long)first;
        while (offset < content.Length)
        {
            Assert.Equal(NtStatus.Success, fs.ReadFile("\\big.bin", buffer, out var part, offset, info));
            if (part <= 0) break;
            offset += part;
        }
        Assert.Equal(0, profile.BlockCount);

        // 对同一位置做两次非顺序随机读，触发块准入
        Assert.Equal(NtStatus.Success, fs.ReadFile("\\big.bin", buffer, out _, 100, info));
        Assert.Equal(NtStatus.Success, fs.ReadFile("\\big.bin", buffer, out _, 100, info));

        var rows = profile.GetBlockRows("\\big.bin", 10);
        var block = Assert.Single(rows);
        Assert.Equal(0, block.Index);
        Assert.True(block.ReadOps >= 1);
        Assert.True(block.UsefulBytes >= 4096);
        Assert.True(block.Utilization > 0);

        fs.CloseFile("\\big.bin", info);
    }

    [Fact]
    public void WarmReadsDoNotEnterProfile()
    {
        WriteBackendFile(Path.Combine(_backend, "warm.bin"), new byte[10_000]);
        using var router = new PoolRouter(Options(), _log);
        router.Initialize();
        router.FillMissing();
        var profile = router.Profile!;

        // 预热直接走路由层读句柄，不经过 Dokan 真实读路径 → 不写画像
        using (var handle = router.OpenRead("\\warm.bin"))
        {
            var buffer = new byte[16 * 1024];
            while (handle.Read(0, buffer, buffer.Length) > 0) break;
        }

        Assert.Equal(0, profile.GetOverview().Files);
        Assert.Equal(0, profile.GetOverview().ReadOps);
    }
}
