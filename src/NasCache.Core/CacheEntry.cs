using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace NasCache.Core;

/// <summary>文件版本指纹：大小 + 最后写入时间，用于判断 SMB 上的文件是否已变化。</summary>
public readonly record struct FileStamp(long Length, long LastWriteUtcTicks)
{
    public static FileStamp FromFileInfo(FileInfo info) =>
        new(info.Length, info.LastWriteTimeUtc.Ticks);

    public override string ToString() => $"{Length}@{new DateTime(LastWriteUtcTicks, DateTimeKind.Utc):O}";
}

/// <summary>打开文件时顺带取得的元数据，避免 GetFileInformation 再次产生 SMB stat。</summary>
public readonly record struct FileMetadata(
    long Length,
    FileAttributes Attributes,
    DateTime CreationTimeUtc,
    DateTime LastAccessTimeUtc,
    DateTime LastWriteTimeUtc)
{
    public static FileMetadata FromFileInfo(FileInfo info) => new(
        info.Length,
        info.Attributes,
        info.CreationTimeUtc,
        info.LastAccessTimeUtc,
        info.LastWriteTimeUtc);
}

public static class CacheKeys
{
    public static string For(string virtualPath)
    {
        var normalized = virtualPath.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }
}

/// <summary>SSD 档缓存条目，元数据以 JSON 旁车文件持久化。</summary>
public sealed class CacheEntry
{
    public string Key { get; set; } = "";
    public string VirtualPath { get; set; } = "";
    public long Length { get; set; }
    public long LastWriteUtcTicks { get; set; }
    public long CachedUtcTicks { get; set; }
    public long LastAccessUtcTicks { get; set; }
    public long Hits { get; set; }

    [JsonIgnore] public string BlobPath { get; set; } = "";
    [JsonIgnore] public volatile bool Dirty;

    private int _openCount;
    private volatile bool _evicted;
    [JsonIgnore] public int OpenCount => Volatile.Read(ref _openCount);

    [JsonIgnore] public FileStamp Stamp => new(Length, LastWriteUtcTicks);

    public bool Matches(FileStamp stamp) =>
        Length == stamp.Length && LastWriteUtcTicks == stamp.LastWriteUtcTicks;

    public void Touch()
    {
        LastAccessUtcTicks = DateTime.UtcNow.Ticks;
        Hits++;
        Dirty = true;
    }

    /// <summary>引用计数 + 淘汰标记检查，防止句柄打开与 LRU 淘汰竞态导致读到已删除的对象。</summary>
    public bool TryPin()
    {
        Interlocked.Increment(ref _openCount);
        if (!_evicted) return true;
        Unpin();
        return false;
    }

    public void MarkEvicted() => _evicted = true;

    public void Unpin()
    {
        if (Interlocked.Decrement(ref _openCount) < 0) Interlocked.Exchange(ref _openCount, 0);
    }
}
