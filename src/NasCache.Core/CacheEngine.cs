using System.Collections.Concurrent;

namespace NasCache.Core;

/// <summary>
/// 缓存管理层：负责命中判断、后端校验、RAM/SSD 分层、并发填充会话与统计。
/// 小文件按「整文件」缓存；超过单文件上限的大文件走块级缓存，只缓存重复随机访问的块。
/// </summary>
public sealed class CacheEngine : IDisposable
{
    private readonly CacheOptions _options;
    private readonly CacheStats _stats;
    private readonly Log _log;
    private readonly SsdCacheStore _ssd;
    private readonly ChunkCacheStore _chunks;
    private readonly RamCacheStore? _ram;

    private readonly ConcurrentDictionary<string, FillSession> _fills = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, StampCheck> _stampChecks = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _fillLock = new();
    private readonly object _promoteLock = new();
    private readonly HashSet<string> _promoting = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _evictLock = new();
    private readonly AutoResetEvent _evictSignal = new(false);
    private readonly Thread _evictThread;
    private readonly Timer _timer;
    private int _disposed;

    public CacheOptions Options => _options;
    public CacheStats Stats => _stats;
    public long CachedBytes => _ssd.TotalBytes;
    public int CachedFileCount => _ssd.Count;
    public long CachedChunkBytes => _chunks.TotalBytes;
    public int CachedChunkCount => _chunks.ChunkCount;
    public long RamCachedBytes => _ram?.TotalBytes ?? 0;
    public int RamCachedFileCount => _ram?.FileStats.Count ?? 0;
    public long RamChunkBytes => _ram?.ChunkStats.Bytes ?? 0;
    public int RamChunkCount => _ram?.ChunkStats.Count ?? 0;

    /// <summary>统计刷新回调（控制台/UI）。</summary>
    public Action<CacheStatsSnapshot>? OnStats;

    /// <summary>导出当前 SSD 整文件缓存条目快照（差量切换用）。</summary>
    public List<CacheEntry> GetCachedWholeFileEntries() => _ssd.SnapshotEntries();

    /// <summary>导出当前块缓存集合快照（差量切换用）。</summary>
    public List<CachedChunkSetSnapshot> GetCachedChunkSets() => _chunks.SnapshotSets();

    /// <summary>该块是否已在块缓存中（SSD / 待落盘 / RAM 热块）。</summary>
    public bool IsChunkCached(string virtualPath, int index) => _chunks.HasChunk(virtualPath, index);

    /// <summary>仅在缓存条目版本仍与预期一致时移除该整文件缓存，并清理同源残留块缓存。</summary>
    public bool RemoveCachedWholeFile(string virtualPath, long expectedLength, long expectedLastWriteUtcTicks, string reason)
    {
        if (!_ssd.Remove(virtualPath, reason, expectedLength, expectedLastWriteUtcTicks)) return false;
        _ram?.RemoveOwner(virtualPath);
        _chunks.Invalidate(virtualPath, reason);
        lock (_fillLock)
        {
            if (_fills.TryGetValue(virtualPath, out var session))
            {
                session.Abandon();
                _fills.TryRemove(virtualPath, out _);
            }
        }
        return true;
    }

    /// <summary>只保留指定索引的块，清理该文件其余块缓存与 RAM 热块；返回移除块数与字节数。</summary>
    public (int RemovedChunks, long RemovedBytes) PruneCachedChunks(string virtualPath, ISet<int> keepIndices) =>
        _chunks.PruneExcept(virtualPath, keepIndices);

    /// <summary>该文件当前是否有整文件缓存（SSD 或 RAM）。用于按画像预热时跳过已缓存文件。</summary>
    public bool IsFileCached(string virtualPath)
    {
        if (_ssd.Find(virtualPath) != null) return true;
        return _ram != null && _ram.Contains(RamCacheStore.FileKey(virtualPath));
    }

