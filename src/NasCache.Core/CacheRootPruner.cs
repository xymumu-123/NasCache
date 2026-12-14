using System.Text.RegularExpressions;

namespace NasCache.Core;

/// <summary>一个可清理的缓存子目录（无主：不在当前后端列表里）。</summary>
public sealed record PruneCandidate(string Path, string Name, long Bytes, int Files, string? SkipReason = null);

/// <summary>清理结果。<see cref="DryRun"/> 为真时只统计不删除。</summary>
public sealed record PruneResult(
    bool DryRun,
    IReadOnlyList<PruneCandidate> Targets,
    IReadOnlyList<PruneCandidate> Removed,
    IReadOnlyList<PruneCandidate> Failed,
    IReadOnlyList<PruneCandidate> Skipped,
    long FreedBytes,
    string? AbortReason = null)
{
    public int RemovedCount => Removed.Count;
    public int FailedCount => Failed.Count;
    public int SkippedCount => Skipped.Count;
    public long TargetBytes => Targets.Sum(t => t.Bytes);
}

/// <summary>
/// 缓存根目录下的无主后端缓存子目录清理。
///
/// 只处理「长得像后端缓存目录」（<c>b</c> + 8 位十六进制，即
/// <see cref="PoolOptions.BackendIdFor"/> 的形状）且不在当前后端列表里的目录；
/// 后端 Id 从 v0.3.2 起由路径派生，改过路径或删过后端后旧目录会失去归属，
/// 一直占着 SSD 又永远不会再被读写。
///
/// 安全边界：
/// - 后端列表为空时整体放弃（配置异常时宁可什么都不删）；
/// - 目录本身或内部任一重解析点（符号链接/联接）一律跳过，避免删到目录树之外；
/// - 只删缓存根的直接子目录，根目录本身永远不删。
/// </summary>
public static class CacheRootPruner
{
    // BackendIdFor 取 SHA256 前 8 字节转十六进制 → "b" + 16 位小写十六进制。
    private static readonly Regex BackendDirectoryName =
        new("^b[0-9a-f]{16}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>目录名是否是后端缓存目录的形状。</summary>
    public static bool LooksLikeBackendCacheDirectory(string? name) =>
        name != null && BackendDirectoryName.IsMatch(name);

    /// <summary>只看有几个无主目录，不统计大小（挂载路径上用这个，避免遍历几十万文件）。</summary>
    public static int CountOrphans(string? cacheRoot, IEnumerable<string> knownBackendIds)
    {
        var root = PathValidator.Normalize(cacheRoot);
        if (root.Length == 0 || !Directory.Exists(root)) return 0;
        var known = new HashSet<string>(knownBackendIds ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        var count = 0;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(dir.TrimEnd('\\', '/'));
            if (LooksLikeBackendCacheDirectory(name) && !known.Contains(name)) count++;
        }
        return count;
    }

    /// <summary>列出缓存根下与当前后端对不上的子目录（不删除）。</summary>
    public static IReadOnlyList<PruneCandidate> Find(string? cacheRoot, IEnumerable<string> knownBackendIds)
    {
        var result = new List<PruneCandidate>();
        var root = PathValidator.Normalize(cacheRoot);
        if (root.Length == 0 || !Directory.Exists(root)) return result;

        var known = new HashSet<string>(knownBackendIds ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(dir.TrimEnd('\\', '/'));
            if (!LooksLikeBackendCacheDirectory(name)) continue;
            if (known.Contains(name)) continue;

            result.Add(Measure(dir, name, known.Count == 0 ? "后端列表为空，已放弃清理" : null));
        }

        return result;
    }

    /// <summary>
    /// 清理缓存根下的无主后端缓存目录。
    /// </summary>
    /// <param name="cacheRoot">缓存根目录。</param>
    /// <param name="knownBackendIds">当前池里的后端 Id。</param>
    /// <param name="dryRun">只统计不删除。</param>
    /// <param name="log">可选的进度输出。</param>
    public static PruneResult Prune(string? cacheRoot, IEnumerable<string> knownBackendIds, bool dryRun,
        Action<string>? log = null)
    {
        var known = (knownBackendIds ?? Array.Empty<string>()).ToList();
        var root = PathValidator.Normalize(cacheRoot);
        if (root.Length == 0 || !Directory.Exists(root))
        {
            return new PruneResult(dryRun, Array.Empty<PruneCandidate>(), Array.Empty<PruneCandidate>(),
                Array.Empty<PruneCandidate>(), Array.Empty<PruneCandidate>(), 0, "缓存根目录不存在。");
        }

        if (known.Count == 0)
        {
            // 宁可什么都不删：配置没读出来时，所有目录都「对不上」。
            return new PruneResult(dryRun, Array.Empty<PruneCandidate>(), Array.Empty<PruneCandidate>(),
                Array.Empty<PruneCandidate>(), Array.Empty<PruneCandidate>(), 0,
                "后端列表为空，已放弃清理（避免误删全部缓存）。");
        }

        var targets = Find(root, known);
        var removed = new List<PruneCandidate>();
        var failed = new List<PruneCandidate>();
        var skipped = new List<PruneCandidate>();
        long freed = 0;

        foreach (var target in targets)
        {
            if (target.SkipReason != null)
            {
                skipped.Add(target);
                log?.Invoke($"跳过 {target.Name}：{target.SkipReason}");
                continue;
            }

            if (dryRun)
            {
                log?.Invoke($"将清理 {target.Name}（{CacheStatsSnapshot.FormatSize(target.Bytes)}，{target.Files} 个文件）");
                continue;
            }

            try
            {
                Directory.Delete(target.Path, recursive: true);
                removed.Add(target);
                freed += target.Bytes;
                log?.Invoke($"已清理 {target.Name}（{CacheStatsSnapshot.FormatSize(target.Bytes)}，{target.Files} 个文件）");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add(target);
                log?.Invoke($"清理失败 {target.Name}：{ex.Message}");
            }
        }

        return new PruneResult(dryRun, targets, removed, failed, skipped, freed);
    }

    private static PruneCandidate Measure(string path, string name, string? skipReason)
    {
        // 重解析点可能指向缓存目录之外，删它等于删用户别处的东西，一律不碰。
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return new PruneCandidate(path, name, 0, 0, "目录本身是符号链接/联接");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PruneCandidate(path, name, 0, 0, "无法读取目录属性");
        }

        long bytes = 0;
        var files = 0;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", options))
            {
                files++;
                try { bytes += new FileInfo(file).Length; }
                catch (IOException) { /* 统计不到长度就按 0 计 */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PruneCandidate(path, name, bytes, files, "枚举内容失败");
        }

        return new PruneCandidate(path, name, bytes, files, skipReason);
    }
}
