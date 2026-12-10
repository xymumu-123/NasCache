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
}
