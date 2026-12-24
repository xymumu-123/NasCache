namespace NasCache.Core;

public enum ProfileDimension
{
    Overall,
    Folder,
    Process,
}

/// <summary>块利用率与请求参数汇总（按整体 / 文件夹 / 进程分别计算）。</summary>
public sealed class UtilizationStats
{
    public int SampleBlocks { get; set; }
    public long SampleBytes { get; set; }
    public long UsefulBytes { get; set; }
    public double WeightedUtilization => SampleBytes > 0 ? (double)UsefulBytes / SampleBytes : 0;
    public int[] UtilizationDistribution { get; set; } = new int[4]; // <25 / 25~50 / 50~80 / >=80
    public long[] RequestHistogram { get; set; } = new long[ProfileHistogram.BucketCount];
    public long RequestOps { get; set; }
    public long ReadBytes { get; set; }
    public long SequentialOps { get; set; }
    public long RandomOps { get; set; }

    public bool HasEnoughSamples(ProfileOptions options) =>
        SampleBlocks >= options.AdviseMinBlocks ||
        SampleBytes >= (long)options.AdviseMinBytesMb * 1024 * 1024;

    public double AverageRequestBytes
    {
        get
        {
            long total = 0, weighted = 0;
            for (var i = 0; i < ProfileHistogram.BucketCount; i++)
            {
                var count = RequestHistogram[i];
                total += count;
                weighted += count * RepresentativeBytes(i);
            }
            return total == 0 ? 0 : (double)weighted / total;
        }
    }

    internal static long RepresentativeBytes(int bucket) => bucket switch
    {
        0 => 4 * 1024,
        1 => 10 * 1024,
        2 => 32 * 1024,
        3 => 128 * 1024,
        4 => 512 * 1024,
        _ => 2 * 1024 * 1024,
    };
}

/// <summary>智能块大小建议（只建议，不自动修改）。</summary>
public sealed class BlockSizeAdvice
{
    public bool HasEnoughSamples { get; set; }
    public int CurrentBlockSizeKb { get; set; }
    public int? SuggestedBlockSizeKb { get; set; }
    public long CommonRequestBytes { get; set; }
    public double WeightedUtilization { get; set; }

    /// <summary>本次评估采用的「利用率偏低」阈值（来自画像选项），供界面画阈值刻度线。</summary>
    public double UtilizationThreshold { get; set; }
    public int SampleBlocks { get; set; }
    public long SampleBytes { get; set; }
    public string Message { get; set; } = "";
    public bool CanShrink => SuggestedBlockSizeKb.HasValue;
}

public sealed class ProfileFileRow
{
    public string Path { get; set; } = "";
    public long Length { get; set; }
    public double Heat { get; set; }
    public long OpenCount { get; set; }
    public long ReadOps { get; set; }
    public long ReadBytes { get; set; }
    public long LastReadSec { get; set; }
    public int BlockCount { get; set; }
    public double AvgUtilization { get; set; }
}

public sealed class ProfileBlockRow
{
    public int Index { get; set; }
    public long Offset { get; set; }
    public int BlockSizeBytes { get; set; }
    public double Heat { get; set; }
    public long ReadOps { get; set; }
    public long RequestedBytes { get; set; }
    public long UsefulBytes { get; set; }
    public double Utilization { get; set; }
    public long LastReadSec { get; set; }
}

public sealed class ProfileDimensionView
{
    public ProfileDimension Dimension { get; set; }
    public string Target { get; set; } = "";
    public int TotalFiles { get; set; }
    public int MatchingFiles { get; set; }
    public int MatchingBlocks { get; set; }
    public long OpenCount { get; set; }
    public long ReadOps { get; set; }
    public long ReadBytes { get; set; }
    public long LastReadSec { get; set; }
    public UtilizationStats Utilization { get; set; } = new();
    public BlockSizeAdvice Advice { get; set; } = new();
    public List<ProfileFileRow> TopFiles { get; set; } = new();
}

/// <summary>画像文件/块/进程列表项（供 GUI 选择）。</summary>
public sealed class ProfileFolderRow
{
    public string Path { get; set; } = "";
    public int Files { get; set; }
    public long ReadBytes { get; set; }
    public long ReadOps { get; set; }
}

public sealed class ProfileProcessRow
{
    public string Name { get; set; } = "";
    public long OpenCount { get; set; }
    public long ReadOps { get; set; }
    public long ReadBytes { get; set; }
    public long LastSec { get; set; }
    public long Files { get; set; }
    public long Blocks { get; set; }
    public double Heat { get; set; }
}

public sealed class ProfileOverview
{
    public int Files { get; set; }
    public int Blocks { get; set; }
    public int Processes { get; set; }
    public long FileBytes { get; set; }
    public long ReadOps { get; set; }
    public long ReadBytes { get; set; }
    public bool Enabled { get; set; }
}

