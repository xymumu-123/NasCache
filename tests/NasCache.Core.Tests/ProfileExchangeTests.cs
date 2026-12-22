using System.Text;
using System.Text.Json;
using NasCache.Core;
using Xunit;

namespace NasCache.Core.Tests;

/// <summary>v0.4.1 画像导出/导入：三维度范围、机器绑定、仅补充缺失、90 天热度清零、坏行/上限与落盘。</summary>
public sealed class ProfileExchangeTests : IDisposable
{
    private readonly string _root;
    private readonly Log _log = new(null, LogLevel.Error, false);

    public ProfileExchangeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nascache-exchange-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    private string Dir(string name) => Path.Combine(_root, name, "profiles", "v1");

    private string OutPath(string name) => Path.Combine(_root, "out", name);

    private ProfileRecorder NewRecorder(string name, Action<ProfileOptions>? configure = null,
        int blockSizeKb = 256, string? machineId = null)
    {
        var dir = Dir(name);
        if (machineId != null)
        {
            Directory.CreateDirectory(dir);
            var meta = ProfileStore.SerializeMeta(new ProfileMeta
            {
                Version = 1,
                CreatedSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                MachineId = machineId,
                BlockSizes = new List<int> { blockSizeKb },
            });
            File.WriteAllText(Path.Combine(dir, "profile.jsonl"), meta + "\n", new UTF8Encoding(false));
        }
        var options = new ProfileOptions();
        configure?.Invoke(options);
        options.Normalize();
        var recorder = new ProfileRecorder(options, dir, _log, blockSizeKb);
        recorder.Initialize();
        return recorder;
    }

    private static JsonElement ParseLine(string line, out JsonDocument doc)
    {
        doc = JsonDocument.Parse(line);
        return doc.RootElement;
    }

