using Microsoft.Win32.SafeHandles;

namespace NasCache.Core;

/// <summary>虚拟盘读句柄。实现内部可能来自 RAM、SSD，或正在填充中的缓存会话。</summary>
public interface ICachedReadHandle : IDisposable
{
    long Length { get; }
    FileStamp Stamp { get; }
    int Read(long offset, Span<byte> buffer);
}

public static class ReadHandleExtensions
{
    public static int Read(this ICachedReadHandle handle, long offset, byte[] buffer, int count) =>
        handle.Read(offset, buffer.AsSpan(0, count));
}

/// <summary>RAM 命中。</summary>
public sealed class MemoryReadHandle : ICachedReadHandle
{
    private readonly byte[] _data;
    private readonly CacheStats _stats;
    private readonly Action? _onRead;

    public MemoryReadHandle(byte[] data, FileStamp stamp, CacheStats stats, Action? onRead = null)
    {
        _data = data;
        Stamp = stamp;
        _stats = stats;
        _onRead = onRead;
    }

    public long Length => _data.Length;

    public FileStamp Stamp { get; }

    public int Read(long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset >= _data.Length) return 0;
        var count = (int)Math.Min(buffer.Length, _data.Length - offset);
        _data.AsSpan((int)offset, count).CopyTo(buffer);
        _stats.RecordRead(count, CacheTier.Ram);
        if (count > 0) _onRead?.Invoke();
        return count;
    }

    public void Dispose()
    {
    }
}

/// <summary>SSD 缓存命中。</summary>
public sealed class BlobReadHandle : ICachedReadHandle
{
    private readonly CacheEntry _entry;
    private readonly SafeFileHandle _handle;
    private readonly CacheStats _stats;
    private readonly Action<CacheEntry>? _onAccess;
    private readonly Action<CacheEntry>? _onRead;
    private int _disposed;

    public BlobReadHandle(CacheEntry entry, CacheStats stats, Action<CacheEntry>? onAccess, Action<CacheEntry>? onRead = null)
    {
        _entry = entry;
        _stats = stats;
        _onAccess = onAccess;
        _onRead = onRead;

        if (!entry.TryPin()) throw new IOException($"缓存对象已被淘汰：{entry.VirtualPath}");
        try
        {
            _handle = File.OpenHandle(entry.BlobPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
        }
        catch
        {
            entry.Unpin();
            throw;
        }
    }

    public long Length => _entry.Length;

    public FileStamp Stamp => _entry.Stamp;

    public int Read(long offset, Span<byte> buffer)
    {
        if (offset < 0) return 0;
        var remaining = Length - offset;
        if (remaining <= 0) return 0;

        var want = (int)Math.Min(buffer.Length, remaining);
        var read = RandomAccess.Read(_handle, buffer[..want], offset);
        if (read < want) buffer.Slice(read, want - read).Clear();
        _stats.RecordRead(read, CacheTier.Ssd);
        // 「最近访问」以最后一次真正读到数据为准，而不是只算打开那一刻。
        if (read > 0) _onRead?.Invoke(_entry);
        return read;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _handle.Dispose(); } catch { /* ignore */ }
        _entry.Unpin();
        _onAccess?.Invoke(_entry);
    }
}

/// <summary>超过缓存上限的文件由 <see cref="ChunkedReadHandle"/> 负责按块读取。</summary>