public static class BlockSizeAdvisor
{
    public static UtilizationStats BuildUtilization(
        IEnumerable<BlockProfileRecord> blocks,
        long[] histogram,
        long requestOps,
        long readBytes,
        long sequentialOps,
        long randomOps)
    {
        var stats = new UtilizationStats
        {
            RequestOps = requestOps,
            ReadBytes = readBytes,
            SequentialOps = sequentialOps,
            RandomOps = randomOps,
        };
        for (var i = 0; i < ProfileHistogram.BucketCount; i++)
            stats.RequestHistogram[i] = i < histogram.Length ? histogram[i] : 0;

        foreach (var block in blocks)
        {
            var length = block.BlockLength;
            if (length <= 0 || block.ReadOps <= 0) continue;
            var useful = block.UsefulBytes;
            stats.SampleBlocks++;
            stats.SampleBytes += length;
            stats.UsefulBytes += useful;
            var ratio = (double)useful / length;
            var bin = ratio < 0.25 ? 0 : ratio < 0.50 ? 1 : ratio < 0.80 ? 2 : 3;
            stats.UtilizationDistribution[bin]++;
        }

        return stats;
    }

    public static BlockSizeAdvice Advise(UtilizationStats util, int currentBlockSizeKb, ProfileOptions options, IReadOnlyList<BlockProfileRecord>? sampleBlocks = null)
    {
        var currentKb = Math.Clamp(currentBlockSizeKb, 64, 8192);
        var advice = new BlockSizeAdvice
        {
            CurrentBlockSizeKb = currentKb,
            WeightedUtilization = util.WeightedUtilization,
            SampleBlocks = util.SampleBlocks,
            SampleBytes = util.SampleBytes,
            CommonRequestBytes = ProfileHistogram.CommonRequestBytes(util.RequestHistogram),
            UtilizationThreshold = options.AdviseUtilizationThreshold,
        };

        if (!util.HasEnoughSamples(options))
        {
            advice.HasEnoughSamples = false;
            advice.Message = $"样本不足（{util.SampleBlocks} 块 / {CacheStatsSnapshot.FormatSize(util.SampleBytes)}，需要至少 {options.AdviseMinBlocks} 块或 {options.AdviseMinBytesMb}MB），暂不给出建议";
            return advice;
        }

        advice.HasEnoughSamples = true;
        var utilRatio = util.WeightedUtilization;
        var threshold = options.AdviseUtilizationThreshold;
        var common = advice.CommonRequestBytes;
        var currentBytes = (long)currentKb * 1024;

        if (utilRatio < threshold && common > 0 && common * 4 < currentBytes)
        {
            var suggestedKb = PickSmallerBlockSize(sampleBlocks, options, currentKb);
            if (suggestedKb.HasValue)
            {
                advice.SuggestedBlockSizeKb = suggestedKb.Value;
                advice.Message = $"加权利用率 {utilRatio:P1}（低于 {threshold:P0}），常见请求 {CacheStatsSnapshot.FormatSize(common)} 远小于块大小；" +
                                 $"建议把块大小从 {currentKb} KB 调小到 {suggestedKb.Value} KB，同等缓存空间可容纳更多热块、减少无效填充。" +
                                 "（本版只建议，不自动修改）";
                return advice;
            }
        }

        if (utilRatio < threshold)
        {
            advice.Message = $"加权利用率 {utilRatio:P1}，但常见读取请求（{CacheStatsSnapshot.FormatSize(common)}）粒度不小，暂不建议调整块大小。";
        }
        else if (utilRatio < 0.60)
        {
            advice.Message = $"加权利用率 {utilRatio:P1}，略偏大，可继续观察。";
        }
        else if (utilRatio < 0.80)
        {
            advice.Message = $"加权利用率 {utilRatio:P1}，当前 {currentKb} KB 基本合适。";
        }
        else
        {
            advice.Message = $"加权利用率 {utilRatio:P1}，当前 {currentKb} KB 合适（本版不建议调大）。";
        }
        return advice;
    }

    private static int? PickSmallerBlockSize(IReadOnlyList<BlockProfileRecord>? sampleBlocks, ProfileOptions options, int currentKb)
    {
        var candidates = options.CandidateBlockSizesKb.Where(kb => kb > 0 && kb < currentKb).OrderBy(kb => kb).ToList();
        if (candidates.Count == 0) return null;

        long targetBytes;
        if (sampleBlocks is { Count: > 0 })
        {
            var useful = sampleBlocks.Where(b => b.ReadOps > 0 && b.BlockLength > 0)
                .Select(b => b.UsefulBytes).OrderBy(v => v).ToList();
            if (useful.Count == 0) return null;
            // 取有效覆盖字节的 P75，向上取整到允许档位
            var index = (int)Math.Ceiling(useful.Count * 0.75) - 1;
            targetBytes = useful[Math.Clamp(index, 0, useful.Count - 1)];
            if (targetBytes <= 0) targetBytes = ProfileLimits.PageBytes;
        }
        else
        {
            return null;
        }

        foreach (var kb in candidates)
        {
            if ((long)kb * 1024 >= targetBytes) return kb;
        }
        return candidates[^1];
    }

    public static string FormatTime(long unixSec)
    {
        if (unixSec <= 0) return "-";
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(unixSec).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        }
        catch (ArgumentOutOfRangeException)
        {
            return "-";
        }
    }
}
