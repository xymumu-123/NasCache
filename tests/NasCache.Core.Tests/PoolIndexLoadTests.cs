using NasCache.Core;
using Xunit;

namespace NasCache.Core.Tests;

/// <summary>
/// 索引回放（Load）的语义回归：v0.3.2.1 把「逐条加锁 + 每条重拆父目录链」
/// 改成「整段一次锁 + 父目录命中就跳过」，这里锁住行为等价。
/// </summary>
public sealed class PoolIndexLoadTests : IDisposable
{
    private readonly string _meta;

    public PoolIndexLoadTests()
    {
        _meta = Path.Combine(Path.GetTempPath(), "nascache-load-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_meta);
    }

    public void Dispose()
    {
        try { Directory.Delete(_meta, recursive: true); } catch (IOException) { }
    }

    private void WriteLog(params string[] lines) =>
        File.WriteAllLines(Path.Combine(_meta, "index.jsonl"), lines);

    [Fact]
    public void LoadRestoresFilesDirectoriesAndBindings()
    {
        WriteLog(
            """{"Op":"backend","P":"D:\\A","B":"b11111111"}""",
            """{"Op":"put","P":"games\\a.txt","B":"b11111111","Len":10,"T":111}""",
            """{"Op":"put","P":"games\\sub\\b.txt","B":"b11111111","Len":20,"T":222}""",
            """{"Op":"mkdir","P":"games\\empty","T":333}""",
            """{"Op":"enum","P":"games","B":"b11111111"}""");

        var index = new PoolIndex(_meta);
        index.Load();

        Assert.Equal(2, index.FileCount);
        Assert.True(index.ContainsDirectory("games"));
        Assert.True(index.ContainsDirectory(@"games\sub"));
        Assert.True(index.ContainsDirectory(@"games\empty"));
        Assert.True(index.IsEnumerated("b11111111", "games"));
        Assert.False(index.IsEnumerated("b11111111", @"games\sub"));
        Assert.Equal(@"D:\A", index.BackendRoots["b11111111"]);
        var gamesChildren = index.ListNames("games").ToArray();
        Assert.Equal(3, gamesChildren.Length);
        Assert.Contains("sub", gamesChildren);
        Assert.Contains("a.txt", gamesChildren);
        Assert.Contains("empty", gamesChildren);
        Assert.Equal(new[] { "b11111111" }, index.KnownBackendIds().ToArray());

        var record = index.TryGet(@"games\sub\b.txt");
        Assert.NotNull(record);
        Assert.Equal("b11111111", record!.BackendId);
        Assert.Equal(20, record.Length);
        Assert.Equal(222, record.LastWriteUtcTicks);
        Assert.Equal(5, index.LastLoadStats.Records);
    }

    [Fact]
    public void LoadReplaysRenameAndDeleteInOrder()
    {
        WriteLog(
            """{"Op":"backend","P":"D:\\A","B":"b11111111"}""",
            """{"Op":"put","P":"old\\keep.txt","B":"b11111111","Len":1,"T":1}""",
            """{"Op":"put","P":"old\\gone.txt","B":"b11111111","Len":1,"T":1}""",
            """{"Op":"ren","P":"old\\keep.txt","To":"new\\keep.txt"}""",
            """{"Op":"del","P":"old\\gone.txt"}""");

        var index = new PoolIndex(_meta);
        index.Load();

        // 目录本身留在索引里（后端上也可能还在），但里面已经没有文件了。
        Assert.True(index.ContainsDirectory("old"));
        Assert.Empty(index.ListNames("old"));
        Assert.True(index.ContainsDirectory("new"));
        Assert.Equal(new[] { "keep.txt" }, index.ListNames("new").ToArray());
        Assert.Equal(1, index.FileCount);
    }

    [Fact]
    public void LoadHandlesDirectoryRemovedBeforeLaterPut()
    {
        // rmdir 之后又往同一路径写文件：父目录必须被重新登记，否则文件变成孤儿。
        WriteLog(
            """{"Op":"backend","P":"D:\\A","B":"b11111111"}""",
            """{"Op":"mkdir","P":"tmp","T":1}""",
            """{"Op":"rmdir","P":"tmp"}""",
            """{"Op":"put","P":"tmp\\again.txt","B":"b11111111","Len":5,"T":2}""");

        var index = new PoolIndex(_meta);
        index.Load();

        Assert.True(index.ContainsDirectory("tmp"));
        Assert.Equal(new[] { "again.txt" }, index.ListNames("tmp").ToArray());
    }

    [Fact]
    public void LoadSkipsBrokenLinesWithoutLosingTheRest()
    {
        WriteLog(
            "not json at all",
            """{"Op":"put","P":"a.txt","B":"b11111111","Len":1,"T":1}""",
            """{"Len":1}""",
            """{"Op":"put","P":"b.txt","B":"b11111111","Len":2,"T":2}""");

        var index = new PoolIndex(_meta);
        index.Load();

        Assert.Equal(2, index.FileCount);
    }

    [Fact]
    public void LoadWithoutFileIsNoOp()
    {
        var index = new PoolIndex(Path.Combine(_meta, "missing"));
        index.Load();

        Assert.Equal(0, index.FileCount);
        Assert.Equal(0, index.LastLoadStats.Records);
        Assert.False(index.LastLoadStats.Compacted);
    }

    [Fact]
    public void SecondLoadSkipsCompactionForCleanSnapshot()
    {
        WriteLog(
            """{"Op":"put","P":"a.txt","B":"b11111111","Len":1,"T":1}""",
            """{"Op":"put","P":"b.txt","B":"b11111111","Len":2,"T":2}""");

        using (var first = new PoolIndex(_meta))
        {
            first.Load();
            Assert.True(first.LastLoadStats.Compacted);
        }

        // 上一次退出时压缩过，文件就是快照本身：第二次启动不该再重写一遍。
        using var second = new PoolIndex(_meta);
        second.Load();
        Assert.False(second.LastLoadStats.Compacted);
        Assert.Equal(2, second.FileCount);
    }

    [Fact]
    public void AppendAfterSnapshotForcesCompactionAgain()
    {
        WriteLog("""{"Op":"put","P":"a.txt","B":"b11111111","Len":1,"T":1}""");

        using (var first = new PoolIndex(_meta))
        {
            first.Load();
            Assert.True(first.LastLoadStats.Compacted);
        }

        // 直接往日志尾追加一条（模拟上次运行没走到压缩就退出），长度变了，标记失效。
        File.AppendAllText(Path.Combine(_meta, "index.jsonl"),
            """{"Op":"put","P":"b.txt","B":"b11111111","Len":2,"T":2}""" + Environment.NewLine);

        using var second = new PoolIndex(_meta);
        second.Load();
        Assert.True(second.LastLoadStats.Compacted);
        Assert.Equal(2, second.FileCount);
    }
}
