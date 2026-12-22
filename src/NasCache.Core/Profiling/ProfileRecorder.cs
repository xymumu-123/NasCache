namespace NasCache.Core;

/// <summary>
/// 访问画像记录器：热路径只在内存里累计；写盘、热度结算、裁剪与清理都在后台维护线程完成。
/// 同一份数据按文件/块各存一条，进程归属作为记录内的小表；整体/文件夹/进程只是查询视角。
/// </summary>
public sealed partial class ProfileRecorder : IDisposable
{
    public const string OtherProcess = "other";

    private readonly ProfileOptions _options;
    private readonly Log _log;
    private readonly ProfileStore _store;
    private readonly ProcessNameResolver _resolver = new();
    private readonly object _gate = new();
    private readonly object _flushLock = new();
    private readonly Dictionary<string, FileProfileRecord> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, FileProfileRecord> _fileById = new();
    private readonly Dictionary<string, BlockProfileRecord> _blocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, HashSet<BlockProfileRecord>> _blocksByFile = new();
    private readonly Dictionary<string, ProcessSummaryRecord> _processes = new(StringComparer.OrdinalIgnoreCase);
    private ProfileMeta _meta = new();
    private int _nextFileId = 1;
    private long _blockSizeKbCurrent;
    private Timer? _timer;
    private int _disposed;
    private int _writeFailures;

    public ProfileRecorder(ProfileOptions options, string profileDirectory, Log log, int currentBlockSizeKb = 1024)
    {
        _options = options;
        _options.Normalize();
        _log = log;
        _blockSizeKbCurrent = Math.Clamp(currentBlockSizeKb, 64, 8192);
        _store = new ProfileStore(profileDirectory, log);
        _meta = new ProfileMeta
        {
            Version = 1,
            CreatedSec = NowSec,
            MachineId = Guid.NewGuid().ToString("N"),
        };
    }

    public ProfileOptions Options => _options;
    public bool Enabled => _options.Enabled;
    public string FilePath => _store.FilePath;
    public string DirectoryPath => _store.DirectoryPath;
    public long DiskBytes => _store.CurrentSize;
    public string MachineId => _meta.MachineId;

    public int FileCount { get { lock (_gate) return _files.Count; } }
    public int BlockCount { get { lock (_gate) return _blocks.Count; } }
    public int ProcessCount { get { lock (_gate) return _processes.Count; } }
    public int WriteFailures => Volatile.Read(ref _writeFailures);

    public static long NowSec => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    // ---------- 加载 / 启动 ----------

    /// <summary>从磁盘加载画像并合并到内存；文件不存在时按新画像处理。</summary>
    public void Initialize()
    {
        var loaded = _store.Load();
        lock (_gate)
        {
            if (loaded.Meta.MachineId.Length > 0)
            {
                _meta = loaded.Meta;
                if (_meta.Version <= 0) _meta.Version = 1;
            }
            else
            {
                _meta.CreatedSec = _meta.CreatedSec > 0 ? _meta.CreatedSec : NowSec;
            }
            if (!_meta.BlockSizes.Contains((int)_blockSizeKbCurrent)) _meta.BlockSizes.Add((int)_blockSizeKbCurrent);

            foreach (var file in loaded.Files.Values)
            {
                _files[file.Path] = file;
                if (file.Id >= _nextFileId) _nextFileId = file.Id + 1;
                if (file.Id > 0) _fileById[file.Id] = file;
            }

            foreach (var block in loaded.Blocks)
            {
                if (!_fileById.TryGetValue(block.FileId, out var file)) continue;
                if (block.BlockSizeBytes <= 0 || block.Index < 0) continue;
                block.File = file;
                block.Dirty = false;
                var key = BlockKey(file.Id, block.Index, block.BlockSizeBytes);
                if (!_blocks.TryAdd(key, block)) continue;
                var set = GetBlockSet(file.Id);
                if (set.Add(block))
                {
                    file.BlockCount++;
                    file.BlockBytes += block.BlockLength;
                }
            }

            foreach (var proc in loaded.Processes.Values)
            {
                proc.Dirty = false;
                _processes[proc.Name] = proc;
            }

            // 加载后按当前上限做一次收缩，避免旧文件超过新配置
            var now = NowSec;
            TrimLocked(now);
        }
        _log.Info($"访问画像已加载：{FileCount} 个文件 / {BlockCount} 块 / {ProcessCount} 个进程，" +
                  $"{CacheStatsSnapshot.FormatSize(DiskBytes)}");
    }

