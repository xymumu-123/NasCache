using System.Text.Json;

namespace NasCache.Core;

public enum CacheTier
{
    Ram = 0,
    Ssd = 1,
    Smb = 2,
    Bypass = 3,
}

/// <summary>无锁计数器，供 Dokan 多线程回调与后台预取共享。</summary>
public sealed class CacheStats
{
    private readonly long[] _ops = new long[4];
    private readonly long[] _bytes = new long[4];
    private long _smbReadBytes;
    private long _smbReadOps;
    private long _writes;
    private long _writeBytes;
    private long _invalidations;
    private long _evictions;
    private long _evictedBytes;
    private long _filesCached;
    private long _opens;
    private long _openHits;
    private long _writeFailures;

    public long SmbReadBytes => Interlocked.Read(ref _smbReadBytes);
    public long SmbReadOps => Interlocked.Read(ref _smbReadOps);
    public long WriteBytes => Interlocked.Read(ref _writeBytes);
    public long Writes => Interlocked.Read(ref _writes);
    public long Invalidations => Interlocked.Read(ref _invalidations);
    public long Evictions => Interlocked.Read(ref _evictions);
    public long EvictedBytes => Interlocked.Read(ref _evictedBytes);
    public long FilesCached => Interlocked.Read(ref _filesCached);
    public long Opens => Interlocked.Read(ref _opens);
    public long OpenHits => Interlocked.Read(ref _openHits);
    /// <summary>写入缓存盘失败的次数（空间不足、权限不足等）。</summary>
    public long WriteFailures => Interlocked.Read(ref _writeFailures);

    public long ReadOps => _ops.Sum();
    public long ReadBytes => _bytes.Sum();
    public long RamOps => Interlocked.Read(ref _ops[(int)CacheTier.Ram]);
    public long SsdOps => Interlocked.Read(ref _ops[(int)CacheTier.Ssd]);
    public long SmbOps => Interlocked.Read(ref _ops[(int)CacheTier.Smb]);
    public long BypassOps => Interlocked.Read(ref _ops[(int)CacheTier.Bypass]);
    public long RamBytes => Interlocked.Read(ref _bytes[(int)CacheTier.Ram]);
    public long SsdBytes => Interlocked.Read(ref _bytes[(int)CacheTier.Ssd]);
    public long SmbBytes => Interlocked.Read(ref _bytes[(int)CacheTier.Smb]);
    public long BypassBytes => Interlocked.Read(ref _bytes[(int)CacheTier.Bypass]);

    public void RecordRead(long bytes, CacheTier tier)
    {
        Interlocked.Increment(ref _ops[(int)tier]);
        if (bytes > 0) Interlocked.Add(ref _bytes[(int)tier], bytes);
        if (tier == CacheTier.Smb) Interlocked.Increment(ref _smbReadOps);
    }

    /// <summary>真正从后端读取的字节数（含预取读到的数据）。</summary>
    public void RecordSmbRead(long bytes)
    {
        if (bytes <= 0) return;
        Interlocked.Add(ref _smbReadBytes, bytes);
    }

    public void RecordWrite(long bytes)
    {
        Interlocked.Increment(ref _writes);
        if (bytes > 0) Interlocked.Add(ref _writeBytes, bytes);
    }

    public void RecordOpen(bool fromCache)
    {
        Interlocked.Increment(ref _opens);
        if (fromCache) Interlocked.Increment(ref _openHits);
    }

    public void RecordInvalidation() => Interlocked.Increment(ref _invalidations);

    public void RecordFileCached() => Interlocked.Increment(ref _filesCached);

    public void RecordWriteFailure() => Interlocked.Increment(ref _writeFailures);

    public void RecordEviction(long bytes) => RecordEviction(1, bytes);

    /// <summary>记录淘汰：<paramref name="count"/> 为被淘汰的对象个数（整文件 + 块）。</summary>
    public void RecordEviction(int count, long bytes)
    {
        if (count <= 0) return;
        Interlocked.Add(ref _evictions, count);
        if (bytes > 0) Interlocked.Add(ref _evictedBytes, bytes);
    }

