namespace NasCache.Core;

/// <summary>访问画像配置。0.4.0 中画像只做记录、展示与建议，不参与淘汰与预热。</summary>
public sealed class ProfileOptions
{
    /// <summary>画像总开关：关闭后不采集、不落盘；已有数据仍保留，可清空。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>全局文件记录上限。</summary>
    public int MaxFiles { get; set; } = 200_000;

    /// <summary>全局块记录上限。</summary>
    public int MaxBlocks { get; set; } = 500_000;

    /// <summary>单个文件保留的块记录上限（256KB 块约覆盖 16GB）。</summary>
    public int MaxBlocksPerFile { get; set; } = 65_536;

    /// <summary>单条记录保留的进程归属条数，超出并入 other。</summary>
    public int MaxProcessesPerRecord { get; set; } = 8;

    /// <summary>画像目录总大小上限（MB）。</summary>
    public int MaxTotalSizeMb { get; set; } = 512;

    /// <summary>无访问条目保留天数，0 表示不自动清理。</summary>
    public int RetentionDays { get; set; } = 90;

    /// <summary>块利用率与读取参数的滚动统计窗口（天）。</summary>
    public int StatsWindowDays { get; set; } = 7;

    /// <summary>热度衰减半衰期（天）。</summary>
    public double ActivityHalfLifeDays { get; set; } = 14;

    /// <summary>画像增量落盘间隔（秒）。</summary>
    public int FlushIntervalSeconds { get; set; } = 60;

    /// <summary>块利用率低于该值时考虑建议调小块大小。</summary>
    public double AdviseUtilizationThreshold { get; set; } = 0.30;

    /// <summary>给出建议所需的最少有效块样本数。</summary>
    public int AdviseMinBlocks { get; set; } = 100;

    /// <summary>给出建议所需的最少有效样本字节（MB）。</summary>
    public int AdviseMinBytesMb { get; set; } = 64;

    /// <summary>建议可选的块大小档位（KB）。</summary>
    public List<int> CandidateBlockSizesKb { get; set; } = new() { 64, 128, 256, 512, 1024 };

    /// <summary>保存的文件夹/进程目标（0.4.0 仅用于查看与预留下一步配置位）。</summary>
    public List<ProfileTarget> Targets { get; set; } = new();

    public void Normalize()
    {
        if (MaxFiles < 100) MaxFiles = 100;
        if (MaxBlocks < 100) MaxBlocks = 100;
        if (MaxBlocksPerFile < 1) MaxBlocksPerFile = 1;
        if (MaxProcessesPerRecord < 1) MaxProcessesPerRecord = 8;
        if (MaxTotalSizeMb < 16) MaxTotalSizeMb = 16;
        if (RetentionDays < 0) RetentionDays = 0;
        if (StatsWindowDays < 1) StatsWindowDays = 7;
        if (ActivityHalfLifeDays <= 0) ActivityHalfLifeDays = 14;
        if (FlushIntervalSeconds < 5) FlushIntervalSeconds = 60;
        if (AdviseUtilizationThreshold <= 0 || AdviseUtilizationThreshold >= 1) AdviseUtilizationThreshold = 0.30;
        if (AdviseMinBlocks < 1) AdviseMinBlocks = 100;
        if (AdviseMinBytesMb < 1) AdviseMinBytesMb = 64;

        CandidateBlockSizesKb ??= new List<int>();
        var cleaned = CandidateBlockSizesKb.Where(kb => kb > 0).Distinct().OrderBy(kb => kb).ToList();
        if (cleaned.Count == 0) cleaned = new List<int> { 64, 128, 256, 512, 1024 };
        CandidateBlockSizesKb = cleaned;

        Targets ??= new List<ProfileTarget>();
        Targets = Targets
            .Where(t => t != null && !string.IsNullOrWhiteSpace(t.Kind) && !string.IsNullOrWhiteSpace(t.Target))
            .ToList();
        foreach (var target in Targets)
        {
            target.Normalize();
        }
    }
}

/// <summary>画像目标：文件夹（虚拟盘内路径）或进程（exe 名）。0.4.0 只保存与查看。</summary>
public sealed class ProfileTarget
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "folder";
    public string Target { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>预留：将来该目标独立的块大小（KB）。为空表示跟随全局。</summary>
    public int? BlockSizeKb { get; set; }

    public bool IsProcess => string.Equals(Kind, "process", StringComparison.OrdinalIgnoreCase);

    public void Normalize()
    {
        Kind = IsProcess ? "process" : "folder";
        if (IsProcess)
        {
            Target = Target.Trim();
        }
        else
        {
            var text = Target.Replace('/', '\\').Trim();
            if (!text.StartsWith('\\')) text = "\\" + text;
            if (text.Length > 1) text = text.TrimEnd('\\');
            Target = text;
        }
        if (string.IsNullOrWhiteSpace(Name)) Name = Target;
    }
}

/// <summary>一条进程归属统计（挂在文件或块记录内，不单独重复存对象）。</summary>
public sealed class ProcAttribution
{
    public string ProcessName { get; set; } = "";
    public long OpenCount { get; set; }
    public long ReadOps { get; set; }
    public long ReadBytes { get; set; }
    public long LastReadSec { get; set; }
    public double Heat { get; set; }
    public long HeatUpdatedSec { get; set; }
    public long PendingHeat { get; set; }
}

/// <summary>文件级画像记录：每个池内相对路径一条。</summary>
public sealed class FileProfileRecord
{
    public int Id { get; set; }
    public string Path { get; set; } = "";
    public long Length { get; set; }
    public long LastWriteSec { get; set; }
    public long FirstReadSec { get; set; }
    public long LastReadSec { get; set; }
    public long OpenCount { get; set; }
    public long ReadOps { get; set; }
    public long ReadBytes { get; set; }
    public long[] Histogram { get; set; } = new long[ProfileHistogram.BucketCount];
    public long SequentialOps { get; set; }
    public long RandomOps { get; set; }
    public double Heat { get; set; }
    public long HeatUpdatedSec { get; set; }
    public long PendingHeat { get; set; }

