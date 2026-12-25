using System.Buffers;
using Microsoft.Win32.SafeHandles;

namespace NasCache.Core;

/// <summary>
/// 大文件读句柄：顺序读直接透传后端；只有被反复随机访问的块才落入块缓存，
/// 其中在 SSD 上被反复命中的块会进一步提升到 RAM，读取顺序为 RAM → SSD → 后端。
/// </summary>
public sealed class ChunkedReadHandle : ICachedReadHandle
{
    private readonly string _virtualPath;
    private readonly string _backendPath;
    private readonly FileStamp _stamp;
    private readonly CacheStats _stats;
    private readonly Log _log;
    private readonly ChunkCacheStore _store;
    private readonly int _chunkSize;
    private readonly ProfileRecorder? _profile;
    private readonly string? _processName;
    private readonly object _gate = new();

    private SafeFileHandle? _backend;
    private long _lastEnd = -1;
    private int _disposed;

    public ChunkedReadHandle(
        string virtualPath,
        string backendPath,
        FileStamp stamp,
        CacheOptions options,
        CacheStats stats,
        Log log,
        ChunkCacheStore store,
        ProfileRecorder? profile = null,
        string? processName = null)
    {
        _virtualPath = virtualPath;
        _backendPath = backendPath;
        _stamp = stamp;
        _stats = stats;
        _log = log;
        _store = store;
        _chunkSize = options.BlockSizeBytes;
        _profile = profile;
        _processName = processName;
    }

    public long Length => _stamp.Length;

    public FileStamp Stamp => _stamp;

    public int Read(long offset, Span<byte> buffer)
    {
        if (Volatile.Read(ref _disposed) != 0 || offset < 0 || buffer.Length == 0) return 0;

        var remaining = Length - offset;
        if (remaining <= 0) return 0;
        var want = (int)Math.Min(buffer.Length, remaining);

        var done = 0;
        while (done < want)
        {
            var position = offset + done;
            var index = (int)(position / _chunkSize);
            var inChunk = (int)(position % _chunkSize);
            var piece = Math.Min(want - done, _chunkSize - inChunk);
            var destination = buffer.Slice(done, piece);

            var (sequential, repeated) = NoteAccess(index, position, position + piece);

            var hit = _store.TryRead(_virtualPath, index, destination, inChunk);
            if (hit == ChunkReadResult.Ram)
            {
                _stats.RecordRead(piece, CacheTier.Ram);
                RecordBlockAccess(index, inChunk, piece);
            }
            else if (hit == ChunkReadResult.Ssd)
            {
                _stats.RecordRead(piece, CacheTier.Ssd);
                RecordBlockAccess(index, inChunk, piece);
            }
            else if (!sequential && repeated && FetchAndCache(index, destination, inChunk))
            {
                _stats.RecordRead(piece, CacheTier.Bypass);
                RecordBlockAccess(index, inChunk, piece);
            }
            else
            {
                ReadBackend(position, destination);
                _stats.RecordRead(piece, CacheTier.Bypass);
            }

            done += piece;
        }

        return done;
    }

    /// <summary>
    /// 按画像预热：直接把指定的当前块从后端读入块缓存。
    /// 不依赖“非顺序重复访问”准入，也不写入访问画像（预热不是用户读取）。
    /// </summary>
    /// <summary>该索引的块当前是否已缓存（预算判断时跳过已缓存块用）。</summary>
    public bool IsBlockCached(int index) => index >= 0 && _store.HasChunk(_virtualPath, index);

    public bool WarmBlock(int index, out long bytes, out bool alreadyCached)
    {
        bytes = 0;
        alreadyCached = false;
        if (Volatile.Read(ref _disposed) != 0 || index < 0) return false;
        var offset = (long)index * _chunkSize;
        if (offset >= Length) return false;
        var chunkLength = (int)Math.Min(_chunkSize, Length - offset);
        if (chunkLength <= 0) return false;

        if (_store.HasChunk(_virtualPath, index))
        {
            alreadyCached = true;
            return true;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(chunkLength);
        try
        {
            var read = ReadBackend(offset, buffer.AsSpan(0, chunkLength));
            bytes = read;
            if (read < chunkLength) return false;
            return _store.PutForWarm(_virtualPath, _stamp, index, buffer.AsSpan(0, chunkLength));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>只记录进入块缓存维度（命中或准入）的块；读取路径外不落盘。</summary>
    private void RecordBlockAccess(int index, int offsetInBlock, int bytes)
    {
        var profile = _profile;
        if (profile == null || !profile.Enabled) return;
        try
        {
            profile.RecordBlockRead(_virtualPath, _processName, _stamp.Length, _stamp.LastWriteUtcTicks,
                index, _chunkSize, offsetInBlock, bytes);
        }
        catch (Exception ex)
        {
            _log.Debug($"访问画像记录异常：{ex.Message}");
        }
    }

    /// <summary>记录访问顺序：紧接上一次读取末尾的算顺序读，不参与缓存准入。</summary>
    private (bool Sequential, bool Repeated) NoteAccess(int index, long position, long end)
    {
        bool sequential;
        lock (_gate)
        {
            sequential = _lastEnd == position;
            _lastEnd = end;
        }

        // 非顺序访问且这块以前也被非顺序访问过，说明存在真实的随机复用
        return (sequential, !sequential && _store.MarkTouched(_virtualPath, index));
    }

    /// <summary>把整块读入并交给块缓存，同时用其中对应片段应答本次读取。</summary>
    private bool FetchAndCache(int index, Span<byte> destination, int inChunk)
    {
        var chunkLength = (int)Math.Min(_chunkSize, Length - (long)index * _chunkSize);
        var buffer = ArrayPool<byte>.Shared.Rent(chunkLength);
        try
        {
            var read = ReadBackend((long)index * _chunkSize, buffer.AsSpan(0, chunkLength));
            if (read < chunkLength) return false;

            buffer.AsSpan(inChunk, destination.Length).CopyTo(destination);
            _store.Put(_virtualPath, _stamp, index, buffer.AsSpan(0, chunkLength));
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private int ReadBackend(long offset, Span<byte> destination)
    {
        var total = 0;
        try
        {
            var handle = Backend;
            while (total < destination.Length)
            {
                var read = RandomAccess.Read(handle, destination[total..], offset + total);
                if (read <= 0) break;
                total += read;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"大文件直读失败 {_virtualPath}：{ex.Message}");
        }

        if (total < destination.Length) destination[total..].Clear();
        _stats.RecordSmbRead(total);
        return total;
    }

    private SafeFileHandle Backend
    {
        get
        {
            lock (_gate)
            {
                return _backend ??= File.OpenHandle(_backendPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_gate)
        {
            try { _backend?.Dispose(); } catch { /* ignore */ }
            _backend = null;
        }
    }
}
