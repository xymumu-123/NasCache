namespace NasCache.Core;

/// <summary>
/// RAM 一级缓存池：同时承载小文件整文件（键前缀 f:）与大文件热块（键前缀 c:），
/// 共用一个容量上限并做全局 LRU 淘汰。所有条目记录所属文件路径，便于按文件整体失效。
/// </summary>
public sealed class RamCacheStore
{
    public const string FileKeyPrefix = "f:";
    public const string ChunkKeyPrefix = "c:";

    private sealed class Node
    {
        public string Key = "";
        public string OwnerPath = "";
        public FileStamp Stamp;
        public byte[] Data = Array.Empty<byte>();
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, LinkedListNode<Node>> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _byOwner = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<Node> _lru = new();
    private readonly long _limitBytes;
    private long _totalBytes;

    public RamCacheStore(long limitBytes)
    {
        _limitBytes = Math.Max(0, limitBytes);
    }

    public static string FileKey(string virtualPath) => FileKeyPrefix + virtualPath;

    public static string ChunkKey(string virtualPath, int chunkSize, int index) =>
        $"{ChunkKeyPrefix}{virtualPath}|{chunkSize}|{index}";

    public long TotalBytes
    {
        get { lock (_sync) return _totalBytes; }
    }

    public int Count
    {
        get { lock (_sync) return _map.Count; }
    }

    public long LimitBytes => _limitBytes;

    /// <summary>整文件条目占用。</summary>
    public (long Bytes, int Count) FileStats
    {
        get { lock (_sync) return SumLocked(FileKeyPrefix); }
    }

    /// <summary>热块条目占用。</summary>
    public (long Bytes, int Count) ChunkStats
    {
        get { lock (_sync) return SumLocked(ChunkKeyPrefix); }
    }

    public bool Contains(string key)
    {
        lock (_sync) return _map.ContainsKey(key);
    }

    public bool TryGet(string key, out FileStamp stamp, out byte[] data)
    {
        lock (_sync)
        {
            if (!_map.TryGetValue(key, out var node))
            {
                stamp = default;
                data = Array.Empty<byte>();
                return false;
            }

            _lru.Remove(node);
            _lru.AddFirst(node);
            stamp = node.Value.Stamp;
            data = node.Value.Data;
            return true;
        }
    }

    public void Put(string key, string ownerPath, FileStamp stamp, byte[] data)
    {
        if (_limitBytes <= 0 || data.Length <= 0 || data.Length > _limitBytes) return;

        lock (_sync)
        {
            if (_map.TryGetValue(key, out var existing)) RemoveNodeLocked(existing);

            while (_totalBytes + data.Length > _limitBytes && _lru.Last != null)
                RemoveNodeLocked(_lru.Last);

            var node = new LinkedListNode<Node>(new Node
            {
                Key = key,
                OwnerPath = ownerPath,
                Stamp = stamp,
                Data = data,
            });
            _lru.AddFirst(node);
            _map[key] = node;
            _totalBytes += data.Length;

            if (!_byOwner.TryGetValue(ownerPath, out var keys))
            {
                keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _byOwner[ownerPath] = keys;
            }
            keys.Add(key);
        }
    }

    public void Remove(string key)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var node)) RemoveNodeLocked(node);
        }
    }

    /// <summary>移除某个文件的所有内存条目（整文件与全部热块）。</summary>
    public void RemoveOwner(string virtualPath)
    {
        lock (_sync)
        {
            if (!_byOwner.TryGetValue(virtualPath, out var keys)) return;
            _byOwner.Remove(virtualPath);
            foreach (var key in keys)
            {
                if (_map.TryGetValue(key, out var node)) RemoveNodeLocked(node);
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _map.Clear();
            _byOwner.Clear();
            _lru.Clear();
            _totalBytes = 0;
        }
    }

    private void RemoveNodeLocked(LinkedListNode<Node> node)
    {
        _lru.Remove(node);
        _map.Remove(node.Value.Key);
        _totalBytes -= node.Value.Data.Length;

        if (_byOwner.TryGetValue(node.Value.OwnerPath, out var keys))
        {
            keys.Remove(node.Value.Key);
            if (keys.Count == 0) _byOwner.Remove(node.Value.OwnerPath);
        }
    }

    private (long Bytes, int Count) SumLocked(string prefix)
    {
        long bytes = 0;
        var count = 0;
        foreach (var node in _lru)
        {
            if (!node.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            bytes += node.Data.Length;
            count++;
        }
        return (bytes, count);
    }
}
