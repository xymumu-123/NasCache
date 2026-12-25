using System.Buffers;
using System.Text.Json;
using System.Threading.Channels;

namespace NasCache.Core;

/// <summary>块缓存的命中层级。</summary>
public enum ChunkReadResult
{
    /// <summary>未命中，需要回源。</summary>
    Miss = 0,

    /// <summary>从 SSD 块缓存命中。</summary>
    Ssd = 1,

    /// <summary>从 RAM 热块命中。</summary>
    Ram = 2,
}

/// <summary>块缓存中某个大文件的状态快照。</summary>
public readonly record struct ChunkFileInfo(long Length, long LastWriteUtcTicks, int ChunkCount);

/// <summary>
/// 大文件的块级缓存：只缓存被反复随机访问的块，块级 LRU 淘汰，不做整文件预取。
/// 顺序读不会进入缓存——顺序读靠网络带宽本身就够用，缓存反而挤占 SSD。
/// 目录结构：chunks/&lt;key前2&gt;/&lt;key&gt;.json（文件版本信息）与
/// chunks/&lt;key前2&gt;/&lt;key&gt;/&lt;块号&gt;.bin（块数据）。
/// </summary>
public sealed class ChunkCacheStore : IDisposable
{
    private sealed class ChunkRecord
    {
        public int Length;
        public long LastAccessUtcTicks;
        public long AccessSeq;
        public int Hits;
        public FileSet? Set;
        public int Index;
        public LinkedListNode<ChunkRecord>? Node;
    }

    private sealed class FileSet
    {
        public string Key = "";
        public string VirtualPath = "";
        public string Directory = "";
        public long Length;
        public long LastWriteUtcTicks;
        public int ChunkSize;
        public long Bytes;
        public byte[]? Touched;
        public readonly Dictionary<int, ChunkRecord> Chunks = new();
    }

    private sealed class FileSetMeta
    {
        public string VirtualPath { get; set; } = "";
        public long Length { get; set; }
        public long LastWriteUtcTicks { get; set; }
        public int ChunkSize { get; set; }
    }

    private readonly record struct ChunkWrite(string PendingKey, string VirtualPath, string Key, int Index, byte[] Data, int Length);

    private readonly object _sync = new();
    private readonly Dictionary<string, FileSet> _sets = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>块级 LRU 队列：头部最近访问，尾部最久未访问。与整文件共用同一个上限，由 CacheEngine 统一淘汰。</summary>
    private readonly LinkedList<ChunkRecord> _lru = new();
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _cancelledWrites = new(StringComparer.OrdinalIgnoreCase);
    private int _writeFailureLogs;
    private readonly HashSet<string> _promoting = new(StringComparer.OrdinalIgnoreCase);
    private readonly CacheOptions _options;
    private readonly CacheStats _stats;
    private readonly Log _log;
    private readonly RamCacheStore? _ram;
    private readonly Channel<ChunkWrite> _writes;
    private readonly Task _writer;

    private long _totalBytes;
    private int _chunkCount;
    private volatile bool _disposed;

    public string ChunksDirectory { get; }
    public string TempDirectory { get; }

    /// <summary>块落盘后的通知，宿主据此重新核算 SSD 容量。</summary>
    public Action? OnCommitted;

    public ChunkCacheStore(CacheOptions options, CacheStats stats, Log log, RamCacheStore? ram)
    {
        _options = options;
        _stats = stats;
        _log = log;
        _ram = ram;
        ChunksDirectory = Path.Combine(options.CacheDirectory, "chunks");
        TempDirectory = Path.Combine(options.CacheDirectory, "temp");
        _writes = Channel.CreateBounded<ChunkWrite>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        _writer = Task.Run(WriteLoopAsync);
    }

    public long TotalBytes
    {
        get { lock (_sync) return _totalBytes; }
    }

    public int ChunkCount
    {
        get { lock (_sync) return _chunkCount; }
    }

    public int FileCount
    {
        get { lock (_sync) return _sets.Count; }
    }

    private int ChunkSize => _options.BlockSizeBytes;

