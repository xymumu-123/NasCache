using NasCache.Core;
using Xunit;

namespace NasCache.Core.Tests;

/// <summary>v0.5.0 一键预热加速（差量缓存切换）：块级对齐保留、只清理无关数据、只补写缺失、预算计入保留字节、安全保护。</summary>
public sealed class ProfileSwitchTests : IDisposable
{
    private readonly string _root;
    private readonly string _backend;
    private readonly string _cache;
    private readonly string _meta;
    private readonly Log _log = new(null, LogLevel.Error, false);

    public ProfileSwitchTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nascache-switch-tests", Guid.NewGuid().ToString("N"));
        _backend = Path.Combine(_root, "backend");
        _cache = Path.Combine(_root, "cache");
        _meta = Path.Combine(_root, "meta");
        Directory.CreateDirectory(_backend);
        Directory.CreateDirectory(_cache);
        Directory.CreateDirectory(_meta);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    private PoolOptions NewOptions()
    {
        var cache = new CacheOptions
        {
            CacheDirectory = _cache,
            SsdCacheSizeGb = 1,
            RamCacheEnabled = false,
            BlockSizeKb = 64,
            MaxCacheFileSizeMb = 0.0625, // 64KB：大于该值走块缓存
            ValidateOnOpen = false,
            StatsIntervalSeconds = 3600,
            LogLevel = "Error",
            LogFile = Path.Combine(_root, "nascache.log"),
        };
        cache.Profile.FlushIntervalSeconds = 3600;
        var options = new PoolOptions
        {
            MountPoint = "X:",
            MetadataRoot = _meta,
            Placement = PlacementPolicy.Sequential,
            ReserveBytes = 0,
            ProbeIntervalMs = 1000,
            OfflineAfterMs = 1000,
            Cache = cache,
        };
        options.Backends.Add(new BackendOptions { Path = _backend, Kind = BackendKind.Local });
        options.Normalize();
        return options;
    }

    private PoolRouter NewRouter(PoolOptions options)
    {
        var router = new PoolRouter(options, _log, null, _ => (1L << 40, 2L << 40));
        router.Initialize();
        router.FillMissing();
        return router;
    }

