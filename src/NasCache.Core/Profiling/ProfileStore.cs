using System.Buffers;
using System.Text;
using System.Text.Json;

namespace NasCache.Core;

/// <summary>画像元信息（profile.jsonl 首行）。</summary>
public sealed class ProfileMeta
{
    public int Version { get; set; } = 1;
    public long CreatedSec { get; set; }
    public string MachineId { get; set; } = "";
    public List<int> BlockSizes { get; set; } = new();
}

/// <summary>
/// 画像文件读写：UTF-8 JSONL，短字段名、Unix 秒。
/// 正常只追加；增量超过快照两倍或文件超过 64MB 时写临时文件并原子替换。
/// </summary>
public sealed class ProfileStore
{
    private const int CompactThresholdBytes = 64 * 1024 * 1024;
    private readonly string _path;
    private readonly string _directory;
    private readonly Log _log;
    private readonly object _ioLock = new();
    private long _snapshotBytes;

    public ProfileStore(string directory, Log log)
    {
        _directory = directory;
        _path = Path.Combine(directory, "profile.jsonl");
        _log = log;
    }

    public string FilePath => _path;
    public string DirectoryPath => _directory;

    public long CurrentSize
    {
        get
        {
            try { return File.Exists(_path) ? new FileInfo(_path).Length : 0; }
            catch { return 0; }
        }
    }

