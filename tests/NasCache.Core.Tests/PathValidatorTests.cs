using NasCache.Core;
using Xunit;

namespace NasCache.Core.Tests;

public sealed class PathValidatorTests
{
    private const string Tool = @"D:\program\file";

    private static PoolOptions NewOptions(params string[] backends)
    {
        var options = new PoolOptions
        {
            MountPoint = "X:",
            Cache = new CacheOptions { CacheDirectory = @"C:\NasCacheCache" },
            MetadataRoot = @"C:\NasCacheMeta",
        };
        for (var i = 0; i < backends.Length; i++)
        {
            options.Backends.Add(new BackendOptions { Id = "b" + (i + 1), Path = backends[i] });
        }
        options.Normalize();
        return options;
    }

    [Fact]
    public void RejectsPathEqualToToolDirectory()
    {
        var result = PathValidator.ValidateBackend(Tool, NewOptions(), Tool);
        Assert.False(result.Ok);
        Assert.Contains("程序目录", result.Message);
    }

    [Fact]
    public void RejectsPathContainingToolDirectory()
    {
        var result = PathValidator.ValidateBackend(@"D:\program", NewOptions(), Tool);
        Assert.False(result.Ok);
    }

    [Fact]
    public void RejectsDriveRootThatContainsToolDirectory()
    {
        var result = PathValidator.ValidateBackend(@"D:\", NewOptions(), Tool);
        Assert.False(result.Ok);
        Assert.Contains("程序目录", result.Message);
    }

    [Fact]
    public void RejectsPathInsideToolDirectory()
    {
        var result = PathValidator.ValidateBackend(@"D:\program\file\sub", NewOptions(), Tool);
        Assert.False(result.Ok);
    }

    [Fact]
    public void AllowsSiblingDirectoryOnSameDrive()
    {
        Assert.True(PathValidator.ValidateBackend(@"D:\Games", NewOptions(), Tool).Ok);
    }

    [Fact]
    public void AllowsOtherDriveRoot()
    {
        Assert.True(PathValidator.ValidateBackend(@"E:\", NewOptions(), Tool).Ok);
    }

    [Fact]
    public void RejectsRelativePath()
    {
        var result = PathValidator.ValidateBackend("Games", NewOptions(), Tool);
        Assert.False(result.Ok);
    }

    [Fact]
    public void RejectsDuplicateBackend()
    {
        var result = PathValidator.ValidateBackend(@"D:\Pool", NewOptions(@"D:\Pool\"), Tool);
        Assert.False(result.Ok);
        Assert.Contains("已添加的后端", result.Message);
    }

    [Fact]
    public void RejectsNestedBackend()
    {
        var result = PathValidator.ValidateBackend(@"D:\Pool\Sub", NewOptions(@"D:\Pool"), Tool);
        Assert.False(result.Ok);
    }

    [Fact]
    public void RejectsPathInsideMountPoint()
    {
        var result = PathValidator.ValidateBackend(@"X:\Games", NewOptions(), Tool);
        Assert.False(result.Ok);
        Assert.Contains("递归", result.Message);
    }

    [Fact]
    public void RejectsPathOverlappingCacheDirectory()
    {
        var result = PathValidator.ValidateBackend(@"C:\", NewOptions(), @"D:\program\file");
        Assert.False(result.Ok);
    }

    [Fact]
    public void AllowsUncShare()
    {
        Assert.True(PathValidator.ValidateBackend(@"\\NAS\Games", NewOptions(), Tool).Ok);
    }

    [Fact]
    public void OverlapsHandlesUncAndDriveRoots()
    {
        Assert.True(PathValidator.Overlaps(@"D:\", @"D:\Games"));
        Assert.True(PathValidator.Overlaps(@"\\NAS\Games", @"\\NAS\Games\Sub"));
        Assert.False(PathValidator.Overlaps(@"D:\Games", @"D:\Games2"));
        Assert.False(PathValidator.Overlaps(@"\\NAS\Games", @"\\NAS\Media"));
    }

    [Fact]
    public void NormalizeKeepsDriveRootAndTrimsTrailingSlash()
    {
        Assert.Equal(@"D:\", PathValidator.Normalize("d:"));
        Assert.Equal(@"D:\", PathValidator.Normalize(@"D:\"));
        Assert.Equal(@"D:\Games", PathValidator.Normalize(@"D:\Games\"));
        Assert.Equal(@"\\NAS\Games", PathValidator.Normalize(@"\\NAS\Games\"));
    }
}
