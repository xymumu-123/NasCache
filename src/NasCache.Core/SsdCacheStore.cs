using System.Text.Json;

namespace NasCache.Core;

/// <summary>
/// SSD 档缓存：以「整文件」为单位存于 objects 目录，LRU 淘汰。
/// 每个对象由 &lt;key&gt;.blob（数据）与 &lt;key&gt;.json（元数据）组成。
/// </summary>
public sealed class SsdCacheStore
{
    private readonly CacheStats _stats;
    private readonly Log _log;
    private readonly object _sync = new();
    private readonly Dictionary<string, CacheEntry> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CacheEntry> _byPath = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>整文件 LRU 队列：头部最近访问，尾部最久未访问。与块缓存共用同一个上限，由 CacheEngine 统一淘汰。</summary>
    private readonly LinkedList<CacheEntry> _lru = new();
    private long _totalBytes;
    private int _writeFailureLogs;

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
        var loadedEntries = new List<CacheEntry>();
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
                loadedEntries.Add(entry);
                loaded++;
            }
            catch (Exception ex)
            {
                _log.Warn($"读取缓存元数据失败，已删除：{metaFile}：{ex.Message}");
                TryDelete(metaFile);
                dropped++;
            }
        }

        // 重启后按持久化的最后访问时间恢复队列顺序，越旧的越靠队尾。
        loadedEntries.Sort((a, b) => a.LastAccessUtcTicks.CompareTo(b.LastAccessUtcTicks));
        lock (_sync)
        {
            foreach (var entry in loadedEntries)
            {
                entry.AccessSeq = AccessClock.FromTimestamp(entry.LastAccessUtcTicks);
                var node = new LinkedListNode<CacheEntry>(entry);
                _lru.AddFirst(node);
                entry.LruNode = node;
            }
        }

        _log.Info($"SSD 缓存索引加载完成：{loaded} 个对象，{CacheStatsSnapshot.FormatSize(TotalBytes)}；清理无效项 {dropped} 个");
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
                RemoveLocked(replaced);
            }

            var now = DateTime.UtcNow.Ticks;
            entry.LastAccessUtcTicks = now;
            entry.AccessSeq = AccessClock.Next();
            _byKey[key] = entry;
            _byPath[entry.VirtualPath] = entry;
            _totalBytes += entry.Length;
            var node = new LinkedListNode<CacheEntry>(entry);
            _lru.AddFirst(node);
            entry.LruNode = node;
        }

        if (replaced != null) TryDelete(MetaPathFor(replaced.Key));
        WriteMeta(entry);
        _log.Debug($"已缓存 {virtualPath}（{CacheStatsSnapshot.FormatSize(stamp.Length)}）");
        return entry;
    }

    public List<CacheEntry> SnapshotEntries()
    {
        lock (_sync) return _byPath.Values.ToList();
    }

    public bool Remove(string virtualPath, string reason, long? expectedLength = null, long? expectedLastWriteUtcTicks = null)
    {
        CacheEntry? entry;
        lock (_sync)
        {
            if (!_byPath.TryGetValue(virtualPath, out entry)) return false;
            if (expectedLength.HasValue && entry.Length != expectedLength.Value) return false;
            if (expectedLastWriteUtcTicks.HasValue && entry.LastWriteUtcTicks != expectedLastWriteUtcTicks.Value) return false;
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
        if (entry.LruNode != null)
        {
            if (entry.LruNode.List == _lru) _lru.Remove(entry.LruNode);
            entry.LruNode = null;
        }
        _totalBytes -= entry.Length;
        if (_totalBytes < 0) _totalBytes = 0;
    }

    /// <summary>
    /// 刷新条目的最近访问时间并移到队首。
    /// <paramref name="countHit"/> 只在「打开命中」时累计 Hits，读取内容不改变 RAM 提升阈值。
    /// </summary>
    internal void Touch(CacheEntry entry, bool countHit)
    {
        lock (_sync)
        {
            if (!_byKey.TryGetValue(entry.Key, out var current) || !ReferenceEquals(current, entry)) return;
            entry.LastAccessUtcTicks = DateTime.UtcNow.Ticks;
            entry.AccessSeq = AccessClock.Next();
            if (countHit) entry.Hits++;
            entry.Dirty = true;
            if (entry.LruNode != null && entry.LruNode.List == _lru)
            {
                _lru.Remove(entry.LruNode);
                _lru.AddFirst(entry.LruNode);
            }
        }
    }

    /// <summary>队列中可被淘汰的最旧整文件（跳过正在被读取的条目），没有则返回 null。</summary>
    internal long? OldestEvictableSeq
    {
        get
        {
            lock (_sync)
            {
                for (var node = _lru.Last; node != null; node = node.Previous)
                {
                    if (node.Value.OpenCount == 0) return node.Value.AccessSeq;
                }
                return null;
            }
        }
    }

    /// <summary>淘汰队列尾部最久未访问且未被打开的整文件。返回 false 表示没有可淘汰项。</summary>
    internal bool TryEvictOldest(out long evictedBytes)
    {
        evictedBytes = 0;
        CacheEntry? victim = null;
        lock (_sync)
        {
            for (var node = _lru.Last; node != null; node = node.Previous)
            {
                if (node.Value.OpenCount > 0) continue;
                victim = node.Value;
                break;
            }

            if (victim == null) return false;
            RemoveLocked(victim);
            evictedBytes = victim.Length;
        }

        TryDelete(victim.BlobPath);
        TryDelete(MetaPathFor(victim.Key));
        return true;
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
            _stats.RecordWriteFailure();
            var count = Interlocked.Increment(ref _writeFailureLogs);
            if (count == 1 || count % 100 == 0)
                _log.Warn($"写入缓存元数据失败 {entry.VirtualPath}（累计 {_stats.WriteFailures} 次，请检查缓存盘空间）：{ex.Message}");
            else
                _log.Debug($"写入缓存元数据失败 {entry.VirtualPath}：{ex.Message}");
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
            _lru.Clear();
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