    public void Initialize()
    {
        Directory.CreateDirectory(ChunksDirectory);
        Directory.CreateDirectory(TempDirectory);

        foreach (var leftover in SafeEnumerate(TempDirectory, "*.part"))
            TryDelete(leftover);

        var loadedSets = 0;
        var loadedChunks = 0;
        foreach (var metaPath in SafeEnumerate(ChunksDirectory, "*.json", SearchOption.AllDirectories))
        {
            try
            {
                var meta = JsonSerializer.Deserialize<FileSetMeta>(File.ReadAllText(metaPath), CacheOptions.JsonOptions);
                var key = Path.GetFileNameWithoutExtension(metaPath);
                if (meta == null || string.IsNullOrWhiteSpace(meta.VirtualPath) || key.Length < 2)
                {
                    TryDelete(metaPath);
                    continue;
                }

                var dir = Path.Combine(Path.GetDirectoryName(metaPath)!, key);
                if (meta.ChunkSize != ChunkSize || !Directory.Exists(dir))
                {
                    TryDelete(metaPath);
                    TryDeleteDirectory(dir);
                    continue;
                }

                var set = new FileSet
                {
                    Key = key,
                    VirtualPath = meta.VirtualPath,
                    Directory = dir,
                    Length = meta.Length,
                    LastWriteUtcTicks = meta.LastWriteUtcTicks,
                    ChunkSize = meta.ChunkSize,
                };

                foreach (var file in SafeEnumerate(dir, "*.bin"))
                {
                    if (!int.TryParse(Path.GetFileNameWithoutExtension(file), out var index) || index < 0)
                    {
                        TryDelete(file);
                        continue;
                    }

                    var length = (int)new FileInfo(file).Length;
                    if (length <= 0)
                    {
                        TryDelete(file);
                        continue;
                    }

                    set.Chunks[index] = new ChunkRecord
                    {
                        Length = length,
                        // 重启后没有访问时间，用块文件的写入时间作为 LRU 起点
                        LastAccessUtcTicks = File.GetLastWriteTimeUtc(file).Ticks,
                    };
                    set.Bytes += length;
                    loadedChunks++;
                }

                if (set.Chunks.Count == 0)
                {
                    TryDelete(metaPath);
                    TryDeleteDirectory(dir);
                    continue;
                }

                lock (_sync)
                {
                    _sets[set.VirtualPath] = set;
                    _totalBytes += set.Bytes;
                    _chunkCount += set.Chunks.Count;
                }
                loadedSets++;
            }
            catch (Exception ex)
            {
                _log.Warn($"读取块缓存元数据失败，已删除：{metaPath}：{ex.Message}");
                TryDelete(metaPath);
            }
        }

        // 重启后按块文件的写入时间恢复队列顺序，越旧的越靠队尾。
        var ordered = new List<(ChunkRecord Record, FileSet Set, int Index)>();
        lock (_sync)
        {
            foreach (var set in _sets.Values)
            foreach (var pair in set.Chunks)
                ordered.Add((pair.Value, set, pair.Key));

            ordered.Sort((a, b) => a.Record.LastAccessUtcTicks.CompareTo(b.Record.LastAccessUtcTicks));
            foreach (var item in ordered)
            {
                item.Record.Set = item.Set;
                item.Record.Index = item.Index;
                item.Record.AccessSeq = AccessClock.FromTimestamp(item.Record.LastAccessUtcTicks);
                var node = new LinkedListNode<ChunkRecord>(item.Record);
                _lru.AddFirst(node);
                item.Record.Node = node;
            }
        }

        _log.Info($"块缓存索引加载完成：{loadedSets} 个文件 / {loadedChunks} 块，{CacheStatsSnapshot.FormatSize(TotalBytes)}");
    }

    /// <summary>导出当前块缓存集合快照（含每个集合已缓存块的索引与字节长度），供差量缓存切换做保留判断。</summary>
    public List<CachedChunkSetSnapshot> SnapshotSets()
    {
        lock (_sync)
        {
            var list = new List<CachedChunkSetSnapshot>(_sets.Count);
            foreach (var set in _sets.Values)
            {
                var pairs = new List<KeyValuePair<int, int>>(set.Chunks.Count);
                foreach (var pair in set.Chunks) pairs.Add(new KeyValuePair<int, int>(pair.Key, pair.Value.Length));
                list.Add(new CachedChunkSetSnapshot(set.VirtualPath, set.Length, set.LastWriteUtcTicks, set.ChunkSize, pairs));
            }
            return list;
        }
    }