    [Fact]
    public void ExportOverall_RoundTripsToSameMachine_AndPersists()
    {
        using var source = NewRecorder("src");
        var ticks = DateTime.UtcNow.Ticks;
        source.RecordFileRead(@"\game\a.pak", "game.exe", 500_000, ticks, 0, 4096, false, true);
        source.RecordFileRead(@"\game\a.pak", "game.exe", 500_000, ticks, 4096, 2000, true, false);
        source.RecordBlockRead(@"\game\a.pak", "game.exe", 500_000, ticks, 0, 262_144, 0, 4096);
        source.RecordBlockRead(@"\game\a.pak", "game.exe", 500_000, ticks, 0, 262_144, 4096, 4096);
        source.RecordFileRead(@"\game\b.dat", "tool.exe", 300_000, ticks, 0, 8192, true, true);
        source.RecordBlockRead(@"\game\b.dat", "tool.exe", 300_000, ticks, 0, 262_144, 0, 8192);

        Assert.Equal(2, source.FileCount);
        Assert.Equal(2, source.BlockCount);
        Assert.Equal(2, source.ProcessCount);

        var outPath = OutPath("overall.ncp.jsonl");
        var export = source.Export(ProfileDimension.Overall, null, outPath);
        Assert.True(export.Ok, export.Error);
        Assert.Equal(outPath, export.Path);
        Assert.Equal(ProfileDimension.Overall, export.Dimension);
        Assert.Equal("", export.Target);
        Assert.Equal(2, export.Files);
        Assert.Equal(2, export.Blocks);
        Assert.Equal(2, export.Processes);
        Assert.True(export.Bytes > 0);
        Assert.Equal(export.Bytes, new FileInfo(outPath).Length);

        // 导出不改动源画像
        Assert.Equal(2, source.FileCount);
        Assert.Equal(2, source.BlockCount);
        Assert.Equal(2, source.ProcessCount);

        var lines = File.ReadAllLines(outPath);
        Assert.Equal(1 + export.Files + export.Blocks + export.Processes, lines.Length);
        using (var doc = JsonDocument.Parse(lines[0]))
        {
            var header = doc.RootElement;
            Assert.Equal("x", header.GetProperty("t").GetString());
            Assert.Equal(1, header.GetProperty("v").GetInt32());
            Assert.Equal("overall", header.GetProperty("dim").GetString());
            Assert.Equal("", header.GetProperty("target").GetString());
            Assert.Equal(source.MachineId, header.GetProperty("machine").GetString());
            Assert.Equal("0.4.1", header.GetProperty("app").GetString());
            Assert.Equal(2, header.GetProperty("files").GetInt32());
            Assert.Equal(2, header.GetProperty("blocks").GetInt32());
            Assert.Equal(2, header.GetProperty("processes").GetInt32());
            Assert.True(header.GetProperty("created").GetInt64() > 0);
        }
        Assert.True(ProfileExchangeFormat.TryParseHeader(lines[0], out var parsed, out var headerError), headerError);
        Assert.NotNull(parsed);
        Assert.Equal(ProfileDimension.Overall, parsed!.Dimension);
        Assert.True(parsed.IsMachineBound);
        Assert.False(parsed.CanShare);

        using var target = NewRecorder("same-machine", machineId: source.MachineId);
        Assert.Equal(source.MachineId, target.MachineId);

        var dry = target.Import(outPath, dryRun: true);
        Assert.True(dry.Ok, dry.Error);
        Assert.True(dry.DryRun);
        Assert.Equal(2, dry.NewFiles);
        Assert.Equal(2, dry.NewBlocks);
        Assert.Equal(2, dry.NewProcesses);
        Assert.Equal(0, dry.MergedAttributions);
        Assert.Equal(0, dry.LocalFilesAfter);
        Assert.Equal(0, dry.LocalBlocksAfter);
        Assert.Equal(0, dry.LocalProcessesAfter);
        Assert.Equal(0, target.FileCount);
        Assert.Equal(0, target.BlockCount);
        Assert.Equal(0, target.ProcessCount);

        var import = target.Import(outPath);
        Assert.True(import.Ok, import.Error);
        Assert.False(import.DryRun);
        Assert.Equal(2, import.NewFiles);
        Assert.Equal(2, import.NewBlocks);
        Assert.Equal(2, import.NewProcesses);
        Assert.Equal(0, import.MergedAttributions);
        Assert.Equal(0, import.SkippedBadLines);
        Assert.Equal(0, import.SkippedOldVersionBlocks);
        Assert.Equal(0, import.SkippedLimitBlocks);
        Assert.Equal(0, import.StaleHeatCleared);
        Assert.Equal(0, import.TrimmedFiles);
        Assert.Equal(0, import.TrimmedBlocks);
        Assert.False(import.DiskWriteFailed);
        Assert.Equal(2, import.LocalFilesAfter);
        Assert.Equal(2, import.LocalBlocksAfter);
        Assert.Equal(2, import.LocalProcessesAfter);
        Assert.NotNull(import.Header);
        Assert.Equal(source.MachineId, import.Header!.MachineId);

        var before = source.GetOverview();
        var after = target.GetOverview();
        Assert.Equal(before.Files, after.Files);
        Assert.Equal(before.Blocks, after.Blocks);
        Assert.Equal(before.Processes, after.Processes);
        Assert.Equal(before.ReadOps, after.ReadOps);
        Assert.Equal(before.ReadBytes, after.ReadBytes);

        var blockRows = target.GetBlockRows(@"\game\a.pak", 10);
        var block = Assert.Single(blockRows);
        Assert.Equal(8192, block.UsefulBytes);
        Assert.Equal(8192, block.RequestedBytes);
        Assert.Equal(2, block.ReadOps);

        var srcGame = source.Query(ProfileDimension.Process, "game.exe", 10);
        var dstGame = target.Query(ProfileDimension.Process, "game.exe", 10);
        Assert.Equal(srcGame.MatchingFiles, dstGame.MatchingFiles);
        Assert.Equal(srcGame.MatchingBlocks, dstGame.MatchingBlocks);
        Assert.Equal(srcGame.ReadOps, dstGame.ReadOps);
        Assert.Equal(srcGame.ReadBytes, dstGame.ReadBytes);
        Assert.Equal(srcGame.OpenCount, dstGame.OpenCount);

        // 导入后立即落盘：重新加载一致
        using var reloaded = NewRecorder("same-machine");
        Assert.Equal(source.MachineId, reloaded.MachineId);
        var reloadedOverview = reloaded.GetOverview();
        Assert.Equal(after.Files, reloadedOverview.Files);
        Assert.Equal(after.Blocks, reloadedOverview.Blocks);
        Assert.Equal(after.Processes, reloadedOverview.Processes);
        Assert.Equal(after.ReadOps, reloadedOverview.ReadOps);
        Assert.Equal(after.ReadBytes, reloadedOverview.ReadBytes);
        Assert.Equal(8192, Assert.Single(reloaded.GetBlockRows(@"\game\a.pak", 10)).UsefulBytes);
    }

