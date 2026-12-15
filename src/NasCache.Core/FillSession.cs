using System.Buffers;
using Microsoft.Win32.SafeHandles;

namespace NasCache.Core;

/// <summary>
/// 一次「缓存未命中 → 边读边缓存」的会话。
/// 首次打开后在后台顺序预取整个文件，同时允许随机定位读取（按块等待/补齐），
/// 全部块落盘后提交为 SSD 缓存对象。读取全程不阻塞在后端目录读取等待之外。
/// </summary>
public sealed class FillSession : ICachedReadHandle
{
    private enum BlockState
    {
        Empty = 0,
        Fetching = 1,
        Done = 2,
    }

    private readonly string _virtualPath;
    private readonly FileStamp _stamp;
    private readonly CacheOptions _options;
    private readonly CacheStats _stats;
    private readonly Log _log;
    private readonly SsdCacheStore _store;
    private readonly Action<FillSession, CacheEntry>? _onCompleted;

    private readonly string _tempPath;
    private readonly int _blockSize;
    private readonly int _blockCount;
    private readonly int[] _states;
    private readonly ManualResetEventSlim?[] _events;

    private readonly SafeFileHandle _backendHandle;
    private readonly SafeFileHandle _stagingHandle;
    private readonly SemaphoreSlim _ioGate;

    private readonly object _commitGate = new();
    private readonly object _cleanupGate = new();

    private volatile bool _failed;
    private volatile bool _cancelled;
    private volatile bool _committed;
    private volatile bool _cleaned;
    private volatile bool _prefetchRunning;
    private int _refs;

