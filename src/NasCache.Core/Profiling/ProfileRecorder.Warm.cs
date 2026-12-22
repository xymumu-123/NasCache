namespace NasCache.Core;

public sealed partial class ProfileRecorder
{
    /// <summary>
    /// 生成按画像预热的候选快照：文件夹维度取该目录边界内的文件及全部已记录块；
    /// 进程维度取归属该进程的文件与归属该进程的块。按热度降序，可选 top 文件数限制。
    /// </summary>
    public ProfileWarmPlan PlanWarm(ProfileDimension dimension, string? target, int topFiles)
    {
        var plan = new ProfileWarmPlan { Dimension = dimension };
        if (dimension is not (ProfileDimension.Folder or ProfileDimension.Process)) return plan;

        lock (_gate)
        {
            var now = NowSec;
            var halfLife = _options.ActivityHalfLifeDays;
            if (dimension == ProfileDimension.Folder)
            {
                if (string.IsNullOrWhiteSpace(target)) return plan;
                plan.Target = NormalizeFolderTarget(target);
            }
            else
            {
                var name = NormalizeProcessName(target);
                if (name == null) return plan;
                plan.Target = name;
            }

            var list = new List<ProfileWarmFileSnapshot>();
            if (dimension == ProfileDimension.Folder)
            {
                foreach (var file in _files.Values)
                {
                    if (!PathMatchesFolder(file.Path, plan.Target)) continue;
                    var blocks = new List<ProfileWarmBlockSnapshot>();
                    foreach (var block in GetBlocksOfFileLocked(file))
                    {
                        blocks.Add(new ProfileWarmBlockSnapshot
                        {
                            Offset = block.Offset,
                            BlockSizeBytes = block.BlockSizeBytes,
                            Heat = block.CurrentHeat(now, halfLife),
                            LastReadSec = block.LastReadSec,
                        });
                    }
                    blocks.Sort(CompareWarmBlocks);
                    list.Add(new ProfileWarmFileSnapshot
                    {
                        Path = file.Path,
                        Length = file.Length,
                        LastWriteSec = file.LastWriteSec,
                        Heat = file.CurrentHeat(now, halfLife),
                        LastReadSec = file.LastReadSec,
                        Blocks = blocks,
                    });
                }
            }
            else
            {
                foreach (var file in _files.Values)
                {
                    if (!file.Processes.TryGetValue(plan.Target, out var attr)) continue;
                    var blocks = new List<ProfileWarmBlockSnapshot>();
                    foreach (var block in GetBlocksOfFileLocked(file))
                    {
                        if (!block.Processes.TryGetValue(plan.Target, out var blockAttr)) continue;
                        blocks.Add(new ProfileWarmBlockSnapshot
                        {
                            Offset = block.Offset,
                            BlockSizeBytes = block.BlockSizeBytes,
                            Heat = ProfileHeat.Decayed(blockAttr.Heat, blockAttr.HeatUpdatedSec, now, halfLife) + blockAttr.PendingHeat,
                            LastReadSec = blockAttr.LastReadSec,
                        });
                    }
                    blocks.Sort(CompareWarmBlocks);
                    list.Add(new ProfileWarmFileSnapshot
                    {
                        Path = file.Path,
                        Length = file.Length,
                        LastWriteSec = file.LastWriteSec,
                        Heat = ProfileHeat.Decayed(attr.Heat, attr.HeatUpdatedSec, now, halfLife) + attr.PendingHeat,
                        LastReadSec = attr.LastReadSec,
                        Blocks = blocks,
                    });
                }
            }

            plan.MatchedFiles = list.Count;
            IEnumerable<ProfileWarmFileSnapshot> ordered = list
                .OrderByDescending(f => f.Heat)
                .ThenByDescending(f => f.LastReadSec)
                .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase);
            if (topFiles > 0) ordered = ordered.Take(topFiles);
            plan.Files = ordered.ToList();
        }
        return plan;
    }

    private static int CompareWarmBlocks(ProfileWarmBlockSnapshot a, ProfileWarmBlockSnapshot b)
    {
        var heat = b.Heat.CompareTo(a.Heat);
        if (heat != 0) return heat;
        var last = b.LastReadSec.CompareTo(a.LastReadSec);
        if (last != 0) return last;
        return a.Offset.CompareTo(b.Offset);
    }
}
