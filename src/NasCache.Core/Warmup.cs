using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

namespace NasCache.Core;

public sealed class WarmupResult
{
    public int Files { get; set; }
    public long Bytes { get; set; }
    public int SkippedFiles { get; set; }
    public long SkippedBytes { get; set; }
    public TimeSpan Elapsed { get; set; }
}

/// <summary>把指定虚拟目录（或单个文件）整树读入缓存，用于可选预热。</summary>
public static class CacheWarmer
{
    public static WarmupResult Warm(
        CacheEngine engine,
        string backendRoot,
        string virtualPath,
        CancellationToken cancellationToken,
        Action<string>? progress = null)
    {
        var started = DateTime.UtcNow;
        var root = backendRoot.TrimEnd('\\');
        var prefix = Normalize(virtualPath);
        var scanRoot = prefix == "\\" ? root : root + prefix;

        var paths = new List<string>();
        if (File.Exists(scanRoot))
        {
            paths.Add(scanRoot);
        }
        else if (Directory.Exists(scanRoot))
        {
            paths.AddRange(Directory.EnumerateFiles(scanRoot, "*", SearchOption.AllDirectories));
        }
        else
        {
            throw new DirectoryNotFoundException($"后端路径不存在：{scanRoot}");
        }

        var result = new WarmupResult();
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = path[root.Length..];
                var virtualFile = Normalize(relative);

                // 超过缓存上限的文件本来就不会进缓存，预热时直接跳过，避免白跑一遍网络流量
                var size = SafeLength(path);
                if (size > engine.Options.MaxCacheFileSizeBytes)
                {
                    result.SkippedFiles++;
                    result.SkippedBytes += size;
                    continue;
                }

                using var handle = engine.OpenRead(virtualFile, path);
                long offset = 0;
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var read = handle.Read(offset, buffer.AsSpan());
                    if (read <= 0) break;
                    offset += read;
                    result.Bytes += read;
                }

                result.Files++;
                progress?.Invoke($"[{result.Files}/{paths.Count}] {CacheStatsSnapshot.FormatSize(result.Bytes)} {virtualFile}");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        result.Elapsed = DateTime.UtcNow - started;
        return result;
    }

    private static long SafeLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return 0;
        }
    }

    private static string Normalize(string path)
    {
        var value = path.Replace('/', '\\');
        if (!value.StartsWith('\\')) value = "\\" + value;
        return value;
    }
}
