using System.Buffers;
using System.Diagnostics;

namespace NasCache.Core;

public sealed class ProfileWarmFileSnapshot
{
    public string Path { get; set; } = "";
    public long Length { get; set; }
    public long LastWriteSec { get; set; }
    public double Heat { get; set; }
    public long LastReadSec { get; set; }
    public List<ProfileWarmBlockSnapshot> Blocks { get; set; } = new();
}

public sealed class ProfileWarmBlockSnapshot
{
    public long Offset { get; set; }
    public int BlockSizeBytes { get; set; }
    public double Heat { get; set; }
    public long LastReadSec { get; set; }
}

public sealed class ProfileWarmPlan
{
    public ProfileDimension Dimension { get; set; }
    public string Target { get; set; } = "";
    public int MatchedFiles { get; set; }
    public List<ProfileWarmFileSnapshot> Files { get; set; } = new();
}

public sealed class ProfileWarmOptions
{
    /// <summary>限制预热的文件个数（按热度取前 N）；0 表示匹配到的全部。</summary>
    public int TopFiles { get; set; }

    /// <summary>
    /// 按后端 Id 指定的最大新写入字节预算；缺省或没有对应后端条目表示该后端不限预算。
    /// 达到预算后该后端剩余整文件 / 块会被跳过（用于一键预热加速，避免超出 SSD 容量后触发 LRU 反向淘汰热数据）。
    /// </summary>
    public Dictionary<string, long>? BackendByteBudgets { get; set; }

    public CancellationToken CancellationToken { get; set; }
    public Action<ProfileWarmProgress>? Progress { get; set; }
}

public sealed class ProfileWarmProgress
{
    public ProfileDimension Dimension { get; set; }
    public string Target { get; set; } = "";
    public int FilesTotal { get; set; }
    public int FilesDone { get; set; }
    public int BlocksWarmed { get; set; }
    public long Bytes { get; set; }
    public string CurrentPath { get; set; } = "";
}

public sealed class ProfileWarmResult
{
    public bool Ok { get; set; } = true;
    public string Error { get; set; } = "";
    public ProfileDimension Dimension { get; set; }
    public string Target { get; set; } = "";
    public int FilesMatched { get; set; }
    public int FilesPlanned { get; set; }
    public int FilesWarmed { get; set; }
    public int FilesSkippedCached { get; set; }
    public int FilesSkippedUpdated { get; set; }
    public int FilesSkippedMissing { get; set; }
    public int FilesSkippedOffline { get; set; }
    public int FilesSkippedEmpty { get; set; }
    public int FilesSkippedNoBlocks { get; set; }
    public int BlocksPlanned { get; set; }
    public int BlocksWarmed { get; set; }
    public int BlocksSkippedCached { get; set; }
    public int BlocksFailed { get; set; }
    public long Bytes { get; set; }
    public bool Canceled { get; set; }
    public long ElapsedMs { get; set; }

    /// <summary>因后端字节预算不足而跳过的整文件数。</summary>
    public int FilesSkippedBudget { get; set; }

    /// <summary>因后端字节预算不足而跳过的大文件块数。</summary>
    public int BlocksSkippedBudget { get; set; }

    public bool BudgetLimited => FilesSkippedBudget > 0 || BlocksSkippedBudget > 0;
    public bool NoCandidates => FilesMatched == 0 || FilesPlanned == 0;
}

/// <summary>
/// 按访问画像手动预热：文件夹 / 进程 / 已启用目标。
/// 预热前用后端真实元数据校验版本；整文件缓存档整份读，大文件只预热画像热块（按字节区间映射当前块大小）。
/// 预热读取不计入访问画像。
/// </summary>
public static partial class ProfileWarmer
{
    private const int WarmBufferBytes = 1024 * 1024;

    /// <summary>一键预热加速默认把每个后端的 SSD 缓存用满到上限的 90%，留出余量避免频繁触发淘汰。</summary>
    public const double SwitchBudgetRatio = 0.90;

    /// <summary>缓存盘可用空间的额外上限比例（防止 SSD 配置上限大于缓存盘实际可用空间）。</summary>
    public const double FreeSpaceBudgetRatio = 0.85;

