using System.Text.Json;
using System.Text.Json.Serialization;

namespace NasCache.Core;

/// <summary>持久化配置。默认值对应「SMB/NAS 或本地 HDD 等慢速后端 + 本地 SSD 缓存」场景。</summary>
public sealed class CacheOptions
{
    /// <summary>虚拟盘符，例如 X: 或 X:\。</summary>
    public string MountPoint { get; set; } = "X:";

    /// <summary>原始数据来源，可以是 UNC 共享路径，也可以是本地 HDD/外接盘目录。</summary>
    public string BackendPath { get; set; } = @"\\NAS\Games";

    /// <summary>本地 SSD 缓存目录，必须位于本地磁盘。</summary>
    public string CacheDirectory { get; set; } = @"D:\NasCache";

    /// <summary>SSD 缓存容量上限（GB）。0 表示不限制。</summary>
    public double SsdCacheSizeGb { get; set; } = 5;

    public bool RamCacheEnabled { get; set; } = true;

    public int RamCacheSizeMb { get; set; } = 1024;

    /// <summary>
    /// 允许整文件缓存进入 RAM 的最大单文件尺寸。超过则只进 SSD，不进内存。
    /// 默认 16MB：比整文件缓存上限小，才能让「只进 SSD」这一档真实存在；
    /// 两者相等时中间档为空，改这个值不会有任何效果。
    /// </summary>
    public int RamMaxFileSizeMb { get; set; } = 16;

    /// <summary>
    /// 大文件的块在 SSD 中被命中多少次后提升进 RAM。0 表示热块不进入内存。
    /// 只统计 SSD 命中，顺序读与首次回源不会触发提升。
    /// </summary>
    public int RamChunkPromoteHits { get; set; } = 3;

    /// <summary>
    /// 整文件缓存的上限（MB）：超过这个大小的文件不做整文件缓存，改走大文件块缓存。
    /// 0 表示不限制（全部按整文件缓存处理）。
    /// 默认只对中小文件做整文件缓存：游戏的随机 IO 瓶颈集中在大量小文件上，
    /// 大文件基本是顺序读，整文件缓存既占空间又几乎不降低延迟。
    /// </summary>
    public double MaxCacheFileSizeMb { get; set; } = 64;

    /// <summary>打开文件时是否启动后台整文件预取（缓存未命中的主要填充分式）。</summary>
    public bool PrefetchOnOpen { get; set; } = true;

    /// <summary>填充/回退读取的块大小（KB），256~8192。</summary>
    public int BlockSizeKb { get; set; } = 1024;

    /// <summary>单个填充会话允许同时发起的后端读取数。</summary>
    public int BackendReadConcurrency { get; set; } = 4;

    /// <summary>是否在打开文件时校验后端文件是否变化。</summary>
    public bool ValidateOnOpen { get; set; } = true;

    /// <summary>校验结果复用秒数，降低启动期大量 stat 造成的后端元数据开销。</summary>
    public int ValidateTtlSeconds { get; set; } = 60;

    /// <summary>后端暂时不可达时，是否允许继续使用已有缓存。</summary>
    public bool ServeStaleWhenBackendUnavailable { get; set; } = true;

    /// <summary>只读模式：拒绝所有写入，全部走缓存读取。</summary>
    public bool ReadOnly { get; set; }

    public string LogLevel { get; set; } = "Info";

    public string? LogFile { get; set; }

    /// <summary>统计信息落盘/控制台刷新间隔秒数。</summary>
    public int StatsIntervalSeconds { get; set; } = 10;

    /// <summary>访问画像（0.4.0：统一采集、三维查看与块大小建议，不参与淘汰/预热）。</summary>
    public ProfileOptions Profile { get; set; } = new();

    [JsonIgnore]
    public long SsdCacheSizeBytes => SsdCacheSizeGb <= 0 ? long.MaxValue : (long)(SsdCacheSizeGb * 1024d * 1024d * 1024d);

    [JsonIgnore]
    public long RamCacheSizeBytes => Math.Max(0, RamCacheSizeMb) * 1024L * 1024L;

    [JsonIgnore]
    public long RamMaxFileSizeBytes => Math.Max(0, RamMaxFileSizeMb) * 1024L * 1024L;

    [JsonIgnore]
    public long MaxCacheFileSizeBytes => MaxCacheFileSizeMb <= 0 ? long.MaxValue : (long)(MaxCacheFileSizeMb * 1024d * 1024d);

    [JsonIgnore]
    public int BlockSizeBytes => Math.Clamp(BlockSizeKb, 64, 8192) * 1024;

    [JsonIgnore]
    public string EffectiveLogFile =>
        string.IsNullOrWhiteSpace(LogFile) ? Path.Combine(CacheDirectory, "logs", "nascache.log") : LogFile!;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static CacheOptions Load(string path)
    {
        var json = File.ReadAllText(path);
        var options = JsonSerializer.Deserialize<CacheOptions>(json, JsonOptions) ?? new CacheOptions();
        options.Normalize();
        return options;
    }

    public void Save(string path)
    {
        Normalize();
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }

    public void Normalize()
    {
        MountPoint = NormalizeMountPoint(MountPoint);
        BackendPath = NormalizeBackendPath(BackendPath);
        if (string.IsNullOrWhiteSpace(CacheDirectory)) CacheDirectory = Path.Combine(Path.GetTempPath(), "NasCache");
        CacheDirectory = Path.GetFullPath(CacheDirectory);
        if (SsdCacheSizeGb < 0) SsdCacheSizeGb = 0;
        if (RamCacheSizeMb < 0) RamCacheSizeMb = 0;
        if (RamMaxFileSizeMb < 0) RamMaxFileSizeMb = 0;
        if (RamChunkPromoteHits < 0) RamChunkPromoteHits = 0;
        if (BlockSizeKb <= 0) BlockSizeKb = 1024;
        if (BackendReadConcurrency <= 0) BackendReadConcurrency = 4;
        if (ValidateTtlSeconds < 0) ValidateTtlSeconds = 0;
        if (StatsIntervalSeconds < 1) StatsIntervalSeconds = 10;
        Profile ??= new ProfileOptions();
        Profile.Normalize();
    }

    public static string NormalizeMountPoint(string? mountPoint)
    {
        var mp = (mountPoint ?? "X:").Trim();
        if (mp.Length == 1) mp += ":";
        mp = mp.TrimEnd('\\', '/');
        return mp.Length >= 2 ? char.ToUpperInvariant(mp[0]) + mp[1..] : "X:";
    }

    public static string NormalizeBackendPath(string? backendPath)
    {
        var text = (backendPath ?? string.Empty).Trim();
        if (text.Length == 0) return string.Empty;

        if (text.StartsWith(@"\\", StringComparison.Ordinal))
            return text.TrimEnd('\\', '/');

        try
        {
            var full = Path.GetFullPath(text);
            var root = Path.GetPathRoot(full);
            return string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
                ? full
                : full.TrimEnd('\\', '/');
        }
        catch
        {
            return text.TrimEnd('\\', '/');
        }
    }
}