    public CacheEngine(CacheOptions options, Log log)
    {
        _options = options;
        _log = log;
        _stats = new CacheStats();
        _ssd = new SsdCacheStore(options, _stats, log);
        if (options.RamCacheEnabled && options.RamCacheSizeBytes > 0)
            _ram = new RamCacheStore(options.RamCacheSizeBytes);
        _chunks = new ChunkCacheStore(options, _stats, log, _ram) { OnCommitted = RequestEnforceCapacity };

        _evictThread = new Thread(EvictLoop)
        {
            IsBackground = true,
            Name = "NasCache-Evict",
        };
        _evictThread.Start();

        var interval = TimeSpan.FromSeconds(Math.Max(1, options.StatsIntervalSeconds));
        _timer = new Timer(_ => Maintenance(), null, interval, interval);
    }

    public void Initialize()
    {
        _ssd.Initialize();
        _chunks.Initialize();
        EnforceCapacity();
    }

    /// <summary>
    /// 整文件缓存与块缓存共用同一个 SSD 上限、同一条 LRU 队列：
    /// 谁最久没有被读到，谁就先被淘汰；不再按「整文件优先、块让位」分先后。
    /// 进来多少就腾出多少空间（直到不超过上限为止），不提前多淘汰。
    /// </summary>
    private void EnforceCapacity()
    {
        var limit = _options.SsdCacheSizeBytes;
        if (limit == long.MaxValue) return;

        lock (_evictLock)
        {
            var total = _ssd.TotalBytes + _chunks.TotalBytes;
            if (total <= limit) return;

            var evictedFiles = 0;
            var evictedChunks = 0;
            long evictedBytes = 0;

            while (total > limit)
            {
                var fileSeq = _ssd.OldestEvictableSeq;
                var chunkSeq = _chunks.OldestEvictableSeq;
                if (fileSeq == null && chunkSeq == null)
                {
                    _log.Warn($"SSD 缓存已超出上限（{CacheStatsSnapshot.FormatSize(total)} / 上限 {CacheStatsSnapshot.FormatSize(limit)}），所有条目都在使用中，暂停淘汰");
                    break;
                }

                if (fileSeq is { } fs && (chunkSeq is null || fs <= chunkSeq.Value))
                {
                    if (!_ssd.TryEvictOldest(out var bytes)) continue;
                    evictedFiles++;
                    evictedBytes += bytes;
                }
                else
                {
                    if (!_chunks.TryEvictOldest(out var bytes)) continue;
                    evictedChunks++;
                    evictedBytes += bytes;
                }

                total = _ssd.TotalBytes + _chunks.TotalBytes;
            }

            if (evictedFiles > 0 || evictedChunks > 0)
            {
                _stats.RecordEviction(evictedFiles + evictedChunks, evictedBytes);
                _log.Info($"缓存超出上限，已淘汰 {evictedFiles} 个整文件 / {evictedChunks} 块，释放 {CacheStatsSnapshot.FormatSize(evictedBytes)}");
            }
        }
    }