    /// <summary>
    /// 差量保留指定块：删除不在 <paramref name="keepIndices"/> 内的块（含对应 RAM 热块与 Touched 标记），
    /// 若集合被清空或块大小与当前配置不一致，则连同索引与目录一并移除。返回实际移除的块数与字节数。
    /// </summary>
    public (int RemovedChunks, long RemovedBytes) PruneExcept(string virtualPath, ISet<int> keepIndices)
    {
        List<string> filesToDelete = new();
        List<string> ramKeysToRemove = new();
        string? metaPath = null, dirPath = null;
        var removedCount = 0;
        long removedBytes = 0;

        lock (_sync)
        {
            if (!_sets.TryGetValue(virtualPath, out var set)) return (0, 0);
            if (set.ChunkSize != ChunkSize)
            {
                removedCount = set.Chunks.Count;
                removedBytes = set.Bytes;
                foreach (var chunk in set.Chunks.Values)
                    ramKeysToRemove.Add(RamCacheStore.ChunkKey(virtualPath, ChunkSize, chunk.Index));
                RemoveSetLocked(set);
                metaPath = Path.Combine(ChunksDirectory, set.Key[..2], set.Key + ".json");
                dirPath = set.Directory;
            }
            else
            {
                foreach (var pair in set.Chunks.ToList())
                {
                    if (keepIndices.Contains(pair.Key)) continue;
                    var chunk = pair.Value;
                    set.Chunks.Remove(pair.Key);
                    UnlinkChunk(chunk);
                    chunk.Set = null;
                    set.Bytes -= chunk.Length;
                    _totalBytes -= chunk.Length;
                    _chunkCount--;
                    removedCount++;
                    removedBytes += chunk.Length;
                    filesToDelete.Add(Path.Combine(set.Directory, pair.Key + ".bin"));
                    ramKeysToRemove.Add(RamCacheStore.ChunkKey(virtualPath, ChunkSize, pair.Key));
                    if (_pending.Contains(set.Key + ":" + pair.Key))
                        _cancelledWrites.Add(set.Key + ":" + pair.Key);
                    if (set.Touched != null)
                    {
                        var slot = pair.Key >> 3;
                        if (slot < set.Touched.Length) set.Touched[slot] &= (byte)~(1 << (pair.Key & 7));
                    }
                }

                if (_totalBytes < 0) _totalBytes = 0;
                if (_chunkCount < 0) _chunkCount = 0;
                if (set.Bytes < 0) set.Bytes = 0;

                if (set.Chunks.Count == 0)
                {
                    RemoveSetLocked(set);
                    metaPath = Path.Combine(ChunksDirectory, set.Key[..2], set.Key + ".json");
                    dirPath = set.Directory;
                }
            }
        }

        foreach (var path in filesToDelete) TryDelete(path);
        foreach (var key in ramKeysToRemove) _ram?.Remove(key);
        if (metaPath != null)
        {
            TryDelete(metaPath);
            if (dirPath != null) TryDeleteDirectory(dirPath);
        }

        return (removedCount, removedBytes);
    }

    /// <summary>查询某个文件的块缓存状态；块大小与当前配置不一致时视为无效。</summary>
    public ChunkFileInfo? Find(string virtualPath)
    {
        lock (_sync)
        {
            if (!_sets.TryGetValue(virtualPath, out var set)) return null;
            if (set.ChunkSize != ChunkSize) return null;
            return new ChunkFileInfo(set.Length, set.LastWriteUtcTicks, set.Chunks.Count);
        }
    }

    /// <summary>该块当前是否已在块缓存或待落盘队列/ RAM 热块中。</summary>
    public bool HasChunk(string virtualPath, int index)
    {
        if (index < 0) return false;
        lock (_sync)
        {
            if (!_sets.TryGetValue(virtualPath, out var set)) return false;
            if (set.ChunkSize != ChunkSize) return false;
            if (set.Chunks.ContainsKey(index)) return true;
            if (_pending.Contains(set.Key + ":" + index)) return true;
        }
        return _ram != null && _ram.Contains(RamCacheStore.ChunkKey(virtualPath, ChunkSize, index));
    }

