using NasCache.Core;
using Xunit;

namespace NasCache.Core.Tests;

public sealed class CacheEngineTests : IDisposable
{
    private readonly string _root;
    private readonly string _backend;
    private readonly string _cache;

    public CacheEngineTests()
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
            SsdCacheSizeGb = 1,
            RamCacheEnabled = false,
            BlockSizeKb = 256,
            PrefetchOnOpen = true,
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
    public void FirstReadFillsCache_SecondReadComesFromLocalCache()
    {
        var content = RandomBytes(3 * 1024 * 1024 + 137, 1);
        var backendPath = WriteBackendFile("game.pak", content);
        var options = CreateOptions();
        using var engine = CreateEngine(options, out var log);
        using (log)
        {
            using (var handle = engine.OpenRead("\\game.pak", backendPath))
            {
                Assert.Equal(content, ReadAll(handle));
            }

            WaitFor(() => engine.CachedFileCount == 1, "首次读取后写入缓存");
            Assert.Equal(content.Length, engine.CachedBytes);

            using var second = engine.OpenRead("\\game.pak", backendPath);
            Assert.IsType<BlobReadHandle>(second);
            Assert.Equal(content, ReadAll(second));
        }
    }

    [Fact]
    public void ChangedBackendFile_InvalidatesCache()
    {
        var first = RandomBytes(1024 * 1024, 2);
        var backendPath = WriteBackendFile("data.bin", first);
        var options = CreateOptions();
        using var engine = CreateEngine(options, out var log);
        using (log)
        {
            using (var handle = engine.OpenRead("\\data.bin", backendPath))
            {
                Assert.Equal(first, ReadAll(handle));
            }
            WaitFor(() => engine.CachedFileCount == 1, "首次读取后写入缓存");

            var second = RandomBytes(1024 * 1024 + 4096, 3);
            File.WriteAllBytes(backendPath, second);
            File.SetLastWriteTimeUtc(backendPath, DateTime.UtcNow.AddMinutes(1));

            using var handle2 = engine.OpenRead("\\data.bin", backendPath);
            Assert.Equal(second, ReadAll(handle2));
            WaitFor(() => engine.CachedFileCount == 1 && engine.CachedBytes == second.Length, "替换缓存");
        }
    }

    [Fact]
    public void CacheEvictsLeastRecentlyUsed_WhenOverLimit()
    {
        var files = new List<(string Virtual, string Backend, byte[] Content)>();
        for (var i = 0; i < 3; i++)
        {
            var content = RandomBytes(1024 * 1024, 10 + i);
            var name = $"pak{i}.pak";
            files.Add(("\\" + name, WriteBackendFile(name, content), content));
        }

        // 约 2MB 上限，3 个 1MB 文件必然触发淘汰
        var options = CreateOptions(o => o.SsdCacheSizeGb = 2.0 / 1024);
        using var engine = CreateEngine(options, out var log);
        using (log)
        {
            foreach (var file in files)
            {
                using var handle = engine.OpenRead(file.Virtual, file.Backend);
                Assert.Equal(file.Content, ReadAll(handle));
                WaitFor(() => engine.CachedBytes >= file.Content.Length, "当前文件进入缓存");
            }

            WaitFor(() => engine.CachedBytes <= options.SsdCacheSizeBytes, "缓存被淘汰到上限以内");
            Assert.True(engine.CachedFileCount < 3, "至少淘汰了一个文件");
            Assert.True(engine.Stats.Evictions > 0, "记录了淘汰次数");
        }
    }

    [Fact]
    public void ZeroLengthFile_ReturnsEmptyHandle()
    {
        var backendPath = WriteBackendFile("empty.dat", Array.Empty<byte>());
        var options = CreateOptions();
        using var engine = CreateEngine(options, out var log);
        using (log)
        {
            using var handle = engine.OpenRead("\\empty.dat", backendPath);
            Assert.IsType<MemoryReadHandle>(handle);
            Assert.Equal(0, handle.Length);
            Assert.Empty(ReadAll(handle));
        }
    }

    [Fact]
    public void OversizedFile_UsesChunkedHandle_AndSequentialReadIsNotCached()
    {
        var content = RandomBytes(2 * 1024 * 1024, 20);
        var backendPath = WriteBackendFile("big.bin", content);
        var options = CreateOptions(o => o.MaxCacheFileSizeMb = 1);
        using var engine = CreateEngine(options, out var log);
        using (log)
        {
            using var handle = engine.OpenRead("\\big.bin", backendPath);
            Assert.IsType<ChunkedReadHandle>(handle);
            Assert.Equal(content, ReadAll(handle));
            Assert.Equal(0, engine.CachedChunkCount);
        }
    }