    /// <summary>启动后台维护线程（每 FlushIntervalSeconds 结算、追增写盘与裁剪）。</summary>
    public void StartMaintenance()
    {
        if (_timer != null || Volatile.Read(ref _disposed) != 0) return;
        var interval = TimeSpan.FromSeconds(Math.Max(5, _options.FlushIntervalSeconds));
        _timer = new Timer(_ => SafeMaintenance(), null, interval, interval);
    }

    /// <summary>测试用：不启动定时器，手动调用写盘。</summary>
    public void StopMaintenance()
    {
        var timer = Interlocked.Exchange(ref _timer, null);
        try { timer?.Dispose(); } catch { /* ignore */ }
    }

    // ---------- 进程名 ----------

    public string? ResolveProcess(int processId) => _options.Enabled ? _resolver.Resolve(processId) : null;

    // ---------- 热路径记录 ----------

    /// <summary>记录一次真实读取（文件级 + 读取参数 + 进程归属）。</summary>
    public void RecordFileRead(string virtualPath, string? processName, long length, long lastWriteUtcTicks,
        long offset, int bytes, bool sequential, bool firstReadOnHandle)
    {
        if (!_options.Enabled || bytes <= 0) return;
        var path = NormalizePath(virtualPath);
        if (path.Length == 0) return;
        var proc = NormalizeProcessName(processName);
        var now = NowSec;
        var lw = ProfileLimits.ToUnixSeconds(lastWriteUtcTicks);
        var bucket = ProfileHistogram.BucketOf(bytes);

        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var file = GetOrCreateFileLocked(path, length, lw, now, out _);
            if (length > 0) file.Length = length;
            if (lw > 0) file.LastWriteSec = lw;
            if (file.FirstReadSec == 0) file.FirstReadSec = now;
            file.LastReadSec = now;
            file.ReadOps++;
            file.ReadBytes += bytes;
            file.Histogram[bucket]++;
            if (sequential) file.SequentialOps++;
            else file.RandomOps++;
            if (firstReadOnHandle)
            {
                file.OpenCount++;
                file.PendingHeat++;
            }
            file.Dirty = true;

            if (proc != null)
            {
                var attr = GetProcAttrLocked(file.Processes, proc, now, out var added);
                if (firstReadOnHandle)
                {
                    attr.OpenCount++;
                    attr.PendingHeat++;
                }
                attr.ReadOps++;
                attr.ReadBytes += bytes;
                attr.LastReadSec = now;
                file.Dirty = true;

                var summary = GetOrCreateProcessLocked(proc, now);
                if (summary.FirstSec == 0) summary.FirstSec = now;
                summary.LastSec = now;
                summary.ReadOps++;
                summary.ReadBytes += bytes;
                summary.Histogram[bucket]++;
                if (sequential) summary.SequentialOps++;
                else summary.RandomOps++;
                if (firstReadOnHandle)
                {
                    summary.OpenCount++;
                    summary.PendingHeat++;
                    if (added) summary.FileCount++;
                }
                summary.Dirty = true;
            }
        }
    }

    /// <summary>记录一次进入块缓存维度的读取（命中或准入），并用页位图更新有效覆盖。</summary>
    public void RecordBlockRead(string virtualPath, string? processName, long fileLength, long lastWriteUtcTicks,
        int blockIndex, int blockSizeBytes, int offsetInBlock, int bytes)
    {
        if (!_options.Enabled || bytes <= 0 || blockIndex < 0 || blockSizeBytes <= 0) return;
        var path = NormalizePath(virtualPath);
        if (path.Length == 0) return;
        var proc = NormalizeProcessName(processName);
        var now = NowSec;
        var lw = ProfileLimits.ToUnixSeconds(lastWriteUtcTicks);

        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var file = GetOrCreateFileLocked(path, fileLength, lw, now, out _);
            if (fileLength > 0) file.Length = fileLength;
            if (lw > 0) file.LastWriteSec = lw;
            if (file.FirstReadSec == 0) file.FirstReadSec = now;

            var offset = (long)blockIndex * blockSizeBytes;
            var blockLength = (int)Math.Min(blockSizeBytes, Math.Max(0, fileLength - offset));
            if (blockLength <= 0) return;

            var key = BlockKey(file.Id, blockIndex, blockSizeBytes);
            if (!_blocks.TryGetValue(key, out var block))
            {
                EnforceBlockLimitLocked(file, now);
                block = new BlockProfileRecord
                {
                    File = file,
                    FileId = file.Id,
                    Index = blockIndex,
                    Offset = offset,
                    BlockSizeBytes = blockSizeBytes,
                    FirstReadSec = now,
                    HeatUpdatedSec = now,
                };
                _blocks[key] = block;
                GetBlockSet(file.Id).Add(block);
                file.BlockCount++;
                file.BlockBytes += blockLength;
                file.Dirty = true;
            }

            block.LastReadSec = now;
            block.ReadOps++;
            block.RequestedBytes += bytes;
            block.PendingHeat++;
            MarkPages(block, offsetInBlock, bytes, blockLength);
            block.Dirty = true;

            if (proc != null)
            {
                var attr = GetProcAttrLocked(block.Processes, proc, now, out var added);
                attr.ReadOps++;
                attr.LastReadSec = now;
                attr.PendingHeat++;
                block.Dirty = true;

                var summary = GetOrCreateProcessLocked(proc, now);
                if (summary.FirstSec == 0) summary.FirstSec = now;
                summary.LastSec = now;
                if (added) summary.BlockCount++;
                summary.Dirty = true;
            }
        }
    }

    private static void MarkPages(BlockProfileRecord block, int offsetInBlock, int bytes, int blockLength)
    {
        var start = Math.Clamp(offsetInBlock, 0, blockLength);
        var end = Math.Clamp(offsetInBlock + bytes, 0, blockLength);
        if (end <= start) return;

        var pageCount = (block.BlockSizeBytes + ProfileLimits.PageBytes - 1) / ProfileLimits.PageBytes;
        var needed = (pageCount + 7) / 8;
        var pages = block.Pages;
        if (pages == null || pages.Length < needed)
        {
            Array.Resize(ref pages, needed);
            block.Pages = pages;
        }

        var firstPage = start / ProfileLimits.PageBytes;
        var lastPage = (end - 1) / ProfileLimits.PageBytes;
        for (var page = firstPage; page <= lastPage && page < pageCount; page++)
            pages[page >> 3] |= (byte)(1 << (page & 7));
    }

    // ---------- 内存结构辅助 ----------

    private HashSet<BlockProfileRecord> GetBlockSet(int fileId)
    {
        if (!_blocksByFile.TryGetValue(fileId, out var set))
        {
            set = new HashSet<BlockProfileRecord>();
            _blocksByFile[fileId] = set;
        }
        return set;
    }

    private static string BlockKey(int fileId, int index, int blockSizeBytes) => $"{fileId}:{index}:{blockSizeBytes}";

    private static string NormalizePath(string? virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath)) return "";
        var text = virtualPath.Replace('/', '\\').Trim();
        if (!text.StartsWith('\\')) text = "\\" + text;
        if (text.Length > 1) text = text.TrimEnd('\\');
        return text;
    }

    private static string? NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return null;
        var name = processName.Trim();
        if (name.Length > 128) name = name[..128];
        return name;
    }

    private FileProfileRecord GetOrCreateFileLocked(string path, long length, long lastWriteSec, long nowSec, out bool created)
    {
        if (_files.TryGetValue(path, out var existing))
        {
            created = false;
            return existing;
        }

        created = true;
        if (_files.Count >= _options.MaxFiles) EvictWeakestFilesLocked(Math.Max(1, _files.Count - _options.MaxFiles + 1), nowSec);

        var file = new FileProfileRecord
        {
            Id = _nextFileId++,
            Path = path,
            Length = length,
            LastWriteSec = lastWriteSec,
            FirstReadSec = 0,
            LastReadSec = 0,
            HeatUpdatedSec = nowSec,
            Dirty = true,
        };
        _files[path] = file;
        _fileById[file.Id] = file;
        return file;
    }

    private ProcessSummaryRecord GetOrCreateProcessLocked(string name, long nowSec)
    {
        if (_processes.TryGetValue(name, out var existing)) return existing;
        var proc = new ProcessSummaryRecord
        {
            Name = name,
            FirstSec = nowSec,
            HeatUpdatedSec = nowSec,
            Dirty = true,
        };
        _processes[name] = proc;
        return proc;
    }

    private ProcAttribution GetProcAttrLocked(Dictionary<string, ProcAttribution> map, string processName, long nowSec, out bool added)
    {
        var key = processName;
        if (!string.Equals(processName, OtherProcess, StringComparison.OrdinalIgnoreCase) &&
            map.Count >= _options.MaxProcessesPerRecord)
        {
            key = OtherProcess;
        }

        if (map.TryGetValue(key, out var existing))
        {
            added = false;
            return existing;
        }

        var attr = new ProcAttribution
        {
            ProcessName = key,
            HeatUpdatedSec = nowSec,
        };
        map[key] = attr;
        added = true;
        return attr;
    }

    // ---------- 裁剪 ----------

    private void EnforceBlockLimitLocked(FileProfileRecord file, long nowSec)
    {
        // 单文件块上限
        if (_blocksByFile.TryGetValue(file.Id, out var set) && set.Count >= _options.MaxBlocksPerFile)
        {
            var victim = set.OrderBy(b => b.CurrentHeat(nowSec, _options.ActivityHalfLifeDays))
                .ThenBy(b => b.LastReadSec)
                .FirstOrDefault();
            if (victim != null) RemoveBlockLocked(victim);
        }

        // 全局块上限
        if (_blocks.Count >= _options.MaxBlocks)
        {
            var excess = _blocks.Count - _options.MaxBlocks + 1;
            EvictWeakestBlocksLocked(excess, nowSec);
        }
    }

    private void RemoveBlockLocked(BlockProfileRecord block)
    {
        var key = BlockKey(block.File.Id, block.Index, block.BlockSizeBytes);
        if (!_blocks.Remove(key)) return;
        if (_blocksByFile.TryGetValue(block.File.Id, out var set)) set.Remove(block);
        if (block.File != null)
        {
            block.File.BlockCount = Math.Max(0, block.File.BlockCount - 1);
            block.File.BlockBytes = Math.Max(0, block.File.BlockBytes - block.BlockLength);
            block.File.Dirty = true;
        }
    }

    private void RemoveFileLocked(FileProfileRecord file)
    {
        if (!_files.Remove(file.Path)) return;
        _fileById.Remove(file.Id);
        if (_blocksByFile.TryGetValue(file.Id, out var set))
        {
            foreach (var block in set.ToList())
            {
                var key = BlockKey(block.File.Id, block.Index, block.BlockSizeBytes);
                _blocks.Remove(key);
            }
            _blocksByFile.Remove(file.Id);
        }
        file.BlockCount = 0;
        file.BlockBytes = 0;
    }

    private void EvictWeakestBlocksLocked(int count, long nowSec)
    {
        if (count <= 0 || _blocks.Count == 0) return;
        var victims = _blocks.Values
            .OrderBy(b => b.CurrentHeat(nowSec, _options.ActivityHalfLifeDays))
            .ThenBy(b => b.LastReadSec)
            .Take(count)
            .ToList();
        foreach (var block in victims) RemoveBlockLocked(block);
    }

    private void EvictWeakestFilesLocked(int count, long nowSec)
    {
        if (count <= 0 || _files.Count == 0) return;
        var victims = _files.Values
            .OrderBy(f => f.CurrentHeat(nowSec, _options.ActivityHalfLifeDays))
            .ThenBy(f => f.LastReadSec)
            .Take(count)
            .ToList();
        foreach (var file in victims) RemoveFileLocked(file);
    }

    private void TrimLocked(long nowSec)
    {
        if (_options.RetentionDays > 0)
        {
            var cutoff = nowSec - (long)_options.RetentionDays * 86400;
            var expiredFiles = _files.Values.Where(f => f.LastReadSec > 0 && f.LastReadSec < cutoff).ToList();
            foreach (var file in expiredFiles) RemoveFileLocked(file);

            var expiredBlocks = _blocks.Values.Where(b => b.LastReadSec > 0 && b.LastReadSec < cutoff).ToList();
            foreach (var block in expiredBlocks) RemoveBlockLocked(block);

            var expiredProcs = _processes.Values.Where(p => p.LastSec > 0 && p.LastSec < cutoff).ToList();
            foreach (var proc in expiredProcs) _processes.Remove(proc.Name);
        }

        if (_files.Count > _options.MaxFiles)
            EvictWeakestFilesLocked(_files.Count - _options.MaxFiles, nowSec);
        if (_blocks.Count > _options.MaxBlocks)
            EvictWeakestBlocksLocked(_blocks.Count - _options.MaxBlocks, nowSec);
    }

    private void SettleDirtyLocked(long nowSec)
    {
        var halfLife = _options.ActivityHalfLifeDays;
        foreach (var file in _files.Values)
        {
            if (!file.Dirty) continue;
            var heat = file.Heat;
            var updated = file.HeatUpdatedSec;
            var pending = file.PendingHeat;
            ProfileHeat.Settle(ref heat, ref updated, ref pending, nowSec, halfLife);
            file.Heat = heat;
            file.HeatUpdatedSec = updated;
            file.PendingHeat = pending;
            foreach (var attr in file.Processes.Values)
            {
                var ah = attr.Heat;
                var au = attr.HeatUpdatedSec;
                var ap = attr.PendingHeat;
                ProfileHeat.Settle(ref ah, ref au, ref ap, nowSec, halfLife);
                attr.Heat = ah;
                attr.HeatUpdatedSec = au;
                attr.PendingHeat = ap;
            }
        }

        foreach (var block in _blocks.Values)
        {
            if (!block.Dirty) continue;
            var heat = block.Heat;
            var updated = block.HeatUpdatedSec;
            var pending = block.PendingHeat;
            ProfileHeat.Settle(ref heat, ref updated, ref pending, nowSec, halfLife);
            block.Heat = heat;
            block.HeatUpdatedSec = updated;
            block.PendingHeat = pending;
            foreach (var attr in block.Processes.Values)
            {
                var ah = attr.Heat;
                var au = attr.HeatUpdatedSec;
                var ap = attr.PendingHeat;
                ProfileHeat.Settle(ref ah, ref au, ref ap, nowSec, halfLife);
                attr.Heat = ah;
                attr.HeatUpdatedSec = au;
                attr.PendingHeat = ap;
            }
        }

        foreach (var proc in _processes.Values)
        {
            if (!proc.Dirty) continue;
            var heat = proc.Heat;
            var updated = proc.HeatUpdatedSec;
            var pending = proc.PendingHeat;
            ProfileHeat.Settle(ref heat, ref updated, ref pending, nowSec, halfLife);
            proc.Heat = heat;
            proc.HeatUpdatedSec = updated;
            proc.PendingHeat = pending;
        }
    }

    // ---------- 落盘 ----------

    private void SafeMaintenance()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            Flush();
        }
        catch (Exception ex)
        {
            _log.Debug($"访问画像维护失败：{ex.Message}");
        }
    }

    /// <summary>结算热度、裁剪并落盘。可被定时器、卸载或测试调用。</summary>
    public void Flush() => FlushCore(forceCompact: false);

    /// <summary>丢弃磁盘上的画像并只保留空元信息行。</summary>
    public void FlushCompact()
    {
        lock (_gate)
        {
            _store.DeleteFile();
        }
        FlushCore(forceCompact: true);
    }

    private void FlushCore(bool forceCompact)
    {
        if (!_options.Enabled && !forceCompact) return;
        lock (_flushLock)
        {
            List<string> lines;
            bool compact;
            long nowSec;
            List<FileProfileRecord> dirtyFiles = new();
            List<BlockProfileRecord> dirtyBlocks = new();
            List<ProcessSummaryRecord> dirtyProcs = new();

            lock (_gate)
            {
                nowSec = NowSec;
                SettleDirtyLocked(nowSec);
                TrimLocked(nowSec);

                // 超过总大小上限：淘汰最弱的一批再做压缩
                var maxBytes = (long)_options.MaxTotalSizeMb * 1024 * 1024;
                var overSize = _store.CurrentSize > maxBytes;
                if (overSize)
                {
                    var blockCut = Math.Max(1, _blocks.Count / 10);
                    var fileCut = Math.Max(1, _files.Count / 20);
                    EvictWeakestBlocksLocked(blockCut, nowSec);
                    EvictWeakestFilesLocked(fileCut, nowSec);
                    _log.Warn($"访问画像超过 {_options.MaxTotalSizeMb}MB 上限，已裁剪最久未用/低热度记录");
                }

                compact = forceCompact || overSize || _store.ShouldCompact();
                var metaLine = ProfileStore.SerializeMeta(BuildMetaLocked());
                var anyDirty = _files.Values.Any(f => f.Dirty) || _blocks.Values.Any(b => b.Dirty) || _processes.Values.Any(p => p.Dirty);

                if (compact)
                {
                    lines = new List<string>(_files.Count + _blocks.Count + _processes.Count + 1);
                    foreach (var file in _files.Values)
                    {
                        file.Dirty = false;
                        lines.Add(ProfileStore.SerializeFile(file));
                    }
                    foreach (var block in _blocks.Values)
                    {
                        block.Dirty = false;
                        lines.Add(ProfileStore.SerializeBlock(block));
                    }
                    foreach (var proc in _processes.Values)
                    {
                        proc.Dirty = false;
                        lines.Add(ProfileStore.SerializeProcess(proc));
                    }

                    var ok = _store.Compact(metaLine, lines);
                    if (!ok)
                    {
                        Interlocked.Increment(ref _writeFailures);
                        // 保守处理：把这些记录重新标脏，等下一轮重试
                        foreach (var file in _files.Values) file.Dirty = true;
                        foreach (var block in _blocks.Values) block.Dirty = true;
                        foreach (var proc in _processes.Values) proc.Dirty = true;
                    }
                    else if (!_meta.BlockSizes.Contains((int)_blockSizeKbCurrent))
                    {
                        _meta.BlockSizes.Add((int)_blockSizeKbCurrent);
                    }
                    return;
                }

                if (!anyDirty && File.Exists(_store.FilePath)) return;

                lines = new List<string>();
                foreach (var file in _files.Values)
                {
                    if (!file.Dirty) continue;
                    dirtyFiles.Add(file);
                    file.Dirty = false;
                    lines.Add(ProfileStore.SerializeFile(file));
                }
                foreach (var proc in _processes.Values)
                {
                    if (!proc.Dirty) continue;
                    dirtyProcs.Add(proc);
                    proc.Dirty = false;
                    lines.Add(ProfileStore.SerializeProcess(proc));
                }
                foreach (var block in _blocks.Values)
                {
                    if (!block.Dirty) continue;
                    dirtyBlocks.Add(block);
                    block.Dirty = false;
                    lines.Add(ProfileStore.SerializeBlock(block));
                }

                if (!File.Exists(_store.FilePath) || _store.CurrentSize == 0)
                {
                    var ok = _store.Compact(metaLine, lines);
                    if (!ok)
                    {
                        RestoreDirtyLocked(dirtyFiles, dirtyBlocks, dirtyProcs);
                        Interlocked.Increment(ref _writeFailures);
                    }
                    return;
                }

                var appended = _store.Append(lines);
                if (!appended)
                {
                    RestoreDirtyLocked(dirtyFiles, dirtyBlocks, dirtyProcs);
                    Interlocked.Increment(ref _writeFailures);
                }
            }
        }
    }

    private void RestoreDirtyLocked(List<FileProfileRecord> files, List<BlockProfileRecord> blocks, List<ProcessSummaryRecord> procs)
    {
        lock (_gate)
        {
            foreach (var file in files) file.Dirty = true;
            foreach (var block in blocks) block.Dirty = true;
            foreach (var proc in procs) proc.Dirty = true;
        }
    }

    private ProfileMeta BuildMetaLocked() => new()
    {
        Version = 1,
        CreatedSec = _meta.CreatedSec,
        MachineId = _meta.MachineId,
        BlockSizes = _meta.BlockSizes.OrderBy(v => v).ToList(),
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        StopMaintenance();
        try { FlushCore(forceCompact: false); } catch { /* ignore */ }
    }

    // ---------- 查询视图 ----------

    public ProfileOverview GetOverview()
    {
        lock (_gate)
        {
            long readOps = 0, readBytes = 0;
            foreach (var file in _files.Values)
            {
                readOps += file.ReadOps;
                readBytes += file.ReadBytes;
            }
            return new ProfileOverview
            {
                Enabled = _options.Enabled,
                Files = _files.Count,
                Blocks = _blocks.Count,
                Processes = _processes.Count,
                FileBytes = _store.CurrentSize,
                ReadOps = readOps,
                ReadBytes = readBytes,
            };
        }
    }

    public long DiskSizeBytes()
    {
        try { return _store.CurrentSize; }
        catch { return 0; }
    }

    public ProfileDimensionView Query(ProfileDimension dimension, string? target, int topFiles = 100)
    {
        lock (_gate)
        {
            var now = NowSec;
            var halfLife = _options.ActivityHalfLifeDays;
            var targetText = dimension switch
            {
                ProfileDimension.Folder => NormalizeFolderTarget(target),
                ProfileDimension.Process => NormalizeProcessName(target) ?? "",
                _ => "",
            };

            var view = new ProfileDimensionView
            {
                Dimension = dimension,
                Target = targetText,
                TotalFiles = _files.Count,
            };

            var matchedFiles = new List<FileProfileRecord>();
            var matchedBlocks = new List<BlockProfileRecord>();
            var histogram = new long[ProfileHistogram.BucketCount];
            long openCount = 0, readOps = 0, readBytes = 0, lastRead = 0, seq = 0, rand = 0;

            switch (dimension)
            {
                case ProfileDimension.Folder:
                    foreach (var file in _files.Values)
                    {
                        if (!PathMatchesFolder(file.Path, targetText)) continue;
                        matchedFiles.Add(file);
                        openCount += file.OpenCount;
                        readOps += file.ReadOps;
                        readBytes += file.ReadBytes;
                        if (file.LastReadSec > lastRead) lastRead = file.LastReadSec;
                        seq += file.SequentialOps;
                        rand += file.RandomOps;
                        ProfileHistogram.Add(histogram, file.Histogram);
                        foreach (var block in GetBlocksOfFileLocked(file)) matchedBlocks.Add(block);
                    }
                    break;

                case ProfileDimension.Process:
                    if (targetText.Length == 0)
                    {
                        foreach (var file in _files.Values) matchedFiles.Add(file);
                        foreach (var block in _blocks.Values) matchedBlocks.Add(block);
                    }
                    else
                    {
                        foreach (var file in _files.Values)
                        {
                            if (file.Processes.TryGetValue(targetText, out var attr) && (attr.ReadOps > 0 || attr.OpenCount > 0))
                                matchedFiles.Add(file);
                        }
                        foreach (var block in _blocks.Values)
                        {
                            if (block.Processes.TryGetValue(targetText, out var attr) && attr.ReadOps > 0)
                                matchedBlocks.Add(block);
                        }
                        if (_processes.TryGetValue(targetText, out var summary))
                        {
                            openCount = summary.OpenCount;
                            readOps = summary.ReadOps;
                            readBytes = summary.ReadBytes;
                            lastRead = summary.LastSec;
                            seq = summary.SequentialOps;
                            rand = summary.RandomOps;
                            ProfileHistogram.Add(histogram, summary.Histogram);
                        }
                    }
                    break;

                default:
                    foreach (var file in _files.Values)
                    {
                        matchedFiles.Add(file);
                        openCount += file.OpenCount;
                        readOps += file.ReadOps;
                        readBytes += file.ReadBytes;
                        if (file.LastReadSec > lastRead) lastRead = file.LastReadSec;
                        seq += file.SequentialOps;
                        rand += file.RandomOps;
                        ProfileHistogram.Add(histogram, file.Histogram);
                    }
                    foreach (var block in _blocks.Values) matchedBlocks.Add(block);
                    break;
            }

            view.MatchingFiles = matchedFiles.Count;
            view.MatchingBlocks = matchedBlocks.Count;
            view.OpenCount = openCount;
            view.ReadOps = readOps;
            view.ReadBytes = readBytes;
            view.LastReadSec = lastRead;
            view.Utilization = BlockSizeAdvisor.BuildUtilization(matchedBlocks, histogram, readOps, readBytes, seq, rand);
            view.Advice = BlockSizeAdvisor.Advise(view.Utilization, (int)_blockSizeKbCurrent, _options, matchedBlocks);

            // 每个文件的块平均利用率
            var utilByFile = new Dictionary<int, (double Sum, int Count)>();
            foreach (var block in matchedBlocks)
            {
                if (block.BlockLength <= 0) continue;
                utilByFile.TryGetValue(block.File.Id, out var pair);
                utilByFile[block.File.Id] = (pair.Sum + block.Utilization, pair.Count + 1);
            }

            var rows = new List<ProfileFileRow>(matchedFiles.Count);
            foreach (var file in matchedFiles)
            {
                double heat;
                long fOpen, fOps, fBytes, fLast;
                if (dimension == ProfileDimension.Process && targetText.Length > 0)
                {
                    var attr = file.Processes[targetText];
                    heat = ProfileHeat.Decayed(attr.Heat, attr.HeatUpdatedSec, now, halfLife);
                    fOpen = attr.OpenCount;
                    fOps = attr.ReadOps;
                    fBytes = attr.ReadBytes;
                    fLast = attr.LastReadSec;
                }
                else
                {
                    heat = file.CurrentHeat(now, halfLife);
                    fOpen = file.OpenCount;
                    fOps = file.ReadOps;
                    fBytes = file.ReadBytes;
                    fLast = file.LastReadSec;
                }
                utilByFile.TryGetValue(file.Id, out var utilPair);
                rows.Add(new ProfileFileRow
                {
                    Path = file.Path,
                    Length = file.Length,
                    Heat = heat,
                    OpenCount = fOpen,
                    ReadOps = fOps,
                    ReadBytes = fBytes,
                    LastReadSec = fLast,
                    BlockCount = file.BlockCount,
                    AvgUtilization = utilPair.Count > 0 ? utilPair.Sum / utilPair.Count : 0,
                });
            }

            view.TopFiles = rows
                .OrderByDescending(r => r.Heat)
                .ThenByDescending(r => r.LastReadSec)
                .Take(Math.Max(1, topFiles))
                .ToList();
            return view;
        }
    }

    public List<ProfileBlockRow> GetBlockRows(string virtualPath, int top = 200)
    {
        var path = NormalizePath(virtualPath);
        lock (_gate)
        {
            var now = NowSec;
            var halfLife = _options.ActivityHalfLifeDays;
            if (!_files.TryGetValue(path, out var file)) return new List<ProfileBlockRow>();

            return GetBlocksOfFileLocked(file)
                .OrderByDescending(b => b.CurrentHeat(now, halfLife))
                .ThenByDescending(b => b.LastReadSec)
                .Take(Math.Max(1, top))
                .Select(b => new ProfileBlockRow
                {
                    Index = b.Index,
                    Offset = b.Offset,
                    BlockSizeBytes = b.BlockSizeBytes,
                    Heat = b.CurrentHeat(now, halfLife),
                    ReadOps = b.ReadOps,
                    RequestedBytes = b.RequestedBytes,
                    UsefulBytes = b.UsefulBytes,
                    Utilization = b.Utilization,
                    LastReadSec = b.LastReadSec,
                })
                .ToList();
        }
    }

    public List<ProfileProcessRow> ListProcesses()
    {
        lock (_gate)
        {
            var now = NowSec;
            var halfLife = _options.ActivityHalfLifeDays;
            return _processes.Values
                .OrderByDescending(p => ProfileHeat.Decayed(p.Heat, p.HeatUpdatedSec, now, halfLife))
                .ThenByDescending(p => p.LastSec)
                .Select(p => new ProfileProcessRow
                {
                    Name = p.Name,
                    OpenCount = p.OpenCount,
                    ReadOps = p.ReadOps,
                    ReadBytes = p.ReadBytes,
                    LastSec = p.LastSec,
                    Files = p.FileCount,
                    Blocks = p.BlockCount,
                    Heat = ProfileHeat.Decayed(p.Heat, p.HeatUpdatedSec, now, halfLife),
                })
                .ToList();
        }
    }

    public List<ProfileFolderRow> ListFolders(int top = 500)
    {
        lock (_gate)
        {
            var map = new Dictionary<string, ProfileFolderRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in _files.Values)
            {
                var dir = ParentFolder(file.Path);
                if (!map.TryGetValue(dir, out var row))
                {
                    row = new ProfileFolderRow { Path = dir };
                    map[dir] = row;
                }
                row.Files++;
                row.ReadOps += file.ReadOps;
                row.ReadBytes += file.ReadBytes;
            }
            return map.Values
                .OrderByDescending(r => r.ReadBytes)
                .ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
                .Take(Math.Max(1, top))
                .ToList();
        }
    }

    public static string ParentFolder(string path)
    {
        var normalized = NormalizePath(path);
        var idx = normalized.LastIndexOf('\\');
        return idx <= 0 ? "\\" : normalized[..idx];
    }

    public static string NormalizeFolderTarget(string? folder)
    {
        var text = NormalizePath(folder);
        return text.Length == 0 ? "\\" : text;
    }

    public static bool PathMatchesFolder(string path, string folder)
    {
        if (folder.Length == 0 || folder == "\\") return true;
        if (string.Equals(path, folder, StringComparison.OrdinalIgnoreCase)) return true;
        return path.Length > folder.Length &&
               path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) &&
               path[folder.Length] == '\\';
    }

    private IEnumerable<BlockProfileRecord> GetBlocksOfFileLocked(FileProfileRecord file)
    {
        if (_blocksByFile.TryGetValue(file.Id, out var set))
        {
            foreach (var block in set) yield return block;
        }
    }

    // ---------- 清理 ----------

    /// <summary>清空全部画像数据（内存与磁盘）。</summary>
    public void ClearAll()
    {
        lock (_gate)
        {
            _files.Clear();
            _fileById.Clear();
            _blocks.Clear();
            _blocksByFile.Clear();
            _processes.Clear();
            _nextFileId = 1;
            _meta.MachineId = Guid.NewGuid().ToString("N");
            _meta.CreatedSec = NowSec;
            _meta.BlockSizes.Clear();
        }
        FlushCompact();
    }

    public int ClearFolder(string folder)
    {
        var normalized = NormalizeFolderTarget(folder);
        int removed;
        lock (_gate)
        {
            var victims = _files.Values.Where(f => PathMatchesFolder(f.Path, normalized)).ToList();
            removed = victims.Count;
            foreach (var file in victims) RemoveFileLocked(file);
        }
        FlushCompact();
        return removed;
    }

    public int ClearProcess(string processName)
    {
        var name = NormalizeProcessName(processName);
        if (name == null) return 0;
        int affected = 0;
        lock (_gate)
        {
            _processes.Remove(name);
            foreach (var file in _files.Values.ToList())
            {
                if (!file.Processes.Remove(name)) continue;
                affected++;
                file.Dirty = true;
                if (file.Processes.Count == 0)
                    RemoveFileLocked(file);
            }
            foreach (var block in _blocks.Values.ToList())
            {
                if (block.Processes.Remove(name)) block.Dirty = true;
            }
        }
        FlushCompact();
        return affected;
    }
}
