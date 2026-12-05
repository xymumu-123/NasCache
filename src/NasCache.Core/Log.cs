using System.Text;

namespace NasCache.Core;

public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
}

/// <summary>线程安全的简单滚动日志。写入失败时静默降级到控制台。</summary>
public sealed class Log : IDisposable
{
    private readonly object _sync = new();
    private readonly StreamWriter? _writer;
    private readonly bool _echo;
    private bool _broken;

    public LogLevel MinLevel { get; }

    public Log(string? filePath, LogLevel minLevel, bool echoToConsole)
    {
        MinLevel = minLevel;
        _echo = echoToConsole;
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var stream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 64 * 1024);
                _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            }
            catch
            {
                _writer = null;
            }
        }
    }

    public void Debug(string message) => Write(LogLevel.Debug, message);
    public void Info(string message) => Write(LogLevel.Info, message);
    public void Warn(string message) => Write(LogLevel.Warn, message);
    public void Error(string message) => Write(LogLevel.Error, message);

    public void Write(LogLevel level, string message)
    {
        if (level < MinLevel) return;
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level.ToString().ToUpperInvariant()}] {message}";
        lock (_sync)
        {
            if (_writer != null && !_broken)
            {
                try
                {
                    _writer.WriteLine(line);
                }
                catch
                {
                    _broken = true;
                }
            }
            if (_echo || _writer == null) Console.WriteLine(line);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            try { _writer?.Dispose(); } catch { /* ignore */ }
        }
    }

    public static LogLevel ParseLevel(string? value) =>
        Enum.TryParse<LogLevel>(value, ignoreCase: true, out var level) ? level : LogLevel.Info;
}