    [Fact]
    public void ChunkCache_CachesRepeatedRandomReads()
    {
        var content = RandomBytes(4 * 1024 * 1024, 21);
        var backendPath = WriteBackendFile("archive.rpf", content);
        var options = CreateOptions(o => o.MaxCacheFileSizeMb = 1);
        using var engine = CreateEngine(options, out var log);
        using (log)
        {
            var buffer = new byte[4096];
            using (var handle = engine.OpenRead("\\archive.rpf", backendPath))
            {
                ReadAt(handle, 0, buffer, content);
                ReadAt(handle, 2 * 1024 * 1024, buffer, content);
                // 回到第一块，属于非顺序的重复访问，应当触发块缓存
                ReadAt(handle, 0, buffer, content);
            }

            WaitFor(() => engine.CachedChunkCount == 1, "随机复读的块进入块缓存");

            var networkBefore = engine.Stats.SmbReadBytes;
            using (var handle = engine.OpenRead("\\archive.rpf", backendPath))
            {
                ReadAt(handle, 1024, buffer, content);
            }

            Assert.Equal(networkBefore, engine.Stats.SmbReadBytes);
            Assert.True(engine.Stats.SsdOps > 0, "块缓存命中计入 SSD 读取");
        }
    }

    [Fact]
    public void ChunkCache_InvalidatedWhenBackendFileChanges()
    {
        var first = RandomBytes(2 * 1024 * 1024, 22);
        var backendPath = WriteBackendFile("archive2.rpf", first);
        var options = CreateOptions(o => o.MaxCacheFileSizeMb = 1);
        using var engine = CreateEngine(options, out var log);
        using (log)
        {
            var buffer = new byte[4096];
            using (var handle = engine.OpenRead("\\archive2.rpf", backendPath))
            {
                ReadAt(handle, 0, buffer, first);
                ReadAt(handle, 1024 * 1024, buffer, first);
                ReadAt(handle, 0, buffer, first);
            }
            WaitFor(() => engine.CachedChunkCount == 1, "随机复读的块进入块缓存");

            var second = RandomBytes(2 * 1024 * 1024, 23);
            File.WriteAllBytes(backendPath, second);
            File.SetLastWriteTimeUtc(backendPath, DateTime.UtcNow.AddMinutes(1));

            using (var handle = engine.OpenRead("\\archive2.rpf", backendPath))
            {
                ReadAt(handle, 0, buffer, second);
            }

            WaitFor(() => engine.CachedChunkCount == 0, "后端变化后旧块被丢弃");
        }
    }

    [Fact]
    public void ChunkCache_PersistsAcrossRestart()
    {
        var content = RandomBytes(4 * 1024 * 1024, 24);
        var backendPath = WriteBackendFile("archive3.rpf", content);
        var options = CreateOptions(o => o.MaxCacheFileSizeMb = 1);
        var buffer = new byte[4096];

        using (var engine = CreateEngine(options, out var log))
        using (log)
        {
            using (var handle = engine.OpenRead("\\archive3.rpf", backendPath))
            {
                ReadAt(handle, 0, buffer, content);
                ReadAt(handle, 2 * 1024 * 1024, buffer, content);
                ReadAt(handle, 0, buffer, content);
            }
            WaitFor(() => engine.CachedChunkCount == 1, "随机复读的块进入块缓存");
        }

        using (var engine = CreateEngine(options, out var log))
        using (log)
        {
            Assert.Equal(1, engine.CachedChunkCount);

            var networkBefore = engine.Stats.SmbReadBytes;
            using var handle = engine.OpenRead("\\archive3.rpf", backendPath);
            ReadAt(handle, 1024, buffer, content);
            Assert.Equal(networkBefore, engine.Stats.SmbReadBytes);
        }
    }

    private static void ReadAt(ICachedReadHandle handle, long offset, byte[] buffer, byte[] expected)
    {
        var read = handle.Read(offset, buffer, buffer.Length);
        Assert.Equal(buffer.Length, read);
        Assert.Equal(expected.AsSpan((int)offset, buffer.Length).ToArray(), buffer);
    }

    [Fact]
    public void Warmup_SkipsFilesAboveCacheLimit()
    {
        var small = RandomBytes(256 * 1024, 30);
        var big = RandomBytes(2 * 1024 * 1024, 31);
        WriteBackendFile(Path.Combine("game", "small.dat"), small);
        WriteBackendFile(Path.Combine("game", "big.pak"), big);

        var options = CreateOptions(o => o.MaxCacheFileSizeMb = 1);
        using var engine = CreateEngine(options, out var log);
        using (log)
        {
            var result = CacheWarmer.Warm(engine, _backend, "\\game", CancellationToken.None);

            Assert.Equal(1, result.Files);
            Assert.Equal(1, result.SkippedFiles);
            Assert.Equal(big.Length, result.SkippedBytes);
            WaitFor(() => engine.CachedFileCount == 1, "预热只把小于上限的文件写入缓存");
            Assert.Equal(small.Length, engine.CachedBytes);
        }
    }

