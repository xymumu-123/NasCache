using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NasCache.Core;

/// <summary>多路径聚合的放置策略。</summary>
public enum PlacementPolicy
{
    /// <summary>按后端顺序填充，前一个剩余空间不够了再用下一个。</summary>
    Sequential,

    /// <summary>选扣除预留后剩余空间最多的后端（按字节均衡，不按文件个数）。</summary>
    MostFree,
}

/// <summary>后端易失性分类，决定默认是否只读。</summary>
public enum BackendKind
{
    Local,
    Usb,
    Network,
}

/// <summary>池内的一个后端目录。</summary>
public sealed class BackendOptions
{
    public string Id { get; set; } = "";

    /// <summary>后端物理根目录，例如 D:\Pool 或 \\NAS\Games。</summary>
    public string Path { get; set; } = "";

    public string Alias { get; set; } = "";

    /// <summary>只读后端：只提供读，绝不接受写入，也不参与放置。</summary>
    public bool ReadOnly { get; set; }

    public BackendKind Kind { get; set; } = BackendKind.Local;

    /// <summary>用户确认过「易失性后端启用读写」的时间。为空表示未确认。</summary>
    public DateTime? RiskAcknowledgedUtc { get; set; }

    /// <summary>确认时记录的路径指纹，路径变了要重新确认。</summary>
    public string? RiskAcknowledgedPathHash { get; set; }

    [JsonIgnore]
    public bool IsVolatile => Kind is BackendKind.Usb or BackendKind.Network;

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Alias) ? Path : Alias;

    /// <summary>该后端是否已就易失性风险做过确认。</summary>
    [JsonIgnore]
    public bool RiskAcknowledged =>
        !IsVolatile || (!ReadOnly && RiskAcknowledgedUtc.HasValue &&
                        string.Equals(RiskAcknowledgedPathHash, PathFingerprint(Path), StringComparison.Ordinal));

    public static string PathFingerprint(string path)
    {
        var normalized = PathValidator.Normalize(path);
        return normalized.ToUpperInvariant();
    }

    public void AcknowledgeRisk(DateTime utcNow)
    {
        RiskAcknowledgedUtc = utcNow;
        RiskAcknowledgedPathHash = PathFingerprint(Path);
    }

    public BackendOptions Clone() => new()
    {
        Id = Id,
        Path = Path,
        Alias = Alias,
        ReadOnly = ReadOnly,
        Kind = Kind,
        RiskAcknowledgedUtc = RiskAcknowledgedUtc,
        RiskAcknowledgedPathHash = RiskAcknowledgedPathHash,
    };
}

/// <summary>一个池（= 一个虚拟盘）的完整配置。</summary>
public sealed class PoolOptions
{
    /// <summary>虚拟盘符。同时同步到 <see cref="Cache"/> 的 MountPoint。</summary>
    public string MountPoint { get; set; } = "X:";

    /// <summary>后端列表。顺序策略按此列表顺序填充。</summary>
    public List<BackendOptions> Backends { get; set; } = new();

    /// <summary>共用的缓存参数；其 CacheDirectory 即缓存根目录。</summary>
    public CacheOptions Cache { get; set; } = new();

    public PlacementPolicy Placement { get; set; } = PlacementPolicy.Sequential;

    /// <summary>每个后端预留的空间。为空时取 max(10GB, 1%)。</summary>
    public long? ReserveBytes { get; set; }

    /// <summary>索引与元数据目录。为空时取 %ProgramData%\NasCache\pool。</summary>
    public string MetadataRoot { get; set; } = "";

    public int ProbeIntervalMs { get; set; } = 1000;

    public int OfflineAfterMs { get; set; } = 3000;

    /// <summary>
    /// 单次探测允许的耗时上限。0 表示自动（取探测间隔，最少 1000ms）。
    /// 超过它还没返回，就当这一次探测失败，而不是一直等——SMB 主机不可达时
    /// <c>Directory.Exists</c> 能阻塞几分钟，等它返回等于放弃了离线检测。
    /// 取「间隔」而不是「若干倍间隔」，是为了让离线判定仍落在 OfflineAfterMs 附近
    /// （实测 1 秒间隔 / 3 秒阈值时，1.9 秒标超时、3 秒判离线）。
    /// </summary>
    public int ProbeTimeoutMs { get; set; }

    /// <summary>列举时跳过的目录名（如 $RECYCLE.BIN）。不承担安全职责。</summary>
    public List<string> Exclusions { get; set; } = new() { "$RECYCLE.BIN", "System Volume Information" };

    [JsonIgnore]
    public string CacheRoot => Cache.CacheDirectory;

    /// <summary>
    /// 单个后端的 SSD 上限。缓存按后端隔离（各自一个缓存子目录），
    /// 所以配置里的容量是「每个后端各自的上限」，不是所有后端加起来的总量。
    /// </summary>
    [JsonIgnore]
    public long SsdLimitPerBackend => Cache.SsdCacheSizeBytes;

