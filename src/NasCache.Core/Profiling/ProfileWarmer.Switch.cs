namespace NasCache.Core;

/// <summary>差量缓存切换的目标块集合（按后端 Id + 相对路径归类）。</summary>
public sealed class ProfileSwitchChunkTarget
{
    public long Length { get; set; }
    public long LastWriteSec { get; set; }
    public HashSet<int> Indices { get; set; } = new();
}

/// <summary>
/// 一键预热加速的目标清单：整文件目标与大文件目标热块集合。
/// 通过 <see cref="ProfileWarmer.BuildSwitchPlan"/> 生成，可复用做确认框预览和正式执行。
/// </summary>
public sealed class ProfileSwitchPlan
{
    public ProfileDimension Dimension { get; set; }
    public string Target { get; set; } = "";
    public int FilesMatched { get; set; }
    public int FilesPlanned { get; set; }

    internal Dictionary<string, Dictionary<string, ProfileWarmFileSnapshot>> WholeFiles { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    internal Dictionary<string, Dictionary<string, ProfileSwitchChunkTarget>> Chunks { get; } =
        new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>执行前的差量切换预览（用于确认框提示，不会修改任何缓存）。</summary>
public sealed class ProfileSwitchPreview
{
    public ProfileDimension Dimension { get; set; }
    public string Target { get; set; } = "";
    public int FilesMatched { get; set; }
    public int FilesPlanned { get; set; }

    /// <summary>当前 SSD 缓存总字节（整文件 + 块）。</summary>
    public long CurrentSsdBytes { get; set; }

    /// <summary>属于目标清单、将被保留不动的 SSD 字节。</summary>
    public long KeepBytes { get; set; }

    public long KeepFiles { get; set; }
    public long KeepChunks { get; set; }

    /// <summary>不属于目标清单、将被清理的 SSD 字节。</summary>
    public long RemoveBytes { get; set; }

    public long RemoveFiles { get; set; }
    public long RemoveChunks { get; set; }

    /// <summary>预计需要新补入的缓存字节（未扣减容量预算限制前的估算值）。</summary>
    public long EstimatedNewBytes { get; set; }

    public bool HasAnythingToRemove => RemoveFiles > 0 || RemoveChunks > 0;
    public bool HasCachedData => KeepBytes > 0 || RemoveBytes > 0;
}

/// <summary>差量切换结果：清理/保留统计 + 常规预热结果。</summary>
public sealed class ProfileSwitchResult
{
    public ProfileWarmResult Warm { get; set; } = new();

    /// <summary>实际保留未动的整文件数 / 块数 / SSD 字节数。</summary>
    public long KeptFiles { get; set; }
    public long KeptChunks { get; set; }
    public long KeptBytes { get; set; }

    /// <summary>实际清理的无关整文件数 / 块数 / SSD 字节数。</summary>
    public long RemovedFiles { get; set; }
    public long RemovedChunks { get; set; }
    public long RemovedBytes { get; set; }

    public ProfileDimension Dimension => Warm.Dimension;
    public string Target => Warm.Target;
    public bool Ok => Warm.Ok;
    public bool Canceled => Warm.Canceled;
}

public static partial class ProfileWarmer
{
    /// <summary>
    /// 生成差量缓存切换目标清单（纯内存画像数据 + 池索引定位，不做后端文件逐个 stat，速度快）。
    /// 保留与清理都按「相对路径 + 画像记录的文件版本（长度/最后写入秒）+ 当前块大小」对齐。
    /// </summary>
    public static ProfileSwitchPlan BuildSwitchPlan(PoolRouter router, ProfileDimension dimension, string? target)
    {
        var result = new ProfileSwitchPlan { Dimension = dimension, Target = target?.Trim() ?? string.Empty };
        var profile = router.Profile;
        if (profile == null || dimension is not (ProfileDimension.Folder or ProfileDimension.Process))
            return result;

        var warmPlan = profile.PlanWarm(dimension, target, 0);
        result.Target = warmPlan.Target;
        result.FilesMatched = warmPlan.MatchedFiles;
        result.FilesPlanned = warmPlan.Files.Count;

        foreach (var file in warmPlan.Files)
        {
            var resolved = router.Locate(file.Path);
            if (resolved == null) continue;
            var backendId = resolved.Backend.Id;
            var cacheOptions = resolved.Backend.CacheOptions;

            if (file.Length <= cacheOptions.MaxCacheFileSizeBytes)
            {
                if (!result.WholeFiles.TryGetValue(backendId, out var map))
                {
                    map = new Dictionary<string, ProfileWarmFileSnapshot>(StringComparer.OrdinalIgnoreCase);
                    result.WholeFiles[backendId] = map;
                }
                map[resolved.RelativePath] = file;
                continue;
            }

            var chunkHeats = MapChunkIndices(file.Blocks, file.Length, cacheOptions.BlockSizeBytes);
            if (chunkHeats.Count == 0) continue;
            if (!result.Chunks.TryGetValue(backendId, out var chunkMap))
            {
                chunkMap = new Dictionary<string, ProfileSwitchChunkTarget>(StringComparer.OrdinalIgnoreCase);
                result.Chunks[backendId] = chunkMap;
            }
            chunkMap[resolved.RelativePath] = new ProfileSwitchChunkTarget
            {
                Length = file.Length,
                LastWriteSec = file.LastWriteSec,
                Indices = new HashSet<int>(chunkHeats.Keys),
            };
        }

        return result;
    }

    /// <summary>计算一次差量切换会保留什么、清理什么、大约还要补写多少；不修改任何缓存。</summary>
    public static ProfileSwitchPreview PreviewSwitch(PoolRouter router, ProfileSwitchPlan plan)
    {
        var evaluation = EvaluateSwitch(router, plan);
        return new ProfileSwitchPreview
        {
            Dimension = plan.Dimension,
            Target = plan.Target,
            FilesMatched = plan.FilesMatched,
            FilesPlanned = plan.FilesPlanned,
            CurrentSsdBytes = evaluation.Preview.KeepBytes + evaluation.Preview.RemoveBytes,
            KeepBytes = evaluation.Preview.KeepBytes,
            KeepFiles = evaluation.Preview.KeepFiles,
            KeepChunks = evaluation.Preview.KeepChunks,
            RemoveBytes = evaluation.Preview.RemoveBytes,
            RemoveFiles = evaluation.Preview.RemoveFiles,
            RemoveChunks = evaluation.Preview.RemoveChunks,
            EstimatedNewBytes = evaluation.Preview.EstimatedNewBytes,
        };
    }

    /// <summary>
    /// 一键预热加速（差量替换）：保留已属于目标清单的缓存，清理无关旧缓存释放空间，
    /// 再把目标缺失的数据按画像热度在字节预算内写入。保留字节预先计入各后端预算，避免超预算反向触发 LRU。
    /// 若目标画像没有任何匹配文件，出于安全不清理任何现有缓存。
    /// </summary>
    public static ProfileSwitchResult SwitchToTarget(PoolRouter router, ProfileSwitchPlan plan,
        ProfileWarmOptions? options = null, Action<string>? stageStatus = null)
    {
        options ??= new ProfileWarmOptions();
        var switchResult = new ProfileSwitchResult
        {
            Warm = new ProfileWarmResult { Dimension = plan.Dimension, Target = plan.Target },
        };

        if (router.Profile == null)
        {
            switchResult.Warm.Ok = false;
            switchResult.Warm.Error = "访问画像未加载（采集已关闭且没有画像文件）。";
            return switchResult;
        }

        // 安全保护：目标在画像里一个文件都没匹配到时，不删旧缓存，避免清空了又写不进新数据。
        if (plan.FilesMatched == 0 || plan.FilesPlanned == 0)
        {
            switchResult.Warm.FilesMatched = plan.FilesMatched;
            switchResult.Warm.FilesPlanned = plan.FilesPlanned;
            switchResult.Warm.Canceled = options.CancellationToken.IsCancellationRequested;
            return switchResult;
        }

        var evaluation = EvaluateSwitch(router, plan);
        var token = options.CancellationToken;

        stageStatus?.Invoke(evaluation.Preview.HasAnythingToRemove
            ? $"正在清理无关旧缓存（保留 {CacheStatsSnapshot.FormatSize(evaluation.Preview.KeepBytes)}，预计清理 {CacheStatsSnapshot.FormatSize(evaluation.Preview.RemoveBytes)}）…"
            : "当前缓存没有需要清理的无关数据，直接补齐目标缺失数据…");

        long removedFiles = 0, removedChunks = 0, removedBytes = 0;
        foreach (var backend in router.Backends)
        {
            if (token.IsCancellationRequested) break;
            var backendId = backend.Id;
            var engine = backend.Engine;

            if (evaluation.WholeToRemove.TryGetValue(backendId, out var wholeList))
            {
                foreach (var entry in wholeList)
                {
                    if (token.IsCancellationRequested) break;
                    if (engine.RemoveCachedWholeFile(entry.VirtualPath, entry.Length, entry.LastWriteUtcTicks, "一键预热加速：清理非目标缓存"))
                    {
                        removedFiles++;
                        removedBytes += entry.Length;
                    }
                }
            }

            if (evaluation.ChunkPruneOps.TryGetValue(backendId, out var chunkOps))
            {
                foreach (var op in chunkOps)
                {
                    if (token.IsCancellationRequested) break;
                    var (count, bytes) = engine.PruneCachedChunks(op.Path, op.KeepIndices);
                    removedChunks += count;
                    removedBytes += bytes;
                }
            }

            stageStatus?.Invoke($"正在清理无关旧缓存，已释放 {CacheStatsSnapshot.FormatSize(removedBytes)}…");
        }

        switchResult.KeptFiles = evaluation.Preview.KeepFiles;
        switchResult.KeptChunks = evaluation.Preview.KeepChunks;
        switchResult.KeptBytes = evaluation.Preview.KeepBytes;
        switchResult.RemovedFiles = removedFiles;
        switchResult.RemovedChunks = removedChunks;
        switchResult.RemovedBytes = removedBytes;

        var budgets = options.BackendByteBudgets ?? ComputeSwitchBudgets(router);
        var warmOptions = new ProfileWarmOptions
        {
            TopFiles = 0,
            BackendByteBudgets = new Dictionary<string, long>(budgets, StringComparer.OrdinalIgnoreCase),
            CancellationToken = token,
            Progress = options.Progress,
        };

        switchResult.Warm = WarmDimension(router, plan.Dimension, plan.Target, warmOptions, evaluation.KeptBytesByBackend);
        return switchResult;
    }

    private sealed class SwitchEvaluation
    {
        public ProfileSwitchPreview Preview { get; } = new();
        public Dictionary<string, long> KeptBytesByBackend { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<CacheEntry>> WholeToRemove { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<ChunkPruneOperation>> ChunkPruneOps { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record ChunkPruneOperation(string Path, HashSet<int> KeepIndices);

    private static SwitchEvaluation EvaluateSwitch(PoolRouter router, ProfileSwitchPlan plan)
    {
        var eval = new SwitchEvaluation();
        var preview = eval.Preview;

        foreach (var backend in router.Backends)
        {
            var backendId = backend.Id;
            var engine = backend.Engine;
            var cacheOptions = backend.CacheOptions;
            var chunkSize = cacheOptions.BlockSizeBytes;

            plan.WholeFiles.TryGetValue(backendId, out var wholeTargets);
            plan.Chunks.TryGetValue(backendId, out var chunkTargets);

            long keptBackendBytes = 0;
            var keptWholePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var keptChunkIndices = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in engine.GetCachedWholeFileEntries())
            {
                var isTargetWhole = wholeTargets != null &&
                                    wholeTargets.TryGetValue(entry.VirtualPath, out var targetFile) &&
                                    targetFile.Length == entry.Length &&
                                    ProfileLimits.ToUnixSeconds(entry.LastWriteUtcTicks) == targetFile.LastWriteSec;
                if (isTargetWhole)
                {
                    preview.KeepFiles++;
                    preview.KeepBytes += entry.Length;
                    keptBackendBytes += entry.Length;
                    keptWholePaths.Add(entry.VirtualPath);
                }
                else
                {
                    preview.RemoveFiles++;
                    preview.RemoveBytes += entry.Length;
                    if (!eval.WholeToRemove.TryGetValue(backendId, out var list))
                    {
                        list = new List<CacheEntry>();
                        eval.WholeToRemove[backendId] = list;
                    }
                    list.Add(entry);
                }
            }

            foreach (var set in engine.GetCachedChunkSets())
            {
                ProfileSwitchChunkTarget? targetChunk = null;
                var versionMatch = chunkTargets != null &&
                                   chunkTargets.TryGetValue(set.VirtualPath, out targetChunk) &&
                                   set.ChunkSize == chunkSize &&
                                   targetChunk!.Length == set.Length &&
                                   ProfileLimits.ToUnixSeconds(set.LastWriteUtcTicks) == targetChunk.LastWriteSec;
                if (!versionMatch)
                {
                    if (set.Chunks.Count == 0) continue;
                    preview.RemoveChunks += set.Chunks.Count;
                    long bytes = 0;
                    foreach (var kv in set.Chunks) bytes += kv.Value;
                    preview.RemoveBytes += bytes;
                    AddChunkPruneOp(eval, backendId, set.VirtualPath, new HashSet<int>());
                    continue;
                }

                var keepSet = new HashSet<int>();
                foreach (var kv in set.Chunks)
                {
                    if (targetChunk!.Indices.Contains(kv.Key))
                    {
                        keepSet.Add(kv.Key);
                        preview.KeepChunks++;
                        preview.KeepBytes += kv.Value;
                        keptBackendBytes += kv.Value;
                    }
                    else
                    {
                        preview.RemoveChunks++;
                        preview.RemoveBytes += kv.Value;
                    }
                }

                if (keepSet.Count != set.Chunks.Count)
                    AddChunkPruneOp(eval, backendId, set.VirtualPath, keepSet);
                if (keepSet.Count > 0) keptChunkIndices[set.VirtualPath] = keepSet;
            }

            // 估算仍需新写入的字节（仅用于提示展示，实际写入仍按后端预算封顶）
            long estimatedNew = 0;
            if (wholeTargets != null)
            {
                foreach (var pair in wholeTargets)
                    if (!keptWholePaths.Contains(pair.Key))
                        estimatedNew += Math.Max(0, pair.Value.Length);
            }
            if (chunkTargets != null)
            {
                foreach (var pair in chunkTargets)
                {
                    keptChunkIndices.TryGetValue(pair.Key, out var present);
                    foreach (var index in pair.Value.Indices)
                    {
                        if (present != null && present.Contains(index)) continue;
                        estimatedNew += Math.Max(0L, Math.Min((long)chunkSize, pair.Value.Length - (long)index * chunkSize));
                    }
                }
            }

            preview.EstimatedNewBytes += estimatedNew;
            if (keptBackendBytes > 0) eval.KeptBytesByBackend[backendId] = keptBackendBytes;
        }

        return eval;
    }

    private static void AddChunkPruneOp(SwitchEvaluation eval, string backendId, string path, HashSet<int> keepIndices)
    {
        if (!eval.ChunkPruneOps.TryGetValue(backendId, out var list))
        {
            list = new List<ChunkPruneOperation>();
            eval.ChunkPruneOps[backendId] = list;
        }
        list.Add(new ChunkPruneOperation(path, keepIndices));
    }
}
