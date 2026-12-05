using System.Text.Json;

namespace NasCache.Core;

/// <summary>
/// SSD 档缓存：以「整文件」为单位存于 objects 目录，LRU 淘汰。
/// 每个对象由 &lt;key&gt;.blob（数据）与 &lt;key&gt;.json（元数据）组成。
/// </summary>
public sealed class SsdCacheStore
{
    private readonly CacheOptions _options;
    private readonly CacheStats _stats;
    private readonly Log _log;
    private readonly object _sync = new();
    private readonly Dictionary<string, CacheEntry> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CacheEntry> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private long _totalBytes;

    public string ObjectsDirectory { get; }
    public string TempDirectory { get; }

    public long TotalBytes
    {
        get { lock (_sync) return _totalBytes; }
    }

    public int Count
    {
        get { lock (_sync) return _byKey.Count; }
    }

    public SsdCacheStore(CacheOptions options, CacheStats stats, Log log)
    {
        _options = options;
        _stats = stats;
        _log = log;
        ObjectsDirectory = Path.Combine(options.CacheDirectory, "objects");
        TempDirectory = Path.Combine(options.CacheDirectory, "temp");
    }

    public void Initialize()
    {
        Directory.CreateDirectory(ObjectsDirectory);
        Directory.CreateDirectory(TempDirectory);

        foreach (var leftover in SafeEnumerate(TempDirectory, "*.part"))
            TryDelete(leftover);

        var loaded = 0;
        var dropped = 0;
        foreach (var metaFile in SafeEnumerate(ObjectsDirectory, "*.json", SearchOption.AllDirectories))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<CacheEntry>(File.ReadAllText(metaFile), CacheOptions.JsonOptions);
                if (entry == null || string.IsNullOrEmpty(entry.Key) || string.IsNullOrEmpty(entry.VirtualPath))
                {
                    TryDelete(metaFile);
                    dropped++;
                    continue;
                }

                entry.BlobPath = BlobPathFor(entry.Key);
                if (!File.Exists(entry.BlobPath) || new FileInfo(entry.BlobPath).Length != entry.Length)
                {
                    TryDelete(metaFile);
                    TryDelete(entry.BlobPath);
                    dropped++;
                    continue;
                }

                if (entry.LastAccessUtcTicks <= 0) entry.LastAccessUtcTicks = entry.CachedUtcTicks;
                lock (_sync)
                {
                    _byKey[entry.Key] = entry;
                    _byPath[entry.VirtualPath] = entry;
                    _totalBytes += entry.Length;
                }
                loaded++;
            }
            catch (Exception ex)
            {
                _log.Warn($"读取缓存元数据失败，已删除：{metaFile}：{ex.Message}");
                TryDelete(metaFile);
                dropped++;
            }
        }

        _log.Info($"SSD 缓存索引加载完成：{loaded} 个对象，{CacheStatsSnapshot.FormatSize(TotalBytes)}；清理无效项 {dropped} 个");
        EvictToLimit();
    }

    public CacheEntry? Find(string virtualPath)
    {
        lock (_sync)
        {
            return _byPath.TryGetValue(virtualPath, out var entry) ? entry : null;
        }
    }

    public string BlobPathFor(string key) =>
        Path.Combine(ObjectsDirectory, key[..2], key + ".blob");

    private string MetaPathFor(string key) =>
        Path.Combine(ObjectsDirectory, key[..2], key + ".json");

    public string CreateTempPath(string key) =>
        Path.Combine(TempDirectory, key + "." + Guid.NewGuid().ToString("N")[..8] + ".part");

    /// <summary>把已下载完成的临时文件提交为正式缓存对象（替换同路径旧版本）。</summary>
    public CacheEntry Commit(string virtualPath, FileStamp stamp, string tempPath)
    {
        var key = CacheKeys.For(virtualPath);
        var blobPath = BlobPathFor(key);
        var blobDir = Path.GetDirectoryName(blobPath)!;
        Directory.CreateDirectory(blobDir);

        File.Move(tempPath, blobPath, overwrite: true);

        var entry = new CacheEntry
        {
            Key = key,
            VirtualPath = virtualPath,
            Length = stamp.Length,
            LastWriteUtcTicks = stamp.LastWriteUtcTicks,
            CachedUtcTicks = DateTime.UtcNow.Ticks,
            LastAccessUtcTicks = DateTime.UtcNow.Ticks,
            Hits = 1,
            BlobPath = blobPath,
        };

        CacheEntry? replaced = null;
        lock (_sync)
        {
            if (_byKey.TryGetValue(key, out replaced))
            {
                _byKey.Remove(key);
                if (_byPath.TryGetValue(replaced.VirtualPath, out var current) && ReferenceEquals(current, replaced))
                    _byPath.Remove(replaced.VirtualPath);
                _totalBytes -= replaced.Length;
            }

            _byKey[key] = entry;
            _byPath[entry.VirtualPath] = entry;
            _totalBytes += entry.Length;
        }

        if (replaced != null) TryDelete(MetaPathFor(replaced.Key));
        WriteMeta(entry);
        _log.Debug($"已缓存 {virtualPath}（{CacheStatsSnapshot.FormatSize(stamp.Length)}）");
        EvictToLimit();
        return entry;
    }

    public bool Remove(string virtualPath, string reason)
    {
        CacheEntry? entry;
        lock (_sync)
        {
            if (!_byPath.TryGetValue(virtualPath, out entry)) return false;
            RemoveLocked(entry);
        }

        TryDelete(entry.BlobPath);
        TryDelete(MetaPathFor(entry.Key));
        _stats.RecordInvalidation();
        _log.Debug($"缓存失效 {virtualPath}（{reason}）");
        return true;
    }

    private void RemoveLocked(CacheEntry entry)
    {
        entry.MarkEvicted();
        if (_byPath.TryGetValue(entry.VirtualPath, out var current) && ReferenceEquals(current, entry))
            _byPath.Remove(entry.VirtualPath);
        if (_byKey.TryGetValue(entry.Key, out var keyed) && ReferenceEquals(keyed, entry))
            _byKey.Remove(entry.Key);
        _totalBytes -= entry.Length;
        if (_totalBytes < 0) _totalBytes = 0;
    }

    /// <summary>按 LRU 淘汰到容量上限以内，返回淘汰数量。正在被读取的条目不会被淘汰。</summary>
    public int EvictToLimit(long? limitOverride = null)
    {
        var limit = limitOverride ?? _options.SsdCacheSizeBytes;
        if (limit == long.MaxValue) return 0;

        var evicted = 0;
        long evictedBytes = 0;
        lock (_sync)
        {
            while (_totalBytes > limit)
            {
                CacheEntry? victim = null;
                foreach (var candidate in _byKey.Values)
                {
                    if (candidate.OpenCount > 0) continue;
                    if (victim == null || candidate.LastAccessUtcTicks < victim.LastAccessUtcTicks) victim = candidate;
                }

                if (victim == null)
                {
                    _log.Warn($"SSD 缓存已超出上限（{CacheStatsSnapshot.FormatSize(_totalBytes)}），但所有条目均在使用中，暂停淘汰");
                    break;
                }

                RemoveLocked(victim);
                TryDelete(victim.BlobPath);
                TryDelete(MetaPathFor(victim.Key));
                evicted++;
                evictedBytes += victim.Length;
            }
        }

        if (evicted > 0)
        {
            _stats.RecordEviction(evictedBytes);
            _log.Info($"缓存容量达到上限，已淘汰 {evicted} 个文件，释放 {CacheStatsSnapshot.FormatSize(evictedBytes)}");
        }

        return evicted;
    }

    public void FlushDirty()
    {
        List<CacheEntry> dirty;
        lock (_sync)
        {
            dirty = _byKey.Values.Where(e => e.Dirty).ToList();
        }

        foreach (var entry in dirty)
        {
            WriteMeta(entry);
            entry.Dirty = false;
        }
    }

    private void WriteMeta(CacheEntry entry)
    {
        try
        {
            var metaPath = MetaPathFor(entry.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(metaPath)!);
            var tmp = metaPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(entry, CacheOptions.JsonOptions));
            File.Move(tmp, metaPath, overwrite: true);
        }
        catch (Exception ex)
        {
            _log.Warn($"写入缓存元数据失败 {entry.VirtualPath}：{ex.Message}");
        }
    }

    public void Purge()
    {
        List<CacheEntry> all;
        lock (_sync)
        {
            all = _byKey.Values.ToList();
            _byKey.Clear();
            _byPath.Clear();
            _totalBytes = 0;
        }

        foreach (var entry in all)
        {
            TryDelete(entry.BlobPath);
            TryDelete(MetaPathFor(entry.Key));
        }
    }

    public List<CacheEntry> SnapshotTop(int count) =>
        _byKey.Values.OrderByDescending(e => e.LastAccessUtcTicks).Take(count).ToList();

    private static IEnumerable<string> SafeEnumerate(string path, string pattern, SearchOption option = SearchOption.TopDirectoryOnly)
    {
        try
        {
            return Directory.EnumerateFiles(path, pattern, option).ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            _log.Debug($"删除文件失败 {path}：{ex.Message}");
        }
    }
}
