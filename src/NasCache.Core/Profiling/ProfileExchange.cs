using System.Buffers;
using System.Text;
using System.Text.Json;

namespace NasCache.Core;

/// <summary>画像导出/导入文件（.ncp.jsonl）的格式常量与头行处理。</summary>
public static class ProfileExchangeFormat
{
    /// <summary>单个导出/导入文件上限 256MB。</summary>
    public const long MaxFileBytes = 256L * 1024 * 1024;

    /// <summary>导出版本号（与程序版本保持一致）。</summary>
    public const string AppVersion = "0.4.1";

    /// <summary>导入时“超过该天数”的记录热度清零。</summary>
    public const int StaleImportDays = 90;

    public const string DimOverall = "overall";
    public const string DimFolder = "folder";
    public const string DimProcess = "process";

    public static string ToDimString(ProfileDimension dimension) => dimension switch
    {
        ProfileDimension.Folder => DimFolder,
        ProfileDimension.Process => DimProcess,
        _ => DimOverall,
    };

    public static bool TryParseDim(string? text, out ProfileDimension dimension)
    {
        switch ((text ?? string.Empty).Trim().ToLowerInvariant())
        {
            case DimOverall:
                dimension = ProfileDimension.Overall;
                return true;
            case DimFolder:
                dimension = ProfileDimension.Folder;
                return true;
            case DimProcess:
                dimension = ProfileDimension.Process;
                return true;
            default:
                dimension = ProfileDimension.Overall;
                return false;
        }
    }

    public static string SerializeHeader(ProfileExportHeader header)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("t", "x");
            writer.WriteNumber("v", header.Version);
            writer.WriteString("dim", ToDimString(header.Dimension));
            writer.WriteString("target", header.Target);
            writer.WriteString("machine", header.MachineId);
            writer.WriteNumber("created", header.CreatedSec);
            writer.WriteString("app", header.App);
            writer.WriteNumber("files", header.Files);
            writer.WriteNumber("blocks", header.Blocks);
            writer.WriteNumber("processes", header.Processes);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static bool TryParseHeader(string? line, out ProfileExportHeader? header, out string error)
    {
        header = null;
        error = "";
        if (string.IsNullOrWhiteSpace(line))
        {
            error = "导出文件为空。";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("t", out var t) || t.ValueKind != JsonValueKind.String || t.GetString() != "x")
            {
                error = "不是 NasCache 画像导出文件（缺少导出头）。";
                return false;
            }

            var version = GetInt(root, "v", 0);
            if (version != 1)
            {
                error = $"不支持的画像导出格式版本：{version}（支持版本 1）。";
                return false;
            }

            var dimText = GetString(root, "dim", "");
            if (!TryParseDim(dimText, out var dim))
            {
                error = $"导出文件维度无效：{dimText}";
                return false;
            }

            var h = new ProfileExportHeader
            {
                Version = version,
                Dimension = dim,
                Target = GetString(root, "target", ""),
                MachineId = GetString(root, "machine", ""),
                CreatedSec = GetLong(root, "created", 0),
                App = GetString(root, "app", ""),
                Files = GetInt(root, "files", 0),
                Blocks = GetInt(root, "blocks", 0),
                Processes = GetInt(root, "processes", 0),
            };

            if (h.Dimension == ProfileDimension.Process)
            {
                if (h.Target.Trim().Length == 0)
                {
                    error = "导出文件缺少进程目标名。";
                    return false;
                }
            }
            else if (h.Dimension == ProfileDimension.Folder)
            {
                if (h.Target.Trim().Length == 0)
                {
                    error = "导出文件缺少文件夹目标路径。";
                    return false;
                }
            }

            header = h;
            return true;
        }
        catch (JsonException ex)
        {
            error = $"导出头解析失败：{ex.Message}";
            return false;
        }
    }

    private static int GetInt(JsonElement root, string name, int fallback) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var v) ? v : fallback;

    private static long GetLong(JsonElement root, string name, long fallback) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var v) ? v : fallback;

    private static string GetString(JsonElement root, string name, string fallback) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() ?? fallback : fallback;
}

/// <summary>导出头（.ncp.jsonl 第一行）。</summary>
public sealed class ProfileExportHeader
{
    public int Version { get; set; } = 1;
    public ProfileDimension Dimension { get; set; } = ProfileDimension.Overall;
    public string Target { get; set; } = "";
    public string MachineId { get; set; } = "";
    public long CreatedSec { get; set; }
    public string App { get; set; } = "";
    public int Files { get; set; }
    public int Blocks { get; set; }
    public int Processes { get; set; }

    public bool IsMachineBound => Dimension != ProfileDimension.Process;
    public bool CanShare => Dimension == ProfileDimension.Process;
}

public sealed class ProfileExportResult
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public string Path { get; set; } = "";
    public ProfileDimension Dimension { get; set; }
    public string Target { get; set; } = "";
    public int Files { get; set; }
    public int Blocks { get; set; }
    public int Processes { get; set; }
    public long Bytes { get; set; }
    public long ElapsedMs { get; set; }
}

public sealed class ProfileImportResult
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public bool DryRun { get; set; }
    public ProfileExportHeader? Header { get; set; }
    public int NewFiles { get; set; }
    public int MergedAttributions { get; set; }
    public int NewBlocks { get; set; }
    public int NewProcesses { get; set; }
    public int SkippedBadLines { get; set; }
    public int SkippedOldVersionBlocks { get; set; }
    public int SkippedLimitBlocks { get; set; }
    public int StaleHeatCleared { get; set; }
    public int TrimmedFiles { get; set; }
    public int TrimmedBlocks { get; set; }
    public bool DiskWriteFailed { get; set; }
    public int LocalFilesAfter { get; set; }
    public int LocalBlocksAfter { get; set; }
    public int LocalProcessesAfter { get; set; }
}
