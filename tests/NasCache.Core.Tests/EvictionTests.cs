using NasCache.Core;
using Xunit;

namespace NasCache.Core.Tests;

/// <summary>v0.3.3 统一淘汰队列：整文件与块在同一条 LRU 队列里按「最近被读到的时间」比较。</summary>
public sealed class EvictionTests : IDisposable
{
    private readonly string _root;
    private readonly string _backend;
    private readonly string _cache;

    public EvictionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nascache-tests", Guid.NewGuid().ToString("N"));
        _backend = Path.Combine(_root, "backend");
        _cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(_backend);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* 测试清理失败可忽略 */ }
    }

    private CacheOptions CreateOptions(Action<CacheOptions>? configure = null)
    {
        var options = new CacheOptions
        {
            BackendPath = _backend,
            CacheDirectory = _cache,
            // 0.88 MB：可容纳「整文件 768KB」或「整文件 768KB + 块 256KB」之一，
            // 两者同时存在必定淘汰一个，且淘汰任意一个后都回到上限以内。
            SsdCacheSizeGb = 0.88 / 1024,
            RamCacheEnabled = false,
            BlockSizeKb = 256,
            // 不后台预取：读满整个文件时同步提交，测试里可以精确控制进入缓存的先后顺序
            PrefetchOnOpen = false,
            ValidateOnOpen = true,
            ValidateTtlSeconds = 0,
            StatsIntervalSeconds = 3600,
            LogLevel = "Error",
            LogFile = Path.Combine(_root, "nascache.log"),
        };
        configure?.Invoke(options);
        options.Normalize();
        return options;
    }

    private CacheEngine CreateEngine(CacheOptions options, out Log log)
    {
        log = new Log(options.EffectiveLogFile, LogLevel.Error, echoToConsole: false);
        var engine = new CacheEngine(options, log);
        engine.Initialize();
        return engine;
    }

    private string WriteBackendFile(string relativePath, byte[] content)
    {
        var path = Path.Combine(_backend, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static byte[] RandomBytes(int size, int seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static byte[] ReadAll(ICachedReadHandle handle, int chunkSize = 64 * 1024)
    {
        var buffer = new byte[chunkSize];
        using var result = new MemoryStream();
        long offset = 0;
        while (true)
        {
            var read = handle.Read(offset, buffer, buffer.Length);
            if (read <= 0) break;
            result.Write(buffer, 0, read);
            offset += read;
        }
        return result.ToArray();
    }

    private static void ReadAt(ICachedReadHandle handle, long offset, byte[] buffer, byte[] expected)
    {
        var read = handle.Read(offset, buffer, buffer.Length);
        Assert.Equal(buffer.Length, read);
        Assert.Equal(expected.AsSpan((int)offset, buffer.Length).ToArray(), buffer);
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

    private static void WarmWholeFile(CacheEngine engine, string virtualPath, string backendPath, byte[] content)
    {
        using (var handle = engine.OpenRead(virtualPath, backendPath))
        {
            Assert.Equal(content, ReadAll(handle));
        }
    }

    private static void WarmChunk(CacheEngine engine, string virtualPath, string backendPath, byte[] content)
    {
        var buffer = new byte[4096];
        using (var handle = engine.OpenRead(virtualPath, backendPath))
        {
            ReadAt(handle, 0, buffer, content);
            ReadAt(handle, 1024 * 1024, buffer, content);
            // 回到第一块：非顺序的重复访问，触发块缓存
            ReadAt(handle, 0, buffer, content);
        }
        WaitFor(() => engine.CachedChunkCount >= 1, "块写入缓存");
    }

    [Fact]
    public void UnifiedQueue_EvictsOlderWholeFileBeforeNewerChunk()
    {
        var small = RandomBytes(768 * 1024, 101);
        var smallBackend = WriteBackendFile("small.dat", small);
        var big = RandomBytes(2 * 1024 * 1024, 102);
        var bigBackend = WriteBackendFile("big.rpf", big);

        var options = CreateOptions(o => o.MaxCacheFileSizeMb = 1);
        using var engine = CreateEngine(options, out var log);
        using (log)
        {
            // 整文件先进入缓存（更久没被读），块后进入（更新）
            WarmWholeFile(engine, "\\small.dat", smallBackend, small);
            WarmChunk(engine, "\\big.rpf", bigBackend, big);

            WaitFor(() => engine.CachedFileCount == 0 && engine.CachedChunkCount == 1 &&
                          engine.CachedBytes + engine.CachedChunkBytes <= options.SsdCacheSizeBytes &&
                          engine.Stats.Evictions > 0,
                "超出上限后淘汰更旧的整文件，保留更新的块");
            Assert.Equal(0, engine.CachedFileCount);
            Assert.Equal(1, engine.CachedChunkCount);
            Assert.True(engine.Stats.Evictions > 0);
        }
    }

    [Fact]
    public void UnifiedQueue_EvictsOlderChunkBeforeNewerWholeFile()
    {
        var small = RandomBytes(768 * 1024, 111);
        var smallBackend = WriteBackendFile("small.dat", small);
        var big = RandomBytes(2 * 1024 * 1024, 112);
        var bigBackend = WriteBackendFile("big.rpf", big);

        var options = CreateOptions(o => o.MaxCacheFileSizeMb = 1);
        using var engine = CreateEngine(options, out var log);
        using (log)
        {
            // 块先进入缓存（更旧），整文件后进入（更新）
            WarmChunk(engine, "\\big.rpf", bigBackend, big);
            WarmWholeFile(engine, "\\small.dat", smallBackend, small);

            WaitFor(() => engine.CachedChunkCount == 0 && engine.CachedFileCount == 1 &&
                          engine.CachedBytes + engine.CachedChunkBytes <= options.SsdCacheSizeBytes &&
                          engine.Stats.Evictions > 0,
                "超出上限后淘汰更旧的块，保留更新的整文件");
            Assert.Equal(1, engine.CachedFileCount);
            Assert.Equal(0, engine.CachedChunkCount);
            Assert.True(engine.Stats.Evictions > 0);
        }
    }

    [Fact]
    public void WholeFile_ReadingAgainRefreshesLruOrder_NotOnlyOpen()
    {
        var a = RandomBytes(400 * 1024, 121);
        var b = RandomBytes(400 * 1024, 122);
        var c = RandomBytes(400 * 1024, 123);
        var pathA = WriteBackendFile("a.dat", a);
        var pathB = WriteBackendFile("b.dat", b);
        var pathC = WriteBackendFile("c.dat", c);

        var options = CreateOptions(o => o.MaxCacheFileSizeMb = 64);
        using var engine = CreateEngine(options, out var log);
        using (log)
        {
            WarmWholeFile(engine, "\\a.dat", pathA, a);
            Assert.Equal(1, engine.CachedFileCount);

            // 先打开 A 并一直持有句柄，此时 A 成为较旧的一方
            var holdA = engine.OpenRead("\\a.dat", pathA);
            Assert.IsType<BlobReadHandle>(holdA);

            WarmWholeFile(engine, "\\b.dat", pathB, b);
            WaitFor(() => engine.CachedFileCount == 2, "A、B 都在缓存中");

            // 不重新打开，只对 A 再读一次：最近访问时间应当刷新到 B 之后
            var buffer = new byte[4096];
            Assert.Equal(buffer.Length, holdA.Read(0, buffer, buffer.Length));
            holdA.Dispose();

            WarmWholeFile(engine, "\\c.dat", pathC, c);
            WaitFor(() => engine.CachedFileCount == 2 && engine.CachedBytes <= options.SsdCacheSizeBytes,
                "超出上限后完成一次淘汰");

            // 被淘汰的应是更久没被读的 B，而不是刚读过一次的 A
            using (var stillA = engine.OpenRead("\\a.dat", pathA))
            {
                Assert.IsType<BlobReadHandle>(stillA);
            }
            using (var missedB = engine.OpenRead("\\b.dat", pathB))
            {
                Assert.IsType<FillSession>(missedB);
            }
        }
    }

    [Fact]
    public void Eviction_RemovesOnlyEnoughToFitLimit()
    {
        var files = new List<(string Virtual, string Backend, byte[] Content)>();
        for (var i = 0; i < 3; i++)
        {
            var content = RandomBytes(400 * 1024, 131 + i);
            var name = $"f{i}.dat";
            files.Add(("\\" + name, WriteBackendFile(name, content), content));
        }

        var options = CreateOptions();

        using var engine = CreateEngine(options, out var log);
        using (log)
        {
            foreach (var file in files)
                WarmWholeFile(engine, file.Virtual, file.Backend, file.Content);

            // 三个 400KB，上限约 0.88MB：进来第三个后只需淘汰一个，不应多淘汰
            WaitFor(() => engine.CachedFileCount == 2 && engine.Stats.Evictions == 1 &&
                          engine.CachedBytes <= options.SsdCacheSizeBytes,
                "只淘汰刚好够腾出空间的数量");
            Thread.Sleep(150);
            Assert.Equal(2, engine.CachedFileCount);
            Assert.Equal(2 * 400 * 1024, engine.CachedBytes);
            Assert.Equal(1, engine.Stats.Evictions);
            Assert.Equal(400 * 1024, engine.Stats.EvictedBytes);
        }
    }
}