    public CacheStatsSnapshot Snapshot(
        long cachedBytes, int cachedFiles,
        long chunkBytes, int chunkCount,
        long ramBytes,
        (long Bytes, int Count) ramFiles,
        (long Bytes, int Count) ramChunks)
    {
        var readOps = ReadOps;
        var cacheOps = RamOps + SsdOps;
        return new CacheStatsSnapshot
        {
            TimestampUtc = DateTime.UtcNow,
            ReadOps = readOps,
            ReadBytes = ReadBytes,
            RamReadOps = RamOps,
            RamReadBytes = RamBytes,
            SsdReadOps = SsdOps,
            SsdReadBytes = SsdBytes,
            SmbReadOps = SmbOps,
            SmbReadBytesServed = SmbBytes,
            BypassReadOps = BypassOps,
            BypassReadBytes = BypassBytes,
            NetworkReadBytes = SmbReadBytes,
            HitRate = readOps == 0 ? 0 : (double)cacheOps / readOps,
            OpenHitRate = Opens == 0 ? 0 : (double)OpenHits / Opens,
            Opens = Opens,
            OpenHits = OpenHits,
            FilesCached = FilesCached,
            Writes = Writes,
            WriteBytes = WriteBytes,
            Invalidations = Invalidations,
            Evictions = Evictions,
            EvictedBytes = EvictedBytes,
            WriteFailures = WriteFailures,
            CachedBytes = cachedBytes,
            CachedFiles = cachedFiles,
            ChunkCachedBytes = chunkBytes,
            ChunkCachedChunks = chunkCount,
            RamCachedBytes = ramBytes,
            RamCachedFiles = ramFiles.Count,
            RamFileBytes = ramFiles.Bytes,
            RamChunkBytes = ramChunks.Bytes,
            RamChunkChunks = ramChunks.Count,
        };
    }
}

public sealed class CacheStatsSnapshot
{
    public DateTime TimestampUtc { get; set; }
    public long ReadOps { get; set; }
    public long ReadBytes { get; set; }
    public long RamReadOps { get; set; }
    public long RamReadBytes { get; set; }
    public long SsdReadOps { get; set; }
    public long SsdReadBytes { get; set; }
    public long SmbReadOps { get; set; }
    public long SmbReadBytesServed { get; set; }
    public long BypassReadOps { get; set; }
    public long BypassReadBytes { get; set; }
    public long NetworkReadBytes { get; set; }
    public double HitRate { get; set; }
    public double OpenHitRate { get; set; }
    public long Opens { get; set; }
    public long OpenHits { get; set; }
    public long FilesCached { get; set; }
    public long Writes { get; set; }
    public long WriteBytes { get; set; }
    public long Invalidations { get; set; }
    public long Evictions { get; set; }
    public long EvictedBytes { get; set; }
    public long WriteFailures { get; set; }
    public long CachedBytes { get; set; }
    public int CachedFiles { get; set; }
    public long ChunkCachedBytes { get; set; }
    public int ChunkCachedChunks { get; set; }
    public long RamCachedBytes { get; set; }
    public int RamCachedFiles { get; set; }
    public long RamFileBytes { get; set; }
    public long RamChunkBytes { get; set; }
    public int RamChunkChunks { get; set; }

    public void Save(string path)
    {
        var json = JsonSerializer.Serialize(this, CacheOptions.JsonOptions);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    public static CacheStatsSnapshot? TryLoad(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<CacheStatsSnapshot>(File.ReadAllText(path), CacheOptions.JsonOptions)
                : null;
        }
        catch
        {
            return null;
        }
    }

    public string ToConsoleLine() =>
        $"命中率 {HitRate:P1}（打开 {OpenHitRate:P1}）| 读 {FormatSize(ReadBytes)} | 后端流量 {FormatSize(NetworkReadBytes)} | " +
        $"SSD 缓存 {FormatSize(CachedBytes)}/{CachedFiles} 个文件 | 块缓存 {FormatSize(ChunkCachedBytes)}/{ChunkCachedChunks} 块 | " +
        $"RAM {FormatSize(RamCachedBytes)}（整文件 {FormatSize(RamFileBytes)}/{RamCachedFiles}，热块 {FormatSize(RamChunkBytes)}/{RamChunkChunks}） | 淘汰 {Evictions}" +
        (WriteFailures > 0 ? $" | 缓存写入失败 {WriteFailures} 次" : string.Empty);

    public static string FormatSize(double bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        var value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.##}{units[unit]}";
    }
}
