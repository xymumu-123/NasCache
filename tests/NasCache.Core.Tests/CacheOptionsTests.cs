using NasCache.Core;
using Xunit;

namespace NasCache.Core.Tests;

public sealed class CacheOptionsTests
{
    [Fact]
    public void NormalizeBackendPath_KeepsDriveRoot()
    {
        var root = Path.GetPathRoot(Path.GetTempPath());

        Assert.False(string.IsNullOrWhiteSpace(root));
        Assert.Equal(root, CacheOptions.NormalizeBackendPath(root));
    }

    [Fact]
    public void NormalizeBackendPath_TrimsUncTrailingSlash()
    {
        Assert.Equal(@"\\NAS\Games", CacheOptions.NormalizeBackendPath(@"\\NAS\Games\"));
    }

    [Fact]
    public void NormalizeBackendPath_TrimsLocalDirectoryTrailingSlash()
    {
        var path = Path.Combine(Path.GetTempPath(), "nascache-backend");
        var expected = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        Assert.Equal(expected, CacheOptions.NormalizeBackendPath(path + Path.DirectorySeparatorChar));
    }
}
