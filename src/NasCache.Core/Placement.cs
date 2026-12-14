namespace NasCache.Core;

/// <summary>放置决策的输入快照（由路由器填充，测试可直接构造）。</summary>
public readonly record struct BackendCandidate(string Id, bool ReadOnly, bool Online, long FreeBytes, long TotalBytes);

public enum PlacementFailure
{
    None,
    /// <summary>没有可写后端（全是只读）。</summary>
    NoWritableBackend,
    /// <summary>可写后端全部离线。</summary>
    AllOffline,
    /// <summary>所有可写后端都低于预留空间。</summary>
    OutOfSpace,
}

public readonly record struct PlacementResult(int Index, PlacementFailure Failure)
{
    public bool Ok => Index >= 0 && Failure == PlacementFailure.None;
}

/// <summary>
/// 文件级放置策略。只在「创建文件」时决策一次，文件落地后绝不迁移。
/// </summary>
public static class Placement
{
    /// <summary>默认预留：max(10GB, 1%)。用户可覆盖。</summary>
    public const long MinimumReserveBytes = 10L * 1024 * 1024 * 1024;

    public static long Reserve(long totalBytes, long? reserveOverride)
    {
        if (reserveOverride.HasValue) return Math.Max(0, reserveOverride.Value);
        var percent = totalBytes > 0 ? (long)(totalBytes * 0.01d) : 0;
        return Math.Max(MinimumReserveBytes, percent);
    }

    public static bool HasRoom(in BackendCandidate candidate, long? reserveOverride)
    {
        // 容量读数未知（刚挂载还没探测到、或这个后端根本读不出卷信息）时不拦写：
        // 「拿不到容量」不等于「没有容量」。真按 0 处理会让挂载后的头几秒所有创建都失败。
        if (candidate.TotalBytes <= 0) return true;
        return candidate.FreeBytes - Reserve(candidate.TotalBytes, reserveOverride) > 0;
    }

    /// <summary>
    /// 选一个后端。顺序策略取列表中第一个可用者；MostFree 取（剩余 - 预留）最大者。
    /// </summary>
    public static PlacementResult Choose(PoolOptions options, IReadOnlyList<BackendCandidate> candidates)
    {
        var writable = new List<int>();
        for (var i = 0; i < candidates.Count; i++)
        {
            if (!candidates[i].ReadOnly) writable.Add(i);
        }
        if (writable.Count == 0) return new PlacementResult(-1, PlacementFailure.NoWritableBackend);

        var online = writable.Where(i => candidates[i].Online).ToList();
        if (online.Count == 0) return new PlacementResult(-1, PlacementFailure.AllOffline);

        var usable = online.Where(i => HasRoom(candidates[i], options.ReserveBytes)).ToList();
        if (usable.Count == 0) return new PlacementResult(-1, PlacementFailure.OutOfSpace);

        if (options.Placement == PlacementPolicy.MostFree)
        {
            var best = usable
                .OrderByDescending(i => candidates[i].FreeBytes - Reserve(candidates[i].TotalBytes, options.ReserveBytes))
                .ThenBy(i => i)
                .First();
            return new PlacementResult(best, PlacementFailure.None);
        }

        return new PlacementResult(usable[0], PlacementFailure.None);
    }
}
