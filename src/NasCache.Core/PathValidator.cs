namespace NasCache.Core;

public readonly record struct ValidationResult(bool Ok, string? Message)
{
    public static readonly ValidationResult Success = new(true, null);
    public static ValidationResult Fail(string message) => new(false, message);
}

/// <summary>
/// 后端路径合法性校验。
/// 唯一要守的不变式：虚拟盘的命名空间里不能出现工具自身占用的任何目录，否则会递归。
/// </summary>
public static class PathValidator
{
    /// <summary>规范化：本地路径取全路径并去尾分隔符（盘根保留），UNC 保留 \\server\share 形式。</summary>
    public static string Normalize(string? path)
    {
        var text = (path ?? string.Empty).Trim().Trim('"');
        if (text.Length == 0) return string.Empty;

        if (text.StartsWith(@"\\", StringComparison.Ordinal))
            return text.TrimEnd('\\', '/');

        // 裸盘符（"X:"）不能交给 GetFullPath，它会解析成该盘当前目录；这里统一按盘根处理。
        if (text.Length == 2 && text[1] == ':')
            return char.ToUpperInvariant(text[0]) + ":\\";

        try
        {
            var full = Path.GetFullPath(text);
            var root = Path.GetPathRoot(full) ?? string.Empty;
            if (root.Length == 0) return full.TrimEnd('\\', '/');
            return string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
                ? root
                : full.TrimEnd('\\', '/');
        }
        catch
        {
            return text.TrimEnd('\\', '/');
        }
    }

    public static bool IsUnc(string? path) =>
        (path ?? string.Empty).TrimStart().StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>a 与 b 是否相同、或互为祖先/后代。</summary>
    public static bool Overlaps(string? a, string? b)
    {
        var left = Normalize(a);
        var right = Normalize(b);
        if (left.Length == 0 || right.Length == 0) return false;
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return true;
        return IsUnder(left, right) || IsUnder(right, left);
    }

    /// <summary>child 是否位于 parent 之下（parent 等于 child 时返回 false）。</summary>
    public static bool IsUnder(string? child, string? parent)
    {
        var c = Normalize(child);
        var p = Normalize(parent);
        if (c.Length == 0 || p.Length == 0) return false;
        var prefix = p.EndsWith('\\') ? p : p + "\\";
        return c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 校验一个候选后端目录。禁止项按顺序检查，返回第一条命中的原因。
    /// </summary>
    /// <param name="candidate">用户输入的路径。</param>
    /// <param name="options">当前池配置（缓存目录、元数据目录、已有后端、挂载点）。</param>
    /// <param name="toolDirectory">本程序自身所在目录。</param>
    public static ValidationResult ValidateBackend(string? candidate, PoolOptions options, string? toolDirectory)
    {
        var path = Normalize(candidate);
        if (path.Length == 0) return ValidationResult.Fail("请填写后端目录。");

        // 注意：必须在规范化之前判断，否则相对路径会被 GetFullPath 补成绝对路径。
        var raw = (candidate ?? string.Empty).Trim().Trim('"');
        var isUnc = IsUnc(raw);
        var looksAbsolute = isUnc || (raw.Length >= 2 && raw[1] == ':');
        if (!looksAbsolute)
            return ValidationResult.Fail("后端目录必须是绝对路径（如 D:\\Games）或网络共享（\\\\服务器\\共享）。");

        // R1：不能与程序自身目录重合，盘根也不例外。
        var tool = Normalize(toolDirectory);
        if (tool.Length > 0 && Overlaps(path, tool))
            return ValidationResult.Fail(
                $"该路径与程序目录（{tool}）重合或互相包含。请选择不包含程序目录的其他位置。");

        // R2：不能与缓存目录、元数据目录重合。
        var cacheRoot = Normalize(options.CacheRoot);
        if (cacheRoot.Length > 0 && Overlaps(path, cacheRoot))
            return ValidationResult.Fail($"该路径与缓存目录（{cacheRoot}）重合或互相包含，缓存不能被自己聚合。");

        var metadata = Normalize(options.MetadataRoot);
        if (metadata.Length > 0 && Overlaps(path, metadata))
            return ValidationResult.Fail($"该路径与元数据目录（{metadata}）重合或互相包含。");

        // R3：后端之间不能重复或嵌套，否则同一文件会出现在两个后端。
        foreach (var existing in options.Backends)
        {
            if (Overlaps(path, existing.Path))
                return ValidationResult.Fail(
                    $"该路径与已添加的后端「{existing.DisplayName}」重合或互相嵌套。");
        }

        // R4：不能位于虚拟盘挂载点内。
        var mount = CacheOptions.NormalizeMountPoint(options.MountPoint);
        if (IsUnder(path, mount) || string.Equals(path.TrimEnd('\\'), mount, StringComparison.OrdinalIgnoreCase))
            return ValidationResult.Fail($"该路径位于虚拟盘 {mount} 内，会造成递归。");

        return ValidationResult.Success;
    }

    /// <summary>列举/落盘时是否属于需要跳过的系统目录。</summary>
    public static bool IsExcludedName(string name, IEnumerable<string> exclusions)
    {
        foreach (var exclusion in exclusions)
        {
            if (string.Equals(name, exclusion, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
