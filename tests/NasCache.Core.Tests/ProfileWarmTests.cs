using NasCache.Core;
using Xunit;

namespace NasCache.Core.Tests;

/// <summary>v0.4.1 按画像预热：版本校验、大文件热块映射、进程范围、已启用目标、top、取消与不计入画像。</summary>
public sealed class ProfileWarmTests : IDisposable
{
    private readonly string _root;
    private readonly string _backend;
    private readonly string _cache;
    private readonly string _meta;
    private readonly Log _log = new(null, LogLevel.Error, false);

    public ProfileWarmTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nascache-warm-tests", Guid.NewGuid().ToString("N"));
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

    private PoolOptions NewOptions(Action<CacheOptions>? configure = null)
    {
        var cache = new CacheOptions
        {
            CacheDirectory = _cache,
            SsdCacheSizeGb = 1,
            RamCacheEnabled = false,
            BlockSizeKb = 64,
            MaxCacheFileSizeMb = 0.0625, // 64KB：大于该值走块缓存，否则整文件缓存
            ValidateOnOpen = false,
            StatsIntervalSeconds = 3600,
            LogLevel = "Error",
            LogFile = Path.Combine(_root, "nascache.log"),
        };
        cache.Profile.FlushIntervalSeconds = 3600;
        configure?.Invoke(cache);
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

    private PoolRouter NewRouter(PoolOptions options, Func<string, bool>? probe = null)
    {
        var router = new PoolRouter(options, _log, probe, _ => (1L << 40, 2L << 40));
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

    private static ProfileOverview Snapshot(ProfileRecorder profile) => profile.GetOverview();

    private static void AssertOverviewEqual(ProfileOverview expected, ProfileOverview actual)
    {
        Assert.Equal(expected.Files, actual.Files);
        Assert.Equal(expected.Blocks, actual.Blocks);
        Assert.Equal(expected.Processes, actual.Processes);
        Assert.Equal(expected.ReadOps, actual.ReadOps);
        Assert.Equal(expected.ReadBytes, actual.ReadBytes);
    }

    [Fact]
    public void WarmFolder_WarmsVersionMatchedSmallFile_AndSkipsUpdatedMissingEmpty()
    {
        var (aPath, aInfo) = WriteBackendFile(@"game\a.bin", Bytes(32 * 1024, 1));
        var (_, bInfo) = WriteBackendFile(@"game\b.bin", Bytes(32 * 1024, 2));
        var (cPath, cInfo) = WriteBackendFile(@"game\c.bin", Bytes(32 * 1024, 3));
        var (_, eInfo) = WriteBackendFile(@"game\empty.bin", Array.Empty<byte>());

        using var router = NewRouter(NewOptions());
        var profile = router.Profile;
        Assert.NotNull(profile);

        profile!.RecordFileRead(@"\game\a.bin", "game.exe", aInfo.Length, aInfo.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
        // 长度与画像不一致 → 文件已更新
        profile.RecordFileRead(@"\game\b.bin", "game.exe", bInfo.Length + 1, bInfo.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
        profile.RecordFileRead(@"\game\c.bin", "game.exe", cInfo.Length, cInfo.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
        profile.RecordFileRead(@"\game\empty.bin", "game.exe", 0, eInfo.LastWriteTimeUtc.Ticks, 0, 1, true, true);
        Assert.Equal(4, profile.FileCount);

        // 模拟文件在画像记录后被删除
        File.Delete(cPath);

        var before = Snapshot(profile);
        var events = new List<ProfileWarmProgress>();
        var result = ProfileWarmer.WarmFolder(router, @"\game", new ProfileWarmOptions
        {
            Progress = p => events.Add(p),
        });

        Assert.True(result.Ok, result.Error);
        Assert.Equal(ProfileDimension.Folder, result.Dimension);
        Assert.Equal(@"\game", result.Target);
        Assert.Equal(4, result.FilesMatched);
        Assert.Equal(4, result.FilesPlanned);
        Assert.Equal(1, result.FilesWarmed);
        Assert.Equal(0, result.FilesSkippedCached);
        Assert.Equal(1, result.FilesSkippedUpdated);
        Assert.Equal(1, result.FilesSkippedMissing);
        Assert.Equal(1, result.FilesSkippedEmpty);
        Assert.Equal(0, result.FilesSkippedOffline);
        Assert.Equal(0, result.FilesSkippedNoBlocks);
        Assert.Equal(0, result.BlocksWarmed);
        Assert.Equal(aInfo.Length, result.Bytes);
        Assert.False(result.Canceled);
        Assert.False(result.NoCandidates);

        Assert.Equal(4, events.Count);
        Assert.All(events, e => Assert.Equal(4, e.FilesTotal));
        Assert.Equal(new[] { 1, 2, 3, 4 }, events.Select(e => e.FilesDone).OrderBy(v => v).ToArray());

        var engine = router.Backends[0].Engine;
        WaitFor(() => engine.CachedFileCount == 1 && engine.IsFileCached("game\\a.bin"), "a.bin 整文件缓存写入");
        Assert.True(engine.IsFileCached("game\\a.bin"));
        Assert.False(engine.IsFileCached("game\\b.bin"));
        Assert.False(engine.IsFileCached("game\\c.bin"));
        Assert.False(engine.IsFileCached("game\\empty.bin"));
        Assert.Equal(1, engine.CachedFileCount);
        Assert.Equal(0, engine.CachedChunkCount);

        // 预热不写画像
        AssertOverviewEqual(before, Snapshot(profile));
        Assert.Equal(0, profile.DiskBytes);

        // 已缓存文件再次预热：跳过
        var again = ProfileWarmer.WarmFolder(router, @"\game");
        Assert.True(again.Ok, again.Error);
        Assert.Equal(0, again.FilesWarmed);
        Assert.Equal(1, again.FilesSkippedCached);
        Assert.Equal(1, again.FilesSkippedUpdated);
        Assert.Equal(1, again.FilesSkippedMissing);
        Assert.Equal(1, again.FilesSkippedEmpty);
        Assert.Equal(0, again.Bytes);
        Assert.Equal(1, engine.CachedFileCount);
        AssertOverviewEqual(before, Snapshot(profile));
    }

    [Fact]
    public void WarmFolder_LargeFile_WarmsOnlyProfiledChunks_MappedByByteRange()
    {
        const int chunk = 64 * 1024;
        var bigLength = 16 * chunk; // 1MB，大文件走块缓存
        var (_, bigInfo) = WriteBackendFile(@"game\big.bin", Bytes(bigLength, 10));
        var (_, noBlocksInfo) = WriteBackendFile(@"game\noblocks.bin", Bytes(200 * 1024, 11));

        using var router = NewRouter(NewOptions());
        var profile = router.Profile!;
        profile.RecordFileRead(@"\game\big.bin", "game.exe", bigInfo.Length, bigInfo.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
        // 旧块大小 256KB 的块（1 → 字节 262144..524288）：映射到当前 64KB 块的 4,5,6,7
        profile.RecordBlockRead(@"\game\big.bin", "game.exe", bigInfo.Length, bigInfo.LastWriteTimeUtc.Ticks, 1, 256 * 1024, 0, 4096);
        // 当前块大小 64KB 的块 10：映射到块 10
        profile.RecordBlockRead(@"\game\big.bin", "game.exe", bigInfo.Length, bigInfo.LastWriteTimeUtc.Ticks, 10, chunk, 0, 4096);
        profile.RecordFileRead(@"\game\noblocks.bin", "game.exe", noBlocksInfo.Length, noBlocksInfo.LastWriteTimeUtc.Ticks, 0, 1024, true, true);

        var plan = profile.PlanWarm(ProfileDimension.Folder, @"\game", 0);
        Assert.Equal(2, plan.MatchedFiles);
        Assert.Equal(2, plan.Files.Count);
        var bigPlan = plan.Files.Single(f => string.Equals(f.Path, @"\game\big.bin", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, bigPlan.Blocks.Count);
        Assert.Equal(new long[] { 256 * 1024, 10L * chunk }, bigPlan.Blocks.Select(b => b.Offset).ToArray());

        var before = Snapshot(profile);
        var beforeRows = profile.GetBlockRows(@"\game\big.bin", 10);
        var result = ProfileWarmer.WarmFolder(router, @"\game");

        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, result.FilesMatched);
        Assert.Equal(2, result.FilesPlanned);
        Assert.Equal(1, result.FilesWarmed);
        Assert.Equal(1, result.FilesSkippedNoBlocks);
        Assert.Equal(5, result.BlocksPlanned);
        Assert.Equal(5, result.BlocksWarmed);
        Assert.Equal(0, result.BlocksSkippedCached);
        Assert.Equal(0, result.BlocksFailed);
        Assert.Equal(5L * chunk, result.Bytes);
        Assert.Equal(0, result.FilesSkippedCached);

        var engine = router.Backends[0].Engine;
        WaitFor(() => engine.CachedChunkCount == 5 && engine.CachedChunkBytes == 5L * chunk, "5 个热块写入块缓存");
        Assert.Equal(5, engine.CachedChunkCount);
        Assert.Equal(5L * chunk, engine.CachedChunkBytes);
        Assert.Equal(0, engine.CachedFileCount);
        Assert.False(engine.IsFileCached("game\\big.bin"));

        // 再预热：全部块已缓存，跳过且不计读取字节
        var again = ProfileWarmer.WarmFolder(router, @"\game");
        Assert.True(again.Ok, again.Error);
        Assert.Equal(0, again.FilesWarmed);
        Assert.Equal(1, again.FilesSkippedCached);
        Assert.Equal(1, again.FilesSkippedNoBlocks);
        Assert.Equal(5, again.BlocksPlanned);
        Assert.Equal(0, again.BlocksWarmed);
        Assert.Equal(5, again.BlocksSkippedCached);
        Assert.Equal(0, again.Bytes);
        Assert.Equal(5, engine.CachedChunkCount);

        // 预热不记画像：统计与热块记录保持不变
        AssertOverviewEqual(before, Snapshot(profile));
        var afterRows = profile.GetBlockRows(@"\game\big.bin", 10);
        Assert.Equal(beforeRows.Count, afterRows.Count);
        for (var i = 0; i < beforeRows.Count; i++)
        {
            Assert.Equal(beforeRows[i].Index, afterRows[i].Index);
            Assert.Equal(beforeRows[i].ReadOps, afterRows[i].ReadOps);
            Assert.Equal(beforeRows[i].Heat, afterRows[i].Heat, 3);
        }
    }

    [Fact]
    public void WarmProcess_WarmsOnlyTargetProcessFilesAndChunks()
    {
        const int chunk = 64 * 1024;
        var (_, pInfo) = WriteBackendFile(@"game\p.bin", Bytes(8 * chunk, 21));
        var (_, qInfo) = WriteBackendFile(@"game\q.bin", Bytes(8 * chunk, 22));

        using var router = NewRouter(NewOptions());
        var profile = router.Profile!;
        var pTicks = pInfo.LastWriteTimeUtc.Ticks;
        var qTicks = qInfo.LastWriteTimeUtc.Ticks;

        profile.RecordFileRead(@"\game\p.bin", "game.exe", pInfo.Length, pTicks, 0, 4096, true, true);
        profile.RecordBlockRead(@"\game\p.bin", "game.exe", pInfo.Length, pTicks, 2, chunk, 0, 4096);
        profile.RecordBlockRead(@"\game\p.bin", "game.exe", pInfo.Length, pTicks, 4, chunk, 0, 4096);
        profile.RecordFileRead(@"\game\p.bin", "tool.exe", pInfo.Length, pTicks, 0, 512, true, true);
        profile.RecordBlockRead(@"\game\p.bin", "tool.exe", pInfo.Length, pTicks, 6, chunk, 0, 4096);

        profile.RecordFileRead(@"\game\q.bin", "tool.exe", qInfo.Length, qTicks, 0, 4096, true, true);
        profile.RecordBlockRead(@"\game\q.bin", "tool.exe", qInfo.Length, qTicks, 1, chunk, 0, 4096);

        var gamePlan = profile.PlanWarm(ProfileDimension.Process, "GAME.EXE", 0);
        Assert.Equal("GAME.EXE", gamePlan.Target);
        Assert.Equal(1, gamePlan.MatchedFiles);
        var gameFile = Assert.Single(gamePlan.Files);
        Assert.Equal(@"\game\p.bin", gameFile.Path);
        Assert.Equal(new long[] { 2L * chunk, 4L * chunk }, gameFile.Blocks.Select(b => b.Offset).ToArray());

        var toolPlan = profile.PlanWarm(ProfileDimension.Process, "tool.exe", 0);
        Assert.Equal(2, toolPlan.MatchedFiles);
        Assert.Equal(2, toolPlan.Files.Sum(f => f.Blocks.Count));

        var before = Snapshot(profile);
        var result = ProfileWarmer.WarmProcess(router, "game.exe");
        Assert.True(result.Ok, result.Error);
        Assert.Equal(ProfileDimension.Process, result.Dimension);
        Assert.Equal("game.exe", result.Target);
        Assert.Equal(1, result.FilesMatched);
        Assert.Equal(1, result.FilesPlanned);
        Assert.Equal(1, result.FilesWarmed);
        Assert.Equal(2, result.BlocksPlanned);
        Assert.Equal(2, result.BlocksWarmed);
        Assert.Equal(0, result.BlocksSkippedCached);
        Assert.Equal(2L * chunk, result.Bytes);

        var engine = router.Backends[0].Engine;
        WaitFor(() => engine.CachedChunkCount == 2 && engine.CachedChunkBytes == 2L * chunk, "game.exe 归属的 2 个块写入");
        Assert.Equal(2, engine.CachedChunkCount);
        Assert.Equal(2L * chunk, engine.CachedChunkBytes);

        // 再次预热 game.exe：已缓存跳过
        var again = ProfileWarmer.WarmProcess(router, "game.exe");
        Assert.True(again.Ok, again.Error);
        Assert.Equal(0, again.FilesWarmed);
        Assert.Equal(1, again.FilesSkippedCached);
        Assert.Equal(2, again.BlocksSkippedCached);
        Assert.Equal(0, again.BlocksWarmed);
        Assert.Equal(0, again.Bytes);

        // 预热 tool.exe：p.bin 的块 6 与 q.bin 的块 1（均为该进程归属）
        var tool = ProfileWarmer.WarmProcess(router, "tool.exe");
        Assert.True(tool.Ok, tool.Error);
        Assert.Equal(2, tool.FilesMatched);
        Assert.Equal(2, tool.FilesPlanned);
        Assert.Equal(2, tool.FilesWarmed);
        Assert.Equal(2, tool.BlocksPlanned);
        Assert.Equal(2, tool.BlocksWarmed);
        Assert.Equal(2L * chunk, tool.Bytes);
        WaitFor(() => engine.CachedChunkCount == 4 && engine.CachedChunkBytes == 4L * chunk, "tool.exe 归属的 2 个块写入");
        Assert.Equal(4, engine.CachedChunkCount);

        AssertOverviewEqual(before, Snapshot(profile));
        Assert.Equal(3, profile.GetBlockRows(@"\game\p.bin", 10).Count);
        Assert.Single(profile.GetBlockRows(@"\game\q.bin", 10));
    }

    [Fact]
    public void WarmTargets_OnlyWarmsEnabledTargets_AndTopFilesLimitsPerTarget()
    {
        const int small = 32 * 1024;
        var (_, f1Info) = WriteBackendFile(@"game\f1.bin", Bytes(small, 31));
        var (_, f2Info) = WriteBackendFile(@"game\f2.bin", Bytes(small, 32));
        var (_, cInfo) = WriteBackendFile(@"other\c.bin", Bytes(small, 33));
        var (_, tInfo) = WriteBackendFile(@"tools\t.bin", Bytes(small, 34));

        var options = NewOptions();
        options.Cache.Profile.Targets = new List<ProfileTarget>
        {
            new() { Name = "GameFolder", Kind = "folder", Target = @"\game", Enabled = true },
            new() { Name = "ToolProcess", Kind = "process", Target = "tool.exe", Enabled = true },
            new() { Name = "OtherFolder", Kind = "folder", Target = @"\other", Enabled = false },
        };
        options.Normalize();

        using var router = NewRouter(options);
        var profile = router.Profile!;
        var ticks1 = f1Info.LastWriteTimeUtc.Ticks;
        var ticks2 = f2Info.LastWriteTimeUtc.Ticks;
        var ticksC = cInfo.LastWriteTimeUtc.Ticks;
        var ticksT = tInfo.LastWriteTimeUtc.Ticks;

        // f1 热度最高（3 次打开），f2 与 c 为 1 次
        for (var i = 0; i < 3; i++)
            profile.RecordFileRead(@"\game\f1.bin", "game.exe", f1Info.Length, ticks1, i * 4096, 4096, true, true);
        profile.RecordFileRead(@"\game\f2.bin", "game.exe", f2Info.Length, ticks2, 0, 4096, true, true);
        profile.RecordFileRead(@"\other\c.bin", "game.exe", cInfo.Length, ticksC, 0, 4096, true, true);
        for (var i = 0; i < 2; i++)
            profile.RecordFileRead(@"\tools\t.bin", "tool.exe", tInfo.Length, ticksT, i * 4096, 4096, true, true);

        var before = Snapshot(profile);
        var results = ProfileWarmer.WarmTargets(router, new ProfileWarmOptions { TopFiles = 1 });
        Assert.Equal(2, results.Count);

        var folder = results[0];
        Assert.True(folder.Ok, folder.Error);
        Assert.Equal(ProfileDimension.Folder, folder.Dimension);
        Assert.Equal(@"\game", folder.Target);
        Assert.Equal(2, folder.FilesMatched);
        Assert.Equal(1, folder.FilesPlanned);
        Assert.Equal(1, folder.FilesWarmed);
        Assert.Equal(f1Info.Length, folder.Bytes);

        var process = results[1];
        Assert.True(process.Ok, process.Error);
        Assert.Equal(ProfileDimension.Process, process.Dimension);
        Assert.Equal("tool.exe", process.Target);
        Assert.Equal(1, process.FilesMatched);
        Assert.Equal(1, process.FilesPlanned);
        Assert.Equal(1, process.FilesWarmed);
        Assert.Equal(tInfo.Length, process.Bytes);

        var engine = router.Backends[0].Engine;
        WaitFor(() => engine.CachedFileCount == 2, "两个目标各预热 1 个文件");
        Assert.True(engine.IsFileCached("game\\f1.bin"));
        Assert.False(engine.IsFileCached("game\\f2.bin")); // 受 TopFiles=1 限制
        Assert.False(engine.IsFileCached("other\\c.bin")); // 目标未启用
        Assert.True(engine.IsFileCached("tools\\t.bin"));
        Assert.Equal(2, engine.CachedFileCount);
        AssertOverviewEqual(before, Snapshot(profile));

        // 全部停用后：不预热，返回说明
        foreach (var target in router.Options.Cache.Profile.Targets) target.Enabled = false;
        var none = ProfileWarmer.WarmTargets(router);
        var single = Assert.Single(none);
        Assert.True(single.Ok);
        Assert.Contains("没有已启用的画像目标", single.Error);
        Assert.True(single.NoCandidates);
        Assert.Equal(2, engine.CachedFileCount);
    }

    [Fact]
    public void Warm_WithoutProfile_ReturnsNotLoadedError()
    {
        var options = NewOptions(cache => cache.Profile.Enabled = false);
        using var router = NewRouter(options);
        Assert.Null(router.Profile);

        var folder = ProfileWarmer.WarmFolder(router, @"\game");
        Assert.False(folder.Ok);
        Assert.Contains("访问画像未加载", folder.Error);
        Assert.True(folder.NoCandidates);

        var targets = ProfileWarmer.WarmTargets(router);
        var single = Assert.Single(targets);
        Assert.False(single.Ok);
        Assert.Contains("访问画像未加载", single.Error);
    }

    [Fact]
    public void Warm_RespectsCancellation_AndReportsProgress()
    {
        var (_, aInfo) = WriteBackendFile(@"game\a.bin", Bytes(20 * 1024, 41));
        var (_, bInfo) = WriteBackendFile(@"game\b.bin", Bytes(20 * 1024, 42));

        using var router = NewRouter(NewOptions());
        var profile = router.Profile!;
        profile.RecordFileRead(@"\game\a.bin", "game.exe", aInfo.Length, aInfo.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
        profile.RecordFileRead(@"\game\b.bin", "game.exe", bInfo.Length, bInfo.LastWriteTimeUtc.Ticks, 0, 4096, true, true);

        var engine = router.Backends[0].Engine;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var canceled = ProfileWarmer.WarmFolder(router, @"\game", new ProfileWarmOptions { CancellationToken = cts.Token });
        Assert.True(canceled.Ok, canceled.Error);
        Assert.True(canceled.Canceled);
        Assert.Equal(2, canceled.FilesMatched);
        Assert.Equal(2, canceled.FilesPlanned);
        Assert.Equal(0, canceled.FilesWarmed);
        Assert.Equal(0, canceled.BlocksPlanned);
        Assert.Equal(0, engine.CachedFileCount);

        var events = new List<ProfileWarmProgress>();
        var result = ProfileWarmer.WarmFolder(router, @"\game", new ProfileWarmOptions
        {
            Progress = p => events.Add(p),
        });
        Assert.True(result.Ok, result.Error);
        Assert.False(result.Canceled);
        Assert.Equal(2, result.FilesMatched);
        Assert.Equal(2, result.FilesWarmed);
        Assert.Equal(aInfo.Length + bInfo.Length, result.Bytes);
        Assert.Equal(2, events.Count);
        Assert.All(events, e =>
        {
            Assert.Equal(ProfileDimension.Folder, e.Dimension);
            Assert.Equal(@"\game", e.Target);
            Assert.Equal(2, e.FilesTotal);
            Assert.EndsWith(".bin", e.CurrentPath);
        });
        Assert.Equal(new[] { 1, 2 }, events.Select(e => e.FilesDone).OrderBy(v => v).ToArray());
        Assert.Equal(result.Bytes, events[^1].Bytes);
        WaitFor(() => engine.CachedFileCount == 2 && engine.IsFileCached("game\\a.bin") && engine.IsFileCached("game\\b.bin"),
            "两文件整文件缓存写入");
        Assert.Equal(2, engine.CachedFileCount);
    }

    [Fact]
    public void ComputeSwitchBudget_CombinesSsdLimitAndFreeSpace()
    {
        const long gb = 1024L * 1024 * 1024;
        Assert.Equal((long)(10 * gb * ProfileWarmer.SwitchBudgetRatio), ProfileWarmer.ComputeSwitchBudget(10 * gb, 100 * gb));
        Assert.Equal((long)(4 * gb * ProfileWarmer.FreeSpaceBudgetRatio), ProfileWarmer.ComputeSwitchBudget(10 * gb, 4 * gb));
        Assert.Equal((long)(10 * gb * ProfileWarmer.FreeSpaceBudgetRatio), ProfileWarmer.ComputeSwitchBudget(long.MaxValue, 10 * gb));
        Assert.Equal(long.MaxValue, ProfileWarmer.ComputeSwitchBudget(0, null));
        Assert.Equal(0, ProfileWarmer.ComputeSwitchBudget(10 * gb, 0));
        Assert.Equal((long)(10 * gb * ProfileWarmer.SwitchBudgetRatio), ProfileWarmer.ComputeSwitchBudget(10 * gb, -5));
    }

    private static bool HasChunkCached(CacheEngine engine, string relativePath, int index)
    {
        var field = typeof(CacheEngine).GetField("_chunks", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var store = (ChunkCacheStore)field.GetValue(engine)!;
        return store.HasChunk(relativePath, index);
    }

    [Fact]
    public void Warm_BudgetOrdersBlocksByHeatAndSkipsOverflow()
    {
        const int chunk = 64 * 1024;
        var heats = new[] { 1, 8, 2, 7, 3, 6, 4, 5 };
        var length = heats.Length * chunk;
        var (_, info) = WriteBackendFile(@"game\big.bin", Bytes(length, 77));

        using var router = NewRouter(NewOptions());
        var profile = router.Profile!;
        for (var i = 0; i < heats.Length; i++)
        {
            for (var n = 0; n < heats[i]; n++)
            {
                profile.RecordBlockRead(@"\game\big.bin", "game.exe", info.Length, info.LastWriteTimeUtc.Ticks, i, chunk, 0, 4096);
            }
        }

        var engine = router.Backends[0].Engine;
        var backendId = router.Backends[0].Id;
        var result = ProfileWarmer.WarmFolder(router, @"\game", new ProfileWarmOptions
        {
            BackendByteBudgets = new Dictionary<string, long> { [backendId] = 3L * chunk },
        });

        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, result.FilesMatched);
        Assert.Equal(8, result.BlocksPlanned);
        Assert.Equal(3, result.BlocksWarmed);
        Assert.Equal(5, result.BlocksSkippedBudget);
        Assert.True(result.BudgetLimited);
        Assert.Equal(3L * chunk, result.Bytes);
        WaitFor(() => engine.CachedChunkCount == 3, "预算内 3 个块落盘");

        // 热度最高的三块：1（热度 8）、3（热度 7）、5（热度 6）
        Assert.True(HasChunkCached(engine, @"game\big.bin", 1));
        Assert.True(HasChunkCached(engine, @"game\big.bin", 3));
        Assert.True(HasChunkCached(engine, @"game\big.bin", 5));
        Assert.False(HasChunkCached(engine, @"game\big.bin", 0));
        Assert.False(HasChunkCached(engine, @"game\big.bin", 7));

        // 不设预算再补一次：把剩下 5 块补满
        var rest = ProfileWarmer.WarmFolder(router, @"\game");
        Assert.Equal(5, rest.BlocksWarmed);
        Assert.Equal(3, rest.BlocksSkippedCached);
        WaitFor(() => engine.CachedChunkCount == 8, "补齐后共 8 个块");
    }

    [Fact]
    public void Warm_WholeFileBudgetSkipsOversizedFileAndContinuesToSmallerHotFiles()
    {
        var (_, f20) = WriteBackendFile(@"game\f20.bin", Bytes(20 * 1024, 1));
        var (_, f30) = WriteBackendFile(@"game\f30.bin", Bytes(30 * 1024, 2));
        var (_, f40) = WriteBackendFile(@"game\f40.bin", Bytes(40 * 1024, 3));

        using var router = NewRouter(NewOptions());
        var profile = router.Profile!;
        void Record(string path, FileInfo info, int heat)
        {
            for (var i = 0; i < heat; i++)
                profile.RecordFileRead(path, "game.exe", info.Length, info.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
        }
        Record(@"\game\f20.bin", f20, 10); // 热度排第三，但最小，最后能塞进剩余预算
        Record(@"\game\f30.bin", f30, 30); // 热度第一：先写入 30KB
        Record(@"\game\f40.bin", f40, 20); // 热度第二：30+40>50KB 超预算跳过

        var result = ProfileWarmer.WarmFolder(router, @"\game", new ProfileWarmOptions
        {
            BackendByteBudgets = new Dictionary<string, long> { [router.Backends[0].Id] = 50L * 1024 },
        });

        Assert.True(result.Ok, result.Error);
        Assert.Equal(3, result.FilesPlanned);
        Assert.Equal(2, result.FilesWarmed);
        Assert.Equal(1, result.FilesSkippedBudget);
        Assert.Equal(50L * 1024, result.Bytes);

        var engine = router.Backends[0].Engine;
        WaitFor(() => engine.CachedFileCount == 2, "预算内两个小文件写入 SSD");
        Assert.True(engine.IsFileCached(@"game\f30.bin"));
        Assert.True(engine.IsFileCached(@"game\f20.bin"));
        Assert.False(engine.IsFileCached(@"game\f40.bin"));
    }

    [Fact]
    public void SwitchScenario_PurgeThenBudgetWarm_SwitchesFromGameAToGameB()
    {
        var (_, aInfo) = WriteBackendFile(@"gameA\a1.bin", Bytes(20 * 1024, 11));
        var (_, b1Info) = WriteBackendFile(@"gameB\b1.bin", Bytes(24 * 1024, 12));
        var (_, b2Info) = WriteBackendFile(@"gameB\b2.bin", Bytes(16 * 1024, 13));

        using var router = NewRouter(NewOptions());
        var profile = router.Profile!;
        profile.RecordFileRead(@"\gameA\a1.bin", "a.exe", aInfo.Length, aInfo.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
        for (var i = 0; i < 5; i++)
            profile.RecordFileRead(@"\gameB\b1.bin", "b.exe", b1Info.Length, b1Info.LastWriteTimeUtc.Ticks, 0, 4096, true, true);
        profile.RecordFileRead(@"\gameB\b2.bin", "b.exe", b2Info.Length, b2Info.LastWriteTimeUtc.Ticks, 0, 4096, true, true);

        // 上次玩的是 A，缓存里是 A 的数据
        var warmA = ProfileWarmer.WarmFolder(router, @"\gameA");
        Assert.Equal(1, warmA.FilesWarmed);
        var engine = router.Backends[0].Engine;
        WaitFor(() => engine.IsFileCached(@"gameA\a1.bin"), "游戏 A 已在缓存");

        var budgets = ProfileWarmer.ComputeSwitchBudgets(router, _ => 100L << 30);
        Assert.True(budgets.ContainsKey(router.Backends[0].Id));
        Assert.Equal((long)(router.Backends[0].CacheOptions.SsdCacheSizeBytes * ProfileWarmer.SwitchBudgetRatio), budgets[router.Backends[0].Id]);

        // 一键预热加速：先清空旧缓存（不动画像），再写 B 的画像
        var before = Snapshot(profile);
        foreach (var backend in router.Backends) backend.Engine.Purge();
        Assert.Equal(0, engine.CachedFileCount);
        Assert.Equal(0L, engine.CachedBytes);

        var warmB = ProfileWarmer.WarmFolder(router, @"\gameB", new ProfileWarmOptions { BackendByteBudgets = budgets });
        Assert.True(warmB.Ok, warmB.Error);
        Assert.Equal(2, warmB.FilesWarmed);
        WaitFor(() => engine.IsFileCached(@"gameB\b1.bin") && engine.IsFileCached(@"gameB\b2.bin"), "游戏 B 两个文件写入缓存");
        Assert.False(engine.IsFileCached(@"gameA\a1.bin"));
        AssertOverviewEqual(before, Snapshot(profile));
    }
}