    /// <summary>把容量核算交给后台淘汰线程，不阻塞缓存写入路径。</summary>
    private void RequestEnforceCapacity()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _evictSignal.Set(); } catch (ObjectDisposedException) { /* 正在退出 */ }
    }

    private void EvictLoop()
    {
        while (true)
        {
            try { _evictSignal.WaitOne(); } catch (ObjectDisposedException) { break; }
            if (Volatile.Read(ref _disposed) != 0) break;

            try
            {
                EnforceCapacity();
            }
            catch (Exception ex)
            {
                _log.Debug($"缓存淘汰异常：{ex.Message}");
            }
        }
    }

    private readonly record struct StampCheck(FileStamp Stamp, FileMetadata Metadata, long CheckedUtcTicks);

    private readonly record struct ProbeResult(bool Missing, FileStamp? Stamp, FileMetadata Metadata);

    /// <summary>
    /// 打开一个只读句柄。命中返回本地数据；未命中从后端读取并同时填充缓存。
    /// </summary>
    public ICachedReadHandle OpenRead(string virtualPath, string backendPath, ProfileRecorder? profile = null, string? processName = null)
    {
        var entry = _ssd.Find(virtualPath);
        if (entry != null)
        {
            if (_options.ValidateOnOpen && !HasFreshStamp(virtualPath, entry.Stamp))
            {
                var check = Probe(backendPath);
                if (check.Missing)
                {
                    Invalidate(virtualPath);
                    throw new FileNotFoundException($"后端已不存在该文件：{backendPath}", backendPath);
                }

                if (check.Stamp is { } stamp)
                {
                    if (!entry.Matches(stamp))
                    {
                        _log.Debug($"后端文件已变化，重建缓存：{virtualPath}");
                        Invalidate(virtualPath);
                        entry = null;
                    }
                    else
                    {
                        RememberStamp(virtualPath, stamp, check.Metadata);
                    }
                }
                else if (!_options.ServeStaleWhenBackendUnavailable)
                {
                    throw new IOException($"后端暂时不可访问：{backendPath}");
                }
                else
                {
                    _log.Warn($"后端暂时不可访问，继续使用已有缓存：{virtualPath}");
                }
            }

            if (entry != null)
            {
                var cachedStamp = entry.Stamp;
                if (_ram != null &&
                    _ram.TryGet(RamCacheStore.FileKey(virtualPath), out var ramStamp, out var data) &&
                    ramStamp.Equals(cachedStamp))
                {
                    _ssd.Touch(entry, countHit: true);
                    _stats.RecordOpen(true);
                    return new MemoryReadHandle(data, cachedStamp, _stats, () => _ssd.Touch(entry, countHit: false));
                }

                var blobHandle = TryOpenBlob(entry);
                if (blobHandle != null)
                {
                    _ssd.Touch(entry, countHit: true);
                    _stats.RecordOpen(true);
                    return blobHandle;
                }

                // 缓存对象刚好被淘汰：退回未命中路径重新填充
                entry = null;
            }
        }

        var probe = Probe(backendPath);
        if (probe.Missing)
        {
            _stats.RecordOpen(false);
            throw new FileNotFoundException($"后端不存在该文件：{backendPath}", backendPath);
        }
        if (probe.Stamp is not { } fresh)
        {
            _stats.RecordOpen(false);
            throw new IOException($"后端不可访问：{backendPath}");
        }
        RememberStamp(virtualPath, fresh, probe.Metadata);

        if (fresh.Length == 0)
        {
            _stats.RecordOpen(false);
            return new MemoryReadHandle(Array.Empty<byte>(), fresh, _stats);
        }

        if (fresh.Length > _options.MaxCacheFileSizeBytes)
        {
            // 大文件：只做块级缓存，不整文件预取；后端版本变化时整组块立即作废
            var info = _chunks.Find(virtualPath);
            if (info is { } cached && (cached.Length != fresh.Length || cached.LastWriteUtcTicks != fresh.LastWriteUtcTicks))
            {
                // 必须完整清除该文件的本地数据：块缓存索引、SSD 块，以及已经提升进 RAM 的热块。
                // fresh stamp 已在上面重新写入，因此这里不清 stamp check，避免丢掉刚取得的元数据。
                _log.Debug($"后端文件已变化，重建块缓存：{virtualPath}");
                InvalidateCachedData(virtualPath, "后端文件已变化");
                info = null;
            }

            var hasChunks = info is { ChunkCount: > 0 };
            _chunks.EnsureFile(virtualPath, fresh);
            _stats.RecordOpen(hasChunks);
            _log.Debug(hasChunks
                ? $"大文件使用块缓存：{virtualPath}（已缓存 {info!.Value.ChunkCount} 块）"
                : $"大文件默认直接走后端，重复随机访问的块才会缓存：{virtualPath}（{CacheStatsSnapshot.FormatSize(fresh.Length)}）");
            return new ChunkedReadHandle(virtualPath, backendPath, fresh, _options, _stats, _log, _chunks, profile, processName);
        }

        _stats.RecordOpen(false);

        FillSession session;
        lock (_fillLock)
        {
            if (_fills.TryGetValue(virtualPath, out var existing))
            {
                if (existing.Stamp.Equals(fresh))
                {
                    session = existing;
                }
                else
                {
                    existing.Abandon();
                    _fills.TryRemove(virtualPath, out _);
                    session = CreateFillLocked(virtualPath, backendPath, fresh);
                }
            }
            else
            {
                session = CreateFillLocked(virtualPath, backendPath, fresh);
            }

            session.AddRef();
        }

        return session;
    }

    private BlobReadHandle? TryOpenBlob(CacheEntry entry)
    {
        try
        {
            return new BlobReadHandle(entry, _stats, MaybePromote, TouchOnRead);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            _log.Debug($"缓存对象不可读，转为重新填充：{entry.VirtualPath}：{ex.Message}");
            return null;
        }
    }

    private FillSession CreateFillLocked(string virtualPath, string backendPath, FileStamp stamp)
    {
        FillSession session;
        try
        {
            session = new FillSession(virtualPath, backendPath, stamp, _options, _stats, _log, _ssd, OnFillCompleted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _stats.RecordWriteFailure();
            _log.Warn($"无法创建缓存临时文件 {virtualPath}（请检查缓存盘空间）：{ex.Message}");
            throw;
        }

        _fills[virtualPath] = session;
        _log.Debug($"缓存未命中，开始填充：{virtualPath}（{CacheStatsSnapshot.FormatSize(stamp.Length)}）");
        session.Start();
        return session;
    }

    private void TouchOnRead(CacheEntry entry) => _ssd.Touch(entry, countHit: false);

    private void OnFillCompleted(FillSession session, CacheEntry entry)
    {
        lock (_fillLock)
        {
            if (_fills.TryGetValue(session.VirtualPath, out var current) && ReferenceEquals(current, session))
                _fills.TryRemove(session.VirtualPath, out _);
        }

        if (_stampChecks.TryGetValue(session.VirtualPath, out var check))
            _stampChecks[session.VirtualPath] = check with { CheckedUtcTicks = DateTime.UtcNow.Ticks };
        RequestEnforceCapacity();
        _log.Debug($"缓存填充完成：{session.VirtualPath}");
    }

    private bool HasFreshStamp(string virtualPath, FileStamp expected)
    {
        if (!_stampChecks.TryGetValue(virtualPath, out var check)) return false;
        if (!check.Stamp.Equals(expected)) return false;
        var age = DateTime.UtcNow - new DateTime(check.CheckedUtcTicks, DateTimeKind.Utc);
        return age <= TimeSpan.FromSeconds(Math.Max(0, _options.ValidateTtlSeconds));
    }

    private void RememberStamp(string virtualPath, FileStamp stamp, FileMetadata metadata) =>
        _stampChecks[virtualPath] = new StampCheck(stamp, metadata, DateTime.UtcNow.Ticks);

    /// <summary>返回打开时缓存的元数据；过期则返回 null，让调用方重新 stat。</summary>
    public FileMetadata? TryGetMetadata(string virtualPath)
    {
        if (!_stampChecks.TryGetValue(virtualPath, out var check)) return null;
        var age = DateTime.UtcNow - new DateTime(check.CheckedUtcTicks, DateTimeKind.Utc);
        return age <= TimeSpan.FromSeconds(Math.Max(_options.ValidateTtlSeconds, 5)) ? check.Metadata : null;
    }

    private ProbeResult Probe(string backendPath)
    {
        try
        {
            var info = new FileInfo(backendPath);
            if (info.Exists) return new ProbeResult(false, FileStamp.FromFileInfo(info), FileMetadata.FromFileInfo(info));

            var parent = Path.GetDirectoryName(backendPath);
            if (parent != null && Directory.Exists(parent)) return new ProbeResult(true, null, default);

            // 父目录也看不到：多半是共享离线/无法访问，而不是文件被删除
            return new ProbeResult(false, null, default);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new ProbeResult(false, null, default);
        }
    }

    /// <summary>文件被写入、删除或重命名后让对应缓存立即失效。</summary>
    public void Invalidate(string virtualPath)
    {
        InvalidateCachedData(virtualPath, "后端写入/删除/重命名");
        _stampChecks.TryRemove(virtualPath, out _);
    }

    /// <summary>清除某个文件的所有本地缓存数据，但保留调用方刚写入的新 stamp。</summary>
    private void InvalidateCachedData(string virtualPath, string reason)
    {
        _ram?.RemoveOwner(virtualPath);
        _ssd.Remove(virtualPath, reason);
        _chunks.Invalidate(virtualPath, reason);

        lock (_fillLock)
        {
            if (_fills.TryGetValue(virtualPath, out var session))
            {
                session.Abandon();
                _fills.TryRemove(virtualPath, out _);
            }
        }
    }

    public void Purge()
    {
        lock (_fillLock)
        {
            foreach (var session in _fills.Values) session.Abandon();
            _fills.Clear();
        }

        _stampChecks.Clear();
        _ram?.Clear();
        _ssd.Purge();
        _chunks.Purge();
        _log.Info("缓存已清空");
    }

    public CacheStatsSnapshot Snapshot() =>
        _stats.Snapshot(
            _ssd.TotalBytes, _ssd.Count,
            _chunks.TotalBytes, _chunks.ChunkCount,
            _ram?.TotalBytes ?? 0,
            _ram?.FileStats ?? (0, 0),
            _ram?.ChunkStats ?? (0, 0));

    private void MaybePromote(CacheEntry entry)
    {
        if (_ram == null || !_options.RamCacheEnabled) return;
        if (entry.Length <= 0 || entry.Length > _options.RamMaxFileSizeBytes) return;
        if (entry.Hits < 2) return;
        var ramKey = RamCacheStore.FileKey(entry.VirtualPath);
        if (_ram.Contains(ramKey)) return;

        lock (_promoteLock)
        {
            if (!_promoting.Add(entry.VirtualPath)) return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var bytes = File.ReadAllBytes(entry.BlobPath);
                if (bytes.Length == entry.Length)
                {
                    _ram.Put(ramKey, entry.VirtualPath, entry.Stamp, bytes);
                    _log.Debug($"已提升到 RAM 缓存：{entry.VirtualPath}（{CacheStatsSnapshot.FormatSize(bytes.Length)}）");
                }
            }
            catch (Exception ex)
            {
                _log.Debug($"RAM 提升失败 {entry.VirtualPath}：{ex.Message}");
            }
            finally
            {
                lock (_promoteLock) _promoting.Remove(entry.VirtualPath);
            }
        });
    }

    /// <summary>清理过期的元数据缓存，避免长时间运行后只增不减。</summary>
    private void PruneStampChecks()
    {
        var keepTicks = TimeSpan.FromSeconds(Math.Max(_options.ValidateTtlSeconds, 300)).Ticks;
        var cutoff = DateTime.UtcNow.Ticks - keepTicks;
        foreach (var pair in _stampChecks)
        {
            if (pair.Value.CheckedUtcTicks >= cutoff) continue;
            // 按值删除：期间若有线程刚刷新了同一条记录，不会误删新值。
            ((ICollection<KeyValuePair<string, StampCheck>>)_stampChecks).Remove(pair);
        }
    }

    private void Maintenance()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            _ssd.FlushDirty();
            PruneStampChecks();
            RequestEnforceCapacity();
            var snapshot = Snapshot();
            snapshot.Save(Path.Combine(_options.CacheDirectory, "stats.json"));
            OnStats?.Invoke(snapshot);
        }
        catch (Exception ex)
        {
            _log.Debug($"统计刷新失败：{ex.Message}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try { _timer.Dispose(); } catch { /* ignore */ }

        // 唤醒并等待后台淘汰线程退出；超时就不再等，避免退出被卡住。
        try { _evictSignal.Set(); } catch { /* ignore */ }
        try { _evictThread.Join(TimeSpan.FromSeconds(5)); } catch { /* ignore */ }

        lock (_fillLock)
        {
            foreach (var session in _fills.Values) session.Abandon();
            _fills.Clear();
        }

        try { _ssd.FlushDirty(); } catch { /* ignore */ }
        try { Snapshot().Save(Path.Combine(_options.CacheDirectory, "stats.json")); } catch { /* ignore */ }
        try { _chunks.Dispose(); } catch { /* ignore */ }
        try { _evictSignal.Dispose(); } catch { /* ignore */ }
    }
}