    /// <summary>N 个后端合起来的 SSD 上限；配置为「不限」时原样返回 long.MaxValue。</summary>
    public long TotalSsdLimit(int backendCount) => ScaleLimit(Cache.SsdCacheSizeBytes, backendCount);

    /// <summary>N 个后端合起来的 RAM 上限（未启用 RAM 层时为 0）。</summary>
    public long TotalRamLimitBytes(int backendCount) =>
        !Cache.RamCacheEnabled ? 0 : ScaleLimit((long)Cache.RamCacheSizeMb * 1024 * 1024, backendCount);

    private static long ScaleLimit(long perBackend, int count)
    {
        if (perBackend == long.MaxValue || perBackend <= 0 || count <= 1) return perBackend;
        return perBackend > long.MaxValue / count ? long.MaxValue : perBackend * count;
    }

    public string BackendCacheDirectory(string backendId) =>
        Path.Combine(CacheRoot, backendId);

    /// <summary>为一个后端生成独立的缓存配置（共用缓存根、按后端分子目录）。</summary>
    public CacheOptions CreateBackendCacheOptions(BackendOptions backend)
    {
        var json = JsonSerializer.Serialize(Cache, CacheOptions.JsonOptions);
        var options = JsonSerializer.Deserialize<CacheOptions>(json, CacheOptions.JsonOptions) ?? new CacheOptions();
        options.MountPoint = MountPoint;
        options.BackendPath = backend.Path;
        options.CacheDirectory = BackendCacheDirectory(backend.Id);
        options.ReadOnly = backend.ReadOnly;
        options.Normalize();
        return options;
    }

    /// <summary>把 v0.2.x 的单后端配置迁移成单后端池。</summary>
    public static PoolOptions FromLegacy(CacheOptions legacy)
    {
        var pool = new PoolOptions
        {
            MountPoint = legacy.MountPoint,
            Cache = legacy,
            Placement = PlacementPolicy.Sequential,
        };
        if (!string.IsNullOrWhiteSpace(legacy.BackendPath))
        {
            pool.Backends.Add(new BackendOptions
            {
                Path = legacy.BackendPath,
                ReadOnly = legacy.ReadOnly,
                Kind = legacy.BackendPath.StartsWith(@"\\", StringComparison.Ordinal)
                    ? BackendKind.Network
                    : BackendKind.Local,
            });
        }
        pool.Normalize();
        return pool;
    }

    /// <summary>
    /// 由规范化路径派生的后端 Id：同一条路径永远同一个 Id，不同路径必然不同。
    /// 索引里的文件记录只带 Id，所以 Id 必须由路径决定——若按添加顺序编号，
    /// 移除一个后端后新路径会复用旧编号，把旧路径的索引记录继承过来。
    /// </summary>
    public static string BackendIdFor(string? path)
    {
        var normalized = PathValidator.Normalize(path).ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "b" + Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }

    public void Normalize()
    {
        Cache ??= new CacheOptions();
        MountPoint = CacheOptions.NormalizeMountPoint(MountPoint);
        Cache.MountPoint = MountPoint;
        Cache.Normalize();

        if (string.IsNullOrWhiteSpace(MetadataRoot))
        {
            MetadataRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "NasCache", "pool");
        }
        MetadataRoot = Path.GetFullPath(MetadataRoot);

        Backends ??= new List<BackendOptions>();

        // 重复路径会得到相同的 Id，后一个会覆盖前一个后端，所以只保留第一次出现的。
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Backends.RemoveAll(backend => !seenPaths.Add(PathValidator.Normalize(backend.Path)));

        foreach (var backend in Backends)
        {
            backend.Path = PathValidator.Normalize(backend.Path);
            backend.Id = BackendIdFor(backend.Path);
            if (string.IsNullOrWhiteSpace(backend.Alias)) backend.Alias = backend.Path;
        }

        Exclusions ??= new List<string>();
        if (ProbeIntervalMs < 200) ProbeIntervalMs = 200;
        if (OfflineAfterMs < ProbeIntervalMs) OfflineAfterMs = Math.Max(ProbeIntervalMs * 3, 1000);
        if (ProbeTimeoutMs <= 0) ProbeTimeoutMs = Math.Max(ProbeIntervalMs, 1000);
        if (ProbeTimeoutMs < ProbeIntervalMs) ProbeTimeoutMs = ProbeIntervalMs;
        if (ReserveBytes is < 0) ReserveBytes = 0;
    }

    public static PoolOptions Load(string path)
    {
        var json = File.ReadAllText(path);
        var options = JsonSerializer.Deserialize<PoolOptions>(json, CacheOptions.JsonOptions) ?? new PoolOptions();
        options.Normalize();
        return options;
    }

    public void Save(string path)
    {
        Normalize();
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, CacheOptions.JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }
}
