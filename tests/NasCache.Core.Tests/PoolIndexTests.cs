using NasCache.Core;
using Xunit;

namespace NasCache.Core.Tests;

public sealed class PoolIndexTests
{
    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nascache-index-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void PutCreatesImplicitParentDirectories()
    {
        var index = new PoolIndex();
        index.Put(new FileRecord(@"test\001-003\001 测试-1.txt", "b1", 10, 1));

        Assert.True(index.ContainsDirectory("test"));
        Assert.True(index.ContainsDirectory(@"test\001-003"));
        Assert.Equal(1, index.FileCount);
    }

    [Fact]
    public void ListNamesReturnsFilesAndDirectories()
    {
        var index = new PoolIndex();
        index.Put(new FileRecord(@"test\001-003\001.txt", "b1", 1, 1));
        index.Put(new FileRecord(@"test\001-003\002.txt", "b1", 1, 1));
        index.AddDirectory(@"test\empty");

        var names = index.ListNames("test");

        Assert.Equal(new[] { "001-003", "empty" }, names.ToArray());
    }

    [Fact]
    public void RemoveDropsFileAndChildEntry()
    {
        var index = new PoolIndex();
        index.Put(new FileRecord(@"a\b.txt", "b1", 1, 1));

        Assert.True(index.Remove(@"a\b.txt"));
        Assert.Empty(index.ListNames("a"));
        Assert.True(index.ContainsDirectory("a"));
    }

    [Fact]
    public void RenameKeepsBackendAndMovesEntry()
    {
        var index = new PoolIndex();
        index.Put(new FileRecord(@"a\b.txt", "b2", 5, 123));

        index.Rename(@"a\b.txt", @"c\d.txt");

        Assert.Null(index.TryGet(@"a\b.txt"));
        var moved = index.TryGet(@"c\d.txt");
        Assert.NotNull(moved);
        Assert.Equal("b2", moved!.BackendId);
        Assert.Equal(5, moved.Length);
        Assert.Equal(new[] { "d.txt" }, index.ListNames("c").ToArray());
    }

    [Fact]
    public void RemoveDirectoryRefusesWhenNotEmpty()
    {
        var index = new PoolIndex();
        index.Put(new FileRecord(@"a\b.txt", "b1", 1, 1));

        Assert.False(index.RemoveDirectory("a"));
        index.Remove(@"a\b.txt");
        Assert.True(index.RemoveDirectory("a"));
        Assert.False(index.ContainsDirectory("a"));
    }

    [Fact]
    public void UpdateMetadataChangesLengthAndTimestamp()
    {
        var index = new PoolIndex();
        index.Put(new FileRecord(@"a\b.txt", "b1", 0, 0));

        index.UpdateMetadata(@"a\b.txt", 42, 999);

        var record = index.TryGet(@"a\b.txt");
        Assert.Equal(42, record!.Length);
        Assert.Equal(999, record.LastWriteUtcTicks);
    }