    /// <summary>
    /// 记录某个块被非顺序访问过；返回 true 表示这块之前已经被非顺序访问过（值得缓存）。
    /// 记录放在存储层，保证同一个文件被多个句柄打开时也能识别出重复随机访问。
    /// </summary>
    public bool MarkTouched(string virtualPath, int index)
    {
        lock (_sync)
        {
            if (!_sets.TryGetValue(virtualPath, out var set)) return false;
            if (set.ChunkSize != ChunkSize || index < 0) return false;

            var chunkCount = (int)((set.Length + set.ChunkSize - 1) / set.ChunkSize);
            if (index >= chunkCount) return false;

            var bytes = (chunkCount + 7) / 8;
            if (set.Touched == null || set.Touched.Length < bytes) set.Touched = new byte[bytes];

            var slot = index >> 3;
            var mask = 1 << (index & 7);
            if ((set.Touched[slot] & mask) != 0) return true;

            set.Touched[slot] |= (byte)mask;
            return false;
        }
    }

    /// <summary>
    /// 读取一个块：先查 RAM 热块，再查 SSD 块缓存。未命中返回 Miss（调用方回源）。
    /// SSD 命中会累计该块的热度，达到阈值后异步提升到 RAM。
    /// </summary>
    public ChunkReadResult TryRead(string virtualPath, int index, Span<byte> destination, int offsetInChunk)
    {
        var ramKey = RamCacheStore.ChunkKey(virtualPath, ChunkSize, index);
        if (_ram != null && _ram.TryGet(ramKey, out _, out var cached) &&
            offsetInChunk >= 0 && offsetInChunk < cached.Length)
        {
            var copy = Math.Min(destination.Length, cached.Length - offsetInChunk);
            cached.AsSpan(offsetInChunk, copy).CopyTo(destination[..copy]);
            if (copy < destination.Length) destination[copy..].Clear();
            // 从 RAM 命中同样算这个块最近被读过，避免它因为 SSD 侧时间陈旧而被提前淘汰。
            TouchRecord(virtualPath, index, countHit: false);
            return ChunkReadResult.Ram;
        }

        string path;
        int length;
        int hits;
        lock (_sync)
        {
            if (!_sets.TryGetValue(virtualPath, out var set)) return ChunkReadResult.Miss;
            if (set.ChunkSize != ChunkSize) return ChunkReadResult.Miss;
            if (!set.Chunks.TryGetValue(index, out var chunk)) return ChunkReadResult.Miss;

            chunk.LastAccessUtcTicks = DateTime.UtcNow.Ticks;
            chunk.AccessSeq = AccessClock.Next();
            chunk.Hits++;
            MoveToFront(chunk);
            hits = chunk.Hits;
            path = Path.Combine(set.Directory, index + ".bin");
            length = chunk.Length;
        }

        if (offsetInChunk < 0 || offsetInChunk >= length) return ChunkReadResult.Miss;

        var want = Math.Min(destination.Length, length - offsetInChunk);
        int read;
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
            read = RandomAccess.Read(handle, destination[..want], offsetInChunk);
            if (read < want) destination.Slice(Math.Max(read, 0), want - Math.Max(read, 0)).Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Debug($"块缓存不可读，转为回源：{virtualPath} 块 {index}：{ex.Message}");
            DropChunk(virtualPath, index);
            return ChunkReadResult.Miss;
        }