    public FillSession(
        string virtualPath,
        string backendPath,
        FileStamp stamp,
        CacheOptions options,
        CacheStats stats,
        Log log,
        SsdCacheStore store,
        Action<FillSession, CacheEntry>? onCompleted)
    {
        _virtualPath = virtualPath;
        _stamp = stamp;
        _options = options;
        _stats = stats;
        _log = log;
        _store = store;
        _onCompleted = onCompleted;

        _blockSize = options.BlockSizeBytes;
        _blockCount = (int)((stamp.Length + _blockSize - 1) / _blockSize);
        _states = new int[Math.Max(_blockCount, 1)];
        _events = new ManualResetEventSlim?[Math.Max(_blockCount, 1)];

        _tempPath = store.CreateTempPath(CacheKeys.For(virtualPath));
        _stagingHandle = File.OpenHandle(_tempPath, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete, FileOptions.None);
        _backendHandle = File.OpenHandle(backendPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
        _ioGate = new SemaphoreSlim(Math.Max(1, options.BackendReadConcurrency));
    }

    public string VirtualPath => _virtualPath;

    public long Length => _stamp.Length;

    public FileStamp Stamp => _stamp;

    public bool IsCommitted => _committed;

    public void AddRef() => Interlocked.Increment(ref _refs);

    public void Start()
    {
        if (!_options.PrefetchOnOpen || _blockCount == 0) return;
        _prefetchRunning = true;
        _ = Task.Run(PrefetchLoop);
    }

    /// <summary>放弃写入正式缓存（例如后端文件已变化），已打开的读取句柄仍可继续读取。</summary>
    public void Abandon()
    {
        _cancelled = true;
        CleanupIfUnused();
    }

    public int Read(long offset, Span<byte> buffer)
    {
        if (offset < 0 || buffer.Length == 0) return 0;
        var length = Length;
        if (offset >= length) return 0;

        var want = (int)Math.Min(buffer.Length, length - offset);
        var firstBlock = (int)(offset / _blockSize);
        var lastBlock = (int)((offset + want - 1) / _blockSize);

        var allFilled = true;
        for (var block = firstBlock; block <= lastBlock; block++)
        {
            if (EnsureBlock(block)) continue;
            allFilled = false;
            break;
        }

        int read;
        if (allFilled)
        {
            read = RandomAccess.Read(_stagingHandle, buffer[..want], offset);
        }
        else
        {
            read = ReadBackend(offset, buffer[..want]);
        }

        if (read < 0) read = 0;
        if (read < want) buffer.Slice(read, want - read).Clear();

        _stats.RecordRead(read, _committed ? CacheTier.Ssd : CacheTier.Smb);

        if (allFilled && !_options.PrefetchOnOpen && AllBlocksDone()) Complete();
        return read;
    }

    private bool EnsureBlock(int index)
    {
        if (Volatile.Read(ref _states[index]) == (int)BlockState.Done) return true;
        if (_failed || _cleaned) return false;

        if (Interlocked.CompareExchange(ref _states[index], (int)BlockState.Fetching, (int)BlockState.Empty) ==
            (int)BlockState.Empty)
        {
            var ok = false;
            try
            {
                ok = FetchBlock(index);
            }
            catch (Exception ex)
            {
                _log.Warn($"预取失败 {_virtualPath} 块 {index}：{ex.Message}");
            }

            Volatile.Write(ref _states[index], ok ? (int)BlockState.Done : (int)BlockState.Empty);
            if (!ok)
            {
                _failed = true;
                _log.Warn($"缓存填充中止（将直读后端）：{_virtualPath}");
            }
            GetEvent(index).Set();
            return ok;
        }

        GetEvent(index).Wait(TimeSpan.FromSeconds(120));
        return Volatile.Read(ref _states[index]) == (int)BlockState.Done;
    }

    private ManualResetEventSlim GetEvent(int index)
    {
        var existing = Volatile.Read(ref _events[index]);
        if (existing != null) return existing;

        var created = new ManualResetEventSlim(false);
        return Interlocked.CompareExchange(ref _events[index], created, null) ?? created;
    }

    private bool FetchBlock(int index)
    {
        var offset = (long)index * _blockSize;
        var length = (int)Math.Min(_blockSize, Length - offset);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var read = ReadBackend(offset, buffer.AsSpan(0, length));
            if (read < length) return false;
            try
            {
                RandomAccess.Write(_stagingHandle, buffer.AsSpan(0, length), offset);
            }
            catch (IOException ex)
            {
                _stats.RecordWriteFailure();
                _log.Warn($"写入缓存临时文件失败 {_virtualPath}（请检查缓存盘空间）：{ex.Message}");
                throw;
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private int ReadBackend(long offset, Span<byte> buffer)
    {
        var total = 0;
        _ioGate.Wait();
        try
        {
            while (total < buffer.Length)
            {
                var read = RandomAccess.Read(_backendHandle, buffer[total..], offset + total);
                if (read <= 0) break;
                total += read;
            }
        }
        finally
        {
            _ioGate.Release();
        }

        _stats.RecordSmbRead(total);
        return total;
    }

    private bool AllBlocksDone()
    {
        for (var i = 0; i < _blockCount; i++)
        {
            if (Volatile.Read(ref _states[i]) != (int)BlockState.Done) return false;
        }
        return true;
    }

    private void PrefetchLoop()
    {
        try
        {
            for (var i = 0; i < _blockCount; i++)
            {
                if (_cancelled || _failed) break;
                if (Volatile.Read(ref _states[i]) == (int)BlockState.Done) continue;
                EnsureBlock(i);
            }

            if (!_cancelled && !_failed && AllBlocksDone()) Complete();
        }
        catch (Exception ex)
        {
            _log.Warn($"后台预取异常 {_virtualPath}：{ex.Message}");
            _failed = true;
        }
        finally
        {
            _prefetchRunning = false;
            CleanupIfUnused();
        }
    }

    private void Complete()
    {
        lock (_commitGate)
        {
            if (_committed || _cleaned || _failed || _cancelled) return;
            _committed = true;
        }

        CacheEntry? entry = null;
        try
        {
            entry = _store.Commit(_virtualPath, _stamp, _tempPath);
            _stats.RecordFileCached();
        }
        catch (Exception ex)
        {
            _stats.RecordWriteFailure();
            _log.Warn($"缓存提交失败 {_virtualPath}（请检查缓存盘空间）：{ex.Message}");
            _failed = true;
            return;
        }

        try
        {
            _onCompleted?.Invoke(this, entry);
        }
        catch (Exception ex)
        {
            _log.Warn($"缓存完成回调异常 {_virtualPath}：{ex.Message}");
        }
    }

    private void CleanupIfUnused()
    {
        if (Volatile.Read(ref _refs) > 0 || _prefetchRunning) return;

        lock (_cleanupGate)
        {
            if (_cleaned) return;
            if (Volatile.Read(ref _refs) > 0 || _prefetchRunning) return;
            _cleaned = true;

            try { _stagingHandle.Dispose(); } catch { /* ignore */ }
            try { _backendHandle.Dispose(); } catch { /* ignore */ }
            if (!_committed)
            {
                try { if (File.Exists(_tempPath)) File.Delete(_tempPath); } catch { /* ignore */ }
            }

            try { _ioGate.Dispose(); } catch { /* ignore */ }
            for (var i = 0; i < _events.Length; i++)
            {
                try { _events[i]?.Dispose(); } catch { /* ignore */ }
                _events[i] = null;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _refs) <= 0)
        {
            Interlocked.Exchange(ref _refs, 0);
            CleanupIfUnused();
        }
    }
}
