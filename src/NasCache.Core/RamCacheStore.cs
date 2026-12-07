namespace NasCache.Core;

/// <summary>RAM 档缓存：整文件字节数组，LRU 淘汰，仅用于小文件（高频重复读取）。</summary>
public sealed class RamCacheStore
{
    private sealed class Node
    {
        public string VirtualPath = "";
        public FileStamp Stamp;
        public byte[] Data = Array.Empty<byte>();
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, LinkedListNode<Node>> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<Node> _lru = new();
    private readonly long _limitBytes;
    private long _totalBytes;

    public RamCacheStore(long limitBytes)
    {
        _limitBytes = Math.Max(0, limitBytes);
    }

    public long TotalBytes
    {
        get { lock (_sync) return _totalBytes; }
    }

    public int Count
    {
        get { lock (_sync) return _map.Count; }
    }

    public long LimitBytes => _limitBytes;

    public bool Contains(string virtualPath)
    {
        lock (_sync) return _map.ContainsKey(virtualPath);
    }

    public bool TryGet(string virtualPath, out FileStamp stamp, out byte[] data)
    {
        lock (_sync)
        {
            if (!_map.TryGetValue(virtualPath, out var node))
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

    public void Put(string virtualPath, FileStamp stamp, byte[] data)
    {
        if (_limitBytes <= 0 || data.Length > _limitBytes) return;

        lock (_sync)
        {
            if (_map.TryGetValue(virtualPath, out var existing))
            {
                _lru.Remove(existing);
                _map.Remove(virtualPath);
                _totalBytes -= existing.Value.Data.Length;
            }

            while (_totalBytes + data.Length > _limitBytes && _lru.Last != null)
            {
                var last = _lru.Last;
                _lru.RemoveLast();
                _map.Remove(last.Value.VirtualPath);
                _totalBytes -= last.Value.Data.Length;
            }

            var node = new LinkedListNode<Node>(new Node { VirtualPath = virtualPath, Stamp = stamp, Data = data });
            _lru.AddFirst(node);
            _map[virtualPath] = node;
            _totalBytes += data.Length;
        }
    }

    public void Remove(string virtualPath)
    {
        lock (_sync)
        {
            if (!_map.TryGetValue(virtualPath, out var node)) return;
            _lru.Remove(node);
            _map.Remove(virtualPath);
            _totalBytes -= node.Value.Data.Length;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _map.Clear();
            _lru.Clear();
            _totalBytes = 0;
        }
    }
}
