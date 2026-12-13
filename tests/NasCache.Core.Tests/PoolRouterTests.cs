using NasCache.Core;
using Xunit;

namespace NasCache.Core.Tests;

public sealed class PoolRouterTests : IDisposable
{
    private readonly string _root;
    private readonly string _backendA;
    private readonly string _backendB;
    private readonly string _idA;
    private readonly string _idB;
    private readonly string _cache;
    private readonly string _meta;
    private readonly Log _log = new(null, LogLevel.Error, false);

    public PoolRouterTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nascache-router-" + Guid.NewGuid().ToString("N")[..8]);
        _backendA = Path.Combine(_root, "A");
        _backendB = Path.Combine(_root, "B");
        // 后端 Id 由规范化路径派生，测试里直接取同一算法，避免硬编码编号。
        _idA = PoolOptions.BackendIdFor(_backendA);
        _idB = PoolOptions.BackendIdFor(_backendB);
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
        options.Backends.Add(new BackendOptions { Path = _backendA, Kind = BackendKind.Local });
        options.Backends.Add(new BackendOptions { Path = _backendB, Kind = BackendKind.Local });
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
        Assert.Equal(_idB, record!.BackendId);
    }

    [Fact]
    public void ExistingFileOnOfflineBackendRefusesWriteInsteadOfFailingOver()
    {
        var options = NewOptions();

        using (var router = NewRouter(options, _ => true, _ => (5000, 5000)))
        {
            using var stream = router.OpenWrite(@"\a.txt", FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None);
            stream.WriteByte(1);
            Assert.Equal(_idA, router.Locate(@"\a.txt")!.Backend.Id);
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
        reloaded.RebuildFromDisk(new[] { (_idA, _backendA), (_idB, _backendB) });

        Assert.Equal(1, reloaded.FileCount);
        Assert.Equal(_idA, reloaded.TryGet(@"shared\a.txt")!.BackendId);
        Assert.True(reloaded.ContainsDirectory("shared"));
    }

    [Fact]
    public void RemovingBackendDropsItsFilesFromListing()
    {
        // 第一轮：A + B 建立索引绑定，并写一个文件到 A。
        using (var both = NewRouter(NewOptions(), _ => true, _ => (5000, 5000)))
        {
            using (var file = both.OpenWrite(@"\fromA.txt", FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None))
                file.WriteByte(1);
        }

        // 模拟上一轮挂载时 B 上也留下过一个文件：实体在 B，索引里归属 B。
        File.WriteAllBytes(Path.Combine(_backendB, "fromB.txt"), new byte[] { 2 });
        using (var index = new PoolIndex(_meta))
        {
            index.Load();
            index.Put(new FileRecord("fromB.txt", _idB, 1, 1));
            index.Compact();
        }

        // 第二轮：只保留 A。B 的文件不能再出现在虚拟盘上。
        var onlyA = new PoolOptions
        {
            MountPoint = "X:",
            MetadataRoot = _meta,
            Placement = PlacementPolicy.Sequential,
            ReserveBytes = 0,
            Cache = new CacheOptions { CacheDirectory = _cache, RamCacheEnabled = false, SsdCacheSizeGb = 1 },
        };
        onlyA.Backends.Add(new BackendOptions { Path = _backendA, Kind = BackendKind.Local });
        onlyA.Normalize();

        using var router = NewRouter(onlyA, _ => true, _ => (5000, 5000));

        var names = router.List(@"\").Select(e => e.Name).ToList();
        Assert.Contains("fromA.txt", names);
        Assert.DoesNotContain("fromB.txt", names);
        Assert.False(router.TryGetRecord(@"\fromB.txt", out _));
    }

    [Fact]
    public void StaleIndexWithoutBindingIsResetInsteadOfInherited()
    {
        // 模拟 v0.3.0/0.3.1 留下的索引：有文件归属，但没有后端根路径绑定。
        using (var stale = new PoolIndex(_meta))
        {
            stale.Put(new FileRecord(@"old\legacy.txt", "b1", 1, 1));
            stale.Compact();
        }

        using var router = NewRouter(NewOptions(), _ => true, _ => (5000, 5000));

        // 无法确认这些记录属于哪条路径，只能整体作废，交给后台重建。
        Assert.False(router.TryGetRecord(@"\old\legacy.txt", out _));
        Assert.Equal(0, router.Index.FileCount);
        Assert.True(router.Index.BackendRoots.Count > 0);
    }

    [Fact]
    public void MatchingBackendsKeepExistingIndex()
    {
        using (var first = NewRouter(NewOptions(), _ => true, _ => (5000, 5000)))
        {
            using var file = first.OpenWrite(@"\keep\a.txt", FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None);
            file.WriteByte(1);
        }

        // 同一套后端再挂一次：索引应当原样保留，不能被重置。
        using var second = NewRouter(NewOptions(), _ => true, _ => (5000, 5000));

        Assert.True(second.TryGetRecord(@"\keep\a.txt", out var kept));
        Assert.Equal(_idA, kept!.BackendId);
    }

    [Fact]
    public void BackendIdIsDerivedFromPath()
    {
        var same = Path.Combine(_backendA, "..", "A");
        Assert.Equal(PoolOptions.BackendIdFor(_backendA), PoolOptions.BackendIdFor(_backendA.ToUpperInvariant()));
        Assert.Equal(PoolOptions.BackendIdFor(_backendA), PoolOptions.BackendIdFor(same + "\\"));
        Assert.NotEqual(PoolOptions.BackendIdFor(_backendA), PoolOptions.BackendIdFor(_backendB));
    }

    [Fact]
    public void DuplicateBackendPathsAreCollapsed()
    {
        var options = new PoolOptions { MetadataRoot = _meta, Cache = new CacheOptions { CacheDirectory = _cache } };
        options.Backends.Add(new BackendOptions { Path = _backendA });
        options.Backends.Add(new BackendOptions { Path = _backendA + "\\" });

        options.Normalize();

        Assert.Single(options.Backends);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* ignore */ }
    }
}