    /// <summary>读取全部行折叠后的数据。损坏行跳过，文件不存在返回空结果。</summary>
    public LoadedProfile Load()
    {
        var result = new LoadedProfile();
        if (!File.Exists(_path)) return result;

        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    ParseLine(line, result);
                }
                catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or OverflowException)
                {
                    // 崩溃产生的末行或坏行跳过，不影响其余记录
                }
            }
            result.Bytes = CurrentSize;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"读取访问画像失败：{ex.Message}");
        }

        _snapshotBytes = result.Bytes;
        return result;
    }

    internal static bool ParseLine(string line, LoadedProfile result)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (!root.TryGetProperty("t", out var typeProp) || typeProp.ValueKind != JsonValueKind.String) return false;
        var type = typeProp.GetString();

        switch (type)
        {
            case "meta":
                result.Meta.Version = GetInt(root, "v", 1);
                result.Meta.CreatedSec = GetLong(root, "created", 0);
                result.Meta.MachineId = GetString(root, "machineId", "");
                result.Meta.BlockSizes.Clear();
                if (root.TryGetProperty("blockSizes", out var bs) && bs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in bs.EnumerateArray()) result.Meta.BlockSizes.Add(item.GetInt32());
                }
                break;

            case "f":
            {
                var file = new FileProfileRecord
                {
                    Id = GetInt(root, "id", 0),
                    Path = GetString(root, "p", ""),
                    Length = GetLong(root, "l", 0),
                    LastWriteSec = GetLong(root, "lw", 0),
                    FirstReadSec = GetLong(root, "fr", 0),
                    LastReadSec = GetLong(root, "la", 0),
                    OpenCount = GetLong(root, "o", 0),
                    ReadOps = GetLong(root, "ro", 0),
                    ReadBytes = GetLong(root, "rb", 0),
                    SequentialOps = GetLong(root, "sq", 0),
                    RandomOps = GetLong(root, "rd", 0),
                    Heat = GetDouble(root, "h", 0),
                    HeatUpdatedSec = GetLong(root, "hu", 0),
                };
                ReadHistogram(root, "hs", file.Histogram);
                ReadProcMap(root, file.Processes, blockShape: false);
                if (file.Path.Length == 0) return false;
                result.Files[file.Path] = file;
                if (file.Id > 0) result.FileById[file.Id] = file;
                break;
            }

            case "b":
            {
                var block = new BlockProfileRecord
                {
                    FileId = GetInt(root, "f", 0),
                    Index = GetInt(root, "i", 0),
                    Offset = GetLong(root, "o", 0),
                    BlockSizeBytes = GetInt(root, "bs", 0),
                    FirstReadSec = GetLong(root, "fr", 0),
                    LastReadSec = GetLong(root, "la", 0),
                    ReadOps = GetLong(root, "ro", 0),
                    RequestedBytes = GetLong(root, "rb", 0),
                    Heat = GetDouble(root, "h", 0),
                    HeatUpdatedSec = GetLong(root, "hu", 0),
                };
                if (root.TryGetProperty("pg", out var pg) && pg.ValueKind == JsonValueKind.String)
                {
                    try { block.Pages = Convert.FromBase64String(pg.GetString() ?? ""); }
                    catch (FormatException) { block.Pages = null; }
                }
                ReadProcMap(root, block.Processes, blockShape: true);
                result.Blocks.Add(block);
                break;
            }

            case "p":
            {
                var proc = new ProcessSummaryRecord
                {
                    Name = GetString(root, "n", ""),
                    FirstSec = GetLong(root, "fs", 0),
                    LastSec = GetLong(root, "ls", 0),
                    OpenCount = GetLong(root, "o", 0),
                    ReadOps = GetLong(root, "ro", 0),
                    ReadBytes = GetLong(root, "rb", 0),
                    SequentialOps = GetLong(root, "sq", 0),
                    RandomOps = GetLong(root, "rd", 0),
                    FileCount = GetLong(root, "fc", 0),
                    BlockCount = GetLong(root, "bc", 0),
                    Heat = GetDouble(root, "h", 0),
                    HeatUpdatedSec = GetLong(root, "hu", 0),
                };
                ReadHistogram(root, "hs", proc.Histogram);
                if (proc.Name.Length > 0) result.Processes[proc.Name] = proc;
                break;
            }

            default:
                return false;
        }
        return true;
    }

    private static void ReadHistogram(JsonElement root, string name, long[] target)
    {
        if (!root.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        var i = 0;
        foreach (var item in arr.EnumerateArray())
        {
            if (i >= target.Length) break;
            target[i++] = item.GetInt64();
        }
    }

    private static void ReadProcMap(JsonElement root, Dictionary<string, ProcAttribution> target, bool blockShape)
    {
        if (!root.TryGetProperty("pr", out var map) || map.ValueKind != JsonValueKind.Object) return;
        foreach (var prop in map.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Array) continue;
            var values = prop.Value.EnumerateArray().ToList();
            if (blockShape)
            {
                // [ReadOps, LastReadSec, Heat, HeatUpdatedSec]
                target[prop.Name] = new ProcAttribution
                {
                    ProcessName = prop.Name,
                    ReadOps = values.Count > 0 ? values[0].GetInt64() : 0,
                    LastReadSec = values.Count > 1 ? values[1].GetInt64() : 0,
                    Heat = values.Count > 2 ? values[2].GetDouble() : 0,
                    HeatUpdatedSec = values.Count > 3 ? values[3].GetInt64() : 0,
                };
            }
            else
            {
                // [OpenCount, ReadOps, ReadBytes, LastReadSec, Heat, HeatUpdatedSec]
                target[prop.Name] = new ProcAttribution
                {
                    ProcessName = prop.Name,
                    OpenCount = values.Count > 0 ? values[0].GetInt64() : 0,
                    ReadOps = values.Count > 1 ? values[1].GetInt64() : 0,
                    ReadBytes = values.Count > 2 ? values[2].GetInt64() : 0,
                    LastReadSec = values.Count > 3 ? values[3].GetInt64() : 0,
                    Heat = values.Count > 4 ? values[4].GetDouble() : 0,
                    HeatUpdatedSec = values.Count > 5 ? values[5].GetInt64() : 0,
                };
            }
        }
    }

    public void WriteMetaIfMissing(ProfileMeta meta)
    {
        lock (_ioLock)
        {
            if (File.Exists(_path) && CurrentSize > 0) return;
            System.IO.Directory.CreateDirectory(_directory);
            var bytes = Encoding.UTF8.GetBytes(SerializeMeta(meta) + "\n");
            using var stream = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            stream.Write(bytes);
            stream.Flush(true);
            _snapshotBytes = bytes.Length;
        }
    }

    /// <summary>追加增量行。失败返回 false，由调用方保留脏标记下次重试。</summary>
    public bool Append(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return true;
        lock (_ioLock)
        {
            try
            {
                System.IO.Directory.CreateDirectory(_directory);
                using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                var writer = new StreamWriter(stream, new UTF8Encoding(false));
                foreach (var line in lines) writer.Write(line);
                writer.Flush();
                stream.Flush();
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"访问画像增量落盘失败：{ex.Message}");
                return false;
            }
        }
    }

    /// <summary>写整份快照到临时文件并原子替换。</summary>
    public bool Compact(string metaLine, IReadOnlyList<string> lines)
    {
        lock (_ioLock)
        {
            var tmp = _path + ".tmp";
            try
            {
                System.IO.Directory.CreateDirectory(_directory);
                long bytes = 0;
                using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    writer.Write(metaLine);
                    writer.Write('\n');
                    foreach (var line in lines)
                    {
                        writer.Write(line);
                        writer.Write('\n');
                    }
                    writer.Flush();
                    stream.Flush(true);
                    bytes = stream.Length;
                }

                File.Move(tmp, _path, overwrite: true);
                _snapshotBytes = bytes;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"访问画像压缩失败：{ex.Message}");
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
                return false;
            }
        }
    }

    public bool ShouldCompact()
    {
        var size = CurrentSize;
        if (size > CompactThresholdBytes) return true;
        return _snapshotBytes > 0 && size > _snapshotBytes * 2;
    }

    public void DeleteFile()
    {
        lock (_ioLock)
        {
            try { if (File.Exists(_path)) File.Delete(_path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"删除访问画像失败：{ex.Message}");
            }
            _snapshotBytes = 0;
        }
    }

    // ---------- 序列化 ----------

    public static string SerializeMeta(ProfileMeta meta)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("t", "meta");
            writer.WriteNumber("v", meta.Version);
            writer.WriteNumber("created", meta.CreatedSec);
            writer.WriteString("machineId", meta.MachineId);
            writer.WriteStartArray("blockSizes");
            foreach (var size in meta.BlockSizes) writer.WriteNumberValue(size);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string SerializeFile(FileProfileRecord file)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("t", "f");
            writer.WriteNumber("id", file.Id);
            writer.WriteString("p", file.Path);
            writer.WriteNumber("l", file.Length);
            writer.WriteNumber("lw", file.LastWriteSec);
            writer.WriteNumber("fr", file.FirstReadSec);
            writer.WriteNumber("la", file.LastReadSec);
            writer.WriteNumber("o", file.OpenCount);
            writer.WriteNumber("ro", file.ReadOps);
            writer.WriteNumber("rb", file.ReadBytes);
            WriteHistogram(writer, "hs", file.Histogram);
            writer.WriteNumber("sq", file.SequentialOps);
            writer.WriteNumber("rd", file.RandomOps);
            writer.WriteNumber("h", RoundHeat(file.Heat));
            writer.WriteNumber("hu", file.HeatUpdatedSec);
            WriteProcMap(writer, file.Processes, blockShape: false);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string SerializeBlock(BlockProfileRecord block)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("t", "b");
            writer.WriteNumber("f", block.File.Id);
            writer.WriteNumber("i", block.Index);
            writer.WriteNumber("o", block.Offset);
            writer.WriteNumber("bs", block.BlockSizeBytes);
            writer.WriteNumber("fr", block.FirstReadSec);
            writer.WriteNumber("la", block.LastReadSec);
            writer.WriteNumber("ro", block.ReadOps);
            writer.WriteNumber("rb", block.RequestedBytes);
            if (block.Pages is { Length: > 0 })
                writer.WriteString("pg", Convert.ToBase64String(block.Pages));
            writer.WriteNumber("h", RoundHeat(block.Heat));
            writer.WriteNumber("hu", block.HeatUpdatedSec);
            WriteProcMap(writer, block.Processes, blockShape: true);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string SerializeProcess(ProcessSummaryRecord proc)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("t", "p");
            writer.WriteString("n", proc.Name);
            writer.WriteNumber("fs", proc.FirstSec);
            writer.WriteNumber("ls", proc.LastSec);
            writer.WriteNumber("o", proc.OpenCount);
            writer.WriteNumber("ro", proc.ReadOps);
            writer.WriteNumber("rb", proc.ReadBytes);
            WriteHistogram(writer, "hs", proc.Histogram);
            writer.WriteNumber("sq", proc.SequentialOps);
            writer.WriteNumber("rd", proc.RandomOps);
            writer.WriteNumber("fc", proc.FileCount);
            writer.WriteNumber("bc", proc.BlockCount);
            writer.WriteNumber("h", RoundHeat(proc.Heat));
            writer.WriteNumber("hu", proc.HeatUpdatedSec);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static double RoundHeat(double heat) => double.IsFinite(heat) ? Math.Round(heat, 4) : 0;

    private static void WriteHistogram(Utf8JsonWriter writer, string name, long[] histogram)
    {
        writer.WriteStartArray(name);
        for (var i = 0; i < ProfileHistogram.BucketCount; i++)
            writer.WriteNumberValue(i < histogram.Length ? histogram[i] : 0);
        writer.WriteEndArray();
    }

    private static void WriteProcMap(Utf8JsonWriter writer, Dictionary<string, ProcAttribution> map, bool blockShape)
    {
        if (map.Count == 0)
        {
            writer.WriteStartObject("pr");
            writer.WriteEndObject();
            return;
        }

        writer.WriteStartObject("pr");
        foreach (var pair in map)
        {
            writer.WriteStartArray(pair.Key);
            var attr = pair.Value;
            if (blockShape)
            {
                writer.WriteNumberValue(attr.ReadOps);
                writer.WriteNumberValue(attr.LastReadSec);
                writer.WriteNumberValue(RoundHeat(attr.Heat));
                writer.WriteNumberValue(attr.HeatUpdatedSec);
            }
            else
            {
                writer.WriteNumberValue(attr.OpenCount);
                writer.WriteNumberValue(attr.ReadOps);
                writer.WriteNumberValue(attr.ReadBytes);
                writer.WriteNumberValue(attr.LastReadSec);
                writer.WriteNumberValue(RoundHeat(attr.Heat));
                writer.WriteNumberValue(attr.HeatUpdatedSec);
            }
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    private static int GetInt(JsonElement root, string name, int fallback) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var v) ? v : fallback;

    private static long GetLong(JsonElement root, string name, long fallback) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var v) ? v : fallback;

    private static double GetDouble(JsonElement root, string name, double fallback) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var v) ? v : fallback;

    private static string GetString(JsonElement root, string name, string fallback) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() ?? fallback : fallback;
}

/// <summary>从磁盘加载出的原始数据（块记录还带着 FileId，由调用方关联文件）。</summary>
public sealed class LoadedProfile
{
    public ProfileMeta Meta { get; set; } = new();
    public Dictionary<string, FileProfileRecord> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<int, FileProfileRecord> FileById { get; } = new();
    public List<BlockProfileRecord> Blocks { get; } = new();
    public Dictionary<string, ProcessSummaryRecord> Processes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public long Bytes { get; set; }
}
