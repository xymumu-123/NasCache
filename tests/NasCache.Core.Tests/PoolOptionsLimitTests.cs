using NasCache.Core;
using Xunit;

namespace NasCache.Core.Tests;

/// <summary>
/// 容量上限的口径：缓存按后端隔离，配置值是「每个后端」的上限。
/// 界面/CLI 的合计值必须由这里算出来，不能直接拿单后端上限当分母。
/// </summary>
public sealed class PoolOptionsLimitTests
{
    private static PoolOptions NewPool(double ssdGb, bool ramEnabled, int ramMb)
    {
        var pool = new PoolOptions
        {
            MountPoint = "X:",
            Cache = new CacheOptions
            {
                CacheDirectory = Path.Combine(Path.GetTempPath(), "nascache-limit"),
                SsdCacheSizeGb = ssdGb,
                RamCacheEnabled = ramEnabled,
                RamCacheSizeMb = ramMb,
            },
        };
        pool.Backends.Add(new BackendOptions { Path = @"D:\A" });
        pool.Backends.Add(new BackendOptions { Path = @"D:\B" });
        pool.Backends.Add(new BackendOptions { Path = @"D:\C" });
        pool.Normalize();
        return pool;
    }

    [Fact]
    public void SsadLimitIsPerBackendAndSumsForDisplay()
    {
        var pool = NewPool(5, ramEnabled: false, ramMb: 1024);
        var per = 5L * 1024 * 1024 * 1024;

        Assert.Equal(per, pool.SsdLimitPerBackend);
        Assert.Equal(per, pool.TotalSsdLimit(1));
        Assert.Equal(per * 3, pool.TotalSsdLimit(3));
        Assert.Equal(0, pool.TotalRamLimitBytes(3));
    }

    [Fact]
    public void RamLimitAlsoCountsPerBackend()
    {
        var pool = NewPool(5, ramEnabled: true, ramMb: 1024);

        Assert.Equal(3L * 1024 * 1024 * 1024, pool.TotalRamLimitBytes(3));
    }

    [Fact]
    public void UnlimitedSsdStaysUnlimited()
    {
        var pool = NewPool(0, ramEnabled: true, ramMb: 512);

        Assert.Equal(long.MaxValue, pool.SsdLimitPerBackend);
        Assert.Equal(long.MaxValue, pool.TotalSsdLimit(3));
    }

    [Fact]
    public void EachBackendGetsItsOwnCopyOfTheLimit()
    {
        var pool = NewPool(2, ramEnabled: true, ramMb: 256);

        foreach (var backend in pool.Backends)
        {
            var options = pool.CreateBackendCacheOptions(backend);
            Assert.Equal(pool.SsdLimitPerBackend, options.SsdCacheSizeBytes);
            Assert.Equal(256, options.RamCacheSizeMb);
            Assert.NotEqual(options.CacheDirectory, pool.CacheRoot);
            Assert.StartsWith(pool.CacheRoot, options.CacheDirectory, StringComparison.OrdinalIgnoreCase);
        }
    }
}
