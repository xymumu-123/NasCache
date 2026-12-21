using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace NasCache.Core;

/// <summary>
/// PID → 进程映像名解析。只在进程首次出现时调用一次系统接口并缓存；
/// 缓存带有效期，避免 PID 复用后一直挂错名字。
/// </summary>
public sealed class ProcessNameResolver
{
    private const int ProcessQueryLimitedInformation = 0x1000;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<int, CacheEntry> _cache = new();
    private readonly Func<int, string?>? _query;

    public ProcessNameResolver(Func<int, string?>? query = null) => _query = query;

    public string? Resolve(int processId)
    {
        if (processId <= 4) return null;
        var now = Environment.TickCount64;
        if (_cache.TryGetValue(processId, out var cached) && now - cached.Ticks < (long)CacheTtl.TotalMilliseconds)
            return cached.Name;

        var name = QueryName(processId);
        _cache[processId] = new CacheEntry(name, now);
        return name;
    }

    public void Clear() => _cache.Clear();

    private sealed record CacheEntry(string? Name, long Ticks);

    private string? QueryName(int pid)
    {
        if (_query != null)
        {
            var custom = _query(pid);
            return Normalize(custom);
        }

        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new StringBuilder(1024);
            var size = buffer.Capacity;
            if (!QueryFullProcessImageNameW(handle, 0, buffer, ref size)) return null;
            var full = buffer.ToString(0, size);
            return Normalize(Path.GetFileName(full));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static string? Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var trimmed = name.Trim();
        var lastSlash = trimmed.LastIndexOfAny(new[] { '\\', '/' });
        if (lastSlash >= 0) trimmed = trimmed[(lastSlash + 1)..];
        if (trimmed.Length == 0) return null;
        return trimmed.Length > 128 ? trimmed[..128] : trimmed;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder exeName, ref int size);
}