    [Fact]
    public void RamCacheStore_EvictsLruEntries()
    {
        var store = new RamCacheStore(1024);
        store.Put(RamCacheStore.FileKey("\\a"), "\\a", new FileStamp(600, 1), new byte[600]);
        store.Put(RamCacheStore.FileKey("\\b"), "\\b", new FileStamp(600, 1), new byte[600]);

        Assert.False(store.TryGet(RamCacheStore.FileKey("\\a"), out _, out _));
        Assert.True(store.TryGet(RamCacheStore.FileKey("\\b"), out var stamp, out var data));
        Assert.Equal(600, stamp.Length);
        Assert.Equal(600, data.Length);
        Assert.Equal(600, store.TotalBytes);
    }

    [Fact]
    public void RamCacheStore_RemoveOwnerClearsFileAndChunkEntries()
    {
        var store = new RamCacheStore(64 * 1024);
        store.Put(RamCacheStore.FileKey("\\a.dat"), "\\a.dat", new FileStamp(100, 1), new byte[100]);
        store.Put(RamCacheStore.ChunkKey("\\a.dat", 256 * 1024, 0), "\\a.dat", default, new byte[200]);
        store.Put(RamCacheStore.FileKey("\\b.dat"), "\\b.dat", new FileStamp(100, 1), new byte[100]);

        store.RemoveOwner("\\a.dat");

        Assert.False(store.Contains(RamCacheStore.FileKey("\\a.dat")));
        Assert.False(store.Contains(RamCacheStore.ChunkKey("\\a.dat", 256 * 1024, 0)));
        Assert.True(store.Contains(RamCacheStore.FileKey("\\b.dat")));
        Assert.Equal(100, store.TotalBytes);
    }

    [Fact]
    public void RamCacheStore_SharedLimitEvictsLeastRecentlyUsed()
    {
        var store = new RamCacheStore(1000);
        store.Put(RamCacheStore.FileKey("\\small.dat"), "\\small.dat", new FileStamp(600, 1), new byte[600]);
        store.Put(RamCacheStore.ChunkKey("\\big.rpf", 256 * 1024, 0), "\\big.rpf", default, new byte[600]);

        // 整文件与热块共用一个上限，后写入的块把更早的条目挤出
        Assert.False(store.Contains(RamCacheStore.FileKey("\\small.dat")));
        Assert.True(store.Contains(RamCacheStore.ChunkKey("\\big.rpf", 256 * 1024, 0)));
        Assert.Equal(600, store.TotalBytes);
    }

    [Fact]
    public void HotChunk_IsPromotedToRamAndServedFromMemory()
    {
        var content = RandomBytes(4 * 1024 * 1024, 40);
        var backendPath = WriteBackendFile("hot.rpf", content);
        var options = CreateOptions(o =>
        {
            o.MaxCacheFileSizeMb = 1;
            o.RamCacheEnabled = true;
            o.RamCacheSizeMb = 64;
            o.RamChunkPromoteHits = 3;
        });

        using var engine = CreateEngine(options, out var log);
        using (log)
        {
            var buffer = new byte[4096];
            using (var handle = engine.OpenRead("\\hot.rpf", backendPath))
            {
                ReadAt(handle, 0, buffer, content);
                ReadAt(handle, 2 * 1024 * 1024, buffer, content);
                ReadAt(handle, 0, buffer, content);
            }
            WaitFor(() => engine.CachedChunkCount == 1, "随机复读的块进入块缓存");

            // 在 SSD 上再命中 3 次，达到提升阈值
            for (var i = 0; i < 3; i++)
            {
                using var handle = engine.OpenRead("\\hot.rpf", backendPath);
                ReadAt(handle, 1024, buffer, content);
            }
            WaitFor(() => engine.RamChunkCount == 1, "热块提升到 RAM");

            var ramBefore = engine.Stats.RamBytes;
            var ssdBefore = engine.Stats.SsdBytes;
            using (var handle = engine.OpenRead("\\hot.rpf", backendPath))
            {
                ReadAt(handle, 1024, buffer, content);
            }

            Assert.Equal(ramBefore + buffer.Length, engine.Stats.RamBytes);
            Assert.Equal(ssdBefore, engine.Stats.SsdBytes);
        }
    }