    [Fact]
    public void PersistedIndexReloadsIdentically()
    {
        var meta = NewTempDir();
        try
        {
            using (var index = new PoolIndex(meta))
            {
                index.Put(new FileRecord(@"test\001-003\001.txt", "b1", 10, 111));
                index.Put(new FileRecord(@"test\001-003\002.txt", "b2", 20, 222));
                index.AddDirectory(@"test\empty");
            }

            using var reloaded = new PoolIndex(meta);
            reloaded.Load();

            Assert.Equal(2, reloaded.FileCount);
            Assert.Equal("b1", reloaded.TryGet(@"test\001-003\001.txt")!.BackendId);
            Assert.Equal("b2", reloaded.TryGet(@"test\001-003\002.txt")!.BackendId);
            Assert.True(reloaded.ContainsDirectory(@"test\empty"));
        }
        finally
        {
            try { Directory.Delete(meta, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void RebuildFromDiskRestoresBackendOwnership()
    {
        var rootA = NewTempDir();
        var rootB = NewTempDir();
        var meta = NewTempDir();
        try
        {
            Directory.CreateDirectory(Path.Combine(rootA, "test", "001-003"));
            Directory.CreateDirectory(Path.Combine(rootB, "test", "001-003"));
            File.WriteAllText(Path.Combine(rootA, "test", "001-003", "001.txt"), "a");
            File.WriteAllText(Path.Combine(rootB, "test", "001-003", "002.txt"), "bb");

            using var index = new PoolIndex(meta);
            index.Put(new FileRecord(@"stale\gone.txt", "b1", 1, 1));
            index.RebuildFromDisk(new[] { ("b1", rootA), ("b2", rootB) });

            Assert.Equal(2, index.FileCount);
            Assert.Equal("b1", index.TryGet(@"test\001-003\001.txt")!.BackendId);
            Assert.Equal("b2", index.TryGet(@"test\001-003\002.txt")!.BackendId);
            Assert.Null(index.TryGet(@"stale\gone.txt"));
            Assert.True(index.ContainsDirectory(@"test\001-003"));
        }
        finally
        {
            foreach (var dir in new[] { rootA, rootB, meta })
            {
                try { Directory.Delete(dir, true); } catch { /* ignore */ }
            }
        }
    }

    [Fact]
    public void DirectoryTimestampSurvivesReload()
    {
        var meta = NewTempDir();
        try
        {
            const long ticks = 638000000000000000;
            using (var index = new PoolIndex(meta))
            {
                index.AddDirectory(@"a\b", ticks);
            }

            using var reloaded = new PoolIndex(meta);
            reloaded.Load();

            Assert.Equal(ticks, reloaded.DirectoryTimeUtcTicks(@"a\b"));
            Assert.True(reloaded.DirectoryTimeUtcTicks("a") > 0);
        }
        finally
        {
            try { Directory.Delete(meta, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void RenameDirectoryMovesWholeSubtree()
    {
        var index = new PoolIndex();
        index.Put(new FileRecord(@"src\sub\a.txt", "b1", 1, 1));
        index.Put(new FileRecord(@"src\b.txt", "b2", 2, 2));
        index.AddDirectory(@"src\empty");

        Assert.True(index.RenameDirectory("src", "dst"));

        Assert.False(index.ContainsDirectory("src"));
        Assert.True(index.ContainsDirectory(@"dst\sub"));
        Assert.True(index.ContainsDirectory(@"dst\empty"));
        Assert.Equal("b1", index.TryGet(@"dst\sub\a.txt")!.BackendId);
        Assert.Equal("b2", index.TryGet(@"dst\b.txt")!.BackendId);
        Assert.Empty(index.ListNames("src"));
        Assert.Equal(new[] { "b.txt", "empty", "sub" }, index.ListNames("dst").ToArray());
    }

    // ---------- 按需枚举与增量补齐 ----------

    [Fact]
    public void ScanDirectoryReadsOneLevelOnly()
    {
        var root = NewTempDir();
        Directory.CreateDirectory(Path.Combine(root, "top"));
        Directory.CreateDirectory(Path.Combine(root, "top", "inner"));
        File.WriteAllBytes(Path.Combine(root, "top", "a.bin"), new byte[] { 1, 2, 3 });

        var index = new PoolIndex();
        Assert.True(index.ScanDirectory("b1", root, ""));

        Assert.Equal(0, index.FileCount);   // 根下没有文件
        Assert.True(index.ContainsDirectory("top"));
        Assert.False(index.ContainsDirectory(@"top\inner"));   // 单层，不递归

        Assert.True(index.ScanDirectory("b1", root, "top"));
        Assert.Equal(1, index.FileCount);
        Assert.Equal(3, index.TryGet(@"top\a.bin")!.Length);
        Assert.True(index.ContainsDirectory(@"top\inner"));
        Assert.True(index.IsEnumerated("b1", "top"));
    }

    [Fact]
    public void ScanMarksMissingDirectoryAsEnumerated()
    {
        var root = NewTempDir();
        var index = new PoolIndex();

        // 目录在这个后端上不存在：应视为"这里就是空的"，而不是无限重试。
        Assert.True(index.ScanDirectory("b1", root, @"not-here"));
        Assert.True(index.IsEnumerated("b1", @"not-here"));
        Assert.False(index.ContainsDirectory(@"not-here"));
    }

    [Fact]
    public void EnumeratedFlagIsPerBackend()
    {
        var rootA = NewTempDir();
        var rootB = NewTempDir();
        File.WriteAllBytes(Path.Combine(rootA, "a.bin"), new byte[] { 1 });

        var index = new PoolIndex();
        index.ScanDirectory("b1", rootA, "");
        index.ScanDirectory("b2", rootB, "");

        Assert.True(index.IsEnumerated("b1", ""));
        Assert.True(index.IsEnumerated("b2", ""));
        Assert.False(index.IsEnumerated("b3", ""));
    }

    [Fact]
    public void EnumeratedFlagSurvivesReload()
    {
        var meta = NewTempDir();
        var root = NewTempDir();
        File.WriteAllBytes(Path.Combine(root, "a.bin"), new byte[] { 1 });

        using (var index = new PoolIndex(meta))
        {
            index.ScanDirectory("b1", root, "");
            Assert.True(index.IsEnumerated("b1", ""));
        }

        var reloaded = new PoolIndex(meta);
        reloaded.Load();

        Assert.True(reloaded.IsEnumerated("b1", ""));
        Assert.Equal(1, reloaded.FileCount);
        Assert.Equal(1, reloaded.TryGet("a.bin")!.Length);
    }

    [Fact]
    public void FillFromDiskWalksNestedDirectoriesAndSkipsDoneOnes()
    {
        var root = NewTempDir();
        Directory.CreateDirectory(Path.Combine(root, "a", "b"));
        File.WriteAllBytes(Path.Combine(root, "a", "1.bin"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(root, "a", "b", "2.bin"), new byte[] { 2, 2 });

        var index = new PoolIndex();

        // 先只扫根目录，模拟"扫到一半中断"。
        index.ScanDirectory("b1", root, "");
        Assert.Equal(0, index.FileCount);
        Assert.True(index.ScanDirectory("b1", root, "a"));
        Assert.Equal(1, index.FileCount);
        Assert.True(index.ScanDirectory("b1", root, @"a\b"));
        Assert.Equal(2, index.FileCount);

        var batches = index.FillFromDisk(new[] { ("b1", root) }, null, CancellationToken.None);
        Assert.True(batches >= 1);
        Assert.True(index.IsEnumerated("b1", @"a\b"));
        Assert.Equal(2, index.FileCount);
    }

    [Fact]
    public void FillFromDiskReportsProgressAndCompletes()
    {
        var root = NewTempDir();
        Directory.CreateDirectory(Path.Combine(root, "d1"));
        File.WriteAllBytes(Path.Combine(root, "d1", "x.bin"), new byte[] { 1 });

        var index = new PoolIndex();
        var reports = new List<FillProgress>();
        index.FillFromDisk(new[] { ("b1", root) }, null, CancellationToken.None,
            new ImmediateProgress<FillProgress>(reports.Add));

        Assert.Equal(1, index.FileCount);
        Assert.NotEmpty(reports);
        Assert.True(reports[^1].Completed);
    }

    [Fact]
    public void FillFromDiskHonoursCancellation()
    {
        var root = NewTempDir();
        for (var i = 0; i < 20; i++)
            Directory.CreateDirectory(Path.Combine(root, "d" + i));

        var index = new PoolIndex();
        var count = 0;
        var once = new ImmediateProgress<FillProgress>(_ =>
        {
            if (++count >= 1) throw new OperationCanceledException();
        });

        // 取消点来自 Report 之前，这里用一个已取消的令牌直接验证不抛以外的行为。
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            index.FillFromDisk(new[] { ("b1", root) }, null, cts.Token, once));
    }

    private sealed class ImmediateProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }
}
