using System.IO;
using DokanNet;
using NasCache.Core;
using DokanAccess = DokanNet.FileAccess;

namespace NasCache.App.Tests;

/// <summary>
/// 不依赖 Dokan 内核驱动的文件系统层测试：直接用 MockDokanFileInfo 调用 IDokanOperations。
/// </summary>
public sealed class DokanFileSystemTests : IDisposable
{
    private readonly string _root;
    private readonly string _backend;
    private readonly string _cache;
    private readonly CacheOptions _options;

    public DokanFileSystemTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nascache-dokan-tests", Guid.NewGuid().ToString("N"));
        _backend = Path.Combine(_root, "backend");
        _cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(Path.Combine(_backend, "GameA", "data"));

        _options = new CacheOptions
        {
            BackendPath = _backend,
            CacheDirectory = _cache,
            SsdCacheSizeGb = 1,
            RamCacheEnabled = false,
            BlockSizeKb = 64,
            ValidateOnOpen = true,
            ValidateTtlSeconds = 0,
            StatsIntervalSeconds = 3600,
            LogLevel = "Error",
            LogFile = Path.Combine(_root, "nascache.log"),
        };
        _options.Normalize();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    private static byte[] WriteFile(string path, int size, int seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        return data;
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
    public void ReadThroughCache_ServesSecondReadFromLocalCache()
    {
        var content = WriteFile(Path.Combine(_backend, "GameA", "data", "pak0.pak"), 1536 * 1024 + 11, 1);
        const string virtualPath = "\\GameA\\data\\pak0.pak";

        using var engine = CreateEngineAndFs(out var fs, out var log);
        using (log)
        {
            var first = new MockDokanFileInfo();
            Assert.Equal(NtStatus.Success, fs.CreateFile(virtualPath, DokanAccess.ReadData | DokanAccess.ReadAttributes,
                FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, first));

            var read = ReadAllViaFs(fs, virtualPath, first);
            Assert.Equal(content, read);

            fs.Cleanup(virtualPath, first);
            fs.CloseFile(virtualPath, first);
            WaitFor(() => engine.CachedFileCount == 1, "文件进入 SSD 缓存");

            var second = new MockDokanFileInfo();
            Assert.Equal(NtStatus.Success, fs.CreateFile(virtualPath, DokanAccess.ReadData, FileShare.ReadWrite,
                FileMode.Open, FileOptions.None, FileAttributes.Normal, second));
            Assert.Equal(content, ReadAllViaFs(fs, virtualPath, second));

            var info = new MockDokanFileInfo();
            fs.CreateFile(virtualPath, DokanAccess.ReadAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, info);
            Assert.Equal(NtStatus.Success, fs.GetFileInformation(virtualPath, out var fileInfo, info));
            Assert.Equal(content.Length, fileInfo.Length);
            fs.CloseFile(virtualPath, info);

            fs.Cleanup(virtualPath, second);
            fs.CloseFile(virtualPath, second);
        }
    }

    [Fact]
    public void WriteThrough_UpdatesBackendAndInvalidatesCache()
    {
        var content = WriteFile(Path.Combine(_backend, "GameA", "data", "save.dat"), 256 * 1024, 2);
        const string virtualPath = "\\GameA\\data\\save.dat";

        using var engine = CreateEngineAndFs(out var fs, out var log);
        using (log)
        {
            var readInfo = new MockDokanFileInfo();
            fs.CreateFile(virtualPath, DokanAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None,
                FileAttributes.Normal, readInfo);
            Assert.Equal(content, ReadAllViaFs(fs, virtualPath, readInfo));
            fs.Cleanup(virtualPath, readInfo);
            fs.CloseFile(virtualPath, readInfo);
            WaitFor(() => engine.CachedFileCount == 1, "文件进入缓存");

            var payload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            var writeInfo = new MockDokanFileInfo();
            Assert.Equal(NtStatus.Success, fs.CreateFile(virtualPath, DokanAccess.WriteData | DokanAccess.ReadData,
                FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, writeInfo));
            Assert.Equal(NtStatus.Success, fs.WriteFile(virtualPath, payload, out var written, 0, writeInfo));
            Assert.Equal(payload.Length, written);
            fs.Cleanup(virtualPath, writeInfo);
            fs.CloseFile(virtualPath, writeInfo);

            Assert.Equal(0, engine.CachedFileCount);
            var onDisk = File.ReadAllBytes(Path.Combine(_backend, "GameA", "data", "save.dat"));
            Assert.Equal(payload, onDisk[..payload.Length]);
        }
    }

    [Fact]
    public void DirectoryEnumerationAndMetadataWork()
    {
        WriteFile(Path.Combine(_backend, "GameA", "data", "pak0.pak"), 1024, 3);
        WriteFile(Path.Combine(_backend, "GameA", "data", "note.txt"), 128, 4);
        Directory.CreateDirectory(Path.Combine(_backend, "GameA", "data", "subdir"));

        using var engine = CreateEngineAndFs(out var fs, out var log);
        using (log)
        {
            var rootInfo = new MockDokanFileInfo();
            Assert.Equal(NtStatus.Success, fs.CreateFile("\\", DokanAccess.ReadAttributes, FileShare.ReadWrite,
                FileMode.Open, FileOptions.None, FileAttributes.Directory, rootInfo));
            Assert.True(rootInfo.IsDirectory);

            Assert.Equal(NtStatus.Success, fs.FindFiles("\\GameA\\data", out var entries, rootInfo));
            var names = entries.Select(e => e.FileName).OrderBy(n => n).ToArray();
            Assert.Equal(new[] { "note.txt", "pak0.pak", "subdir" }, names);

            Assert.Equal(NtStatus.Success, fs.FindFilesWithPattern("\\GameA\\data", "*.pak", out var pakFiles, rootInfo));
            Assert.Single(pakFiles);
            Assert.Equal("pak0.pak", pakFiles[0].FileName);

            Assert.Equal(NtStatus.Success, fs.GetFileInformation("\\GameA\\data\\note.txt", out var meta, new MockDokanFileInfo()));
            Assert.Equal(128, meta.Length);
            Assert.False(meta.Attributes.HasFlag(FileAttributes.Directory));
        }
    }

    [Fact]
    public void DeleteAndMoveInvalidateCache()
    {
        WriteFile(Path.Combine(_backend, "GameA", "data", "tmp.bin"), 64 * 1024, 5);
        using var engine = CreateEngineAndFs(out var fs, out var log);
        using (log)
        {
            var info = new MockDokanFileInfo();
            fs.CreateFile("\\GameA\\data\\tmp.bin", DokanAccess.ReadData, FileShare.ReadWrite, FileMode.Open,
                FileOptions.None, FileAttributes.Normal, info);
            ReadAllViaFs(fs, "\\GameA\\data\\tmp.bin", info);
            fs.Cleanup("\\GameA\\data\\tmp.bin", info);
            fs.CloseFile("\\GameA\\data\\tmp.bin", info);
            WaitFor(() => engine.CachedFileCount == 1, "文件进入缓存");

            Assert.Equal(NtStatus.Success, fs.MoveFile("\\GameA\\data\\tmp.bin", "\\GameA\\data\\renamed.bin", false, new MockDokanFileInfo()));
            Assert.Equal(0, engine.CachedFileCount);
            Assert.True(File.Exists(Path.Combine(_backend, "GameA", "data", "renamed.bin")));

            Assert.Equal(NtStatus.Success, fs.DeleteFile("\\GameA\\data\\renamed.bin", new MockDokanFileInfo()));
            Assert.False(File.Exists(Path.Combine(_backend, "GameA", "data", "renamed.bin")));
        }
    }

    [Fact]
    public void MissingFile_ReturnsNotFound()
    {
        using var engine = CreateEngineAndFs(out var fs, out var log);
        using (log)
        {
            var info = new MockDokanFileInfo();
            Assert.Equal(NtStatus.ObjectNameNotFound, fs.CreateFile("\\nope.bin", DokanAccess.ReadData, FileShare.Read,
                FileMode.Open, FileOptions.None, FileAttributes.Normal, info));
            Assert.Equal(NtStatus.ObjectNameNotFound, fs.GetFileInformation("\\nope.bin", out _, new MockDokanFileInfo()));
        }
    }

    private CacheEngine CreateEngineAndFs(out DokanFileSystem fs, out Log log)
    {
        log = new Log(_options.EffectiveLogFile, LogLevel.Error, echoToConsole: false);
        var engine = new CacheEngine(_options, log);
        engine.Initialize();
        fs = new DokanFileSystem(engine, _options, log);
        return engine;
    }

    private static byte[] ReadAllViaFs(DokanFileSystem fs, string virtualPath, MockDokanFileInfo info)
    {
        var buffer = new byte[64 * 1024];
        using var result = new MemoryStream();
        long offset = 0;
        while (true)
        {
            var status = fs.ReadFile(virtualPath, buffer, out var read, offset, info);
            Assert.Equal(NtStatus.Success, status);
            if (read <= 0) break;
            result.Write(buffer, 0, read);
            offset += read;
        }
        return result.ToArray();
    }
}