    public Dictionary<string, ProcAttribution> Processes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // 以下为内存派生值，不落盘
    public int BlockCount { get; set; }
    public long BlockBytes { get; set; }
    public bool Dirty { get; set; }

    public double CurrentHeat(long nowSec, double halfLifeDays) =>
        ProfileHeat.Decayed(Heat, HeatUpdatedSec, nowSec, halfLifeDays) + PendingHeat;
}

/// <summary>块级画像记录：每个进入块缓存维度的热块一条。</summary>
public sealed class BlockProfileRecord
{
    /// <summary>仅用于从磁盘回放时关联文件，不参与落盘。</summary>
    public int FileId { get; set; }

    public FileProfileRecord File { get; set; } = null!;
    public int Index { get; set; }
    public long Offset { get; set; }
    public int BlockSizeBytes { get; set; }
    public long FirstReadSec { get; set; }
    public long LastReadSec { get; set; }
    public long ReadOps { get; set; }
    public long RequestedBytes { get; set; }
    public double Heat { get; set; }
    public long HeatUpdatedSec { get; set; }
    public long PendingHeat { get; set; }

    /// <summary>4KB 页位图：记录块内真正被读取覆盖的页。</summary>
    public byte[]? Pages { get; set; }

    public Dictionary<string, ProcAttribution> Processes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public long BlockLength => Math.Max(0, Math.Min(BlockSizeBytes, File.Length - Offset));
    public bool Dirty { get; set; }

    public long UsefulBytes
    {
        get
        {
            if (Pages == null || Pages.Length == 0) return 0;
            long pages = 0;
            foreach (var b in Pages)
            {
                byte v = b;
                while (v != 0)
                {
                    pages += v & 1;
                    v >>= 1;
                }
            }
            var bytes = pages * ProfileLimits.PageBytes;
            return Math.Min(bytes, BlockLength);
        }
    }

    public double Utilization
    {
        get
        {
            var length = BlockLength;
            return length <= 0 ? 0 : (double)UsefulBytes / length;
        }
    }

    public double CurrentHeat(long nowSec, double halfLifeDays) =>
        ProfileHeat.Decayed(Heat, HeatUpdatedSec, nowSec, halfLifeDays) + PendingHeat;
}

/// <summary>进程汇总记录：每进程一条轻量聚合，用于进程维度读取参数。</summary>
public sealed class ProcessSummaryRecord
{
    public string Name { get; set; } = "";
    public long FirstSec { get; set; }
    public long LastSec { get; set; }
    public long OpenCount { get; set; }
    public long ReadOps { get; set; }
    public long ReadBytes { get; set; }
    public long[] Histogram { get; set; } = new long[ProfileHistogram.BucketCount];
    public long SequentialOps { get; set; }
    public long RandomOps { get; set; }
    public long FileCount { get; set; }
    public long BlockCount { get; set; }
    public double Heat { get; set; }
    public long HeatUpdatedSec { get; set; }
    public long PendingHeat { get; set; }
    public bool Dirty { get; set; }
}

/// <summary>读取请求大小直方图：≤4K、4~16K、16~64K、64~256K、256K~1M、>1M。</summary>
public static class ProfileHistogram
{
    public const int BucketCount = 6;

    public static readonly long[] UpperBounds =
    {
        4 * 1024, 16 * 1024, 64 * 1024, 256 * 1024, 1024 * 1024, long.MaxValue,
    };

    public static int BucketOf(int bytes)
    {
        for (var i = 0; i < BucketCount; i++)
        {
            if (bytes <= UpperBounds[i]) return i;
        }
        return BucketCount - 1;
    }

    /// <summary>把直方图折算成一个代表性的常见请求大小（取累计到一半所在桶的上界）。</summary>
    public static long CommonRequestBytes(long[] histogram)
    {
        long total = 0;
        foreach (var count in histogram) total += count;
        if (total <= 0) return 0;

        long cumulative = 0;
        for (var i = 0; i < BucketCount; i++)
        {
            cumulative += histogram[i];
            if (cumulative * 2 >= total)
                return i == BucketCount - 1 ? 2 * 1024 * 1024L : UpperBounds[i];
        }
        return UpperBounds[BucketCount - 1];
    }

    public static void Add(long[] target, long[] source)
    {
        for (var i = 0; i < BucketCount; i++) target[i] += source[i];
    }
}

public static class ProfileLimits
{
    public const int PageBytes = 4096;

    public static long ToUnixSeconds(long utcTicks)
    {
        if (utcTicks <= 0) return 0;
        var seconds = (utcTicks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerSecond;
        return seconds < 0 ? 0 : seconds;
    }
}

public static class ProfileHeat
{
    private const double Ln2 = 0.6931471805599453;

    public static double Decayed(double heat, long updatedSec, long nowSec, double halfLifeDays)
    {
        if (heat <= 0 || updatedSec <= 0) return 0;
        if (halfLifeDays <= 0) halfLifeDays = 14;
        var elapsedSec = Math.Max(0, nowSec - updatedSec);
        var x = Ln2 * elapsedSec / (halfLifeDays * 86400d);
        if (x > 512) return 0;
        return heat * Math.Exp(-x);
    }

    public static void Settle(ref double heat, ref long updatedSec, ref long pending, long nowSec, double halfLifeDays)
    {
        heat = Decayed(heat, updatedSec, nowSec, halfLifeDays) + pending;
        updatedSec = nowSec;
        pending = 0;
    }
}
