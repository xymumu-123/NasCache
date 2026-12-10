using System.Text;
using System.Text.Json;

namespace NasCache.Core;

/// <summary>池内的一个文件实体：相对路径 + 所在后端 + 基本元数据。</summary>
public sealed record FileRecord(string RelativePath, string BackendId, long Length, long LastWriteUtcTicks);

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
    private readonly object _sync = new();

    private readonly string? _indexFile;
    private bool _disposed;
    private bool _suppressAppend;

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

    public int FileCount
    {
        get { lock (_sync) return _files.Count; }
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
            _dirs.Add("");
        }
    }

    /// <summary>从后端实际内容重建索引。实体路径 = 后端根 + 相对路径。</summary>
    public void RebuildFromDisk(IEnumerable<(string BackendId, string Root)> backends, IEnumerable<string>? exclusions = null)
    {
        Reset();
        var skip = exclusions?.ToArray() ?? Array.Empty<string>();
        _suppressAppend = true;

        try
        {
            foreach (var (backendId, root) in backends)
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
                var prefix = root.TrimEnd('\\');

                foreach (var dir in SafeEnumerate(root, Directory.EnumerateDirectories, skip))
                {
                    var ticks = SafeDirectoryTimeUtcTicks(dir);
                    AddDirectory(ToRelative(prefix, dir), ticks);
                }

                foreach (var file in SafeEnumerate(root, Directory.EnumerateFiles, skip))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        Put(new FileRecord(ToRelative(prefix, file), backendId, info.Length, info.LastWriteTimeUtc.Ticks));
                    }
                    catch (IOException)
                    {
                        // 单个文件读属性失败不影响整体重建
                    }
                }
            }
        }
        finally
        {
            _suppressAppend = false;
        }

        Compact();
    }

    public void Load()
    {
        if (_indexFile == null || !File.Exists(_indexFile)) return;

        foreach (var line in File.ReadLines(_indexFile))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            IndexOp? op;
            try { op = JsonSerializer.Deserialize<IndexOp>(line); }
            catch (JsonException) { continue; }
            if (op?.P == null) continue;

            var rel = Normalize(op.P);
            lock (_sync)
            {
                switch (op.Op)
                {
                    case "put":
                        EnsureDirectoryLocked(ParentOf(rel));
                        if (_files.TryGetValue(rel, out var existing) && op.B == null)
                            _files[rel] = existing with { Length = op.Len, LastWriteUtcTicks = op.T };
                        else
                            _files[rel] = new FileRecord(rel, op.B ?? "", op.Len, op.T);
                        EnsureChildLocked(ParentOf(rel), NameOf(rel));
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
                            EnsureDirectoryLocked(ParentOf(target));
                            _files[target] = moved with { RelativePath = target };
                            EnsureChildLocked(ParentOf(target), NameOf(target));
                        }
                        if (_children.TryGetValue(ParentOf(rel), out var oldSiblings)) oldSiblings.Remove(NameOf(rel));
                        break;
                    case "mkdir":
                        EnsureDirectoryLocked(rel, op.T > 0 ? op.T : null);
                        _dirTimes[rel] = op.T > 0 ? op.T : DateTime.UtcNow.Ticks;
                        break;
                    case "rmdir":
                        _dirs.Remove(rel);
                        _dirTimes.Remove(rel);
                        if (_children.TryGetValue(ParentOf(rel), out var removedSiblings)) removedSiblings.Remove(NameOf(rel));
                        break;
                }
            }
        }

        Compact();
    }

    /// <summary>把追加日志压成一份等价快照。</summary>
    public void Compact()
    {
        if (_indexFile == null) return;

        var builder = new StringBuilder();
        lock (_sync)
        {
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

    private static long SafeDirectoryTimeUtcTicks(string path)
    {
        try { return Directory.GetLastWriteTimeUtc(path).Ticks; }
        catch { return DateTime.UtcNow.Ticks; }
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
        if (_indexFile == null || _disposed || _suppressAppend) return;
        try
        {
            using var stream = new FileStream(_indexFile, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.WriteLine(JsonSerializer.Serialize(op));
        }
        catch (IOException)
        {
            // 索引落盘失败不应阻断文件操作；下次启动会由 RebuildFromDisk 兜底
        }
    }

    private static string ToRelative(string prefix, string fullPath)
    {
        var rel = fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? fullPath[prefix.Length..]
            : fullPath;
        return Normalize(rel);
    }

    private static IEnumerable<string> SafeEnumerate(
        string root, Func<string, string, SearchOption, IEnumerable<string>> enumerate, string[] skip)
    {
        IEnumerable<string> items;
        try
        {
            items = enumerate(root, "*", SearchOption.AllDirectories);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var item in items)
        {
            if (skip.Length > 0)
            {
                var name = Path.GetFileName(item);
                if (PathValidator.IsExcludedName(name, skip)) continue;
            }
            yield return item;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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