    private (string Path, FileInfo Info) WriteBackendFile(string relativePath, byte[] content)
    {
        var path = Path.Combine(_backend, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return (path, new FileInfo(path));
    }

    private static byte[] Bytes(int size, int seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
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
    public void SwitchToTarget_KeepsTargetFiles_RemovesUnrelated_AndWritesOnlyMissing()
    {
        var (_, a1) = WriteBackendFile(@"gameA\a1.bin", Bytes(20 * 1024, 1));
        var (_, a2) = WriteBackendFile(@"gameA\a2.bin", Bytes(24 * 1024, 2));
        var (_, b1) = WriteBackendFile(@"gameB\b1.bin", Bytes(28 * 1024, 3));
        var (_, b2) = WriteBackendFile(@"gameB\b2.bin", Bytes(32 * 1024, 4));

        using var router = NewRouter(NewOptions());
        var profile = router.Profile!;
        foreach (var (rel, info) in new[] { (@"\gameA\a1.bin", a1), (@"\gameA\a2.bin", a2), (@"\gameB\b1.bin", b1), (@"\gameB\b2.bin", b2) })
            profile.RecordFileRead(rel, "game.exe", info.Length, info.LastWriteTimeUtc.Ticks, 0, 4096, true, true);

        // 上次残留缓存：游戏 A 两个文件 + 游戏 B 的 b1
        profile.RecordFileRead(@"\gameB\b1.bin", "game.exe", b1.Length, b1.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
        profile.RecordFileRead(@"\gameB\b1.bin", "game.exe", b1.Length, b1.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
        ProfileWarmer.WarmFolder(router, @"\gameA");
        ProfileWarmer.WarmFolder(router, @"\gameB", new ProfileWarmOptions { TopFiles = 1 });
        var engine = router.Backends[0].Engine;
        WaitFor(() => engine.IsFileCached("gameA\\a1.bin") && engine.IsFileCached("gameA\\a2.bin") && engine.IsFileCached("gameB\\b1.bin"),
            "预置 a1、a2、b1 缓存完成");

        var plan = ProfileWarmer.BuildSwitchPlan(router, ProfileDimension.Folder, @"\gameB");
        Assert.Equal(2, plan.FilesMatched);
        var preview = ProfileWarmer.PreviewSwitch(router, plan);
        Assert.True(preview.HasAnythingToRemove);
        Assert.True(preview.HasCachedData);
        Assert.Equal(1, preview.KeepFiles);
        Assert.Equal(b1.Length, preview.KeepBytes);
        Assert.Equal(2, preview.RemoveFiles);
        Assert.Equal(a1.Length + a2.Length, preview.RemoveBytes);
        Assert.Equal(b2.Length, preview.EstimatedNewBytes);
        // 预览不改动缓存
        Assert.True(engine.IsFileCached("gameA\\a1.bin"));

        var result = ProfileWarmer.SwitchToTarget(router, plan);
        Assert.True(result.Ok, result.Warm.Error);
        Assert.Equal(1, result.KeptFiles);
        Assert.Equal(b1.Length, result.KeptBytes);
        Assert.Equal(2, result.RemovedFiles);
        Assert.Equal(a1.Length + a2.Length, result.RemovedBytes);
        Assert.Equal(b2.Length, result.Warm.Bytes); // 只新读 b2，没有重读 b1
        Assert.Equal(1, result.Warm.FilesWarmed);
        Assert.Equal(1, result.Warm.FilesSkippedCached);

        WaitFor(() => engine.IsFileCached("gameB\\b2.bin"), "b2 补写完成");
        Assert.True(engine.IsFileCached("gameB\\b1.bin"));
        Assert.False(engine.IsFileCached("gameA\\a1.bin"));
        Assert.False(engine.IsFileCached("gameA\\a2.bin"));
        Assert.Equal(b1.Length + b2.Length, engine.CachedBytes);
    }

    [Fact]
    public void SwitchToTarget_ChunkAlignment_KeepsOnlyTargetChunksWithoutRewriting()
    {
        const int chunk = 64 * 1024;
        var bigLength = 32 * chunk;
        var otherLength = 8 * chunk;
        var (_, bigInfo) = WriteBackendFile(@"gameB\big.bin", Bytes(bigLength, 11));
        var (_, aBigInfo) = WriteBackendFile(@"gameA\abig.bin", Bytes(otherLength, 12));

        using var router = NewRouter(NewOptions());
        var profile = router.Profile!;
        profile.RecordFileRead(@"\gameB\big.bin", "b.exe", bigInfo.Length, bigInfo.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
        profile.RecordBlockRead(@"\gameB\big.bin", "b.exe", bigInfo.Length, bigInfo.LastWriteTimeUtc.Ticks, 4, chunk, 0, 4096);
        profile.RecordBlockRead(@"\gameB\big.bin", "b.exe", bigInfo.Length, bigInfo.LastWriteTimeUtc.Ticks, 7, chunk, 0, 4096);
        profile.RecordBlockRead(@"\gameA\abig.bin", "a.exe", aBigInfo.Length, aBigInfo.LastWriteTimeUtc.Ticks, 0, chunk, 0, 4096);

        var engine = router.Backends[0].Engine;
        using (var h = (ChunkedReadHandle)router.OpenRead(@"\gameB\big.bin", trackProfile: false))
        {
            foreach (var index in new[] { 2, 4, 7 }) Assert.True(h.WarmBlock(index, out _, out _));
        }
        using (var h = (ChunkedReadHandle)router.OpenRead(@"\gameA\abig.bin", trackProfile: false))
        {
            Assert.True(h.WarmBlock(0, out _, out _));
        }
        WaitFor(() => engine.CachedChunkCount == 4 && engine.CachedChunkBytes == 4L * chunk, "预置 4 个块落盘");

        var plan = ProfileWarmer.BuildSwitchPlan(router, ProfileDimension.Folder, @"\gameB");
        var preview = ProfileWarmer.PreviewSwitch(router, plan);
        Assert.Equal(2, preview.KeepChunks);
        Assert.Equal(2L * chunk, preview.KeepBytes);
        Assert.Equal(2, preview.RemoveChunks); // big.bin 的块 2 + abig.bin 的块 0
        Assert.Equal(2L * chunk, preview.RemoveBytes);

        var result = ProfileWarmer.SwitchToTarget(router, plan);
        Assert.True(result.Ok, result.Warm.Error);
        Assert.Equal(2, result.KeptChunks);
        Assert.Equal(2L * chunk, result.KeptBytes);
        Assert.Equal(2, result.RemovedChunks);
        Assert.Equal(2L * chunk, result.RemovedBytes);
        Assert.Equal(0L, result.Warm.Bytes); // 目标块 4、7 全部保留，没有重新从后端读取
        Assert.Equal(0, result.Warm.BlocksWarmed);
        Assert.Equal(2, result.Warm.BlocksSkippedCached);

        Assert.True(engine.IsChunkCached("gameB\\big.bin", 4));
        Assert.True(engine.IsChunkCached("gameB\\big.bin", 7));
        Assert.False(engine.IsChunkCached("gameB\\big.bin", 2));
        Assert.False(engine.IsChunkCached("gameA\\abig.bin", 0));
        Assert.Equal(2, engine.CachedChunkCount);
        Assert.Equal(2L * chunk, engine.CachedChunkBytes);

        // 稍候确认被清理的块不会被晚到的异步落盘任务复活
        Thread.Sleep(200);
        Assert.False(engine.IsChunkCached("gameB\\big.bin", 2));
        Assert.Equal(2, engine.CachedChunkCount);
    }

    [Fact]
    public void SwitchToTarget_RetainedBytesConsumeBudget_ButCachedItemsAreNotBudgetSkipped()
    {
        var (_, b1) = WriteBackendFile(@"gameB\b1.bin", Bytes(30 * 1024, 21));
        var (_, b2) = WriteBackendFile(@"gameB\b2.bin", Bytes(30 * 1024, 22));

        using var router = NewRouter(NewOptions());
        var profile = router.Profile!;
        profile.RecordFileRead(@"\gameB\b1.bin", "b.exe", b1.Length, b1.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
        profile.RecordFileRead(@"\gameB\b2.bin", "b.exe", b2.Length, b2.LastWriteTimeUtc.Ticks, 0, 4096, true, true);

        profile.RecordFileRead(@"\gameB\b1.bin", "b.exe", b1.Length, b1.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
        ProfileWarmer.WarmFolder(router, @"\gameB", new ProfileWarmOptions { TopFiles = 1 });
        var engine = router.Backends[0].Engine;
        WaitFor(() => engine.IsFileCached("gameB\\b1.bin"), "b1 已缓存");

        var backendId = router.Backends[0].Id;
        var plan = ProfileWarmer.BuildSwitchPlan(router, ProfileDimension.Folder, @"\gameB");

        // 预算 45KB：保留的 b1 已占 30KB，剩余预算放不下 30KB 的 b2
        var result = ProfileWarmer.SwitchToTarget(router, plan, new ProfileWarmOptions
        {
            BackendByteBudgets = new Dictionary<string, long> { [backendId] = 45L * 1024 },
        });
        Assert.True(result.Ok, result.Warm.Error);
        Assert.Equal(30L * 1024, result.KeptBytes);
        Assert.Equal(1, result.Warm.FilesSkippedBudget);
        Assert.True(engine.IsFileCached("gameB\\b1.bin"));
        Assert.False(engine.IsFileCached("gameB\\b2.bin"));

        // 预算 10KB 小于已保留的 b1：b1 仍保留，且不会被误报为“因预算跳过未缓存”
        var tinyBudget = ProfileWarmer.SwitchToTarget(router, plan, new ProfileWarmOptions
        {
            BackendByteBudgets = new Dictionary<string, long> { [backendId] = 10L * 1024 },
        });
        Assert.True(tinyBudget.KeptBytes == 30L * 1024);
        Assert.True(engine.IsFileCached("gameB\\b1.bin"));
        Assert.Equal(1, tinyBudget.Warm.FilesSkippedCached);
        Assert.Equal(1, tinyBudget.Warm.FilesSkippedBudget);
    }

    [Fact]
    public void SwitchToTarget_NoMatchedTargetOrEmptyCache_BehavesSafely()
    {
        var (_, a1) = WriteBackendFile(@"gameA\a1.bin", Bytes(20 * 1024, 31));
        using var router = NewRouter(NewOptions());
        var profile = router.Profile!;
        profile.RecordFileRead(@"\gameA\a1.bin", "a.exe", a1.Length, a1.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
        ProfileWarmer.WarmFolder(router, @"\gameA");
        var engine = router.Backends[0].Engine;
        WaitFor(() => engine.IsFileCached("gameA\\a1.bin"), "a1 已缓存");

        // 画像里匹配不到的目標：不清理任何现有缓存
        var emptyPlan = ProfileWarmer.BuildSwitchPlan(router, ProfileDimension.Folder, @"\no-such-folder");
        Assert.Equal(0, emptyPlan.FilesMatched);
        var protectedResult = ProfileWarmer.SwitchToTarget(router, emptyPlan);
        Assert.Equal(0, protectedResult.RemovedFiles);
        Assert.Equal(0, protectedResult.Warm.FilesWarmed);
        Assert.True(engine.IsFileCached("gameA\\a1.bin"));

        // 缓存清空后预览：HasCachedData=false 且 HasAnythingToRemove=false，对应界面不弹确认框
        engine.Purge();
        var bPlan = ProfileWarmer.BuildSwitchPlan(router, ProfileDimension.Folder, @"\gameA");
        var preview = ProfileWarmer.PreviewSwitch(router, bPlan);
        Assert.False(preview.HasCachedData);
        Assert.False(preview.HasAnythingToRemove);
        Assert.Equal(a1.Length, preview.EstimatedNewBytes);
    }

    [Fact]
    public void SwitchToTarget_DoesNotKeepCachedDataFromDifferentFileVersion()
    {
        var (path, v1) = WriteBackendFile(@"gameB\b1.bin", Bytes(20 * 1024, 41));
        using var router = NewRouter(NewOptions());
        var profile = router.Profile!;
        profile.RecordFileRead(@"\gameB\b1.bin", "b.exe", v1.Length, v1.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
        ProfileWarmer.WarmFolder(router, @"\gameB");
        var engine = router.Backends[0].Engine;
        WaitFor(() => engine.IsFileCached("gameB\\b1.bin"), "旧版本 b1 已缓存");

        // 后端文件已更新，画像也记录了新版本
        WriteBackendFile(@"gameB\b1.bin", Bytes(26 * 1024, 42));
        var v2 = new FileInfo(path);
        v2.Refresh();
        profile.RecordFileRead(@"\gameB\b1.bin", "b.exe", v2.Length, v2.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
        router.FillMissing();

        var plan = ProfileWarmer.BuildSwitchPlan(router, ProfileDimension.Folder, @"\gameB");
        var preview = ProfileWarmer.PreviewSwitch(router, plan);
        Assert.Equal(0, preview.KeepFiles);
        Assert.Equal(1, preview.RemoveFiles);

        var result = ProfileWarmer.SwitchToTarget(router, plan);
        Assert.Equal(0, result.KeptFiles);
        WaitFor(() => engine.IsFileCached("gameB\\b1.bin") && engine.CachedBytes == v2.Length, "新版本 b1 已重新写入");
        Assert.Equal(v2.Length, result.Warm.Bytes);
    }

    [Fact]
    public void SwitchAcrossEngineRestart_UnmountTempWarmRemountLifecycle_SurvivesCleanly()
    {
        // 模拟 GUI 新流程：挂载中的 router1 卸载释放 → 临时 router 独占做差量切换 → 按配置快照重建 router3（重挂载）
        var poolTemplate = NewOptions();
        poolTemplate.MountPoint = "Z:";
        var json = System.Text.Json.JsonSerializer.Serialize(poolTemplate, CacheOptions.JsonOptions);
        PoolOptions ClonePool()
        {
            var c = System.Text.Json.JsonSerializer.Deserialize<PoolOptions>(json, CacheOptions.JsonOptions)!;
            c.Normalize();
            return c;
        }

        var (_, a1) = WriteBackendFile(@"gameA\a1.bin", Bytes(20 * 1024, 1));
        var (_, b1) = WriteBackendFile(@"gameB\b1.bin", Bytes(28 * 1024, 3));
        var (_, b2) = WriteBackendFile(@"gameB\b2.bin", Bytes(32 * 1024, 4));

        // 1) “挂载中”的旧引擎：积累画像并预置 A + B(b1) 缓存，随后卸载释放
        using (var router1 = NewRouter(ClonePool()))
        {
            var profile = router1.Profile!;
            foreach (var (rel, info) in new[] { (@"\gameA\a1.bin", a1), (@"\gameB\b1.bin", b1), (@"\gameB\b2.bin", b2) })
                profile.RecordFileRead(rel, "game.exe", info.Length, info.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
            profile.RecordFileRead(@"\gameB\b1.bin", "game.exe", b1.Length, b1.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
            ProfileWarmer.WarmFolder(router1, @"\gameA");
            ProfileWarmer.WarmFolder(router1, @"\gameB", new ProfileWarmOptions { TopFiles = 1 });
            var e1 = router1.Backends[0].Engine;
            WaitFor(() => e1.IsFileCached("gameA\\a1.bin") && e1.IsFileCached("gameB\\b1.bin"), "router1 预置缓存完成");
        }

        // GUI 在卸载前保存的快照（重挂载时用它，不应被临时 router 的 Normalize 改动）
        var snapshot = ClonePool();
        ProfileSwitchPlan plan;
        using (var tempLog = new Log(Path.Combine(_root, "switch-temp.log"), LogLevel.Error, false))
        using (var tempRouter = new PoolRouter(ClonePool(), tempLog, null, _ => (1L << 40, 2L << 40)))
        {
            tempRouter.Initialize(); // 不 FillMissing：验证卸载态只靠 Locate 按需解析
            Assert.NotNull(tempRouter.Profile);
            plan = ProfileWarmer.BuildSwitchPlan(tempRouter, ProfileDimension.Folder, @"\gameB");
            Assert.Equal(2, plan.FilesMatched);

            var result = ProfileWarmer.SwitchToTarget(tempRouter, plan);
            Assert.True(result.Ok, result.Warm.Error);
            Assert.Equal(1, result.KeptFiles);
            Assert.Equal(b1.Length, result.KeptBytes);
            Assert.Equal(1, result.RemovedFiles);
            Assert.Equal(b2.Length, result.Warm.Bytes); // b1 保留未重读
            WaitFor(() => tempRouter.Backends[0].Engine.IsFileCached("gameB\\b2.bin"), "临时引擎 b2 写入落盘");
        } // tempRouter 释放（引擎写入队列与索引句柄全部关闭）

        // 2) “重新挂载”的新引擎：从快照恢复，验证 SSD 保留项与补写项都在、A 不在、文件可读且内容一致
        using var router3 = NewRouter(ClonePool());
        var e3 = router3.Backends[0].Engine;
        WaitFor(() => e3.IsFileCached("gameB\\b1.bin") && e3.IsFileCached("gameB\\b2.bin"), "重挂载后 SSD 索引恢复目标文件");
        Assert.True(e3.IsFileCached("gameB\\b1.bin"));
        Assert.True(e3.IsFileCached("gameB\\b2.bin"));
        Assert.False(e3.IsFileCached("gameA\\a1.bin"));
        Assert.Equal("Z:", snapshot.MountPoint);

        using var readB1 = router3.OpenRead(@"\gameB\b1.bin", null, trackProfile: false);
        var buf = new byte[b1.Length];
        var total = 0;
        while (total < buf.Length)
        {
            var n = readB1.Read(total, buf.AsSpan(total));
            if (n <= 0) break;
            total += n;
        }
        Assert.Equal(b1.Length, total);
        Assert.Equal(File.ReadAllBytes(b1.FullName), buf);
    }
}
