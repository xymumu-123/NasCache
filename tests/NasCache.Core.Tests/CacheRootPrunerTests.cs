using NasCache.Core;
using Xunit;

namespace NasCache.Core.Tests;

public sealed class CacheRootPrunerTests : IDisposable
{
    private readonly string _root;
    private readonly string _cache;

    public CacheRootPrunerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nascache-prune-" + Guid.NewGuid().ToString("N")[..8]);
        _cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(_cache);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private void MakeCacheDirectory(string name, int files, int bytesEach = 1024)
    {
        var dir = Path.Combine(_cache, name);
        Directory.CreateDirectory(dir);
        for (var i = 0; i < files; i++)
            File.WriteAllBytes(Path.Combine(dir, $"f{i}.bin"), new byte[bytesEach]);
    }

    [Fact]
    public void PruneRemovesOnlyOrphanBackendDirectories()
    {
        MakeCacheDirectory("b1111111111111111", 2);
        MakeCacheDirectory("b2222222222222222", 3);
        MakeCacheDirectory("notes", 1);           // 不是后端 Id 形状，永远不碰

        var result = CacheRootPruner.Prune(_cache, new[] { "b1111111111111111" }, dryRun: false);

        Assert.Equal(1, result.RemovedCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(3L * 1024, result.FreedBytes);
        Assert.True(Directory.Exists(Path.Combine(_cache, "b1111111111111111")));
        Assert.False(Directory.Exists(Path.Combine(_cache, "b2222222222222222")));
        Assert.True(Directory.Exists(Path.Combine(_cache, "notes")));
    }

    [Fact]
    public void DryRunReportsWithoutDeleting()
    {
        MakeCacheDirectory("b2222222222222222", 2);

        var result = CacheRootPruner.Prune(_cache, new[] { "b1111111111111111" }, dryRun: true);

        Assert.True(result.DryRun);
        Assert.Single(result.Targets);
        Assert.Equal(0, result.RemovedCount);
        Assert.Equal(2L * 1024, result.TargetBytes);
        Assert.True(Directory.Exists(Path.Combine(_cache, "b2222222222222222")));
    }

    [Fact]
    public void EmptyBackendListAbortsInsteadOfWipingEverything()
    {
        MakeCacheDirectory("b1111111111111111", 1);
        MakeCacheDirectory("b2222222222222222", 1);

        var result = CacheRootPruner.Prune(_cache, Array.Empty<string>(), dryRun: false);

        Assert.NotNull(result.AbortReason);
        Assert.Equal(0, result.RemovedCount);
        Assert.True(Directory.Exists(Path.Combine(_cache, "b1111111111111111")));
        Assert.True(Directory.Exists(Path.Combine(_cache, "b2222222222222222")));
    }

    [Fact]
    public void CountOrphansIgnoresNonBackendDirectories()
    {
        MakeCacheDirectory("b1111111111111111", 1);
        MakeCacheDirectory("b2222222222222222", 1);
        MakeCacheDirectory("b3333333333333333", 1);
        MakeCacheDirectory("downloads", 1);

        Assert.Equal(2, CacheRootPruner.CountOrphans(_cache, new[] { "b1111111111111111" }));
        Assert.Equal(0, CacheRootPruner.CountOrphans(_cache, new[] { "b1111111111111111", "b2222222222222222", "b3333333333333333" }));
    }

    [Fact]
    public void MissingCacheRootIsNotAnError()
    {
        var result = CacheRootPruner.Prune(Path.Combine(_root, "nope"), new[] { "b1111111111111111" }, dryRun: false);

        Assert.NotNull(result.AbortReason);
        Assert.Empty(result.Targets);
        Assert.Equal(0, CacheRootPruner.CountOrphans(Path.Combine(_root, "nope"), new[] { "b1111111111111111" }));
    }

    [Fact]
    public void BackendIdShapeMatchesWhatPoolOptionsGenerates()
    {
        var id = PoolOptions.BackendIdFor(@"D:\Games");

        Assert.True(CacheRootPruner.LooksLikeBackendCacheDirectory(id));
        Assert.False(CacheRootPruner.LooksLikeBackendCacheDirectory("b1"));
        Assert.False(CacheRootPruner.LooksLikeBackendCacheDirectory("B1111111111111111"));
    }
}
