using System.Text;
using System.Text.Json;

namespace NasCache.Core;

/// <summary>池内的一个文件实体：相对路径 + 所在后端 + 基本元数据。</summary>
public sealed record FileRecord(string RelativePath, string BackendId, long Length, long LastWriteUtcTicks);

/// <summary>索引补齐进度。补齐只在后台进行，前台按需枚举单个目录。</summary>
public readonly record struct FillProgress(int DirectoriesDone, int FilesKnown, string CurrentDirectory, bool Completed);

/// <summary>一次索引回放的规模与耗时：回放（读 + 反序列化）与压缩（重写快照）分开计。</summary>
public readonly record struct IndexLoadStats(int Records, long ReplayMs, long CompactMs, bool Compacted)
{
    public long ElapsedMs => ReplayMs + CompactMs;
}

/// <summary>
/// 池的权威索引：相对路径 → 后端。
/// 目录语义也在这里维护，后端只承载文件实体，因此后端离线不影响目录可见性。
/// 实体路径 = 后端根 + 相对路径，所以整份索引可由后端内容完整重建。
/// </summary>
public sealed class PoolIndex : IDisposable
{
    private static readonly StringComparer Cmp = StringComparer.OrdinalIgnoreCase;

    private readonly Dictionary<string, FileRecord> _files = new(Cmp);
    private readonly Dictionary<string, HashSet<string>> _children = new(Cmp);
    private readonly HashSet<string> _dirs = new(Cmp) { "" };
    private readonly Dictionary<string, long> _dirTimes = new(Cmp);

    /// <summary>
    /// 已完整枚举过的「后端 × 目录」。粒度必须到后端，否则一个后端离线时
    /// 会被误判成"该目录为空"，导致它上面的文件永久不可见。
    /// </summary>
    private readonly Dictionary<string, HashSet<string>> _enumerated = new(Cmp);

    /// <summary>
    /// 后端 Id → 规范化根路径。索引里的每条文件记录只带后端 Id，
    /// 若 Id 与物理根路径的绑定不记录在案，切换路径或复用 Id 时旧记录会被当成新路径的内容。
    /// </summary>
    private readonly Dictionary<string, string> _backendRoots = new(Cmp);

    private readonly object _sync = new();
    private readonly object _appendSync = new();
    private readonly List<string> _appendBuffer = new();
    private const int AppendBatch = 256;

    private readonly string? _indexFile;
    private bool _disposed;