    [Fact]
    public void HotChunk_StaysOnSsdWhenPromotionDisabled()
    {
        var content = RandomBytes(4 * 1024 * 1024, 41);
        var backendPath = WriteBackendFile("hot2.rpf", content);
        var options = CreateOptions(o =>
        {
            o.MaxCacheFileSizeMb = 1;
            o.RamCacheEnabled = true;
            o.RamCacheSizeMb = 64;
            o.RamChunkPromoteHits = 0;
        });

        using var engine = CreateEngine(options, out var log);
        using (log)
        {
            var buffer = new byte[4096];
            using (var handle = engine.OpenRead("\\hot2.rpf", backendPath))
            {
                ReadAt(handle, 0, buffer, content);
                ReadAt(handle, 2 * 1024 * 1024, buffer, content);
                ReadAt(handle, 0, buffer, content);
            }
            WaitFor(() => engine.CachedChunkCount == 1, "随机复读的块进入块缓存");

            for (var i = 0; i < 5; i++)
            {
                using var handle = engine.OpenRead("\\hot2.rpf", backendPath);
                ReadAt(handle, 1024, buffer, content);
            }
            Thread.Sleep(300);

            Assert.Equal(0, engine.RamChunkBytes);
            Assert.Equal(1, engine.CachedChunkCount);
        }
    }

    [Fact]
    public void Invalidate_RemovesPromotedChunksFromRam()
    {
        var content = RandomBytes(4 * 1024 * 1024, 42);
        var backendPath = WriteBackendFile("hot3.rpf", content);
        var options = CreateOptions(o =>
        {
            o.MaxCacheFileSizeMb = 1;
            o.RamCacheEnabled = true;
            o.RamCacheSizeMb = 64;
            o.RamChunkPromoteHits = 3;
        });

        using var engine = CreateEngine(options, out var log);
        using (log)
        {
            var buffer = new byte[4096];
            using (var handle = engine.OpenRead("\\hot3.rpf", backendPath))
            {
                ReadAt(handle, 0, buffer, content);
                ReadAt(handle, 2 * 1024 * 1024, buffer, content);
                ReadAt(handle, 0, buffer, content);
            }
            WaitFor(() => engine.CachedChunkCount == 1, "随机复读的块进入块缓存");

            for (var i = 0; i < 3; i++)
            {
                using var handle = engine.OpenRead("\\hot3.rpf", backendPath);
                ReadAt(handle, 1024, buffer, content);
            }
            WaitFor(() => engine.RamChunkCount == 1, "热块提升到 RAM");

            engine.Invalidate("\\hot3.rpf");

            Assert.Equal(0, engine.RamChunkBytes);
            Assert.Equal(0, engine.CachedChunkCount);
        }
    }

    [Fact]
    public void BackendChange_DropsPromotedChunksFromRam()
    {
        var content = RandomBytes(4 * 1024 * 1024, 43);
        var backendPath = WriteBackendFile("hot4.rpf", content);
        var options = CreateOptions(o =>
        {
            o.MaxCacheFileSizeMb = 1;
            o.RamCacheEnabled = true;
            o.RamCacheSizeMb = 64;
            o.RamChunkPromoteHits = 3;
        });

        using var engine = CreateEngine(options, out var log);
        using (log)
        {
            var buffer = new byte[4096];
            using (var handle = engine.OpenRead("\\hot4.rpf", backendPath))
            {
                ReadAt(handle, 0, buffer, content);
                ReadAt(handle, 2 * 1024 * 1024, buffer, content);
                ReadAt(handle, 0, buffer, content);
            }
            WaitFor(() => engine.CachedChunkCount == 1, "随机复读的块进入块缓存");

            for (var i = 0; i < 3; i++)
            {
                using var handle = engine.OpenRead("\\hot4.rpf", backendPath);
                ReadAt(handle, 1024, buffer, content);
            }
            WaitFor(() => engine.RamChunkCount == 1, "热块提升到 RAM");

            var changed = (byte[])content.Clone();
            changed[1024] ^= 0xFF;
            changed[1025] ^= 0xFF;
            File.WriteAllBytes(backendPath, changed);
            File.SetLastWriteTimeUtc(backendPath, File.GetLastWriteTimeUtc(backendPath).AddMinutes(1));

            using (var handle = engine.OpenRead("\\hot4.rpf", backendPath))
            {
                Assert.IsType<ChunkedReadHandle>(handle);
                Assert.Equal(0, engine.RamChunkBytes);
                ReadAt(handle, 1024, buffer, changed);
            }

            Assert.Equal(0, engine.RamChunkBytes);
            Assert.Equal(0, engine.RamChunkCount);
        }
    }
}
