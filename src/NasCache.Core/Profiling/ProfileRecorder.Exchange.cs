using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace NasCache.Core;

public sealed partial class ProfileRecorder
{
    // ---------- 导出 ----------

    /// <summary>按整体/文件夹/进程维度导出明文 JSONL 快照（.ncp.jsonl）；不修改画像数据。</summary>
    public ProfileExportResult Export(ProfileDimension dimension, string? target, string outputPath)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new ProfileExportResult { Dimension = dimension };
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            result.Error = "请指定导出文件路径。";
            return result;
        }

        if (dimension is not (ProfileDimension.Overall or ProfileDimension.Folder or ProfileDimension.Process))
        {
            result.Error = "不支持的导出维度。";
            return result;
        }

        string targetText;
        if (dimension == ProfileDimension.Folder)
        {
            if (string.IsNullOrWhiteSpace(target))
            {
                result.Error = "按文件夹导出需要指定文件夹路径。";
                return result;
            }
            targetText = NormalizeFolderTarget(target);
        }
        else if (dimension == ProfileDimension.Process)
        {
            var name = NormalizeProcessName(target);
            if (name == null)
            {
                result.Error = "按进程导出需要指定进程名。";
                return result;
            }
            targetText = name;
        }
        else
        {
            targetText = "";
        }

        var files = new List<FileProfileRecord>();
        var blocks = new List<BlockProfileRecord>();
        var processes = new List<ProcessSummaryRecord>();
        string storePath;

        lock (_gate)
        {
            var now = NowSec;
            var halfLife = _options.ActivityHalfLifeDays;
            if (Volatile.Read(ref _disposed) != 0)
            {
                result.Error = "访问画像记录器已释放。";
                return result;
            }
            storePath = _store.FilePath;

            if (dimension == ProfileDimension.Overall)
            {
                foreach (var file in _files.Values) files.Add(CloneFileForExport(file, null, now, halfLife));
                foreach (var block in _blocks.Values) blocks.Add(CloneBlockForExport(block, null, now, halfLife));
                foreach (var proc in _processes.Values) processes.Add(CloneProcess(proc, null, now, halfLife));
            }
            else if (dimension == ProfileDimension.Folder)
            {
                foreach (var file in _files.Values)
                {
                    if (!PathMatchesFolder(file.Path, targetText)) continue;
                    files.Add(CloneFileForExport(file, null, now, halfLife));
                    if (!_blocksByFile.TryGetValue(file.Id, out var set)) continue;
                    foreach (var block in set) blocks.Add(CloneBlockForExport(block, null, now, halfLife));
                }

                if (files.Count == 0)
                {
                    result.Error = $"该文件夹没有访问画像记录：{targetText}";
                    return result;
                }
            }
            else
            {
                var fileIdsWithBlocks = new HashSet<int>();
                foreach (var block in _blocks.Values)
                {
                    if (!block.Processes.ContainsKey(targetText)) continue;
                    fileIdsWithBlocks.Add(block.File.Id);
                    blocks.Add(CloneBlockForExport(block, targetText, now, halfLife));
                }

                foreach (var file in _files.Values)
                {
                    if (!file.Processes.ContainsKey(targetText) && !fileIdsWithBlocks.Contains(file.Id)) continue;
                    files.Add(CloneFileForExport(file, targetText, now, halfLife));
                }

                if (_processes.TryGetValue(targetText, out var summary)) processes.Add(CloneProcess(summary, null, now, halfLife));

                if (files.Count == 0 && blocks.Count == 0)
                {
                    result.Error = $"该进程没有访问画像记录：{targetText}";
                    return result;
                }
            }
        }

        var header = new ProfileExportHeader
        {
            Version = 1,
            Dimension = dimension,
            Target = targetText,
            MachineId = dimension == ProfileDimension.Process ? "" : _meta.MachineId,
            CreatedSec = NowSec,
            App = ProfileExchangeFormat.AppVersion,
            Files = files.Count,
            Blocks = blocks.Count,
            Processes = processes.Count,
        };

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(outputPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            result.Error = $"导出路径无效：{ex.Message}";
            return result;
        }

        if (string.Equals(fullPath, Path.GetFullPath(storePath), StringComparison.OrdinalIgnoreCase))
        {
            result.Error = "导出路径不能是访问画像的存储文件本身。";
            return result;
        }

        var dir = Path.GetDirectoryName(fullPath);
        var tmp = fullPath + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        var tooLarge = false;
        try
        {
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            long bytes;
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                bytes = 0;
                bool WriteLine(string line)
                {
                    var size = Encoding.UTF8.GetByteCount(line) + 1;
                    if (bytes + size > ProfileExchangeFormat.MaxFileBytes) return false;
                    writer.Write(line);
                    writer.Write('\n');
                    bytes += size;
                    return true;
                }

                if (!WriteLine(ProfileExchangeFormat.SerializeHeader(header))) tooLarge = true;
                if (!tooLarge)
                {
                    foreach (var file in files)
                    {
                        if (WriteLine(ProfileStore.SerializeFile(file))) continue;
                        tooLarge = true;
                        break;
                    }
                }
                if (!tooLarge)
                {
                    foreach (var block in blocks)
                    {
                        if (WriteLine(ProfileStore.SerializeBlock(block))) continue;
                        tooLarge = true;
                        break;
                    }
                }
                if (!tooLarge)
                {
                    foreach (var proc in processes)
                    {
                        if (WriteLine(ProfileStore.SerializeProcess(proc))) continue;
                        tooLarge = true;
                        break;
                    }
                }

                if (!tooLarge)
                {
                    writer.Flush();
                    stream.Flush(true);
                }
            }

            if (tooLarge)
            {
                TryDeleteFile(tmp);
                result.Error = "导出内容超过 256MB 上限，请缩小范围（按文件夹或按进程分批导出）。";
                return result;
            }

            File.Move(tmp, fullPath, overwrite: true);

            result.Ok = true;
            result.Path = fullPath;
            result.Dimension = dimension;
            result.Target = targetText;
            result.Files = files.Count;
            result.Blocks = blocks.Count;
            result.Processes = processes.Count;
            result.Bytes = bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteFile(tmp);
            result.Error = $"导出失败：{ex.Message}";
        }
        finally
        {
            result.ElapsedMs = stopwatch.ElapsedMilliseconds;
        }
        return result;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
    }

    private static ProcAttribution CloneAttr(ProcAttribution source, string? name, long now, double halfLife) => new()
    {
        ProcessName = name ?? source.ProcessName,
        OpenCount = source.OpenCount,
        ReadOps = source.ReadOps,
        ReadBytes = source.ReadBytes,
        LastReadSec = source.LastReadSec,
        Heat = ProfileHeat.Decayed(source.Heat, source.HeatUpdatedSec, now, halfLife) + source.PendingHeat,
        HeatUpdatedSec = now,
        PendingHeat = 0,
    };

    private static Dictionary<string, ProcAttribution> CloneProcMap(Dictionary<string, ProcAttribution> source, string? only, long now, double halfLife)
    {
        var map = new Dictionary<string, ProcAttribution>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in source)
        {
            if (only != null && !string.Equals(pair.Key, only, StringComparison.OrdinalIgnoreCase)) continue;
            map[pair.Key] = CloneAttr(pair.Value, pair.Key, now, halfLife);
        }
        return map;
    }

    private static FileProfileRecord CloneFileForExport(FileProfileRecord source, string? onlyProcess, long now, double halfLife) => new()
    {
        Id = source.Id,
        Path = source.Path,
        Length = source.Length,
        LastWriteSec = source.LastWriteSec,
        FirstReadSec = source.FirstReadSec,
        LastReadSec = source.LastReadSec,
        OpenCount = source.OpenCount,
        ReadOps = source.ReadOps,
        ReadBytes = source.ReadBytes,
        Histogram = source.Histogram.ToArray(),
        SequentialOps = source.SequentialOps,
        RandomOps = source.RandomOps,
        Heat = ProfileHeat.Decayed(source.Heat, source.HeatUpdatedSec, now, halfLife) + source.PendingHeat,
        HeatUpdatedSec = now,
        PendingHeat = 0,
        Processes = CloneProcMap(source.Processes, onlyProcess, now, halfLife),
        BlockCount = source.BlockCount,
        BlockBytes = source.BlockBytes,
    };

    private static BlockProfileRecord CloneBlockForExport(BlockProfileRecord source, string? onlyProcess, long now, double halfLife) => new()
    {
        File = source.File,
        FileId = source.FileId,
        Index = source.Index,
        Offset = source.Offset,
        BlockSizeBytes = source.BlockSizeBytes,
        FirstReadSec = source.FirstReadSec,
        LastReadSec = source.LastReadSec,
        ReadOps = source.ReadOps,
        RequestedBytes = source.RequestedBytes,
        Heat = ProfileHeat.Decayed(source.Heat, source.HeatUpdatedSec, now, halfLife) + source.PendingHeat,
        HeatUpdatedSec = now,
        PendingHeat = 0,
        Pages = source.Pages is { Length: > 0 } ? source.Pages.ToArray() : null,
        Processes = CloneProcMap(source.Processes, onlyProcess, now, halfLife),
    };

    private static ProcessSummaryRecord CloneProcess(ProcessSummaryRecord source, string? name, long now, double halfLife) => new()
    {
        Name = name ?? source.Name,
        FirstSec = source.FirstSec,
        LastSec = source.LastSec,
        OpenCount = source.OpenCount,
        ReadOps = source.ReadOps,
        ReadBytes = source.ReadBytes,
        Histogram = source.Histogram.ToArray(),
        SequentialOps = source.SequentialOps,
        RandomOps = source.RandomOps,
        FileCount = source.FileCount,
        BlockCount = source.BlockCount,
        Heat = ProfileHeat.Decayed(source.Heat, source.HeatUpdatedSec, now, halfLife) + source.PendingHeat,
        HeatUpdatedSec = now,
        PendingHeat = 0,
    };

    // ---------- 导入 ----------

    /// <summary>
    /// 导入 .ncp.jsonl：整体/文件夹校验 machineId；仅补充本地缺失的记录与归属小项，
    /// 不覆盖已有统计与进程名；超 90 天的记录热度清零。
    /// </summary>
    public ProfileImportResult Import(string inputPath, bool dryRun = false)
    {
        var result = new ProfileImportResult { DryRun = dryRun };
        if (string.IsNullOrWhiteSpace(inputPath))
        {
            result.Error = "请指定导入文件。";
            return result;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(inputPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            result.Error = $"导入路径无效：{ex.Message}";
            return result;
        }

        if (!File.Exists(fullPath))
        {
            result.Error = $"导入文件不存在：{fullPath}";
            return result;
        }

        try
        {
            var size = new FileInfo(fullPath).Length;
            if (size > ProfileExchangeFormat.MaxFileBytes)
            {
                result.Error = "导入文件超过 256MB 上限。";
                return result;
            }
            if (size == 0)
            {
                result.Error = "导入文件为空。";
                return result;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.Error = $"无法读取导入文件：{ex.Message}";
            return result;
        }

        ProfileExportHeader? header = null;
        var loaded = new LoadedProfile();
        var badLines = 0;
        var headerSeen = false;
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (!headerSeen)
                {
                    headerSeen = true;
                    if (!ProfileExchangeFormat.TryParseHeader(line, out header, out var headerError))
                    {
                        result.Error = headerError;
                        return result;
                    }
                    continue;
                }

                try
                {
                    if (!ProfileStore.ParseLine(line, loaded)) badLines++;
                }
                catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or OverflowException)
                {
                    badLines++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.Error = $"读取导入文件失败：{ex.Message}";
            return result;
        }

        if (!headerSeen || header == null)
        {
            result.Error = "导入文件为空。";
            return result;
        }

        if (header.Dimension == ProfileDimension.Folder)
            header.Target = NormalizeFolderTarget(header.Target);
        else if (header.Dimension == ProfileDimension.Process)
            header.Target = NormalizeProcessName(header.Target) ?? header.Target.Trim();
        else
            header.Target = "";

        result.Header = header;
        result.SkippedBadLines = badLines;

        string localMachineId;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                result.Error = "访问画像记录器已释放。";
                return result;
            }
            localMachineId = _meta.MachineId;
        }

        if (header.IsMachineBound &&
            !string.Equals(header.MachineId, localMachineId, StringComparison.OrdinalIgnoreCase))
        {
            result.Error = "此画像仅限来源机器使用（machineId 不匹配）。";
            return result;
        }

        if (loaded.Files.Count == 0 && loaded.Blocks.Count == 0 && loaded.Processes.Count == 0 && badLines > 0)
        {
            result.Error = "导入文件中没有有效的画像记录。";
            return result;
        }

        var writeFailuresBefore = Volatile.Read(ref _writeFailures);
        try
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    result.Error = "访问画像记录器已释放。";
                    return result;
                }
                MergeImportLocked(loaded, header, dryRun, NowSec, result);
                result.LocalFilesAfter = _files.Count;
                result.LocalBlocksAfter = _blocks.Count;
                result.LocalProcessesAfter = _processes.Count;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            result.Error = $"导入失败：{ex.Message}";
            return result;
        }

        if (!dryRun)
        {
            try { FlushCore(forceCompact: true); } catch { /* 由写失败计数报告 */ }
            if (Volatile.Read(ref _writeFailures) > writeFailuresBefore) result.DiskWriteFailed = true;
        }

        result.Ok = true;
        return result;
    }

    private void MergeImportLocked(LoadedProfile loaded, ProfileExportHeader header, bool dryRun, long now, ProfileImportResult result)
    {
        var halfLife = _options.ActivityHalfLifeDays;
        var cutoff = now - ProfileExchangeFormat.StaleImportDays * 86400L;
        var createdFromP = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var simulatedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fileMap = new Dictionary<int, FileProfileRecord?>();
        var versionMatch = new Dictionary<int, bool>();
        var filesBefore = _files.Count;
        var blocksBefore = _blocks.Count;

        // 1. 进程汇总 p：本地缺失直接补建；已有不覆盖
        foreach (var imported in loaded.Processes.Values)
        {
            var name = NormalizeProcessName(imported.Name);
            if (name == null) continue;
            var exists = _processes.ContainsKey(name) || (dryRun && simulatedProcesses.Contains(name));
            if (exists) continue;

            result.NewProcesses++;
            createdFromP.Add(name);
            if (dryRun)
            {
                simulatedProcesses.Add(name);
                continue;
            }

            var proc = CloneProcess(imported, name, now, halfLife);
            ApplyStaleToProcess(proc, cutoff, now, result);
            proc.Dirty = true;
            _processes[name] = proc;
        }

        // 2. 文件记录：缺失新增；已有只补缺失的进程归属小项
        foreach (var imported in loaded.Files.Values)
        {
            var path = NormalizePath(imported.Path);
            if (path.Length == 0) continue;

            if (!_files.TryGetValue(path, out var local))
            {
                result.NewFiles++;
                versionMatch[imported.Id] = true;
                if (dryRun)
                {
                    fileMap[imported.Id] = null;
                    continue;
                }

                var file = CloneImportedFile(imported, path, cutoff, now, halfLife, result);
                file.Id = _nextFileId++;
                _files[path] = file;
                _fileById[file.Id] = file;
                fileMap[imported.Id] = file;

                foreach (var pair in file.Processes)
                    AccumulateProcessFromFileAttrLocked(pair.Key, pair.Value, now, halfLife, createdFromP, result);
                continue;
            }

            fileMap[imported.Id] = local;
            versionMatch[imported.Id] = local.Length == imported.Length && local.LastWriteSec == imported.LastWriteSec;

            foreach (var pair in imported.Processes)
            {
                var name = NormalizeProcessName(pair.Key);
                if (name == null || local.Processes.ContainsKey(name)) continue;
                result.MergedAttributions++;
                if (dryRun) continue;

            var attr = CloneAttr(pair.Value, name, now, halfLife);
            ApplyStaleToAttr(attr, cutoff, now, result);
            local.Processes[name] = attr;
                local.Dirty = true;
                AccumulateProcessFromFileAttrLocked(name, attr, now, halfLife, createdFromP, result);
            }
        }

        // 3. 块记录：文件新增或版本一致时才处理；缺失新增，已有只补缺失归属
        foreach (var imported in loaded.Blocks)
        {
            if (!versionMatch.TryGetValue(imported.FileId, out var sameVersion)) continue;
            if (!sameVersion)
            {
                result.SkippedOldVersionBlocks++;
                continue;
            }
            if (imported.BlockSizeBytes <= 0 || imported.Index < 0) continue;

            if (!fileMap.TryGetValue(imported.FileId, out var localFile))
            {
                // 所属文件记录本身无效/被跳过
                continue;
            }

            if (localFile == null)
            {
                // dry-run 下“新文件”的块只计数，不建对象
                result.NewBlocks++;
                continue;
            }

            var key = BlockKey(localFile.Id, imported.Index, imported.BlockSizeBytes);
            if (_blocks.TryGetValue(key, out var localBlock))
            {
                foreach (var pair in imported.Processes)
                {
                    var name = NormalizeProcessName(pair.Key);
                    if (name == null || localBlock.Processes.ContainsKey(name)) continue;
                    result.MergedAttributions++;
                    if (dryRun) continue;

                    var attr = CloneAttr(pair.Value, name, now, halfLife);
                    ApplyStaleToAttr(attr, cutoff, now, result);
                    localBlock.Processes[name] = attr;
                    localBlock.Dirty = true;
                    AccumulateProcessFromBlockAttrLocked(name, attr, now, halfLife, createdFromP, result);
                }
                continue;
            }

            if (_blocks.Count >= _options.MaxBlocks ||
                localFile.BlockCount >= _options.MaxBlocksPerFile ||
                (_blocksByFile.TryGetValue(localFile.Id, out var existingSet) && existingSet.Count >= _options.MaxBlocksPerFile))
            {
                result.SkippedLimitBlocks++;
                continue;
            }

            result.NewBlocks++;
            if (dryRun) continue;

            var block = CloneImportedBlock(imported, localFile, cutoff, now, halfLife, result);
            _blocks[key] = block;
            GetBlockSet(localFile.Id).Add(block);
            localFile.BlockCount++;
            localFile.BlockBytes += block.BlockLength;
            localFile.Dirty = true;

            foreach (var pair in block.Processes)
                AccumulateProcessFromBlockAttrLocked(pair.Key, pair.Value, now, halfLife, createdFromP, result);
        }

        if (dryRun) return;

        TrimLocked(now);
        result.TrimmedFiles = Math.Max(0, filesBefore + result.NewFiles - _files.Count);
        result.TrimmedBlocks = Math.Max(0, blocksBefore + result.NewBlocks - _blocks.Count);
    }

    private static FileProfileRecord CloneImportedFile(FileProfileRecord imported, string path,
        long cutoff, long now, double halfLife, ProfileImportResult result)
    {
        var file = new FileProfileRecord
        {
            Path = path,
            Length = imported.Length,
            LastWriteSec = imported.LastWriteSec,
            FirstReadSec = imported.FirstReadSec,
            LastReadSec = imported.LastReadSec,
            OpenCount = imported.OpenCount,
            ReadOps = imported.ReadOps,
            ReadBytes = imported.ReadBytes,
            Histogram = imported.Histogram.ToArray(),
            SequentialOps = imported.SequentialOps,
            RandomOps = imported.RandomOps,
            Heat = imported.Heat,
            HeatUpdatedSec = imported.HeatUpdatedSec,
            PendingHeat = 0,
            Processes = new Dictionary<string, ProcAttribution>(StringComparer.OrdinalIgnoreCase),
            Dirty = true,
        };
        ApplyStaleToFile(file, cutoff, now, result);

        foreach (var pair in imported.Processes)
        {
            var name = NormalizeProcessName(pair.Key);
            if (name == null) continue;
            var attr = CloneAttr(pair.Value, name, now, halfLife);
            ApplyStaleToAttr(attr, cutoff, now, result);
            file.Processes[name] = attr;
        }
        return file;
    }

    private static BlockProfileRecord CloneImportedBlock(BlockProfileRecord imported, FileProfileRecord localFile,
        long cutoff, long now, double halfLife, ProfileImportResult result)
    {
        var block = new BlockProfileRecord
        {
            File = localFile,
            FileId = 0,
            Index = imported.Index,
            Offset = imported.Offset,
            BlockSizeBytes = imported.BlockSizeBytes,
            FirstReadSec = imported.FirstReadSec,
            LastReadSec = imported.LastReadSec,
            ReadOps = imported.ReadOps,
            RequestedBytes = imported.RequestedBytes,
            Heat = imported.Heat,
            HeatUpdatedSec = imported.HeatUpdatedSec,
            PendingHeat = 0,
            Pages = imported.Pages is { Length: > 0 } ? imported.Pages.ToArray() : null,
            Processes = new Dictionary<string, ProcAttribution>(StringComparer.OrdinalIgnoreCase),
            Dirty = true,
        };
        ApplyStaleToBlock(block, cutoff, now, result);

        foreach (var pair in imported.Processes)
        {
            var name = NormalizeProcessName(pair.Key);
            if (name == null) continue;
            var attr = CloneAttr(pair.Value, name, now, halfLife);
            ApplyStaleToAttr(attr, cutoff, now, result);
            block.Processes[name] = attr;
        }
        return block;
    }

    private static void ApplyStaleToFile(FileProfileRecord file, long cutoff, long now, ProfileImportResult result)
    {
        if (file.LastReadSec <= 0 || file.LastReadSec >= cutoff) return;
        file.Heat = 0;
        file.HeatUpdatedSec = now;
        file.PendingHeat = 0;
        result.StaleHeatCleared++;
    }

    private static void ApplyStaleToBlock(BlockProfileRecord block, long cutoff, long now, ProfileImportResult result)
    {
        if (block.LastReadSec <= 0 || block.LastReadSec >= cutoff) return;
        block.Heat = 0;
        block.HeatUpdatedSec = now;
        block.PendingHeat = 0;
        result.StaleHeatCleared++;
    }

    private static void ApplyStaleToAttr(ProcAttribution attr, long cutoff, long now, ProfileImportResult result)
    {
        if (attr.LastReadSec <= 0 || attr.LastReadSec >= cutoff) return;
        attr.Heat = 0;
        attr.HeatUpdatedSec = now;
        attr.PendingHeat = 0;
        result.StaleHeatCleared++;
    }

    private static void ApplyStaleToProcess(ProcessSummaryRecord proc, long cutoff, long now, ProfileImportResult result)
    {
        if (proc.LastSec <= 0 || proc.LastSec >= cutoff) return;
        proc.Heat = 0;
        proc.HeatUpdatedSec = now;
        proc.PendingHeat = 0;
        result.StaleHeatCleared++;
    }

    private void AccumulateProcessFromFileAttrLocked(string name, ProcAttribution attr, long now, double halfLife,
        HashSet<string> createdFromP, ProfileImportResult result)
    {
        if (createdFromP.Contains(name)) return;
        if (!_processes.TryGetValue(name, out var summary))
        {
            summary = new ProcessSummaryRecord
            {
                Name = name,
                FirstSec = attr.LastReadSec,
                HeatUpdatedSec = now,
                Dirty = true,
            };
            _processes[name] = summary;
            result.NewProcesses++;
        }

        if (attr.LastReadSec > 0 && (summary.FirstSec == 0 || attr.LastReadSec < summary.FirstSec))
            summary.FirstSec = attr.LastReadSec;
        if (attr.LastReadSec > summary.LastSec) summary.LastSec = attr.LastReadSec;
        summary.OpenCount += attr.OpenCount;
        summary.ReadOps += attr.ReadOps;
        summary.ReadBytes += attr.ReadBytes;
        summary.FileCount++;
        AddHeatToSummary(summary, attr, now, halfLife);
        summary.Dirty = true;
    }

    private void AccumulateProcessFromBlockAttrLocked(string name, ProcAttribution attr, long now, double halfLife,
        HashSet<string> createdFromP, ProfileImportResult result)
    {
        if (createdFromP.Contains(name)) return;
        if (!_processes.TryGetValue(name, out var summary))
        {
            summary = new ProcessSummaryRecord
            {
                Name = name,
                FirstSec = attr.LastReadSec,
                HeatUpdatedSec = now,
                Dirty = true,
            };
            _processes[name] = summary;
            result.NewProcesses++;
        }

        if (attr.LastReadSec > 0 && (summary.FirstSec == 0 || attr.LastReadSec < summary.FirstSec))
            summary.FirstSec = attr.LastReadSec;
        if (attr.LastReadSec > summary.LastSec) summary.LastSec = attr.LastReadSec;
        summary.ReadOps += attr.ReadOps;
        summary.BlockCount++;
        AddHeatToSummary(summary, attr, now, halfLife);
        summary.Dirty = true;
    }

    private static void AddHeatToSummary(ProcessSummaryRecord summary, ProcAttribution attr, long now, double halfLife)
    {
        var current = ProfileHeat.Decayed(summary.Heat, summary.HeatUpdatedSec, now, halfLife) + summary.PendingHeat;
        var contribution = ProfileHeat.Decayed(attr.Heat, attr.HeatUpdatedSec, now, halfLife) + attr.PendingHeat;
        summary.Heat = current + contribution;
        summary.HeatUpdatedSec = now;
        summary.PendingHeat = 0;
    }
}
