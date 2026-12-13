using System.IO;
using DokanNet;
using NasCache.Core;
using DokanAccess = DokanNet.FileAccess;

namespace NasCache.App.Tests;

/// <summary>
/// 聚合盘的 Dokan 层测试：两个后端合成一个命名空间，目录只在索引里，文件落在各自后端。
/// 不依赖内核驱动，直接调用 IDokanOperations。
/// </summary>
public sealed class AggregateFileSystemTests : IDisposable
{
    private readonly string _root;
    private readonly string _backendA;
    private readonly string _backendB;
    private readonly string _idA;
    private readonly string _idB;
    private readonly string _cache;
    private readonly string _meta;
    private readonly Log _log = new(null, LogLevel.Error, false);

    public AggregateFileSystemTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nascache-pool-tests", Guid.NewGuid().ToString("N"));
        _backendA = Path.Combine(_root, "A");
        _backendB = Path.Combine(_root, "B");
        // 后端 Id 由规范化路径派生，测试里用同一算法取真实 Id。
        _idA = PoolOptions.BackendIdFor(_backendA);
        _idB = PoolOptions.BackendIdFor(_backendB);
        _cache = Path.Combine(_root, "cache");
        _meta = Path.Combine(_root, "meta");
        Directory.CreateDirectory(_backendA);
        Directory.CreateDirectory(_backendB);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    private PoolOptions NewOptions(Action<PoolOptions>? configure = null)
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
        options.Backends.Add(new BackendOptions { Path = _backendA, Kind = BackendKind.Local });
        options.Backends.Add(new BackendOptions { Path = _backendB, Kind = BackendKind.Local });
        configure?.Invoke(options);
        options.Normalize();
        return options;
    }

    private sealed class Pool : IDisposable
    {
        public required PoolRouter Router { get; init; }
        public required AggregateFileSystem Fs { get; init; }
        public void Dispose()
        {
            Router.Dispose();
        }
    }

    /// <summary>
    /// 构造一个已挂载的池。默认会把索引补齐一次，等价于后台扫描完成后的稳定状态；
    /// 需要验证「索引尚未建立」的按需行为时传 fill: false。
    /// </summary>
    private Pool CreatePool(Action<PoolOptions>? configure = null, Func<string, bool>? probe = null,
        Func<string, (long Free, long Total)>? space = null, bool fill = true)
    {
        var router = new PoolRouter(NewOptions(configure), _log, probe, space ?? (_ => (100L * 1024 * 1024 * 1024, 200L * 1024 * 1024 * 1024)));
        router.Initialize();
        if (fill) router.FillMissing();
        return new Pool { Router = router, Fs = new AggregateFileSystem(router, _log) };
    }

    private static void WriteBackendFile(string path, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    private static byte[] ReadAll(AggregateFileSystem fs, string path, MockDokanFileInfo info)
    {
        var buffer = new byte[64 * 1024];
        using var result = new MemoryStream();
        long offset = 0;
        while (true)
        {
            var status = fs.ReadFile(path, buffer, out var read, offset, info);
            Assert.Equal(NtStatus.Success, status);
            if (read <= 0) break;
            result.Write(buffer, 0, read);
            offset += read;
        }
        return result.ToArray();
    }

    private static void WaitFor(Func<bool> condition, string description, int timeoutMs = 20000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            Thread.Sleep(25);
        }
        Assert.True(condition(), $"等待超时：{description}");
    }

    [Fact]
    public void SecondReadIsServedFromLocalCache()
    {
        var content = new byte[512 * 1024 + 7];
        new Random(11).NextBytes(content);
        WriteBackendFile(Path.Combine(_backendA, "big.bin"), content);

        using var pool = CreatePool();

        var first = new MockDokanFileInfo();
        Assert.Equal(NtStatus.Success, pool.Fs.CreateFile("\\big.bin", DokanAccess.ReadData, FileShare.Read,
            FileMode.Open, FileOptions.None, FileAttributes.Normal, first));
        Assert.Equal(content, ReadAll(pool.Fs, "\\big.bin", first));
        pool.Fs.Cleanup("\\big.bin", first);
        pool.Fs.CloseFile("\\big.bin", first);

        WaitFor(() => pool.Router.Backends[0].Engine.CachedFileCount == 1, "文件进入 SSD 缓存");

        var second = new MockDokanFileInfo();
        Assert.Equal(NtStatus.Success, pool.Fs.CreateFile("\\big.bin", DokanAccess.ReadData, FileShare.Read,
            FileMode.Open, FileOptions.None, FileAttributes.Normal, second));
        Assert.Equal(content, ReadAll(pool.Fs, "\\big.bin", second));
        pool.Fs.CloseFile("\\big.bin", second);
    }

    [Fact]
    public void FilesFromBothBackendsShareOneNamespace()
    {
        var dataA = new byte[] { 1, 2, 3, 4, 5 };
        var dataB = new byte[] { 9, 8, 7 };
        WriteBackendFile(Path.Combine(_backendA, "shared", "a.bin"), dataA);
        WriteBackendFile(Path.Combine(_backendB, "shared", "b.bin"), dataB);

        using var pool = CreatePool();

        Assert.Equal(NtStatus.Success, pool.Fs.FindFiles("\\shared", out var entries, new MockDokanFileInfo()));
        Assert.Equal(new[] { "a.bin", "b.bin" }, entries.Select(e => e.FileName).OrderBy(n => n).ToArray());

        var infoA = new MockDokanFileInfo();
        Assert.Equal(NtStatus.Success, pool.Fs.CreateFile("\\shared\\a.bin", DokanAccess.ReadData, FileShare.Read,
            FileMode.Open, FileOptions.None, FileAttributes.Normal, infoA));
        Assert.Equal(dataA, ReadAll(pool.Fs, "\\shared\\a.bin", infoA));
        pool.Fs.CloseFile("\\shared\\a.bin", infoA);

        var infoB = new MockDokanFileInfo();
        Assert.Equal(NtStatus.Success, pool.Fs.CreateFile("\\shared\\b.bin", DokanAccess.ReadData, FileShare.Read,
            FileMode.Open, FileOptions.None, FileAttributes.Normal, infoB));
        Assert.Equal(dataB, ReadAll(pool.Fs, "\\shared\\b.bin", infoB));
        pool.Fs.CloseFile("\\shared\\b.bin", infoB);
    }

    [Fact]
    public void NewFileIsPlacedOnFirstBackendInOrder()
    {
        using var pool = CreatePool();

        var info = new MockDokanFileInfo();
        Assert.Equal(NtStatus.Success, pool.Fs.CreateFile("\\games\\new.bin", DokanAccess.WriteData | DokanAccess.ReadData,
            FileShare.ReadWrite, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info));
        Assert.Equal(NtStatus.Success, pool.Fs.WriteFile("\\games\\new.bin", new byte[] { 42, 43 }, out var written, 0, info));
        Assert.Equal(2, written);
        pool.Fs.Cleanup("\\games\\new.bin", info);
        pool.Fs.CloseFile("\\games\\new.bin", info);

        Assert.True(File.Exists(Path.Combine(_backendA, "games", "new.bin")));
        Assert.False(File.Exists(Path.Combine(_backendB, "games", "new.bin")));
        Assert.True(pool.Router.TryGetRecord("\\games\\new.bin", out var record));
        Assert.Equal(_idA, record!.BackendId);
        Assert.Equal(2, record.Length);
    }

    [Fact]
    public void DirectoryExistsOnlyInIndex()
    {
        using var pool = CreatePool();

        var info = new MockDokanFileInfo { IsDirectory = true };
        Assert.Equal(NtStatus.Success, pool.Fs.CreateFile("\\only-virtual", DokanAccess.ReadAttributes, FileShare.ReadWrite,
            FileMode.CreateNew, FileOptions.None, FileAttributes.Directory, info));

        Assert.True(pool.Router.DirectoryExists("\\only-virtual"));
        Assert.False(Directory.Exists(Path.Combine(_backendA, "only-virtual")));
        Assert.False(Directory.Exists(Path.Combine(_backendB, "only-virtual")));

        Assert.Equal(NtStatus.Success, pool.Fs.FindFiles("\\", out var entries, new MockDokanFileInfo()));
        var entry = entries.Single(e => e.FileName == "only-virtual");
        Assert.True(entry.Attributes.HasFlag(FileAttributes.Directory));
        Assert.True(entry.LastWriteTime > new DateTime(2000, 1, 1));
    }

    [Fact]
    public void DeleteRemovesPhysicalFileAndIndexEntry()
    {
        WriteBackendFile(Path.Combine(_backendA, "a.txt"), new byte[] { 1 });
        using var pool = CreatePool();

        var info = new MockDokanFileInfo();
        Assert.Equal(NtStatus.Success, pool.Fs.DeleteFile("\\a.txt", info));
        Assert.True(info.DeletePending);
        pool.Fs.Cleanup("\\a.txt", info);
        pool.Fs.CloseFile("\\a.txt", info);

        Assert.False(File.Exists(Path.Combine(_backendA, "a.txt")));
        Assert.False(pool.Router.TryGetRecord("\\a.txt", out _));
    }

    [Fact]
    public void MoveFileKeepsBackendAndRenamesPhysical()
    {
        WriteBackendFile(Path.Combine(_backendB, "dir", "a.txt"), new byte[] { 7, 7 });
        using var pool = CreatePool();

        Assert.Equal(NtStatus.Success, pool.Fs.MoveFile("\\dir\\a.txt", "\\dir\\b.txt", false, new MockDokanFileInfo()));

        Assert.True(File.Exists(Path.Combine(_backendB, "dir", "b.txt")));
        Assert.False(File.Exists(Path.Combine(_backendB, "dir", "a.txt")));
        Assert.Equal(_idB, pool.Router.Locate("\\dir\\b.txt")!.Backend.Id);
    }

    [Fact]
    public void MoveDirectoryRenamesTreeOnSameBackend()
    {
        WriteBackendFile(Path.Combine(_backendA, "dir", "sub", "a.txt"), new byte[] { 1, 2 });
        WriteBackendFile(Path.Combine(_backendB, "dir", "b.txt"), new byte[] { 3 });
        using var pool = CreatePool();

        var info = new MockDokanFileInfo { IsDirectory = true };
        Assert.Equal(NtStatus.Success, pool.Fs.MoveFile("\\dir", "\\renamed", false, info));

        Assert.True(File.Exists(Path.Combine(_backendA, "renamed", "sub", "a.txt")));
        Assert.True(File.Exists(Path.Combine(_backendB, "renamed", "b.txt")));
        Assert.False(Directory.Exists(Path.Combine(_backendA, "dir")));

        Assert.Equal(NtStatus.Success, pool.Fs.FindFiles("\\renamed", out var entries, new MockDokanFileInfo()));
        Assert.Contains(entries, e => e.FileName == "sub");
        Assert.Contains(entries, e => e.FileName == "b.txt");
        Assert.False(pool.Router.DirectoryExists("\\dir"));
    }

    [Fact]
    public void ExistingFileOnOfflineBackendReturnsDeviceNotReady()
    {
        WriteBackendFile(Path.Combine(_backendA, "a.txt"), new byte[] { 5 });
        using var pool = CreatePool(probe: path => !path.Equals(_backendA, StringComparison.OrdinalIgnoreCase));
        pool.Router.ProbeAll();

        var info = new MockDokanFileInfo();
        var status = pool.Fs.CreateFile("\\a.txt", DokanAccess.WriteData, FileShare.ReadWrite, FileMode.Open,
            FileOptions.None, FileAttributes.Normal, info);

        Assert.Equal(NtStatus.NoSuchDevice, status);
        Assert.False(File.Exists(Path.Combine(_backendB, "a.txt")));
    }

    [Fact]
    public void ReadOnlyBackendRejectsWrite()
    {
        WriteBackendFile(Path.Combine(_backendA, "a.txt"), new byte[] { 5 });
        using var pool = CreatePool(o =>
        {
            o.Backends[0].ReadOnly = true;
            o.Backends[1].ReadOnly = true;
        });

        var info = new MockDokanFileInfo();
        var status = pool.Fs.CreateFile("\\a.txt", DokanAccess.WriteData, FileShare.ReadWrite, FileMode.Open,
            FileOptions.None, FileAttributes.Normal, info);

        Assert.Equal(NtStatus.AccessDenied, status);
    }

    [Fact]
    public void DiskFreeSpaceIsSummedAcrossBackends()
    {
        using var pool = CreatePool(space: path =>
            path.Equals(_backendA, StringComparison.OrdinalIgnoreCase) ? (100, 200) : (300, 400));

        Assert.Equal(NtStatus.Success, pool.Fs.GetDiskFreeSpace(out var free, out var total, out _, new MockDokanFileInfo()));
        Assert.Equal(400, free);
        Assert.Equal(600, total);
    }

    // ---------- 索引按需补齐 ----------

    [Fact]
    public void MountDoesNotScanBackendContent()
    {
        for (var i = 0; i < 200; i++)
            WriteBackendFile(Path.Combine(_backendA, "many", $"f{i:D4}.bin"), new byte[] { 1 });

        using var pool = CreatePool(fill: false);

        // 挂载时一个文件都不该被读进索引：扫描已经从挂载路径上摘掉了。
        Assert.Equal(0, pool.Router.Index.FileCount);
        Assert.Empty(pool.Router.Index.Directories);
    }

    [Fact]
    public void ListingUnscannedDirectoryEnumeratesJustThatDirectory()
    {
        WriteBackendFile(Path.Combine(_backendA, "games", "a.bin"), new byte[] { 1, 2, 3 });
        WriteBackendFile(Path.Combine(_backendB, "games", "sub", "b.bin"), new byte[] { 4 });

        using var pool = CreatePool(fill: false);
        Assert.Equal(0, pool.Router.Index.FileCount);

        Assert.Equal(NtStatus.Success, pool.Fs.FindFiles("\\games", out var entries, new MockDokanFileInfo()));
        Assert.Contains(entries, e => e.FileName == "a.bin");
        Assert.Contains(entries, e => e.FileName == "sub");

        // 只枚举了 games 这一层，sub 的内容还没进去。
        Assert.Equal(1, pool.Router.Index.FileCount);

        Assert.Equal(NtStatus.Success, pool.Fs.FindFiles("\\games\\sub", out var subEntries, new MockDokanFileInfo()));
        Assert.Contains(subEntries, e => e.FileName == "b.bin");
        Assert.Equal(2, pool.Router.Index.FileCount);
    }

    [Fact]
    public void OpeningFileInUnscannedDirectoryFindsItOnAnyBackend()
    {
        WriteBackendFile(Path.Combine(_backendB, "deep", "nested", "a.txt"), new byte[] { 9, 8 });
        using var pool = CreatePool(fill: false);

        var info = new MockDokanFileInfo();
        Assert.Equal(NtStatus.Success, pool.Fs.CreateFile("\\deep\\nested\\a.txt", DokanAccess.ReadData,
            FileShare.Read, FileMode.Open, FileOptions.None, FileAttributes.Normal, info));
        Assert.Equal(new byte[] { 9, 8 }, ReadAll(pool.Fs, "\\deep\\nested\\a.txt", info));

        pool.Fs.Cleanup("\\deep\\nested\\a.txt", info);
        pool.Fs.CloseFile("\\deep\\nested\\a.txt", info);
    }

    [Fact]
    public void CreateNewInUnscannedDirectoryRejectsFileOnOtherBackend()
    {
        WriteBackendFile(Path.Combine(_backendB, "dir", "a.txt"), new byte[] { 1 });
        using var pool = CreatePool(fill: false);

        var status = pool.Fs.CreateFile("\\dir\\a.txt", DokanAccess.WriteData, FileShare.ReadWrite,
            FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, new MockDokanFileInfo());

        // 索引里还没有它，但不能因此当成新文件写到别的后端去，否则会出现两份。
        Assert.Equal(NtStatus.ObjectNameCollision, status);
        Assert.False(File.Exists(Path.Combine(_backendA, "dir", "a.txt")));
    }

    [Fact]
    public void FillSkipsDirectoriesThatWereAlreadyEnumerated()
    {
        WriteBackendFile(Path.Combine(_backendA, "dir", "a.txt"), new byte[] { 1 });

        using (var first = new PoolRouter(NewOptions(), _log))
        {
            first.Initialize();
            first.FillMissing();
            Assert.True(first.Index.IsEnumerated(_idA, ""));
            Assert.True(first.Index.IsEnumerated(_idA, "dir"));
            Assert.Equal(1, first.Index.FileCount);
        }

        // 后端上凭空多出一个文件：已枚举过的目录不会被重扫，所以它不该悄悄进索引。
        WriteBackendFile(Path.Combine(_backendA, "dir", "external.txt"), new byte[] { 2 });

        using var second = new PoolRouter(NewOptions(), _log);
        second.Initialize();
        second.FillMissing();

        Assert.Equal(1, second.Index.FileCount);

        // 已枚举过的目录不会重扫，所以后端上的外部写入不会自动出现（设计上禁止外部写入，
        // 需要时用 rebuild 显式导入）。
        second.EnsureEnumerated("dir");
        Assert.Equal(1, second.Index.FileCount);
    }
}
