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
        public int Hits;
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
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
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

        _log.Info($"块缓存索引加载完成：{loadedSets} 个文件 / {loadedChunks} 块，{CacheStatsSnapshot.FormatSize(TotalBytes)}");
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
            chunk.Hits++;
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
    public void Put(string virtualPath, FileStamp stamp, int index, ReadOnlySpan<byte> data)
    {
        if (_disposed || data.Length == 0) return;

        string key;
        string pendingKey;
        lock (_sync)
        {
            if (!_sets.TryGetValue(virtualPath, out var set)) return;
            if (set.Length != stamp.Length || set.LastWriteUtcTicks != stamp.LastWriteUtcTicks || set.ChunkSize != ChunkSize)
            {
                // 文件版本已变化，交给打开流程做整体失效，这里不写旧数据
                return;
            }

            key = set.Key;
            pendingKey = key + ":" + index;
            if (!_pending.Add(pendingKey)) return;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(data.Length);
        data.CopyTo(buffer);
        if (!_writes.Writer.TryWrite(new ChunkWrite(pendingKey, virtualPath, key, index, buffer, data.Length)))
        {
            ArrayPool<byte>.Shared.Return(buffer);
            lock (_sync) _pending.Remove(pendingKey);
        }
    }

    /// <summary>块级 LRU 淘汰到指定容量以内，返回淘汰的块数。</summary>
    public int EvictToLimit(long limitBytes)
    {
        var paths = new List<string>();
        long evictedBytes = 0;

        lock (_sync)
        {
            if (_totalBytes <= limitBytes) return 0;

            var candidates = new List<(FileSet Set, int Index, ChunkRecord Record)>();
            foreach (var set in _sets.Values)
            foreach (var pair in set.Chunks)
                candidates.Add((set, pair.Key, pair.Value));

            candidates.Sort((a, b) => a.Record.LastAccessUtcTicks.CompareTo(b.Record.LastAccessUtcTicks));

            foreach (var candidate in candidates)
            {
                if (_totalBytes <= limitBytes) break;
                candidate.Set.Chunks.Remove(candidate.Index);
                candidate.Set.Bytes -= candidate.Record.Length;
                _totalBytes -= candidate.Record.Length;
                _chunkCount--;
                evictedBytes += candidate.Record.Length;
                paths.Add(Path.Combine(candidate.Set.Directory, candidate.Index + ".bin"));
            }

            if (_totalBytes < 0) _totalBytes = 0;
            if (_chunkCount < 0) _chunkCount = 0;
        }

        foreach (var path in paths) TryDelete(path);
        if (paths.Count > 0)
        {
            _stats.RecordEviction(evictedBytes);
            _log.Debug($"块缓存超出容量，淘汰 {paths.Count} 块，释放 {CacheStatsSnapshot.FormatSize(evictedBytes)}");
        }

        return paths.Count;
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
            }
            else
            {
                _chunkCount++;
            }

            current.Chunks[item.Index] = new ChunkRecord
            {
                Length = item.Length,
                LastAccessUtcTicks = DateTime.UtcNow.Ticks,
            };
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
