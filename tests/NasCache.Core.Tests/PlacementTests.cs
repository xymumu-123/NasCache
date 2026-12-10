using NasCache.Core;
using Xunit;

namespace NasCache.Core.Tests;

public sealed class PlacementTests
{
    private const long Gb = 1024L * 1024 * 1024;

    private static PoolOptions NewOptions(PlacementPolicy policy, long? reserve = null) =>
        new() { Placement = policy, ReserveBytes = reserve };

    [Fact]
    public void DefaultReserveIsTenGigabytesForSmallVolume()
    {
        Assert.Equal(10 * Gb, Placement.Reserve(100 * Gb, null));
    }

    [Fact]
    public void DefaultReserveUsesOnePercentForHugeVolume()
    {
        Assert.Equal((long)(2000 * Gb * 0.01d), Placement.Reserve(2000 * Gb, null));
    }

    [Fact]
    public void ExplicitReserveOverridesDefault()
    {
        Assert.Equal(2 * Gb, Placement.Reserve(2000 * Gb, 2 * Gb));
    }

    [Fact]
    public void SequentialPicksFirstUsableBackend()
    {
        var candidates = new[]
        {
            new BackendCandidate("a", false, true, 100 * Gb, 500 * Gb),
            new BackendCandidate("b", false, true, 100 * Gb, 500 * Gb),
        };

        var result = Placement.Choose(NewOptions(PlacementPolicy.Sequential), candidates);

        Assert.True(result.Ok);
        Assert.Equal(0, result.Index);
    }

    [Fact]
    public void SequentialSkipsBackendBelowReserve()
    {
        var candidates = new[]
        {
            new BackendCandidate("a", false, true, 5 * Gb, 500 * Gb),
            new BackendCandidate("b", false, true, 100 * Gb, 500 * Gb),
        };

        var result = Placement.Choose(NewOptions(PlacementPolicy.Sequential), candidates);

        Assert.True(result.Ok);
        Assert.Equal(1, result.Index);
    }

    [Fact]
    public void SequentialSkipsOfflineBackend()
    {
        var candidates = new[]
        {
            new BackendCandidate("a", false, false, 100 * Gb, 500 * Gb),
            new BackendCandidate("b", false, true, 100 * Gb, 500 * Gb),
        };

        var result = Placement.Choose(NewOptions(PlacementPolicy.Sequential), candidates);

        Assert.True(result.Ok);
        Assert.Equal(1, result.Index);
    }

    [Fact]
    public void ReadOnlyBackendIsNeverChosen()
    {
        var candidates = new[]
        {
            new BackendCandidate("a", true, true, 400 * Gb, 500 * Gb),
            new BackendCandidate("b", false, true, 100 * Gb, 500 * Gb),
        };

        var result = Placement.Choose(NewOptions(PlacementPolicy.Sequential), candidates);

        Assert.True(result.Ok);
        Assert.Equal(1, result.Index);
    }

    [Fact]
    public void AllReadOnlyReportsNoWritableBackend()
    {
        var candidates = new[] { new BackendCandidate("a", true, true, 400 * Gb, 500 * Gb) };

        var result = Placement.Choose(NewOptions(PlacementPolicy.Sequential), candidates);

        Assert.False(result.Ok);
        Assert.Equal(PlacementFailure.NoWritableBackend, result.Failure);
    }

    [Fact]
    public void AllOfflineReportsAllOffline()
    {
        var candidates = new[]
        {
            new BackendCandidate("a", false, false, 400 * Gb, 500 * Gb),
            new BackendCandidate("b", false, false, 400 * Gb, 500 * Gb),
        };

        var result = Placement.Choose(NewOptions(PlacementPolicy.Sequential), candidates);

        Assert.False(result.Ok);
        Assert.Equal(PlacementFailure.AllOffline, result.Failure);
    }

    [Fact]
    public void NoRoomReportsOutOfSpace()
    {
        var candidates = new[] { new BackendCandidate("a", false, true, 1 * Gb, 500 * Gb) };

        var result = Placement.Choose(NewOptions(PlacementPolicy.Sequential), candidates);

        Assert.False(result.Ok);
        Assert.Equal(PlacementFailure.OutOfSpace, result.Failure);
    }

    [Fact]
    public void MostFreePicksBackendWithMostHeadroom()
    {
        var candidates = new[]
        {
            new BackendCandidate("a", false, true, 100 * Gb, 500 * Gb),
            new BackendCandidate("b", false, true, 300 * Gb, 500 * Gb),
        };

        var result = Placement.Choose(NewOptions(PlacementPolicy.MostFree), candidates);

        Assert.True(result.Ok);
        Assert.Equal(1, result.Index);
    }

    [Fact]
    public void MostFreeBalancesByBytesNotByPercentage()
    {
        // a：剩余 100G/共 1000G（仅 10% 空闲）；b：剩余 80G/共 90G（89% 空闲）。
        // 按字节剩余选 a，按百分比剩余会选 b —— 我们只按字节。
        var candidates = new[]
        {
            new BackendCandidate("a", false, true, 100 * Gb, 1000 * Gb),
            new BackendCandidate("b", false, true, 80 * Gb, 90 * Gb),
        };

        var result = Placement.Choose(NewOptions(PlacementPolicy.MostFree), candidates);

        Assert.True(result.Ok);
        Assert.Equal(0, result.Index);
    }
}
