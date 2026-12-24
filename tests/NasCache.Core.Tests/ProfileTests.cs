using NasCache.Core;
using Xunit;

namespace NasCache.Core.Tests;

/// <summary>v0.4.0 访问画像：统一记录、进程归属、位图利用率、块大小建议、持久化与裁剪。</summary>
public sealed class ProfileTests : IDisposable
{
    private readonly string _root;
    private readonly string _dir;
    private readonly Log _log = new(null, LogLevel.Error, false);

    public ProfileTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nascache-profile-tests", Guid.NewGuid().ToString("N"));
        _dir = Path.Combine(_root, "profiles", "v1");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    private ProfileRecorder NewRecorder(Action<ProfileOptions>? configure = null, int blockSizeKb = 1024, bool initialize = true)
    {
        var options = new ProfileOptions();
        configure?.Invoke(options);
        options.Normalize();
        var recorder = new ProfileRecorder(options, _dir, _log, blockSizeKb);
        if (initialize) recorder.Initialize();
        return recorder;
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    [Fact]
    public void FileRecordIsUnifiedAcrossProcesses()
    {
        using var recorder = NewRecorder();
        var ticks = DateTime.UtcNow.Ticks;

        recorder.RecordFileRead(@"\game\a.pak", "game.exe", 1_000, ticks, 0, 4096, false, firstReadOnHandle: true);
        recorder.RecordFileRead(@"\game\a.pak", "launcher.exe", 1_000, ticks, 4096, 4096, true, firstReadOnHandle: true);
        recorder.RecordFileRead(@"\GAME\A.PAK", "game.exe", 1_000, ticks, 8192, 2000, true, firstReadOnHandle: false);

        var overview = recorder.GetOverview();
        Assert.Equal(1, overview.Files);
        Assert.Equal(2, overview.Processes);
        Assert.Equal(3, overview.ReadOps);
        Assert.Equal(4096 + 4096 + 2000, overview.ReadBytes);

        var overall = recorder.Query(ProfileDimension.Overall, null, 10);
        Assert.Equal(1, overall.MatchingFiles);
        Assert.Equal(2, overall.OpenCount);
        Assert.Equal(2, overall.TopFiles.Count == 1 ? overall.TopFiles[0].OpenCount : -1);
        Assert.Equal(2, overall.Utilization.SequentialOps);
        Assert.Equal(1, overall.Utilization.RandomOps);

        var game = recorder.Query(ProfileDimension.Process, "game.exe", 10);
        Assert.Equal(1, game.MatchingFiles);
        Assert.Equal(4096 + 2000, game.ReadBytes);
        Assert.Equal(1, game.OpenCount);

        var launcher = recorder.Query(ProfileDimension.Process, "launcher.exe", 10);
        Assert.Equal(4096, launcher.ReadBytes);
        Assert.Equal(1, launcher.OpenCount);

        var missing = recorder.Query(ProfileDimension.Process, "nope.exe", 10);
        Assert.Equal(0, missing.MatchingFiles);
        Assert.Equal(0, missing.ReadOps);
    }

    [Fact]
    public void ProcessAttributionIsCappedAndOverflowGoesToOther()
    {
        using var recorder = NewRecorder(o => o.MaxProcessesPerRecord = 2);
        var ticks = DateTime.UtcNow.Ticks;
        var procs = new[] { "p1.exe", "p2.exe", "p3.exe", "p4.exe" };
        for (var i = 0; i < procs.Length; i++)
            recorder.RecordFileRead(@"\game\big.bin", procs[i], 10_000, ticks, i * 4096L, 4096, true, firstReadOnHandle: true);

        var view = recorder.Query(ProfileDimension.Overall, null, 10);
        Assert.Equal(4, view.TopFiles.Single().OpenCount);
        Assert.Equal(4, recorder.ListProcesses().Count); // 进程汇总仍保留每个真实进程

        // 归属小表上限 2：p1、p2 直接归属，p3、p4 合并到 other
        var other = recorder.Query(ProfileDimension.Process, ProfileRecorder.OtherProcess, 10);
        Assert.Equal(1, other.MatchingFiles);
        Assert.Equal(8192, other.TopFiles.Single().ReadBytes);
        Assert.Equal(0, recorder.Query(ProfileDimension.Process, "p3.exe", 10).MatchingFiles);
    }

    [Fact]
    public void BlockUsefulBytesCountsUniquePagesAndTruncatesLastBlock()
    {
        using var recorder = NewRecorder(blockSizeKb: 256);
        var ticks = DateTime.UtcNow.Ticks;
        const int blockSize = 256 * 1024;
        var fileLength = (long)blockSize * 2;

        // 同一个 4KB 页反复读只算一次；相邻页各自算一次
        recorder.RecordBlockRead(@"\game\big.dat", null, fileLength, ticks, 0, blockSize, 0, 4096);
        recorder.RecordBlockRead(@"\game\big.dat", null, fileLength, ticks, 0, blockSize, 0, 4096);
        recorder.RecordBlockRead(@"\game\big.dat", null, fileLength, ticks, 0, blockSize, 4096, 100);
        recorder.RecordBlockRead(@"\game\big.dat", null, fileLength, ticks, 0, blockSize, 4096, 4096);
        recorder.RecordBlockRead(@"\game\big.dat", null, fileLength, ticks, 0, blockSize, 8192, 4096);

        var rows = recorder.GetBlockRows(@"\game\big.dat", 10);
        var block = Assert.Single(rows);
        Assert.Equal(3 * 4096, block.UsefulBytes);
        Assert.Equal(3 * 4096d / blockSize, block.Utilization, 4);
        Assert.Equal(5, block.ReadOps);
        Assert.Equal(4096 * 4 + 100, block.RequestedBytes);

        // 文件末尾不足一个块：按实际长度截断
        var shortLength = (long)blockSize + 5000;
        recorder.RecordBlockRead(@"\game\short.dat", null, shortLength, ticks, 1, blockSize, 0, 4000);
        recorder.RecordBlockRead(@"\game\short.dat", null, shortLength, ticks, 1, blockSize, 4096, 904);
        var tail = Assert.Single(recorder.GetBlockRows(@"\game\short.dat", 10));
        Assert.Equal(5000, tail.UsefulBytes);
        Assert.Equal(1.0, tail.Utilization, 4);
    }

    [Fact]
    public void BlockRecordsTrackProcessAttribution()
    {
        using var recorder = NewRecorder(blockSizeKb: 256);
        var ticks = DateTime.UtcNow.Ticks;
        const int blockSize = 256 * 1024;
        recorder.RecordBlockRead(@"\game\b.dat", "game.exe", blockSize, ticks, 0, blockSize, 0, 4096);
        recorder.RecordBlockRead(@"\game\b.dat", "game.exe", blockSize, ticks, 0, blockSize, 4096, 4096);
        recorder.RecordBlockRead(@"\game\b.dat", "tool.exe", blockSize, ticks, 0, blockSize, 0, 4096);

        recorder.RecordFileRead(@"\game\b.dat", "game.exe", blockSize, ticks, 0, 4096, false, true);
        recorder.RecordFileRead(@"\game\b.dat", "game.exe", blockSize, ticks, 4096, 4096, true, false);
        recorder.RecordFileRead(@"\game\b.dat", "tool.exe", blockSize, ticks, 0, 4096, false, true);

        var game = recorder.Query(ProfileDimension.Process, "game.exe", 5);
        Assert.Equal(1, game.MatchingFiles);
        Assert.Equal(1, game.MatchingBlocks);
        Assert.Equal(2, Assert.Single(game.TopFiles).ReadOps);
        var blocks = recorder.GetBlockRows(@"\game\b.dat", 5);
        Assert.Equal(3, Assert.Single(blocks).ReadOps);

        var tool = recorder.Query(ProfileDimension.Process, "tool.exe", 5);
        Assert.Equal(1, tool.MatchingBlocks);
        Assert.Equal(1, Assert.Single(tool.TopFiles).ReadOps);
    }

    [Fact]
    public void FolderQueryMatchesPathBoundaryOnly()
    {
        using var recorder = NewRecorder();
        var ticks = DateTime.UtcNow.Ticks;
        recorder.RecordFileRead(@"\Game\a.bin", "game.exe", 100, ticks, 0, 100, true, true);
        recorder.RecordFileRead(@"\Game\Sub\b.bin", "game.exe", 100, ticks, 0, 100, true, true);
        recorder.RecordFileRead(@"\Game2\c.bin", "game.exe", 100, ticks, 0, 100, true, true);

        var folder = recorder.Query(ProfileDimension.Folder, "\\Game", 10);
        Assert.Equal(2, folder.MatchingFiles);
        Assert.All(folder.TopFiles, row => Assert.StartsWith("\\Game\\", row.Path, StringComparison.OrdinalIgnoreCase));

        var root = recorder.Query(ProfileDimension.Folder, "\\", 10);
        Assert.Equal(3, root.MatchingFiles);

        var folders = recorder.ListFolders();
        Assert.Contains(folders, row => string.Equals(row.Path, "\\Game2", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(folders, row => string.Equals(row.Path, "\\Game", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(folders, row => string.Equals(row.Path, "\\Game\\Sub", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void HeatDecaysAndSettlesCorrectly()
    {
        var now = Now;
        var halfLife = 14d;
        var decayed = ProfileHeat.Decayed(100, now - 14 * 86400, now, halfLife);
        Assert.InRange(decayed, 49.9, 50.1);

        var heat = 100d;
        var updated = now - 14 * 86400;
        long pending = 3;
        ProfileHeat.Settle(ref heat, ref updated, ref pending, now, halfLife);
        Assert.InRange(heat, 52.9, 53.1);
        Assert.Equal(now, updated);
        Assert.Equal(0, pending);

        using var recorder = NewRecorder(o => o.ActivityHalfLifeDays = 14);
        recorder.RecordFileRead(@"\game\a.bin", "game.exe", 100, DateTime.UtcNow.Ticks, 0, 100, true, true);
        recorder.RecordFileRead(@"\game\a.bin", "game.exe", 100, DateTime.UtcNow.Ticks, 100, 100, true, false);
        var row = Assert.Single(recorder.Query(ProfileDimension.Overall, null, 1).TopFiles);
        Assert.InRange(row.Heat, 0.99, 1.01); // 只有打开时 +1，普通读取不加热度
    }

    [Fact]
    public void AdvisorRequiresEnoughSamplesAndSuggestsSmallerBlocksOnLowUtilization()
    {
        const int blockSize = 256 * 1024;
        var options = new ProfileOptions().Also(o => o.Normalize());

        // 样本不足：10 块
        var few = Enumerable.Range(0, 10).Select(i => MakeBlock(i, blockSize, 8192)).ToList();
        var fewUtil = BlockSizeAdvisor.BuildUtilization(few, new long[] { 100, 0, 0, 0, 0, 0 }, 100, 100 * 4096, 100, 0);
        var fewAdvice = BlockSizeAdvisor.Advise(fewUtil, 256, options, few);
        Assert.False(fewAdvice.HasEnoughSamples);
        Assert.Null(fewAdvice.SuggestedBlockSizeKb);
        Assert.Equal(options.AdviseUtilizationThreshold, fewAdvice.UtilizationThreshold);

        // 低利用率 + 小请求：256KB 块每次只覆盖 2 个 4KB 页 → 3.1%，建议调小
        var low = Enumerable.Range(0, 200).Select(i => MakeBlock(i, blockSize, 8192)).ToList();
        var lowUtil = BlockSizeAdvisor.BuildUtilization(low, new long[] { 400, 0, 0, 0, 0, 0 }, 400, 400 * 4096, 0, 400);
        var lowAdvice = BlockSizeAdvisor.Advise(lowUtil, 256, options, low);
        Assert.True(lowAdvice.HasEnoughSamples);
        Assert.True(lowAdvice.CanShrink);
        Assert.Equal(64, lowAdvice.SuggestedBlockSizeKb);
        Assert.Contains("建议", lowAdvice.Message);
        Assert.Equal(4096, lowAdvice.CommonRequestBytes);

        // 利用率中等：提示略偏大、不强制建议
        var mid = Enumerable.Range(0, 200).Select(i => MakeBlock(i, blockSize, 128 * 1024)).ToList();
        var midUtil = BlockSizeAdvisor.BuildUtilization(mid, new long[] { 0, 0, 400, 0, 0, 0 }, 400, 400 * 64 * 1024, 0, 400);
        var midAdvice = BlockSizeAdvisor.Advise(midUtil, 256, options, mid);
        Assert.Null(midAdvice.SuggestedBlockSizeKb);
        Assert.Contains("观察", midAdvice.Message);

        // 利用率高：提示合适、不建议调大
        var high = Enumerable.Range(0, 200).Select(i => MakeBlock(i, blockSize, blockSize)).ToList();
        var highUtil = BlockSizeAdvisor.BuildUtilization(high, new long[] { 0, 0, 0, 0, 400, 0 }, 400, 400 * 256 * 1024, 400, 0);
        var highAdvice = BlockSizeAdvisor.Advise(highUtil, 256, options, high);
        Assert.Null(highAdvice.SuggestedBlockSizeKb);
        Assert.Contains("合适", highAdvice.Message);
    }

    private static BlockProfileRecord MakeBlock(int index, int blockSize, int usefulBytes)
    {
        var file = new FileProfileRecord { Id = 1, Path = "\\k.dat", Length = (long)blockSize * 1000 };
        var record = new BlockProfileRecord
        {
            File = file,
            Index = index,
            Offset = (long)index * blockSize,
            BlockSizeBytes = blockSize,
            ReadOps = 1,
            FirstReadSec = 1,
            LastReadSec = 1,
            Heat = 1,
            HeatUpdatedSec = 1,
        };
        var pageCount = (blockSize + 4095) / 4096;
        var pages = new byte[(pageCount + 7) / 8];
        var usefulPages = usefulBytes / 4096;
        for (var p = 0; p < usefulPages && p < pageCount; p++) pages[p >> 3] |= (byte)(1 << (p & 7));
        record.Pages = pages;
        return record;
    }

    [Fact]
    public void PersistenceRoundTripsAndSkipsCorruptLine()
    {
        string machineId;
        var ticks = DateTime.UtcNow.Ticks;
        using (var recorder = NewRecorder(blockSizeKb: 256))
        {
            machineId = recorder.MachineId;
            recorder.RecordFileRead(@"\game\a.pak", "game.exe", 500_000, ticks, 0, 4096, false, true);
            recorder.RecordFileRead(@"\game\a.pak", "game.exe", 500_000, ticks, 4096, 4096, true, false);
            recorder.RecordBlockRead(@"\game\a.pak", "game.exe", 500_000, ticks, 0, 262_144, 0, 4096);
            recorder.RecordBlockRead(@"\game\a.pak", "game.exe", 500_000, ticks, 0, 262_144, 4096, 4096);
            recorder.Flush();
            Assert.True(File.Exists(recorder.FilePath));
            File.AppendAllText(recorder.FilePath, "{broken json line\n", System.Text.Encoding.UTF8);
        }

        using var reloaded = NewRecorder(blockSizeKb: 256);
        var overview = reloaded.GetOverview();
        Assert.Equal(1, overview.Files);
        Assert.Equal(1, overview.Blocks);
        Assert.Equal(2, overview.ReadOps);
        Assert.Equal(machineId, reloaded.MachineId);

        var rows = reloaded.GetBlockRows(@"\game\a.pak", 10);
        var block = Assert.Single(rows);
        Assert.Equal(8192, block.UsefulBytes);
        Assert.Equal(2, block.ReadOps);

        var view = reloaded.Query(ProfileDimension.Process, "game.exe", 10);
        Assert.Equal(1, view.MatchingFiles);
        Assert.Equal(2, view.ReadOps);
        Assert.Equal(8192, view.ReadBytes);
    }

    [Fact]
    public void RetentionRemovesExpiredRecordsOnLoad()
    {
        var now = Now;
        var old = now - 91 * 86400;
        var meta = "{\"t\":\"meta\",\"v\":1,\"created\":" + old + ",\"machineId\":\"m1\",\"blockSizes\":[1048576]}";
        var expired = "{\"t\":\"f\",\"id\":1,\"p\":\"\\\\old\\\\a.bin\",\"l\":10,\"lw\":" + old + ",\"fr\":" + old + ",\"la\":" + old +
                      ",\"o\":1,\"ro\":1,\"rb\":10,\"hs\":[1,0,0,0,0,0],\"sq\":0,\"rd\":1,\"h\":1,\"hu\":" + old + ",\"pr\":{}}";
        var fresh = "{\"t\":\"f\",\"id\":2,\"p\":\"\\\\new\\\\b.bin\",\"l\":10,\"lw\":" + now + ",\"fr\":" + now + ",\"la\":" + now +
                    ",\"o\":1,\"ro\":1,\"rb\":10,\"hs\":[1,0,0,0,0,0],\"sq\":1,\"rd\":0,\"h\":1,\"hu\":" + now + ",\"pr\":{}}";
        File.WriteAllLines(Path.Combine(_dir, "profile.jsonl"), new[] { meta, expired, fresh });

        using var recorder = NewRecorder();
        var overview = recorder.GetOverview();
        Assert.Equal(1, overview.Files);
        Assert.Equal("\\new\\b.bin", Assert.Single(recorder.Query(ProfileDimension.Overall, null, 10).TopFiles).Path);
    }

    [Fact]
    public void CapsEvictWeakestBlocksAndFiles()
    {
        var ticks = DateTime.UtcNow.Ticks;

        using (var perFile = NewRecorder(o =>
               {
                   o.MaxFiles = 100;
                   o.MaxBlocks = 100;
                   o.MaxBlocksPerFile = 5;
               }, blockSizeKb: 64))
        {
            for (var i = 0; i < 7; i++)
                perFile.RecordBlockRead(@"\game\hot.dat", null, 64 * 1024 * 10, ticks, i, 64 * 1024, 0, 4096);
            Assert.Equal(5, perFile.BlockCount);
        }

        using (var limited = NewRecorder(o =>
               {
                   o.MaxFiles = 100;
                   o.MaxBlocks = 100;
                   o.MaxBlocksPerFile = 1000;
               }, blockSizeKb: 64))
        {
            for (var i = 0; i < 105; i++)
                limited.RecordFileRead($@"\game\f{i}.bin", null, 10, ticks, 0, 10, true, true);
            Assert.Equal(100, limited.FileCount);
        }

        using (var blocks = NewRecorder(o =>
               {
                   o.MaxFiles = 1000;
                   o.MaxBlocks = 100;
                   o.MaxBlocksPerFile = 1000;
               }, blockSizeKb: 64))
        {
            for (var i = 0; i < 105; i++)
                blocks.RecordBlockRead($@"\game\m{i}.dat", null, 64 * 1024 * 4, ticks, 0, 64 * 1024, 0, 4096);
            Assert.Equal(100, blocks.BlockCount);
        }
    }

    [Fact]
    public void ClearFolderProcessAndAllWork()
    {
        using var recorder = NewRecorder();
        var ticks = DateTime.UtcNow.Ticks;
        recorder.RecordFileRead(@"\a\1.bin", "p1.exe", 100, ticks, 0, 100, true, true);
        recorder.RecordFileRead(@"\a\2.bin", "p2.exe", 100, ticks, 0, 100, true, true);
        recorder.RecordFileRead(@"\b\1.bin", "p1.exe", 100, ticks, 0, 100, true, true);
        recorder.RecordFileRead(@"\b\1.bin", "p2.exe", 100, ticks, 100, 100, true, true);

        Assert.Equal(2, recorder.ClearFolder("\\a"));
        Assert.Equal(1, recorder.FileCount);
        Assert.Contains("p2.exe", recorder.ListProcesses().Select(p => p.Name));

        recorder.ClearProcess("p1.exe");
        Assert.Equal(1, recorder.FileCount);
        Assert.DoesNotContain("p1.exe", recorder.ListProcesses().Select(p => p.Name));
        Assert.Contains("p2.exe", recorder.ListProcesses().Select(p => p.Name));

        recorder.ClearAll();
        Assert.Equal(0, recorder.FileCount);
        Assert.Equal(0, recorder.BlockCount);
        Assert.Equal(0, recorder.ProcessCount);
    }

    [Fact]
    public void DisabledProfileRecordsNothing()
    {
        using var recorder = NewRecorder(o => o.Enabled = false);
        var ticks = DateTime.UtcNow.Ticks;
        recorder.RecordFileRead(@"\a.bin", "p.exe", 100, ticks, 0, 100, true, true);
        recorder.RecordBlockRead(@"\a.bin", "p.exe", 100, ticks, 0, 65536, 0, 100);
        Assert.Equal(0, recorder.GetOverview().Files);
        Assert.Equal(0, recorder.GetOverview().Blocks);
        recorder.Flush();
        Assert.False(File.Exists(recorder.FilePath));
    }

    [Fact]
    public void ProfileOptionsNormalizeDefaults()
    {
        var options = new ProfileOptions();
        options.Normalize();
        Assert.True(options.Enabled);
        Assert.Equal(200_000, options.MaxFiles);
        Assert.Equal(500_000, options.MaxBlocks);
        Assert.Equal(65_536, options.MaxBlocksPerFile);
        Assert.Equal(8, options.MaxProcessesPerRecord);
        Assert.Equal(512, options.MaxTotalSizeMb);
        Assert.Equal(90, options.RetentionDays);
        Assert.Equal(7, options.StatsWindowDays);
        Assert.Equal(14, options.ActivityHalfLifeDays);
        Assert.Equal(60, options.FlushIntervalSeconds);
        Assert.Equal(0.30, options.AdviseUtilizationThreshold);
        Assert.Equal(new[] { 64, 128, 256, 512, 1024 }, options.CandidateBlockSizesKb);

        var bad = new ProfileOptions
        {
            MaxFiles = 1,
            MaxBlocks = 1,
            MaxBlocksPerFile = 0,
            MaxProcessesPerRecord = 0,
            MaxTotalSizeMb = 1,
            StatsWindowDays = 0,
            ActivityHalfLifeDays = 0,
            FlushIntervalSeconds = 1,
            AdviseUtilizationThreshold = 2,
            CandidateBlockSizesKb = new List<int>(),
        };
        bad.Normalize();
        Assert.Equal(100, bad.MaxFiles);
        Assert.Equal(100, bad.MaxBlocks);
        Assert.Equal(1, bad.MaxBlocksPerFile);
        Assert.Equal(8, bad.MaxProcessesPerRecord);
        Assert.Equal(16, bad.MaxTotalSizeMb);
        Assert.Equal(7, bad.StatsWindowDays);
        Assert.Equal(14, bad.ActivityHalfLifeDays);
        Assert.Equal(60, bad.FlushIntervalSeconds);
        Assert.Equal(0.30, bad.AdviseUtilizationThreshold);
        Assert.NotEmpty(bad.CandidateBlockSizesKb);
    }

    [Fact]
    public void HistogramPicksRepresentativeCommonRequest()
    {
        Assert.Equal(4096, ProfileHistogram.CommonRequestBytes(new long[] { 10, 0, 0, 0, 0, 0 }));
        Assert.Equal(16 * 1024, ProfileHistogram.CommonRequestBytes(new long[] { 1, 10, 0, 0, 0, 0 }));
        Assert.Equal(2 * 1024 * 1024, ProfileHistogram.CommonRequestBytes(new long[] { 0, 0, 0, 0, 0, 10 }));
    }

    [Fact]
    public void HotPathRecordingStaysFastForManyEvents()
    {
        using var recorder = NewRecorder(o =>
        {
            o.MaxFiles = 200000;
            o.MaxBlocks = 500000;
        });

        const int files = 200;
        const int blocksPerFile = 50;
        const int blockBytes = 65536;
        const int events = 50000;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < events; i++)
        {
            var path = $"\\bench\\file{i % files}.bin";
            int offset = (i * 4096) % (blocksPerFile * blockBytes);
            recorder.RecordFileRead(path, "bench.exe", 64L * 1024 * 1024, 0, offset, 4096, (i & 7) == 0, i < files);
            recorder.RecordBlockRead(path, "bench.exe", 64L * 1024 * 1024, 0,
                offset / blockBytes, blockBytes, offset % blockBytes, 4096);
        }
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10),
            $"{events} 次文件+块采集耗时 {sw.Elapsed.TotalMilliseconds:F0} ms");
        var overview = recorder.GetOverview();
        Assert.Equal(events, overview.ReadOps);
        Assert.Equal(files, overview.Files);
        Assert.True(overview.Blocks > 0);
    }
}

internal static class ProfileTestExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