    [Fact]
    public void ExportFolder_UsesPathBoundary_AndOnlyWritesFilesBlocks()
    {
        using var rec = NewRecorder("folder");
        var ticks = DateTime.UtcNow.Ticks;
        rec.RecordFileRead(@"\Game\a.bin", "game.exe", 1000, ticks, 0, 1000, true, true);
        rec.RecordFileRead(@"\Game\Sub\b.bin", "game.exe", 1000, ticks, 0, 1000, true, true);
        rec.RecordFileRead(@"\Game2\c.bin", "game.exe", 1000, ticks, 0, 1000, true, true);
        rec.RecordBlockRead(@"\Game\a.bin", "game.exe", 1000, ticks, 0, 262_144, 0, 1000);
        rec.RecordBlockRead(@"\Game2\c.bin", "game.exe", 1000, ticks, 0, 262_144, 0, 1000);

        var outPath = OutPath("folder.ncp.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        File.WriteAllText(outPath, "old content should be replaced");

        var export = rec.Export(ProfileDimension.Folder, @"\Game\", outPath);
        Assert.True(export.Ok, export.Error);
        Assert.Equal(@"\Game", export.Target);
        Assert.Equal(2, export.Files);
        Assert.Equal(1, export.Blocks);
        Assert.Equal(0, export.Processes);

        var lines = File.ReadAllLines(outPath);
        Assert.Equal(4, lines.Length); // 头 + 2 文件 + 1 块（文件夹导出不写 p）
        Assert.True(ProfileExchangeFormat.TryParseHeader(lines[0], out var header, out var error), error);
        Assert.Equal(ProfileDimension.Folder, header!.Dimension);
        Assert.Equal(@"\Game", header.Target);
        Assert.Equal(rec.MachineId, header.MachineId);
        Assert.Equal("0.4.1", header.App);
        Assert.Equal(2, header.Files);
        Assert.Equal(1, header.Blocks);
        Assert.Equal(0, header.Processes);
        Assert.Contains(lines, line => line.Contains("b.bin", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(lines, line => line.Contains("Game2", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(lines, line => line.Contains("\"t\":\"p\"", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("\"t\":\"meta\"", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("old content", StringComparison.Ordinal));

        // 导出不修改画像
        Assert.Equal(3, rec.FileCount);
        Assert.Equal(2, rec.BlockCount);

        var missingFolder = rec.Export(ProfileDimension.Folder, @"\Nope", OutPath("nope.ncp.jsonl"));
        Assert.False(missingFolder.Ok);
        Assert.Contains("没有访问画像记录", missingFolder.Error);
        Assert.False(File.Exists(OutPath("nope.ncp.jsonl")));

        var noTargetFolder = rec.Export(ProfileDimension.Folder, " ", OutPath("no-folder.ncp.jsonl"));
        Assert.False(noTargetFolder.Ok);
        Assert.Contains("需要指定文件夹路径", noTargetFolder.Error);

        var noTargetProcess = rec.Export(ProfileDimension.Process, null, OutPath("no-process.ncp.jsonl"));
        Assert.False(noTargetProcess.Ok);
        Assert.Contains("需要指定进程名", noTargetProcess.Error);

        var missingProcess = rec.Export(ProfileDimension.Process, "unknown.exe", OutPath("missing-process.ncp.jsonl"));
        Assert.False(missingProcess.Ok);
        Assert.Contains("该进程没有访问画像记录", missingProcess.Error);

        var sameAsStore = rec.Export(ProfileDimension.Overall, null, rec.FilePath);
        Assert.False(sameAsStore.Ok);
        Assert.Contains("不能是访问画像的存储文件", sameAsStore.Error);

        var emptyOut = rec.Export(ProfileDimension.Overall, null, "");
        Assert.False(emptyOut.Ok);
        Assert.Contains("请指定导出文件路径", emptyOut.Error);
    }

    [Fact]
    public void ExportProcess_IsShareable_OnlyKeepsTargetProcess_AndImportsOnOtherMachine()
    {
        using var source = NewRecorder("process-src");
        var ticks = DateTime.UtcNow.Ticks;
        var ticks2 = ticks + TimeSpan.TicksPerSecond;
        source.RecordFileRead(@"\game\a.pak", "game.exe", 1000, ticks2, 0, 100, false, true);
        source.RecordFileRead(@"\game\a.pak", "launcher.exe", 1000, ticks2, 0, 200, true, true);
        source.RecordBlockRead(@"\game\a.pak", "game.exe", 1000, ticks2, 0, 262_144, 0, 100);
        source.RecordBlockRead(@"\game\a.pak", "launcher.exe", 1000, ticks2, 0, 262_144, 0, 200);
        source.RecordFileRead(@"\game\other.dat", "launcher.exe", 1000, ticks2, 0, 300, true, true);

        var export = source.Export(ProfileDimension.Process, " game.exe ", OutPath("process.ncp.jsonl"));
        Assert.True(export.Ok, export.Error);
        Assert.Equal(ProfileDimension.Process, export.Dimension);
        Assert.Equal("game.exe", export.Target);
        Assert.Equal(1, export.Files);
        Assert.Equal(1, export.Blocks);
        Assert.Equal(1, export.Processes);

        var lines = File.ReadAllLines(export.Path);
        Assert.Equal(4, lines.Length);
        Assert.True(ProfileExchangeFormat.TryParseHeader(lines[0], out var header, out var error), error);
        Assert.Equal(ProfileDimension.Process, header!.Dimension);
        Assert.Equal("game.exe", header.Target);
        Assert.Equal("", header.MachineId);
        Assert.False(header.IsMachineBound);
        Assert.True(header.CanShare);
        Assert.Equal("0.4.1", header.App);

        var body = string.Join("\n", lines.Skip(1));
        Assert.DoesNotContain("launcher.exe", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("other.dat", body, StringComparison.OrdinalIgnoreCase);

        using (var doc = JsonDocument.Parse(lines.Single(l => l.Contains("\"t\":\"f\""))))
        {
            var file = doc.RootElement;
            Assert.Equal(@"\game\a.pak", file.GetProperty("p").GetString());
            var pr = file.GetProperty("pr");
            Assert.Equal("game.exe", Assert.Single(pr.EnumerateObject()).Name);
            Assert.Equal(6, pr.GetProperty("game.exe").GetArrayLength());
        }
        using (var doc = JsonDocument.Parse(lines.Single(l => l.Contains("\"t\":\"b\""))))
        {
            var pr = doc.RootElement.GetProperty("pr");
            Assert.Equal("game.exe", Assert.Single(pr.EnumerateObject()).Name);
            Assert.Equal(4, pr.GetProperty("game.exe").GetArrayLength());
        }
        using (var doc = JsonDocument.Parse(lines.Single(l => l.Contains("\"t\":\"p\""))))
        {
            Assert.Equal("game.exe", doc.RootElement.GetProperty("n").GetString());
        }

        // 另一台机器：整体/文件夹被拒绝，进程导出可导入
        var overall = source.Export(ProfileDimension.Overall, null, OutPath("proc-overall.ncp.jsonl"));
        Assert.True(overall.Ok, overall.Error);
        var folder = source.Export(ProfileDimension.Folder, @"\game", OutPath("proc-folder.ncp.jsonl"));
        Assert.True(folder.Ok, folder.Error);

        using var other = NewRecorder("other-machine");
        Assert.NotEqual(source.MachineId, other.MachineId);

        var rejectOverall = other.Import(overall.Path);
        Assert.False(rejectOverall.Ok);
        Assert.Contains("仅限来源机器", rejectOverall.Error);
        Assert.Equal(0, other.FileCount);
        Assert.Equal(0, other.BlockCount);
        Assert.Equal(0, other.ProcessCount);

        var rejectFolder = other.Import(folder.Path);
        Assert.False(rejectFolder.Ok);
        Assert.Contains("仅限来源机器", rejectFolder.Error);
        Assert.Equal(0, other.FileCount);

        var imported = other.Import(export.Path);
        Assert.True(imported.Ok, imported.Error);
        Assert.Equal(1, imported.NewFiles);
        Assert.Equal(1, imported.NewBlocks);
        Assert.Equal(1, imported.NewProcesses);
        Assert.Equal(0, imported.MergedAttributions);
        Assert.Equal(1, other.FileCount);
        Assert.Equal(1, other.BlockCount);
        Assert.Equal(1, other.ProcessCount);
        Assert.Equal("game.exe", Assert.Single(other.ListProcesses()).Name);

        var srcView = source.Query(ProfileDimension.Process, "game.exe", 10);
        var dstView = other.Query(ProfileDimension.Process, "game.exe", 10);
        Assert.Equal(1, dstView.MatchingFiles);
        Assert.Equal(1, dstView.MatchingBlocks);
        Assert.Equal(srcView.ReadOps, dstView.ReadOps);
        Assert.Equal(srcView.ReadBytes, dstView.ReadBytes);
        Assert.Equal(srcView.OpenCount, dstView.OpenCount);
        Assert.Equal(0, other.Query(ProfileDimension.Process, "launcher.exe", 10).MatchingFiles);

        // 重复导入：全部已存在，只补缺失（无新增）
        var again = other.Import(export.Path);
        Assert.True(again.Ok, again.Error);
        Assert.Equal(0, again.NewFiles);
        Assert.Equal(0, again.NewBlocks);
        Assert.Equal(0, again.NewProcesses);
        Assert.Equal(0, again.MergedAttributions);
        Assert.Equal(1, other.BlockCount);
        Assert.Equal(1, other.ProcessCount);
    }

    [Fact]
    public void Import_SupplementsMissingAttributions_WithoutOverwritingExisting()
    {
        var ticks = DateTime.UtcNow.Ticks;
        const string machine = "m-shared";

        using var target = NewRecorder("merge-target", machineId: machine);
        target.RecordFileRead(@"\game\a.pak", "local.exe", 500_000, ticks, 0, 100, true, true);
        target.RecordBlockRead(@"\game\a.pak", "local.exe", 500_000, ticks, 0, 262_144, 0, 100);
        target.RecordFileRead(@"\local\only.bin", "game.exe", 100, ticks, 0, 500, true, true);

        using var source = NewRecorder("merge-source", machineId: machine);
        source.RecordFileRead(@"\game\a.pak", "game.exe", 500_000, ticks, 0, 4096, false, true);
        source.RecordFileRead(@"\game\a.pak", "game.exe", 500_000, ticks, 4096, 2000, true, false);
        source.RecordBlockRead(@"\game\a.pak", "game.exe", 500_000, ticks, 0, 262_144, 0, 4096);
        source.RecordBlockRead(@"\game\a.pak", "game.exe", 500_000, ticks, 0, 262_144, 4096, 4096);
        source.RecordBlockRead(@"\game\a.pak", "game.exe", 500_000, ticks, 1, 262_144, 0, 4096);

        var export = source.Export(ProfileDimension.Overall, null, OutPath("merge.ncp.jsonl"));
        Assert.True(export.Ok, export.Error);

        var import = target.Import(export.Path);
        Assert.True(import.Ok, import.Error);
        Assert.Equal(0, import.NewFiles);
        Assert.Equal(1, import.NewBlocks);
        Assert.Equal(0, import.NewProcesses);
        Assert.Equal(2, import.MergedAttributions); // 已有文件补 game.exe + 已有块补 game.exe
        Assert.Equal(0, import.SkippedOldVersionBlocks);
        Assert.Equal(0, import.SkippedLimitBlocks);
        Assert.Equal(2, import.LocalFilesAfter);
        Assert.Equal(2, import.LocalBlocksAfter);
        Assert.Equal(2, import.LocalProcessesAfter);

        // 本地已有文件统计原封不动
        var fileRow = target.Query(ProfileDimension.Overall, null, 10).TopFiles
            .Single(f => string.Equals(f.Path, @"\game\a.pak", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, fileRow.OpenCount);
        Assert.Equal(1, fileRow.ReadOps);
        Assert.Equal(100, fileRow.ReadBytes);
        Assert.Equal(2, fileRow.BlockCount);

        // 已有块（index 0）统计与页位图不变；缺失块（index 1）新增
        var blocks = target.GetBlockRows(@"\game\a.pak", 10);
        Assert.Equal(2, blocks.Count);
        var existingBlock = Assert.Single(blocks, b => b.Index == 0);
        Assert.Equal(1, existingBlock.ReadOps);
        Assert.Equal(100, existingBlock.RequestedBytes);
        Assert.Equal(4096, existingBlock.UsefulBytes);
        var newBlock = Assert.Single(blocks, b => b.Index == 1);
        Assert.Equal(1, newBlock.ReadOps);
        Assert.Equal(4096, newBlock.RequestedBytes);
        Assert.Equal(4096, newBlock.UsefulBytes);

        // 已有进程汇总不覆盖，只累加本次新增归属量
        var processes = target.ListProcesses().ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(2, processes.Count);
        var local = processes["local.exe"];
        Assert.Equal(1, local.OpenCount);
        Assert.Equal(1, local.ReadOps);
        Assert.Equal(100, local.ReadBytes);
        Assert.Equal(1, local.Files);
        Assert.Equal(1, local.Blocks);

        var game = processes["game.exe"];
        Assert.Equal(2, game.OpenCount);       // 1（原有）+ 1（补入文件归属）
        Assert.Equal(6, game.ReadOps);         // 1 + 2（文件归属）+ 2（已有块补归属）+ 1（新块）
        Assert.Equal(6596, game.ReadBytes);    // 500 + 6096
        Assert.Equal(2, game.Files);           // 原有文件 + 补入 a.pak
        Assert.Equal(2, game.Blocks);
        Assert.True(game.Heat > 3.5);

        // 归属补入后可按新进程查询到文件/块
        var gameView = target.Query(ProfileDimension.Process, "game.exe", 10);
        Assert.Equal(2, gameView.MatchingFiles);
        Assert.Equal(2, gameView.MatchingBlocks);

        // 落盘重载仍一致
        using var reloaded = NewRecorder("merge-target");
        var reloadedGame = reloaded.ListProcesses().Single(p => string.Equals(p.Name, "game.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(6, reloadedGame.ReadOps);
        Assert.Equal(6596, reloadedGame.ReadBytes);
        Assert.Equal(2, reloadedGame.Files);
        Assert.Equal(2, reloadedGame.Blocks);
        Assert.Equal(2, reloaded.GetBlockRows(@"\game\a.pak", 10).Count);
    }

    [Fact]
    public void Import_EnforcesVersionCheck_OnlySupplementsAttributionForChangedFile()
    {
        var ticks = DateTime.UtcNow.Ticks;
        const string machine = "m-version";

        using var source = NewRecorder("version-src", machineId: machine);
        source.RecordFileRead(@"\game\a.pak", "game.exe", 5000, ticks, 0, 500, false, true);
        source.RecordBlockRead(@"\game\a.pak", "game.exe", 5000, ticks, 0, 262_144, 0, 500);
        var export = source.Export(ProfileDimension.Overall, null, OutPath("version.ncp.jsonl"));
        Assert.True(export.Ok, export.Error);

        using var target = NewRecorder("version-dst", machineId: machine);
        target.RecordFileRead(@"\game\a.pak", "local.exe", 6000, ticks, 0, 100, true, true);

        var import = target.Import(export.Path);
        Assert.True(import.Ok, import.Error);
        Assert.Equal(0, import.NewFiles);
        Assert.Equal(0, import.NewBlocks);
        Assert.Equal(1, import.SkippedOldVersionBlocks);
        Assert.Equal(1, import.MergedAttributions); // 文件归属仍可补
        Assert.Equal(0, target.BlockCount);

        var row = target.Query(ProfileDimension.Overall, null, 10).TopFiles.Single();
        Assert.Equal(1, row.OpenCount);
        Assert.Equal(1, row.ReadOps);
        Assert.Equal(100, row.ReadBytes); // 已有文件统计不变
        Assert.Equal(0, row.BlockCount);

        var game = target.Query(ProfileDimension.Process, "game.exe", 10);
        Assert.Equal(1, game.MatchingFiles);
        Assert.Equal(0, game.MatchingBlocks);
        Assert.Equal(1, game.OpenCount);
        Assert.Equal(500, game.ReadBytes);
    }

    [Fact]
    public void Import_ClearsHeatOlderThan90Days_AndKeepsFreshHeat()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var old = now - 100 * 86400L;
        var write = now - 300 * 86400L;
        const string machine = "machine-stale";

        var header = ProfileExchangeFormat.SerializeHeader(new ProfileExportHeader
        {
            Version = 1,
            Dimension = ProfileDimension.Overall,
            Target = "",
            MachineId = machine,
            CreatedSec = now,
            App = ProfileExchangeFormat.AppVersion,
            Files = 2,
            Blocks = 2,
            Processes = 1,
        });
        var oldFile = $$$"""{"t":"f","id":1,"p":"\\old\\a.bin","l":300000,"lw":{{{write}}},"fr":{{{old}}},"la":{{{old}}},"o":5,"ro":7,"rb":8192,"hs":[7,0,0,0,0,0],"sq":3,"rd":4,"h":12.5,"hu":{{{old}}},"pr":{"game.exe":[5,7,8192,{{{old}}},12.5,{{{old}}}]}}""";
        var oldBlock = $$$"""{"t":"b","f":1,"i":0,"o":0,"bs":262144,"fr":{{{old}}},"la":{{{old}}},"ro":7,"rb":20000,"pg":"AQ==","h":3.5,"hu":{{{old}}},"pr":{"game.exe":[7,{{{old}}},3.5,{{{old}}}]}}""";
        var freshFile = $$$"""{"t":"f","id":2,"p":"\\fresh\\b.bin","l":400000,"lw":{{{write}}},"fr":{{{now}}},"la":{{{now}}},"o":2,"ro":2,"rb":100,"hs":[2,0,0,0,0,0],"sq":2,"rd":0,"h":12.5,"hu":{{{now}}},"pr":{}}""";
        var freshBlock = $$$"""{"t":"b","f":2,"i":0,"o":0,"bs":262144,"fr":{{{now}}},"la":{{{now}}},"ro":2,"rb":8192,"pg":"AQ==","h":6.25,"hu":{{{now}}},"pr":{}}""";
        var oldProc = $$$"""{"t":"p","n":"game.exe","fs":{{{old}}},"ls":{{{old}}},"o":5,"ro":7,"rb":8192,"hs":[7,0,0,0,0,0],"sq":3,"rd":4,"fc":1,"bc":1,"h":4.5,"hu":{{{old}}}}""";
        var path = OutPath("stale.ncp.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, new[] { header, oldFile, oldBlock, freshFile, freshBlock, oldProc }, new UTF8Encoding(false));

        using var target = NewRecorder("stale-target", o => o.RetentionDays = 365, machineId: machine);
        var import = target.Import(path);
        Assert.True(import.Ok, import.Error);
        Assert.Equal(2, import.NewFiles);
        Assert.Equal(2, import.NewBlocks);
        Assert.Equal(1, import.NewProcesses);
        Assert.Equal(5, import.StaleHeatCleared); // 旧文件 + 旧块 + 文件归属 + 块归属 + 进程
        Assert.Equal(0, import.TrimmedFiles);
        Assert.Equal(0, import.TrimmedBlocks);
        Assert.Equal(2, import.LocalFilesAfter);
        Assert.Equal(2, import.LocalBlocksAfter);
        Assert.Equal(1, import.LocalProcessesAfter);

        var files = target.Query(ProfileDimension.Overall, null, 10).TopFiles;
        var oldRow = files.Single(f => string.Equals(f.Path, @"\old\a.bin", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0d, oldRow.Heat);
        Assert.Equal(7, oldRow.ReadOps);
        Assert.Equal(5, oldRow.OpenCount);
        Assert.Equal(1, oldRow.BlockCount);
        var freshRow = files.Single(f => string.Equals(f.Path, @"\fresh\b.bin", StringComparison.OrdinalIgnoreCase));
        Assert.True(freshRow.Heat > 10);

        var oldBlocks = target.GetBlockRows(@"\old\a.bin", 10);
        var oldBlockRow = Assert.Single(oldBlocks);
        Assert.Equal(0d, oldBlockRow.Heat);
        Assert.Equal(7, oldBlockRow.ReadOps);
        Assert.Equal(20000, oldBlockRow.RequestedBytes);
        Assert.Equal(4096, oldBlockRow.UsefulBytes);
        var freshBlockRow = Assert.Single(target.GetBlockRows(@"\fresh\b.bin", 10));
        Assert.True(freshBlockRow.Heat > 5);

        var proc = Assert.Single(target.ListProcesses());
        Assert.Equal("game.exe", proc.Name);
        Assert.Equal(0d, proc.Heat);
        Assert.Equal(5, proc.OpenCount);
        Assert.Equal(7, proc.ReadOps);
        Assert.Equal(1, proc.Files);
        Assert.Equal(1, proc.Blocks);
    }

    [Fact]
    public void Import_SkipsBadLines_AndRejectsInvalidHeadersOrFiles()
    {
        using var source = NewRecorder("badlines-src");
        var ticks = DateTime.UtcNow.Ticks;
        source.RecordFileRead(@"\game\a.pak", "game.exe", 1000, ticks, 0, 100, true, true);
        var export = source.Export(ProfileDimension.Overall, null, OutPath("badlines.ncp.jsonl"));
        Assert.True(export.Ok, export.Error);

        var path = OutPath("badlines-mixed.ncp.jsonl");
        var lines = File.ReadAllLines(export.Path).ToList();
        lines.Add(""); // 空行：忽略，不计坏行
        lines.Add("{broken json line");
        lines.Add("""{"t":"zzz","x":1}""");
        lines.Add("""{"t":"f","p":""}""");
        File.WriteAllLines(path, lines, new UTF8Encoding(false));

        using var target = NewRecorder("badlines-dst", machineId: source.MachineId);
        var import = target.Import(path);
        Assert.True(import.Ok, import.Error);
        Assert.Equal(3, import.SkippedBadLines);
        Assert.Equal(1, import.NewFiles);
        Assert.Equal(1, import.NewProcesses);
        Assert.Equal(1, target.FileCount);

        // 路径/文件预检错误
        Assert.Contains("请指定导入文件", target.Import("").Error);
        var missingPath = Path.Combine(_root, "no-such.ncp.jsonl");
        Assert.Contains("导入文件不存在", target.Import(missingPath).Error);

        var empty = OutPath("empty.ncp.jsonl");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        Assert.Contains("导入文件为空", target.Import(empty).Error);

        string WriteTemp(string name, params string[] content)
        {
            var p = OutPath(name);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllLines(p, content, new UTF8Encoding(false));
            return p;
        }

        var notHeader = WriteTemp("not-header.ncp.jsonl", """{"t":"f","id":1,"p":"\\a.bin"}""");
        var notHeaderResult = target.Import(notHeader);
        Assert.False(notHeaderResult.Ok);
        Assert.Contains("不是 NasCache 画像导出文件", notHeaderResult.Error);

        var badVersion = WriteTemp("bad-version.ncp.jsonl", """{"t":"x","v":2,"dim":"overall"}""");
        var badVersionResult = target.Import(badVersion);
        Assert.False(badVersionResult.Ok);
        Assert.Contains("不支持的画像导出格式版本", badVersionResult.Error);

        var badDim = WriteTemp("bad-dim.ncp.jsonl", """{"t":"x","v":1,"dim":"bogus"}""");
        var badDimResult = target.Import(badDim);
        Assert.False(badDimResult.Ok);
        Assert.Contains("维度无效", badDimResult.Error);

        var folderNoTarget = WriteTemp("folder-no-target.ncp.jsonl", """{"t":"x","v":1,"dim":"folder","machine":"m"}""");
        Assert.Contains("缺少文件夹目标路径", target.Import(folderNoTarget).Error);

        var procNoTarget = WriteTemp("process-no-target.ncp.jsonl", """{"t":"x","v":1,"dim":"process","target":"  "}""");
        Assert.Contains("缺少进程目标名", target.Import(procNoTarget).Error);

        var onlyBad = WriteTemp("only-bad.ncp.jsonl",
            ProfileExchangeFormat.SerializeHeader(new ProfileExportHeader
            {
                MachineId = source.MachineId,
                App = ProfileExchangeFormat.AppVersion,
            }),
            "{not json");
        var onlyBadResult = target.Import(onlyBad);
        Assert.False(onlyBadResult.Ok);
        Assert.Contains("没有有效的画像记录", onlyBadResult.Error);

        // 上述失败均未改变本地画像
        Assert.Equal(1, target.FileCount);
        Assert.Equal(1, target.ProcessCount);
    }

    [Fact]
    public void Import_EnforcesBlockLimit_AndTrimsOverflowFiles()
    {
        var ticks = DateTime.UtcNow.Ticks;

        // 单文件块数上限：只新增 1 块，其余计入 SkippedLimitBlocks
        using var blockSource = NewRecorder("limit-blocks-src");
        blockSource.RecordFileRead(@"\game\m.dat", "game.exe", 600_000, ticks, 0, 100, true, true);
        blockSource.RecordBlockRead(@"\game\m.dat", "game.exe", 600_000, ticks, 0, 262_144, 0, 100);
        blockSource.RecordBlockRead(@"\game\m.dat", "game.exe", 600_000, ticks, 1, 262_144, 0, 100);
        var blockExport = blockSource.Export(ProfileDimension.Overall, null, OutPath("limit-blocks.ncp.jsonl"));
        Assert.True(blockExport.Ok, blockExport.Error);

        using var blockTarget = NewRecorder("limit-blocks-dst", o => o.MaxBlocksPerFile = 1, machineId: blockSource.MachineId);
        var blockImport = blockTarget.Import(blockExport.Path);
        Assert.True(blockImport.Ok, blockImport.Error);
        Assert.Equal(1, blockImport.NewFiles);
        Assert.Equal(1, blockImport.NewBlocks);
        Assert.Equal(1, blockImport.SkippedLimitBlocks);
        Assert.Equal(1, blockTarget.BlockCount);
        Assert.Single(blockTarget.GetBlockRows(@"\game\m.dat", 10));

        // 文件数上限：导入 105 个文件后按上限裁剪 5 个
        using var fileSource = NewRecorder("limit-files-src");
        for (var i = 0; i < 105; i++)
            fileSource.RecordFileRead($@"\many\f{i}.bin", "p.exe", 10, ticks, 0, 10, true, true);
        Assert.Equal(105, fileSource.FileCount);
        var fileExport = fileSource.Export(ProfileDimension.Overall, null, OutPath("limit-files.ncp.jsonl"));
        Assert.True(fileExport.Ok, fileExport.Error);
        Assert.Equal(105, fileExport.Files);

        using var fileTarget = NewRecorder("limit-files-dst", o => o.MaxFiles = 100, machineId: fileSource.MachineId);
        var fileImport = fileTarget.Import(fileExport.Path);
        Assert.True(fileImport.Ok, fileImport.Error);
        Assert.Equal(105, fileImport.NewFiles);
        Assert.Equal(100, fileImport.LocalFilesAfter);
        Assert.Equal(5, fileImport.TrimmedFiles);
        Assert.Equal(100, fileTarget.FileCount);
        Assert.Equal(1, fileImport.NewProcesses);
    }
}