    /// <summary>
    /// 计算单个后端的一键预热加速字节预算：SSD 配置上限 × 90%（不限上限时取 long.MaxValue），
    /// 若提供了缓存盘可用空间，则再取缓存盘可用空间 × 85% 的较小值。返回非负值。
    /// </summary>
    public static long ComputeSwitchBudget(long ssdLimitBytes, long? cacheFreeBytes)
    {
        long budget = ssdLimitBytes <= 0 || ssdLimitBytes == long.MaxValue
            ? long.MaxValue
            : (long)(ssdLimitBytes * SwitchBudgetRatio);

        if (cacheFreeBytes is { } free && free >= 0)
        {
            var freeCap = (long)(free * FreeSpaceBudgetRatio);
            budget = budget == long.MaxValue ? freeCap : Math.Min(budget, freeCap);
        }

        return Math.Max(0, budget);
    }

    /// <summary>按当前各后端配置与缓存盘剩余空间生成一键预热加速的后端字节预算表（键为后端 Id）。</summary>
    public static Dictionary<string, long> ComputeSwitchBudgets(PoolRouter router, Func<string, long?>? getFreeBytes = null)
    {
        var budgets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var backend in router.Backends)
        {
            var cacheDir = backend.CacheOptions.CacheDirectory;
            long? free = null;
            try
            {
                free = getFreeBytes != null
                    ? getFreeBytes(cacheDir)
                    : TryGetDriveFreeBytes(cacheDir);
            }
            catch
            {
                free = null;
            }
            budgets[backend.Id] = ComputeSwitchBudget(backend.CacheOptions.SsdCacheSizeBytes, free);
        }
        return budgets;
    }

    private static long? TryGetDriveFreeBytes(string directory)
    {
        try
        {
            var full = Path.GetFullPath(directory);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrWhiteSpace(root)) return null;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }

    public static ProfileWarmResult WarmFolder(PoolRouter router, string folder, ProfileWarmOptions? options = null) =>
        WarmDimension(router, ProfileDimension.Folder, folder, options);

    public static ProfileWarmResult WarmProcess(PoolRouter router, string processName, ProfileWarmOptions? options = null) =>
        WarmDimension(router, ProfileDimension.Process, processName, options);

    /// <summary>按保存顺序预热所有 Enabled=true 的已保存文件夹/进程目标。</summary>
    public static List<ProfileWarmResult> WarmTargets(PoolRouter router, ProfileWarmOptions? options = null)
    {
        var results = new List<ProfileWarmResult>();
        var profile = router.Profile;
        if (profile == null)
        {
            results.Add(new ProfileWarmResult
            {
                Ok = false,
                Error = "访问画像未加载（采集已关闭且没有画像文件）。",
            });
            return results;
        }

        var targets = router.Options.Cache.Profile.Targets
            .Where(t => t != null && t.Enabled && !string.IsNullOrWhiteSpace(t.Target))
            .ToList();
        if (targets.Count == 0)
        {
            results.Add(new ProfileWarmResult
            {
                Ok = true,
                Error = "没有已启用的画像目标（请先在访问画像页保存并勾选目标）。",
            });
            return results;
        }

        foreach (var target in targets)
        {
            if (options?.CancellationToken.IsCancellationRequested == true) break;
            var dimension = target.IsProcess ? ProfileDimension.Process : ProfileDimension.Folder;
            results.Add(WarmDimension(router, dimension, target.Target, options));
        }
        return results;
    }

    private static ProfileWarmResult WarmDimension(PoolRouter router, ProfileDimension dimension, string? target, ProfileWarmOptions? options,
        Dictionary<string, long>? initialBudgetUsed = null)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new ProfileWarmResult { Dimension = dimension };
        options ??= new ProfileWarmOptions();

        var profile = router.Profile;
        if (profile == null)
        {
            result.Ok = false;
            result.Error = "访问画像未加载（采集已关闭且没有画像文件）。";
            result.ElapsedMs = stopwatch.ElapsedMilliseconds;
            return result;
        }

        var plan = profile.PlanWarm(dimension, target, Math.Max(0, options.TopFiles));
        result.Target = plan.Target;
        result.FilesMatched = plan.MatchedFiles;
        result.FilesPlanned = plan.Files.Count;
        if (plan.MatchedFiles == 0)
        {
            result.ElapsedMs = stopwatch.ElapsedMilliseconds;
            return result;
        }

        var total = plan.Files.Count;
        var budgetUsedByBackend = initialBudgetUsed != null
            ? new Dictionary<string, long>(initialBudgetUsed, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < total; i++)
        {
            if (options.CancellationToken.IsCancellationRequested)
            {
                result.Canceled = true;
                break;
            }

            var file = plan.Files[i];
            try
            {
                WarmOneFile(router, file, options, result, budgetUsedByBackend);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PoolException)
            {
                result.BlocksFailed++;
            }

            options.Progress?.Invoke(new ProfileWarmProgress
            {
                Dimension = dimension,
                Target = result.Target,
                FilesTotal = total,
                FilesDone = i + 1,
                BlocksWarmed = result.BlocksWarmed,
                Bytes = result.Bytes,
                CurrentPath = file.Path,
            });
        }

        result.ElapsedMs = stopwatch.ElapsedMilliseconds;
        return result;
    }

    /// <summary>把画像记录的字节区间热块映射到当前块大小的块索引（值取重叠块的最高热度）。</summary>
    internal static Dictionary<int, double> MapChunkIndices(List<ProfileWarmBlockSnapshot> blocks, long fileLength, int chunkSize)
    {
        var chunkHeats = new Dictionary<int, double>();
        foreach (var block in blocks)
        {
            var start = Math.Max(0, block.Offset);
            var length = Math.Min((long)block.BlockSizeBytes, fileLength - start);
            if (length <= 0) continue;
            var end = Math.Min(fileLength, start + length);
            var first = (int)(start / chunkSize);
            var last = (int)((end - 1) / chunkSize);
            for (var index = first; index <= last; index++)
            {
                chunkHeats[index] = chunkHeats.TryGetValue(index, out var h) ? Math.Max(h, block.Heat) : block.Heat;
            }
        }
        return chunkHeats;
    }

    private static bool TryGetBackendBudget(ProfileWarmOptions options, string backendId, out long budget)
    {
        budget = long.MaxValue;
        if (options.BackendByteBudgets == null) return false;
        if (!options.BackendByteBudgets.TryGetValue(backendId, out budget)) return false;
        budget = Math.Max(0, budget);
        return true;
    }

    private static long GetUsedBudget(Dictionary<string, long> usedByBackend, string backendId) =>
        usedByBackend.TryGetValue(backendId, out var used) ? used : 0;

    private static void AddUsedBudget(Dictionary<string, long> usedByBackend, string backendId, long delta)
    {
        if (delta <= 0) return;
        usedByBackend[backendId] = GetUsedBudget(usedByBackend, backendId) + delta;
    }

    private static void WarmOneFile(PoolRouter router, ProfileWarmFileSnapshot file, ProfileWarmOptions options,
        ProfileWarmResult result, Dictionary<string, long> budgetUsedByBackend)
    {
        var token = options.CancellationToken;
        var resolved = router.Locate(file.Path);
        if (resolved == null)
        {
            result.FilesSkippedMissing++;
            return;
        }
        if (!resolved.Backend.Online)
        {
            result.FilesSkippedOffline++;
            return;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(resolved.PhysicalPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            result.FilesSkippedMissing++;
            return;
        }
        if (!info.Exists)
        {
            result.FilesSkippedMissing++;
            return;
        }

        // 版本校验：长度或最后写入秒与画像不一致 → 文件已更新，跳过
        if (info.Length != file.Length ||
            ProfileLimits.ToUnixSeconds(info.LastWriteTimeUtc.Ticks) != file.LastWriteSec)
        {
            result.FilesSkippedUpdated++;
            return;
        }
        if (info.Length == 0)
        {
            result.FilesSkippedEmpty++;
            return;
        }

        var backendId = resolved.Backend.Id;
        var hasBudget = TryGetBackendBudget(options, backendId, out var budget);
        var cacheOptions = resolved.Backend.CacheOptions;
        if (info.Length <= cacheOptions.MaxCacheFileSizeBytes)
        {
            if (hasBudget && !resolved.Backend.Engine.IsFileCached(resolved.RelativePath) &&
                GetUsedBudget(budgetUsedByBackend, backendId) + info.Length > budget)
            {
                result.FilesSkippedBudget++;
                return;
            }

            var beforeBytes = result.Bytes;
            WarmWholeFile(router, file, resolved, result, token);
            AddUsedBudget(budgetUsedByBackend, backendId, result.Bytes - beforeBytes);
            return;
        }

        // 大文件：只预热画像记录的目标块，按字节区间映射到当前全局块大小的块索引
        if (file.Blocks.Count == 0)
        {
            result.FilesSkippedNoBlocks++;
            return;
        }

        var chunkSize = cacheOptions.BlockSizeBytes;
        var chunkHeats = MapChunkIndices(file.Blocks, info.Length, chunkSize);
        if (chunkHeats.Count == 0)
        {
            result.FilesSkippedNoBlocks++;
            return;
        }

        using var handle = router.OpenRead(file.Path, null, trackProfile: false);
        if (handle is not ChunkedReadHandle chunked)
        {
            // 打开时若走了整文件路径（例如刚被缓存），按整文件读取处理
            if (hasBudget && !resolved.Backend.Engine.IsFileCached(resolved.RelativePath) &&
                GetUsedBudget(budgetUsedByBackend, backendId) + handle.Length > budget)
            {
                result.FilesSkippedBudget++;
                return;
            }
            var beforeFallback = result.Bytes;
            ReadWholeHandle(handle, result, token, out var canceledFallback);
            AddUsedBudget(budgetUsedByBackend, backendId, result.Bytes - beforeFallback);
            if (canceledFallback) result.Canceled = true;
            else result.FilesWarmed++;
            return;
        }

        result.BlocksPlanned += chunkHeats.Count;
        var warmedAny = false;
        var skippedCachedHere = 0;
        var skippedBudgetHere = 0;
        var canceledHere = false;
        // 块也按画像热度从高到低写入（同热度按块号升序），确保预算耗尽时先装最热的块
        foreach (var pair in chunkHeats.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key))
        {
            if (token.IsCancellationRequested)
            {
                canceledHere = true;
                result.Canceled = true;
                break;
            }

            var index = pair.Key;
            if (hasBudget && !chunked.IsBlockCached(index))
            {
                var offset = (long)index * chunkSize;
                var chunkLength = Math.Max(0L, Math.Min((long)chunkSize, info.Length - offset));
                if (GetUsedBudget(budgetUsedByBackend, backendId) + chunkLength > budget)
                {
                    result.BlocksSkippedBudget++;
                    skippedBudgetHere++;
                    continue;
                }
            }

            if (chunked.WarmBlock(index, out var bytes, out var alreadyCached))
            {
                if (alreadyCached)
                {
                    result.BlocksSkippedCached++;
                    skippedCachedHere++;
                }
                else
                {
                    result.BlocksWarmed++;
                    result.Bytes += bytes;
                    AddUsedBudget(budgetUsedByBackend, backendId, bytes);
                    warmedAny = true;
                }
            }
            else
            {
                result.BlocksFailed++;
            }
        }

        if (canceledHere) return;
        if (warmedAny) result.FilesWarmed++;
        else if (skippedCachedHere > 0) result.FilesSkippedCached++;
        else if (skippedBudgetHere > 0) result.FilesSkippedBudget++;
    }

    private static void WarmWholeFile(PoolRouter router, ProfileWarmFileSnapshot file, ResolvedFile resolved,
        ProfileWarmResult result, CancellationToken token)
    {
        if (resolved.Backend.Engine.IsFileCached(resolved.RelativePath))
        {
            result.FilesSkippedCached++;
            return;
        }

        using var handle = router.OpenRead(file.Path, null, trackProfile: false);
        ReadWholeHandle(handle, result, token, out var canceled);
        if (canceled) result.Canceled = true;
        else result.FilesWarmed++;
    }

    private static void ReadWholeHandle(ICachedReadHandle handle, ProfileWarmResult result, CancellationToken token, out bool canceled)
    {
        canceled = false;
        var buffer = ArrayPool<byte>.Shared.Rent(WarmBufferBytes);
        try
        {
            long offset = 0;
            var length = handle.Length;
            while (offset < length)
            {
                if (token.IsCancellationRequested)
                {
                    canceled = true;
                    return;
                }
                var want = (int)Math.Min(buffer.Length, length - offset);
                var read = handle.Read(offset, buffer.AsSpan(0, want));
                if (read <= 0) break;
                offset += read;
                result.Bytes += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