        if (read <= 0) return ChunkReadResult.Miss;
        if (hits >= _options.RamChunkPromoteHits) MaybePromoteToRam(virtualPath, index);
        return ChunkReadResult.Ssd;
    }

    /// <summary>把被反复命中的块异步复制到 RAM。只在 SSD 命中达到阈值后调用。</summary>
    private void MaybePromoteToRam(string virtualPath, int index)
    {
        if (_ram == null || _options.RamChunkPromoteHits <= 0) return;

        var key = RamCacheStore.ChunkKey(virtualPath, ChunkSize, index);
        if (_ram.Contains(key)) return;

        FileSet? set;
        string path;
        int expected;
        long expectedLength;
        long expectedTicks;
        lock (_sync)
        {
            if (!_sets.TryGetValue(virtualPath, out set)) return;
            if (!set.Chunks.TryGetValue(index, out var chunk)) return;
            if (!_promoting.Add(key)) return;
            path = Path.Combine(set.Directory, index + ".bin");
            expected = chunk.Length;
            expectedLength = set.Length;
            expectedTicks = set.LastWriteUtcTicks;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var bytes = File.ReadAllBytes(path);
                if (bytes.Length != expected) return;

                // 提升是异步的：在此期间文件版本可能已被外部改写并整体失效。
                // 重新确认集合与版本仍一致，避免把旧块重新塞回 RAM。
                lock (_sync)
                {
                    if (!_sets.TryGetValue(virtualPath, out var current) ||
                        !ReferenceEquals(current, set) ||
                        current.Length != expectedLength ||
                        current.LastWriteUtcTicks != expectedTicks ||
                        !current.Chunks.ContainsKey(index))
                    {
                        return;
                    }
                }

                _ram.Put(key, virtualPath, default, bytes);
                _log.Debug($"热块已提升到 RAM：{virtualPath} 块 {index}（{CacheStatsSnapshot.FormatSize(bytes.Length)}）");
            }
            catch (Exception ex)
            {
                _log.Debug($"热块 RAM 提升失败 {virtualPath} 块 {index}：{ex.Message}");
            }
            finally
            {
                lock (_sync) _promoting.Remove(key);
            }
        });
    }

    /// <summary>
    /// 打开大文件时登记版本信息。改为在这里建集合，是为了避免「刚失效的旧句柄」
    /// 在后续读取中又把旧块写回来。
    /// </summary>
    public void EnsureFile(string virtualPath, FileStamp stamp)
    {
        lock (_sync)
        {
            if (_sets.ContainsKey(virtualPath)) return;
            var key = CacheKeys.For(virtualPath);
            var set = new FileSet
            {
                Key = key,
                VirtualPath = virtualPath,
                Directory = Path.Combine(ChunksDirectory, key[..2], key),
                Length = stamp.Length,
                LastWriteUtcTicks = stamp.LastWriteUtcTicks,
                ChunkSize = ChunkSize,
            };
            _sets[virtualPath] = set;
            WriteMeta(set);
        }
    }

    /// <summary>写入一个块（异步落盘，不阻塞读取线程）。</summary>
    public void Put(string virtualPath, FileStamp stamp, int index, ReadOnlySpan<byte> data) =>
        EnqueueChunkWrite(virtualPath, stamp, index, data, waitForCapacity: false);

    /// <summary>按画像预热写入：队列满时等待而不是丢弃，保证每个热块都真正入队。</summary>
    public bool PutForWarm(string virtualPath, FileStamp stamp, int index, ReadOnlySpan<byte> data) =>
        EnqueueChunkWrite(virtualPath, stamp, index, data, waitForCapacity: true);

    private bool EnqueueChunkWrite(string virtualPath, FileStamp stamp, int index, ReadOnlySpan<byte> data, bool waitForCapacity)
    {
        if (_disposed || data.Length == 0) return false;

        string key;
        string pendingKey;
        lock (_sync)
        {
            if (!_sets.TryGetValue(virtualPath, out var set)) return false;
            if (set.Length != stamp.Length || set.LastWriteUtcTicks != stamp.LastWriteUtcTicks || set.ChunkSize != ChunkSize)
            {
                // 文件版本已变化，交给打开流程做整体失效，这里不写旧数据
                return false;
            }

            key = set.Key;
            pendingKey = key + ":" + index;
            if (!_pending.Add(pendingKey)) return false;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(data.Length);
        data.CopyTo(buffer);
        var item = new ChunkWrite(pendingKey, virtualPath, key, index, buffer, data.Length);
        if (waitForCapacity)
        {
            try
            {
                _writes.Writer.WriteAsync(item).AsTask().GetAwaiter().GetResult();
                return true;
            }
            catch (Exception ex) when (ex is ChannelClosedException or OperationCanceledException)
            {
                // 缓存已释放，落到下面的回滚
            }
        }
        else if (_writes.Writer.TryWrite(item))
        {
            return true;
        }

        ArrayPool<byte>.Shared.Return(buffer);
        lock (_sync) _pending.Remove(pendingKey);
        return false;
    }

    private void MoveToFront(ChunkRecord record)
    {
        if (record.Node == null || record.Node.List != _lru) return;
        _lru.Remove(record.Node);
        _lru.AddFirst(record.Node);
    }

    private void UnlinkChunk(ChunkRecord record)
    {
        if (record.Node != null)
        {
            if (record.Node.List == _lru) _lru.Remove(record.Node);
            record.Node = null;
        }
    }

    private void TouchRecord(string virtualPath, int index, bool countHit)
    {
        lock (_sync)
        {
            if (!_sets.TryGetValue(virtualPath, out var set)) return;
            if (!set.Chunks.TryGetValue(index, out var chunk)) return;
            chunk.LastAccessUtcTicks = DateTime.UtcNow.Ticks;
            chunk.AccessSeq = AccessClock.Next();
            if (countHit) chunk.Hits++;
            MoveToFront(chunk);
        }
    }

    /// <summary>队列中最久未访问的块序号，没有则返回 null。</summary>
    internal long? OldestEvictableSeq
    {
        get
        {
            lock (_sync)
            {
                return _lru.Last?.Value.AccessSeq;
            }
        }
    }

    /// <summary>淘汰队列尾部最久未访问的块。返回 false 表示没有可淘汰项。</summary>
    internal bool TryEvictOldest(out long evictedBytes)
    {
        evictedBytes = 0;
        string? path = null;
        lock (_sync)
        {
            var node = _lru.Last;
            if (node == null) return false;

            var record = node.Value;
            _lru.RemoveLast();
            record.Node = null;
            var set = record.Set;
            record.Set = null;
            if (set != null)
            {
                if (set.Chunks.TryGetValue(record.Index, out var current) && ReferenceEquals(current, record))
                    set.Chunks.Remove(record.Index);
                set.Bytes -= record.Length;
                if (set.Bytes < 0) set.Bytes = 0;
                path = Path.Combine(set.Directory, record.Index + ".bin");
            }

            _totalBytes -= record.Length;
            _chunkCount--;
            if (_totalBytes < 0) _totalBytes = 0;
            if (_chunkCount < 0) _chunkCount = 0;
            evictedBytes = record.Length;
        }

        if (path != null) TryDelete(path);
        return true;
    }

    public bool Invalidate(string virtualPath, string reason)
    {
        FileSet? set;
        lock (_sync)
        {
            if (!_sets.TryGetValue(virtualPath, out set)) return false;
            RemoveSetLocked(set);
        }

        TryDelete(Path.Combine(ChunksDirectory, set.Key[..2], set.Key + ".json"));
        TryDeleteDirectory(set.Directory);
        _stats.RecordInvalidation();
        _log.Debug($"块缓存失效 {virtualPath}（{reason}）");
        return true;
    }

    public void Purge()
    {
        List<FileSet> all;
        lock (_sync)
        {
            all = _sets.Values.ToList();
            _sets.Clear();
            _cancelledWrites.Clear();
            _lru.Clear();
            _totalBytes = 0;
            _chunkCount = 0;
        }

        foreach (var set in all)
        {
            TryDelete(Path.Combine(ChunksDirectory, set.Key[..2], set.Key + ".json"));
            TryDeleteDirectory(set.Directory);
        }

        TryDeleteDirectory(ChunksDirectory);
        Directory.CreateDirectory(ChunksDirectory);
        _log.Info("块缓存已清空");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _writes.Writer.TryComplete();
        try { _writer.Wait(TimeSpan.FromSeconds(10)); } catch { /* ignore */ }
    }

    private async Task WriteLoopAsync()
    {
        await foreach (var item in _writes.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                Commit(item);
            }
            catch (Exception ex)
            {
                _stats.RecordWriteFailure();
                var count = Interlocked.Increment(ref _writeFailureLogs);
                if (count == 1 || count % 100 == 0)
                    _log.Warn($"块缓存写入失败 {item.VirtualPath} 块 {item.Index}（累计 {_stats.WriteFailures} 次，请检查缓存盘空间）：{ex.Message}");
                else
                    _log.Debug($"块缓存写入失败 {item.VirtualPath} 块 {item.Index}：{ex.Message}");
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(item.Data);
                lock (_sync) _pending.Remove(item.PendingKey);
            }
        }
    }

    private void Commit(ChunkWrite item)
    {
        lock (_sync)
        {
            if (_cancelledWrites.Remove(item.PendingKey)) return;
            if (!_sets.TryGetValue(item.VirtualPath, out var current) || current.Key != item.Key) return;
        }

        var dir = Path.Combine(ChunksDirectory, item.Key[..2], item.Key);
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, item.Index + ".bin");
        var temp = Path.Combine(TempDirectory, item.Key + "-" + item.Index + "-" + Guid.NewGuid().ToString("N")[..8] + ".part");

        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
                stream.Write(item.Data, 0, item.Length);
            File.Move(temp, target, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }

        lock (_sync)
        {
            if (!_sets.TryGetValue(item.VirtualPath, out var current) || current.Key != item.Key)
            {
                // 写入期间该文件的缓存已被失效
                TryDelete(target);
                return;
            }

            if (current.Chunks.TryGetValue(item.Index, out var existing))
            {
                _totalBytes -= existing.Length;
                current.Bytes -= existing.Length;
                UnlinkChunk(existing);
                existing.Set = null;
            }
            else
            {
                _chunkCount++;
            }

            var record = new ChunkRecord
            {
                Length = item.Length,
                LastAccessUtcTicks = DateTime.UtcNow.Ticks,
                AccessSeq = AccessClock.Next(),
                Set = current,
                Index = item.Index,
            };
            var node = new LinkedListNode<ChunkRecord>(record);
            _lru.AddFirst(node);
            record.Node = node;
            current.Chunks[item.Index] = record;
            current.Bytes += item.Length;
            _totalBytes += item.Length;
        }

        OnCommitted?.Invoke();
    }

    private void DropChunk(string virtualPath, int index)
    {
        string? path = null;
        lock (_sync)
        {
            if (!_sets.TryGetValue(virtualPath, out var set)) return;
            if (!set.Chunks.TryGetValue(index, out var record)) return;
            set.Chunks.Remove(index);
            UnlinkChunk(record);
            record.Set = null;
            set.Bytes -= record.Length;
            _totalBytes -= record.Length;
            _chunkCount--;
            if (_totalBytes < 0) _totalBytes = 0;
            if (_chunkCount < 0) _chunkCount = 0;
            path = Path.Combine(set.Directory, index + ".bin");
        }

        if (path != null) TryDelete(path);
    }

    private void RemoveSetLocked(FileSet set)
    {
        if (_sets.TryGetValue(set.VirtualPath, out var current) && ReferenceEquals(current, set))
            _sets.Remove(set.VirtualPath);
        foreach (var chunk in set.Chunks.Values)
        {
            UnlinkChunk(chunk);
            chunk.Set = null;
        }
        _totalBytes -= set.Bytes;
        _chunkCount -= set.Chunks.Count;
        if (_totalBytes < 0) _totalBytes = 0;
        if (_chunkCount < 0) _chunkCount = 0;
    }

    private void WriteMeta(FileSet set)
    {
        try
        {
            var root = Path.Combine(ChunksDirectory, set.Key[..2]);
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, set.Key + ".json");
            var meta = new FileSetMeta
            {
                VirtualPath = set.VirtualPath,
                Length = set.Length,
                LastWriteUtcTicks = set.LastWriteUtcTicks,
                ChunkSize = set.ChunkSize,
            };
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(meta, CacheOptions.JsonOptions));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _log.Warn($"写入块缓存元数据失败 {set.VirtualPath}：{ex.Message}");
        }
    }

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

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 忽略清理失败
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // 忽略清理失败
        }
    }
}

/// <summary>块缓存集合快照：用于差量预热前对照目标热块集合。</summary>
public sealed record CachedChunkSetSnapshot(
    string VirtualPath,
    long Length,
    long LastWriteUtcTicks,
    int ChunkSize,
    List<KeyValuePair<int, int>> Chunks);