    public PoolIndex(string? metadataRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(metadataRoot))
        {
            Directory.CreateDirectory(metadataRoot);
            _indexFile = Path.Combine(metadataRoot, "index.jsonl");
        }
    }

    public bool Persisted => _indexFile != null;

    /// <summary>索引文件是否已经存在。首次运行（或索引被删除）时为 false，需要从后端重建。</summary>
    public bool HasSnapshot => _indexFile != null && File.Exists(_indexFile);

    /// <summary>索引里登记过的「后端 Id → 根路径」绑定。</summary>
    public IReadOnlyDictionary<string, string> BackendRoots
    {
        get { lock (_sync) return new Dictionary<string, string>(_backendRoots, Cmp); }
    }

    /// <summary>索引记录到的后端 Id 集合（绑定、文件归属、枚举标记三者的并集）。</summary>
    public IReadOnlyCollection<string> KnownBackendIds()
    {
        lock (_sync)
        {
            var ids = new HashSet<string>(_backendRoots.Keys, Cmp);
            foreach (var record in _files.Values) ids.Add(record.BackendId);
            foreach (var id in _enumerated.Keys) ids.Add(id);
            return ids;
        }
    }

    /// <summary>
    /// 索引登记的绑定是否与当前配置完全一致（Id 集合相同，且每个 Id 的根路径相同）。
    /// 没有绑定记录的老索引一律视为不一致，交给调用方重置重建。
    /// </summary>
    public bool BackendsMatch(IReadOnlyList<(string Id, string Root)> backends)
    {
        lock (_sync)
        {
            if (_backendRoots.Count == 0) return false;
            if (_backendRoots.Count != backends.Count) return false;

            foreach (var (id, root) in backends)
            {
                if (!_backendRoots.TryGetValue(id, out var known)) return false;
                if (!string.Equals(known, NormalizeRoot(root), StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }
    }

    /// <summary>登记「后端 Id → 根路径」绑定并落盘。用于首次使用或对账一致时刷新绑定。</summary>
    public void BindBackends(IReadOnlyList<(string Id, string Root)> backends)
    {
        lock (_sync)
        {
            foreach (var (id, root) in backends) _backendRoots[id] = NormalizeRoot(root);
        }
        foreach (var (id, root) in backends)
        {
            Append(new IndexOp { Op = "backend", B = id, P = NormalizeRoot(root) });
        }
    }

    /// <summary>
    /// 后端集合或根路径变化时重置索引：清空全部文件归属、枚举标记与绑定，
    /// 换成新配置的绑定并截断索引文件，之后由后台补齐从后端实际内容重建。
    /// 宁可重扫，也不能让旧后端的记录残留到新配置里。
    /// </summary>
    public void ResetForBackends(IReadOnlyList<(string Id, string Root)> backends)
    {
        Reset();
        TruncateIndexFile();
        BindBackends(backends);
        Compact();
    }

    private static string NormalizeRoot(string? root) => (root ?? string.Empty).TrimEnd('\\');

    public int FileCount
    {
        get { lock (_sync) return _files.Count; }
    }

    /// <summary>已知目录数量（不含根），用于进度显示。</summary>
    public int DirectoryCount
    {
        get { lock (_sync) return Math.Max(0, _dirs.Count - 1); }
    }

    public IReadOnlyList<string> Directories
    {
        get { lock (_sync) return _dirs.Where(d => d.Length > 0).OrderBy(d => d, Cmp).ToList(); }
    }

    public static string Normalize(string? relativePath) =>
        (relativePath ?? string.Empty).Replace('/', '\\').Trim('\\');

    public static string ParentOf(string relativePath)
    {
        var index = relativePath.LastIndexOf('\\');
        return index < 0 ? string.Empty : relativePath[..index];
    }

    public static string NameOf(string relativePath)
    {
        var index = relativePath.LastIndexOf('\\');
        return index < 0 ? relativePath : relativePath[(index + 1)..];
    }

    public FileRecord? TryGet(string? relativePath)
    {
        var key = Normalize(relativePath);
        lock (_sync) return _files.TryGetValue(key, out var record) ? record : null;
    }

    public bool ContainsDirectory(string? relativePath)
    {
        var key = Normalize(relativePath);
        lock (_sync) return _dirs.Contains(key);
    }

    /// <summary>目录的最后写入时间（UTC ticks）。未知时返回 0。</summary>
    public long DirectoryTimeUtcTicks(string? relativePath)
    {
        var key = Normalize(relativePath);
        lock (_sync) return _dirTimes.TryGetValue(key, out var ticks) ? ticks : 0;
    }

    public IReadOnlyList<string> ListNames(string? relativeDir)
    {
        var key = Normalize(relativeDir);
        lock (_sync)
        {
            return _children.TryGetValue(key, out var set)
                ? set.OrderBy(n => n, Cmp).ToList()
                : Array.Empty<string>();
        }
    }

    /// <summary>某目录下已被索引登记的直属子目录。</summary>
    public IReadOnlyList<string> ListChildDirectories(string? relativeDir)
    {
        var key = Normalize(relativeDir);
        lock (_sync)
        {
            if (!_children.TryGetValue(key, out var set)) return Array.Empty<string>();

            var result = new List<string>();
            foreach (var name in set)
            {
                var childRel = key.Length == 0 ? name : key + "\\" + name;
                if (_dirs.Contains(childRel)) result.Add(childRel);
            }
            return result;
        }
    }

    /// <summary>该后端上的这个目录是否已经完整枚举过。</summary>
    public bool IsEnumerated(string backendId, string? relativeDir)
    {
        var key = Normalize(relativeDir);
        lock (_sync)
        {
            return _enumerated.TryGetValue(backendId, out var set) && set.Contains(key);
        }
    }

    /// <summary>标记「后端 × 目录」已枚举。只应在枚举成功（含目录不存在）后调用。</summary>
    public void MarkEnumerated(string backendId, string? relativeDir)
    {
        var key = Normalize(relativeDir);
        lock (_sync)
        {
            if (!_enumerated.TryGetValue(backendId, out var set))
            {
                set = new HashSet<string>(Cmp);
                _enumerated[backendId] = set;
            }
            if (!set.Add(key)) return;
        }
        Append(new IndexOp { Op = "enum", B = backendId, P = key });
    }

    /// <summary>该目录是否所有给定后端都已枚举过（用于判断能否跳过补齐）。</summary>
    public bool IsEnumeratedEverywhere(IEnumerable<string> backendIds, string? relativeDir)
    {
        var key = Normalize(relativeDir);
        lock (_sync)
        {
            foreach (var id in backendIds)
            {
                if (!_enumerated.TryGetValue(id, out var set) || !set.Contains(key)) return false;
            }
            return true;
        }
    }

    public void Put(FileRecord record)
    {
        var rel = Normalize(record.RelativePath);
        if (rel.Length == 0) return;

        lock (_sync)
        {
            EnsureDirectoryLocked(ParentOf(rel));
            _files[rel] = record with { RelativePath = rel };
            EnsureChildLocked(ParentOf(rel), NameOf(rel));
        }
        Append(new IndexOp { Op = "put", P = rel, B = record.BackendId, Len = record.Length, T = record.LastWriteUtcTicks });
    }

    public void UpdateMetadata(string? relativePath, long length, long lastWriteUtcTicks)
    {
        var rel = Normalize(relativePath);
        lock (_sync)
        {
            if (!_files.TryGetValue(rel, out var record)) return;
            _files[rel] = record with { Length = length, LastWriteUtcTicks = lastWriteUtcTicks };
        }
        Append(new IndexOp { Op = "put", P = rel, B = null, Len = length, T = lastWriteUtcTicks });
    }

    public bool Remove(string? relativePath)
    {
        var rel = Normalize(relativePath);
        bool removed;
        lock (_sync)
        {
            removed = _files.Remove(rel);
            if (removed && _children.TryGetValue(ParentOf(rel), out var siblings)) siblings.Remove(NameOf(rel));
        }
        if (removed) Append(new IndexOp { Op = "del", P = rel });
        return removed;
    }

    public void Rename(string? from, string? to)
    {
        var oldPath = Normalize(from);
        var newPath = Normalize(to);
        if (oldPath.Length == 0 || newPath.Length == 0 || string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
            return;

        lock (_sync)
        {
            if (!_files.TryGetValue(oldPath, out var record)) return;
            _files.Remove(oldPath);
            if (_children.TryGetValue(ParentOf(oldPath), out var siblings)) siblings.Remove(NameOf(oldPath));

            EnsureDirectoryLocked(ParentOf(newPath));
            _files[newPath] = record with { RelativePath = newPath };
            EnsureChildLocked(ParentOf(newPath), NameOf(newPath));
        }
        Append(new IndexOp { Op = "ren", P = oldPath, To = newPath });
    }

    /// <summary>列出某目录下（含子目录）的所有文件记录。</summary>
    public IReadOnlyList<FileRecord> FilesUnder(string? relativePath)
    {
        var rel = Normalize(relativePath);
        var prefix = rel.Length == 0 ? string.Empty : rel + "\\";
        lock (_sync)
        {
            return _files.Values
                .Where(r => prefix.Length == 0 || r.RelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }

    /// <summary>
    /// 目录改名：整棵子树在索引内平移，文件仍归属各自后端。
    /// 物理搬运由调用方完成；这里只保证索引与新的实体路径一致。
    /// </summary>
    public bool RenameDirectory(string? from, string? to)
    {
        var oldPath = Normalize(from);
        var newPath = Normalize(to);
        if (oldPath.Length == 0 || newPath.Length == 0) return false;
        if (string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase)) return true;

        lock (_sync)
        {
            if (!_dirs.Contains(oldPath)) return false;

            var oldPrefix = oldPath + "\\";
            var dirs = _dirs
                .Where(d => string.Equals(d, oldPath, StringComparison.OrdinalIgnoreCase) ||
                            d.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var files = _files.Values
                .Where(r => r.RelativePath.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var times = dirs.ToDictionary(
                d => d,
                d => _dirTimes.TryGetValue(d, out var ticks) ? ticks : DateTime.UtcNow.Ticks,
                Cmp);

            foreach (var dir in dirs)
            {
                _dirs.Remove(dir);
                _dirTimes.Remove(dir);
            }

            foreach (var key in _children.Keys
                         .Where(k => string.Equals(k, oldPath, StringComparison.OrdinalIgnoreCase) ||
                                k.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                         .ToList())
            {
                _children.Remove(key);
            }

            if (_children.TryGetValue(ParentOf(oldPath), out var oldSiblings)) oldSiblings.Remove(NameOf(oldPath));
            foreach (var file in files) _files.Remove(file.RelativePath);

            EnsureDirectoryLocked(ParentOf(newPath));

            foreach (var dir in dirs.OrderBy(d => d.Length))
            {
                var renamed = newPath + dir[oldPath.Length..];
                _dirs.Add(renamed);
                _dirTimes[renamed] = times[dir];
            }

            foreach (var dir in dirs)
            {
                var renamed = newPath + dir[oldPath.Length..];
                EnsureChildLocked(ParentOf(renamed), NameOf(renamed));
            }

            foreach (var file in files)
            {
                var renamed = newPath + file.RelativePath[oldPath.Length..];
                _files[renamed] = file with { RelativePath = renamed };
                EnsureChildLocked(ParentOf(renamed), NameOf(renamed));
            }
        }

        // 整树平移是一次性的结构变更，直接重写快照比追加大量细粒度操作更简单可靠。
        Compact();
        return true;
    }

    public void AddDirectory(string? relativePath, long? timeUtcTicks = null)
    {
        var rel = Normalize(relativePath);
        var ticks = timeUtcTicks ?? DateTime.UtcNow.Ticks;
        lock (_sync)
        {
            EnsureDirectoryLocked(rel, ticks);
            _dirTimes[rel] = ticks;
        }
        if (rel.Length > 0) Append(new IndexOp { Op = "mkdir", P = rel, T = ticks });
    }

    /// <summary>只在目录为空时删除；目录不存在返回 true（幂等）。</summary>
    public bool RemoveDirectory(string? relativePath)
    {
        var rel = Normalize(relativePath);
        if (rel.Length == 0) return false;

        lock (_sync)
        {
            if (_children.TryGetValue(rel, out var set) && set.Count > 0) return false;
            if (!_dirs.Remove(rel)) return true;
            _dirTimes.Remove(rel);
            if (_children.TryGetValue(ParentOf(rel), out var siblings)) siblings.Remove(NameOf(rel));
        }
        Append(new IndexOp { Op = "rmdir", P = rel });
        return true;
    }

    public void Reset()
    {
        lock (_sync)
        {
            _files.Clear();
            _children.Clear();
            _dirs.Clear();
            _dirTimes.Clear();
            _enumerated.Clear();
            _backendRoots.Clear();
            _dirs.Add("");
        }
    }

    private static readonly EnumerationOptions EntryOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private static readonly EnumerationOptions SubtreeOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        ReturnSpecialDirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    /// <summary>
    /// 递归枚举一整棵子树并写入索引，属性随枚举一起返回。
    /// 用于后台补齐：一次调用扫完一层目录树，比逐目录请求省掉大量固定开销。
    /// </summary>
    public bool ScanSubtree(string backendId, string root, string relativeDir, IReadOnlyList<string>? exclusions = null)
    {
        var rel = Normalize(relativeDir);
        var physical = rel.Length == 0 ? root : Path.Combine(root, rel);

        DirectoryInfo directory;
        try
        {
            directory = new DirectoryInfo(physical);
            if (!directory.Exists)
            {
                MarkEnumerated(backendId, rel);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }

        var children = new List<string>();
        try
        {
            foreach (var entry in directory.EnumerateFileSystemInfos("*", SubtreeOptions))
            {
                if (exclusions is { Count: > 0 } && PathValidator.IsExcludedName(entry.Name, exclusions)) continue;

                var childRel = ToRelative(root, entry.FullName);
                if (childRel.Length == 0) continue;

                if (entry is DirectoryInfo)
                {
                    AddDirectory(childRel, SafeEntryTicks(entry));
                    children.Add(childRel);
                    continue;
                }

                long length = 0, ticks = 0;
                try
                {
                    if (entry is FileInfo file)
                    {
                        length = file.Length;
                        ticks = file.LastWriteTimeUtc.Ticks;
                    }
                }
                catch (IOException)
                {
                    // 单个文件取属性失败不影响整体
                }

                Put(new FileRecord(childRel, backendId, length, ticks));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 网络中断一类：已写入的条目保留，但不标记已枚举，下次整棵重扫（写入是幂等的）。
            return false;
        }

        MarkEnumerated(backendId, rel);
        foreach (var child in children) MarkEnumerated(backendId, child);
        return true;
    }

    private static string ToRelative(string prefix, string fullPath)
    {
        var rel = fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? fullPath[prefix.Length..]
            : fullPath;
        return Normalize(rel);
    }

    /// <summary>
    /// 枚举一个目录（单层）并写入索引，属性随枚举一起返回，不额外发请求。
    /// 返回 true 表示该「后端 × 目录」已被标记为已枚举。
    /// </summary>
    public bool ScanDirectory(string backendId, string root, string relativeDir, IReadOnlyList<string>? exclusions = null)
    {
        var rel = Normalize(relativeDir);
        var physical = rel.Length == 0 ? root : Path.Combine(root, rel);

        DirectoryInfo directory;
        try
        {
            directory = new DirectoryInfo(physical);
            if (!directory.Exists)
            {
                // 目录在该后端上不存在：这个后端在这部分就是空的，记为已枚举。
                MarkEnumerated(backendId, rel);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }

        var entries = new List<FileSystemInfo>();
        try
        {
            foreach (var entry in directory.EnumerateFileSystemInfos("*", EntryOptions))
                entries.Add(entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 目录存在但读不了（权限不足、设备掉线）：不标记，留给下次重试。
            return false;
        }

        foreach (var entry in entries)
        {
            if (exclusions is { Count: > 0 } && PathValidator.IsExcludedName(entry.Name, exclusions)) continue;

            var childRel = rel.Length == 0 ? entry.Name : rel + "\\" + entry.Name;
            if (entry is DirectoryInfo)
            {
                AddDirectory(childRel, SafeEntryTicks(entry));
                continue;
            }

            long length = 0, ticks = 0;
            try
            {
                if (entry is FileInfo file)
                {
                    length = file.Length;
                    ticks = file.LastWriteTimeUtc.Ticks;
                }
            }
            catch (IOException)
            {
                // 单个文件取属性失败不影响整体
            }

            Put(new FileRecord(childRel, backendId, length, ticks));
        }

        MarkEnumerated(backendId, rel);
        return true;
    }

    private static long SafeEntryTicks(FileSystemInfo entry)
    {
        try { return entry.LastWriteTimeUtc.Ticks; }
        catch { return DateTime.UtcNow.Ticks; }
    }

    /// <summary>
    /// 后台补齐索引。以「顶层目录」为批次递归扫描：一次调用扫完一整棵子树，
    /// 既有单遍递归的吞吐，又能在中断后跳过已完成的批次。
    /// 已标记的「后端 × 目录」直接跳过，所以可中断、可续扫。
    /// </summary>
    public int FillFromDisk(
        IReadOnlyList<(string BackendId, string Root)> backends,
        IReadOnlyList<string>? exclusions,
        CancellationToken cancellationToken = default,
        IProgress<FillProgress>? progress = null,
        bool reset = false)
    {
        if (reset)
        {
            Reset();
            TruncateIndexFile();
        }

        var batches = 0;

        foreach (var (backendId, root) in backends)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var normalizedRoot = root.TrimEnd('\\');
            if (string.IsNullOrWhiteSpace(normalizedRoot) || !Directory.Exists(normalizedRoot))
                continue;

            // 根目录单独扫一层，先拿到顶层目录清单。
            if (!IsEnumerated(backendId, string.Empty))
                ScanDirectory(backendId, normalizedRoot, string.Empty, exclusions);

            batches++;
            progress?.Report(new FillProgress(DirectoryCount, FileCount, string.Empty, false));

            // 再逐个顶层目录递归：目录结构是各后端的并集，每个后端都要对齐整棵树。
            foreach (var top in ListChildDirectories(string.Empty).ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsEnumerated(backendId, top)) continue;

                ScanSubtree(backendId, normalizedRoot, top, exclusions);
                batches++;

                if (batches % 200 == 0)
                {
                    Compact();
                    progress?.Report(new FillProgress(DirectoryCount, FileCount, top, false));
                }
            }
        }

        FlushAppend();
        Compact();
        progress?.Report(new FillProgress(DirectoryCount, FileCount, string.Empty, true));
        return batches;
    }

    /// <summary>从后端实际内容重建索引（显式维护操作，会清空现有索引）。</summary>
    public void RebuildFromDisk(IEnumerable<(string BackendId, string Root)> backends, IEnumerable<string>? exclusions = null)
    {
        FillFromDisk(backends.ToList(), exclusions?.ToList(), CancellationToken.None, null, reset: true);
    }

    private void TruncateIndexFile()
    {
        if (_indexFile == null) return;
        FlushAppend();
        try
        {
            File.WriteAllText(_indexFile, string.Empty);
            // 清空后快照标记必须失效，否则长度恰好为 0 时会被当成「已压缩」。
            if (File.Exists(SnapshotStampPath)) File.Delete(SnapshotStampPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            /* 写不了就保留旧内容，Compact 会覆盖 */
        }
    }

    /// <summary>最近一次 <see cref="Load"/> 的规模与耗时，用于判断首次挂载的等待来自哪里。</summary>
    public IndexLoadStats LastLoadStats { get; private set; }

    public void Load()
    {
        if (_indexFile == null || !File.Exists(_indexFile)) return;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var records = 0;

        // 整段只持一次锁：早先逐条 lock、每条都重新拆一遍父目录链，
        // 二十万条时挂载会明显变慢（拆链是每条 4~6 次分配 + 哈希）。
        // Load 只发生在启动期，这里没有并发消费者需要抢锁。
        lock (_sync)
        {
            using var stream = new FileStream(_indexFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0) continue;
                IndexOp? op;
                try { op = JsonSerializer.Deserialize<IndexOp>(line); }
                catch (JsonException) { continue; }
                if (op?.P == null) continue;

                ApplyLocked(op);
                records++;
            }
        }

        var replayMs = watch.ElapsedMilliseconds;
        var compactMs = 0L;

        // 文件已经是上一次压缩出来的快照（期间没有任何追加写入）时，重写一遍
        // 只是把同样的 20 万行再序列化一次。压缩是纯本地的，但要几秒，能省就省。
        var compacted = false;
        if (!IsCleanSnapshot())
        {
            var compactWatch = System.Diagnostics.Stopwatch.StartNew();
            Compact();
            compactMs = compactWatch.ElapsedMilliseconds;
            compacted = true;
        }

        LastLoadStats = new IndexLoadStats(records, replayMs, compactMs, compacted);
    }

    private void ApplyLocked(IndexOp op)
    {
        var rel = Normalize(op.P!);
        switch (op.Op)
        {
            case "backend":
                // 根路径按原值保存：Normalize() 会把 UNC 前导反斜杠去掉，不能复用到路径上。
                if (op.B != null) _backendRoots[op.B] = NormalizeRoot(op.P!);
                break;
            case "put":
                var parent = ParentOf(rel);
                EnsureParentLocked(parent);
                if (_files.TryGetValue(rel, out var existing) && op.B == null)
                    _files[rel] = existing with { Length = op.Len, LastWriteUtcTicks = op.T };
                else
                    _files[rel] = new FileRecord(rel, op.B ?? "", op.Len, op.T);
                EnsureChildLocked(parent, NameOf(rel));
                break;
            case "del":
                _files.Remove(rel);
                if (_children.TryGetValue(ParentOf(rel), out var siblings)) siblings.Remove(NameOf(rel));
                break;
            case "ren":
                if (op.To == null) break;
                var target = Normalize(op.To);
                if (_files.Remove(rel, out var moved))
                {
                    EnsureParentLocked(ParentOf(target));
                    _files[target] = moved with { RelativePath = target };
                    EnsureChildLocked(ParentOf(target), NameOf(target));
                }
                if (_children.TryGetValue(ParentOf(rel), out var oldSiblings)) oldSiblings.Remove(NameOf(rel));
                break;
            case "mkdir":
                EnsureDirectoryLocked(rel, op.T > 0 ? op.T : null);
                _dirTimes[rel] = op.T > 0 ? op.T : DateTime.UtcNow.Ticks;
                break;
            case "enum":
                if (op.B == null) break;
                if (!_enumerated.TryGetValue(op.B, out var enumSet))
                {
                    enumSet = new HashSet<string>(Cmp);
                    _enumerated[op.B] = enumSet;
                }
                enumSet.Add(rel);
                break;
            case "rmdir":
                _dirs.Remove(rel);
                _dirTimes.Remove(rel);
                if (_children.TryGetValue(ParentOf(rel), out var removedSiblings)) removedSiblings.Remove(NameOf(rel));
                break;
        }
    }

    /// <summary>
    /// 回放时确认父目录已登记：只做一次哈希查询，命中就跳过拆链（快照按路径排序，命中率很高）。
    /// 目录被 rmdir 之后又出现 put 的情况会重建，语义与逐条 EnsureDirectoryLocked 一致。
    /// </summary>
    private void EnsureParentLocked(string parent)
    {
        // _dirs 的不变式：一个目录在表里，它的整条祖先链也在表里
        // （只由 EnsureDirectoryLocked 逐段登记）。所以一次哈希查询就够。
        if (parent.Length == 0) return;
        if (_dirs.Contains(parent)) return;
        EnsureDirectoryLocked(parent);
    }

    /// <summary>把追加日志压成一份等价快照。</summary>
    public void Compact()
    {
        if (_indexFile == null) return;

        FlushAppend();

        var builder = new StringBuilder();
        lock (_sync)
        {
            // 绑定必须落在快照里，否则下次启动无法判断索引是否还属于这套后端。
            foreach (var (id, root) in _backendRoots.OrderBy(k => k.Key, Cmp))
            {
                builder.AppendLine(JsonSerializer.Serialize(new IndexOp { Op = "backend", B = id, P = root }));
            }
            foreach (var (backendId, set) in _enumerated)
            {
                foreach (var dir in set.OrderBy(d => d, Cmp))
                {
                    builder.AppendLine(JsonSerializer.Serialize(new IndexOp { Op = "enum", B = backendId, P = dir }));
                }
            }
            foreach (var dir in _dirs.Where(d => d.Length > 0).OrderBy(d => d, Cmp))
            {
                var ticks = _dirTimes.TryGetValue(dir, out var t) ? t : 0;
                builder.AppendLine(JsonSerializer.Serialize(new IndexOp { Op = "mkdir", P = dir, T = ticks }));
            }
            foreach (var record in _files.Values.OrderBy(r => r.RelativePath, Cmp))
            {
                builder.AppendLine(JsonSerializer.Serialize(new IndexOp
                {
                    Op = "put",
                    P = record.RelativePath,
                    B = record.BackendId,
                    Len = record.Length,
                    T = record.LastWriteUtcTicks,
                }));
            }
        }

        var tmp = _indexFile + ".tmp";
        File.WriteAllText(tmp, builder.ToString());
        File.Move(tmp, _indexFile, overwrite: true);
        WriteSnapshotStamp();
    }

    /// <summary>快照标记文件名。内容是压缩后文件的字节数。</summary>
    private string SnapshotStampPath => _indexFile + ".stamp";

    /// <summary>
    /// 记录「当前文件正好是一次压缩的产物」。追加写入会改变长度，
    /// 因此长度不一致就说明日志里还有增量记录，必须再压一次。
    /// </summary>
    private void WriteSnapshotStamp()
    {
        if (_indexFile == null) return;
        try
        {
            File.WriteAllText(SnapshotStampPath,
                new FileInfo(_indexFile).Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 写不了标记只意味着下次启动会白压一遍，不影响正确性
        }
    }

    private bool IsCleanSnapshot()
    {
        if (_indexFile == null) return false;
        try
        {
            if (!File.Exists(SnapshotStampPath)) return false;
            if (!long.TryParse(File.ReadAllText(SnapshotStampPath).Trim(), out var snapshotLength)) return false;
            return snapshotLength == new FileInfo(_indexFile).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void EnsureDirectoryLocked(string relativePath, long? timeUtcTicks = null)
    {
        if (relativePath.Length == 0) return;

        var ticks = timeUtcTicks ?? DateTime.UtcNow.Ticks;
        var segments = relativePath.Split('\\');
        var current = "";
        foreach (var segment in segments)
        {
            var parent = current;
            current = current.Length == 0 ? segment : current + "\\" + segment;
            if (!_dirs.Add(current)) continue;
            _dirTimes[current] = ticks;
            EnsureChildLocked(parent, segment);
        }
    }

    private void EnsureChildLocked(string parent, string name)
    {
        if (!_children.TryGetValue(parent, out var set))
        {
            set = new HashSet<string>(Cmp);
            _children[parent] = set;
        }
        set.Add(name);
    }

    private void Append(IndexOp op)
    {
        if (_indexFile == null || _disposed) return;

        var line = JsonSerializer.Serialize(op);
        bool shouldFlush;
        lock (_appendSync)
        {
            _appendBuffer.Add(line);
            shouldFlush = _appendBuffer.Count >= AppendBatch;
        }
        if (shouldFlush) FlushAppend();
    }

    /// <summary>
    /// 把缓冲区里的追加记录一次写盘。逐条开关文件在补齐几十万文件时开销很大，
    /// 批量写入后中断最多丢一批，已扫目录的标记不会回退。
    /// </summary>
    public void FlushAppend()
    {
        if (_indexFile == null) return;

        string[] lines;
        lock (_appendSync)
        {
            if (_appendBuffer.Count == 0) return;
            lines = _appendBuffer.ToArray();
            _appendBuffer.Clear();
        }

        try
        {
            using var stream = new FileStream(_indexFile, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            foreach (var line in lines) writer.WriteLine(line);
        }
        catch (IOException)
        {
            // 落盘失败不应阻断文件操作；索引可由后端内容重建
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        FlushAppend();
        if (_indexFile != null) Compact();
    }

    private sealed class IndexOp
    {
        public string Op { get; set; } = "";
        public string? P { get; set; }
        public string? To { get; set; }
        public string? B { get; set; }
        public long Len { get; set; }
        public long T { get; set; }
    }
}
