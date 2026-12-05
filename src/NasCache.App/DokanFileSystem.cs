using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using DokanNet;
using NasCache.Core;
using DokanAccess = DokanNet.FileAccess;

namespace NasCache.App;

/// <summary>
/// 把 SMB 后端 + 本地缓存包装成一个普通盘符文件系统。
/// 读路径：RAM → SSD → 边读边缓存；写路径：直写后端并让缓存失效。
/// </summary>
public sealed class DokanFileSystem : IDokanOperations
{
    private readonly CacheEngine _engine;
    private readonly CacheOptions _options;
    private readonly Log _log;
    private readonly CacheStats _stats;
    private readonly string _backendRoot;
    private readonly FileSystemSecurity _security;

    public DokanFileSystem(CacheEngine engine, CacheOptions options, Log log)
    {
        _engine = engine;
        _options = options;
        _log = log;
        _stats = engine.Stats;
        _backendRoot = options.BackendPath.TrimEnd('\\');
        _security = CreateDefaultSecurity();
    }

    // ---------- 路径与上下文 ----------

    private static string NormalizeVirtual(string path)
    {
        var value = path.Replace('/', '\\');
        if (!value.StartsWith('\\')) value = "\\" + value;
        return value;
    }

    private string ToBackend(string path) => _backendRoot + NormalizeVirtual(path);

    private abstract class OpenContext : IDisposable
    {
        private int _disposed;

        public bool Disposed => Volatile.Read(ref _disposed) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            DisposeCore();
        }

        protected abstract void DisposeCore();
    }

    private sealed class ReadContext : OpenContext
    {
        public ReadContext(ICachedReadHandle handle) => Handle = handle;

        public ICachedReadHandle Handle { get; }

        protected override void DisposeCore() => Handle.Dispose();
    }

    private sealed class WriteContext : OpenContext
    {
        public WriteContext(FileStream stream, string backendPath)
        {
            Stream = stream;
            BackendPath = backendPath;
        }

        public FileStream Stream { get; }
        public string BackendPath { get; }
        public bool Written { get; set; }
        public bool DeleteOnClose { get; set; }

        protected override void DisposeCore()
        {
            try { Stream.Dispose(); } catch { /* ignore */ }
        }
    }

    // ---------- 打开 / 读写 ----------

    public NtStatus CreateFile(string fileName, DokanAccess access, FileShare share, FileMode mode,
        FileOptions options, FileAttributes attributes, IDokanFileInfo info)
    {
        var virtualPath = NormalizeVirtual(fileName);
        var backendPath = ToBackend(fileName);

        try
        {
            if (Directory.Exists(backendPath))
            {
                info.IsDirectory = true;
                info.Context = null;
                return NtStatus.Success;
            }

            if (info.IsDirectory) return NtStatus.ObjectNameNotFound;

            var wantsWrite = WantsWrite(access, mode);
            if (_options.ReadOnly && wantsWrite) return NtStatus.AccessDenied;

            if (wantsWrite)
            {
                var stream = OpenWriteStream(backendPath, access, share, mode, options);
                info.Context = new WriteContext(stream, backendPath);
                _engine.Invalidate(virtualPath);
                return NtStatus.Success;
            }

            if (!File.Exists(backendPath))
            {
                if (mode is FileMode.CreateNew or FileMode.Create or FileMode.OpenOrCreate or FileMode.Append)
                {
                    if (_options.ReadOnly) return NtStatus.AccessDenied;
                    var created = File.Open(backendPath, FileMode.OpenOrCreate, System.IO.FileAccess.Write, share);
                    info.Context = new WriteContext(created, backendPath);
                    _engine.Invalidate(virtualPath);
                    return NtStatus.Success;
                }

                return NtStatus.ObjectNameNotFound;
            }

            info.Context = new ReadContext(_engine.OpenRead(virtualPath, backendPath));
            return NtStatus.Success;
        }
        catch (FileNotFoundException)
        {
            return NtStatus.ObjectNameNotFound;
        }
        catch (DirectoryNotFoundException)
        {
            return NtStatus.ObjectPathNotFound;
        }
        catch (UnauthorizedAccessException)
        {
            return NtStatus.AccessDenied;
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
        {
            return NtStatus.SharingViolation;
        }
        catch (IOException ex)
        {
            _log.Warn($"打开失败 {virtualPath}：{ex.Message}");
            return NtStatus.Error;
        }
    }

    private static bool WantsWrite(DokanAccess access, FileMode mode)
    {
        const DokanAccess writeAccess = DokanAccess.WriteData | DokanAccess.AppendData |
                                       DokanAccess.WriteAttributes | DokanAccess.WriteExtendedAttributes |
                                       DokanAccess.GenericWrite | DokanAccess.GenericAll | DokanAccess.Delete;
        if ((access & writeAccess) != 0) return true;
        return mode is FileMode.Create or FileMode.CreateNew or FileMode.Truncate or FileMode.Append;
    }

    private static FileStream OpenWriteStream(string backendPath, DokanAccess access, FileShare share, FileMode mode, FileOptions options)
    {
        var wantsWriteData = (access & (DokanAccess.WriteData | DokanAccess.AppendData | DokanAccess.GenericWrite | DokanAccess.GenericAll)) != 0;
        var fileAccess = wantsWriteData ? System.IO.FileAccess.ReadWrite : System.IO.FileAccess.Read;
        var streamOptions = options & (FileOptions.SequentialScan | FileOptions.RandomAccess | FileOptions.WriteThrough);
        var bufferSize = 64 * 1024;
        return new FileStream(backendPath, mode, fileAccess, share, bufferSize, streamOptions);
    }

    public NtStatus ReadFile(string fileName, byte[] buffer, out int bytesRead, long offset, IDokanFileInfo info)
    {
        bytesRead = 0;
        try
        {
            switch (info.Context)
            {
                case ReadContext read:
                    bytesRead = read.Handle.Read(offset, buffer, buffer.Length);
                    return NtStatus.Success;
                case WriteContext write:
                    lock (write.Stream)
                    {
                        write.Stream.Position = offset;
                        bytesRead = write.Stream.Read(buffer, 0, buffer.Length);
                    }
                    return NtStatus.Success;
                default:
                    return NtStatus.InvalidHandle;
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _log.Debug($"读取失败 {fileName} offset={offset}：{ex.Message}");
            return NtStatus.Error;
        }
    }

    public NtStatus WriteFile(string fileName, byte[] buffer, out int bytesWritten, long offset, IDokanFileInfo info)
    {
        bytesWritten = 0;
        if (info.Context is not WriteContext write) return NtStatus.AccessDenied;

        try
        {
            lock (write.Stream)
            {
                write.Stream.Position = offset;
                write.Stream.Write(buffer, 0, buffer.Length);
            }
            write.Written = true;
            bytesWritten = buffer.Length;
            _stats.RecordWrite(buffer.Length);
            return NtStatus.Success;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _log.Warn($"写入失败 {fileName} offset={offset}：{ex.Message}");
            return NtStatus.Error;
        }
    }

    public NtStatus FlushFileBuffers(string fileName, IDokanFileInfo info)
    {
        if (info.Context is not WriteContext write) return NtStatus.Success;
        try
        {
            write.Stream.Flush(true);
            return NtStatus.Success;
        }
        catch (IOException)
        {
            return NtStatus.Error;
        }
    }

    public void Cleanup(string fileName, IDokanFileInfo info)
    {
        var virtualPath = NormalizeVirtual(fileName);
        if (info.Context is not WriteContext write) return;

        try
        {
            write.Stream.Flush();
            if (info.DeletePending) write.DeleteOnClose = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"清理失败 {virtualPath}：{ex.Message}");
        }
        finally
        {
            if (write.Written || info.DeletePending)
            {
                _engine.Invalidate(virtualPath);
            }
        }
    }

    public void CloseFile(string fileName, IDokanFileInfo info)
    {
        if (info.Context is WriteContext write)
        {
            write.Dispose();
            if (write.DeleteOnClose || info.DeletePending)
            {
                try
                {
                    if (File.Exists(write.BackendPath)) File.Delete(write.BackendPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log.Warn($"关闭时删除失败 {fileName}：{ex.Message}");
                }
                _engine.Invalidate(NormalizeVirtual(fileName));
            }
        }
        else
        {
            (info.Context as OpenContext)?.Dispose();
        }

        info.Context = null;
    }

    // ---------- 元数据 ----------

    public NtStatus GetFileInformation(string fileName, out FileInformation fileInfo, IDokanFileInfo info)
    {
        var virtualPath = NormalizeVirtual(fileName);
        var backendPath = ToBackend(fileName);

        try
        {
            if (Directory.Exists(backendPath))
            {
                var dir = new DirectoryInfo(backendPath);
                if (!dir.Exists)
                {
                    fileInfo = new FileInformation();
                    return NtStatus.ObjectNameNotFound;
                }
                fileInfo = new FileInformation
                {
                    FileName = dir.Name,
                    Attributes = dir.Attributes,
                    CreationTime = dir.CreationTime,
                    LastAccessTime = dir.LastAccessTime,
                    LastWriteTime = dir.LastWriteTime,
                    Length = 0,
                };
                return NtStatus.Success;
            }

            if (info.Context is ReadContext read)
            {
                var metadata = _engine.TryGetMetadata(virtualPath);
                var lastWrite = metadata is { } m
                    ? m.LastWriteTimeUtc.ToLocalTime()
                    : new DateTime(read.Handle.Stamp.LastWriteUtcTicks, DateTimeKind.Utc).ToLocalTime();
                fileInfo = new FileInformation
                {
                    FileName = Path.GetFileName(fileName),
                    Attributes = metadata?.Attributes ?? FileAttributes.Normal | FileAttributes.Archive,
                    CreationTime = metadata?.CreationTimeUtc.ToLocalTime() ?? lastWrite,
                    LastAccessTime = metadata?.LastAccessTimeUtc.ToLocalTime() ?? lastWrite,
                    LastWriteTime = lastWrite,
                    Length = read.Handle.Length,
                };
                return NtStatus.Success;
            }

            var file = new FileInfo(backendPath);
            if (!file.Exists)
            {
                fileInfo = new FileInformation();
                return NtStatus.ObjectNameNotFound;
            }
            fileInfo = new FileInformation
            {
                FileName = file.Name,
                Attributes = file.Attributes,
                CreationTime = file.CreationTime,
                LastAccessTime = file.LastAccessTime,
                LastWriteTime = file.LastWriteTime,
                Length = file.Length,
            };
            return NtStatus.Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Debug($"读取属性失败 {virtualPath}：{ex.Message}");
            fileInfo = new FileInformation();
            return NtStatus.Error;
        }
    }

    public NtStatus FindFiles(string fileName, out IList<FileInformation> files, IDokanFileInfo info) =>
        FindFilesCore(fileName, null, out files);

    public NtStatus FindFilesWithPattern(string fileName, string searchPattern, out IList<FileInformation> files, IDokanFileInfo info) =>
        FindFilesCore(fileName, string.IsNullOrEmpty(searchPattern) ? null : searchPattern, out files);

    private NtStatus FindFilesCore(string fileName, string? pattern, out IList<FileInformation> files)
    {
        files = new List<FileInformation>();
        var backendPath = ToBackend(fileName);

        try
        {
            var dir = new DirectoryInfo(backendPath);
            if (!dir.Exists) return NtStatus.ObjectPathNotFound;

            foreach (var entry in dir.EnumerateFileSystemInfos())
            {
                if (pattern != null && !DokanHelper.DokanIsNameInExpression(pattern, entry.Name, ignoreCase: true))
                    continue;

                try
                {
                    var isDirectory = entry is DirectoryInfo;
                    files.Add(new FileInformation
                    {
                        FileName = entry.Name,
                        Attributes = entry.Attributes,
                        CreationTime = entry.CreationTime,
                        LastAccessTime = entry.LastAccessTime,
                        LastWriteTime = entry.LastWriteTime,
                        Length = entry is FileInfo file && !isDirectory ? file.Length : 0,
                    });
                }
                catch (IOException)
                {
                    // 单个条目读属性失败（权限/竞态）不影响整个目录列举
                }
            }

            return NtStatus.Success;
        }
        catch (UnauthorizedAccessException)
        {
            return NtStatus.AccessDenied;
        }
        catch (DirectoryNotFoundException)
        {
            return NtStatus.ObjectPathNotFound;
        }
        catch (IOException ex)
        {
            _log.Debug($"目录列举失败 {fileName}：{ex.Message}");
            return NtStatus.Error;
        }
    }

    public NtStatus SetFileAttributes(string fileName, FileAttributes attributes, IDokanFileInfo info)
    {
        try
        {
            File.SetAttributes(ToBackend(fileName), attributes);
            return NtStatus.Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return MapError(ex);
        }
    }

    public NtStatus SetFileTime(string fileName, DateTime? creationTime, DateTime? lastAccessTime, DateTime? lastWriteTime, IDokanFileInfo info)
    {
        var backendPath = ToBackend(fileName);
        try
        {
            if (info.IsDirectory) return NtStatus.Success;
            if (creationTime.HasValue) File.SetCreationTime(backendPath, creationTime.Value);
            if (lastAccessTime.HasValue) File.SetLastAccessTime(backendPath, lastAccessTime.Value);
            if (lastWriteTime.HasValue) File.SetLastWriteTime(backendPath, lastWriteTime.Value);
            _engine.Invalidate(NormalizeVirtual(fileName));
            return NtStatus.Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return MapError(ex);
        }
    }

    public NtStatus SetEndOfFile(string fileName, long length, IDokanFileInfo info) => SetLengthCore(fileName, length, info);

    public NtStatus SetAllocationSize(string fileName, long length, IDokanFileInfo info) => SetLengthCore(fileName, length, info);

    private NtStatus SetLengthCore(string fileName, long length, IDokanFileInfo info)
    {
        if (info.Context is not WriteContext write) return NtStatus.AccessDenied;
        if (length < 0) return NtStatus.InvalidParameter;

        try
        {
            lock (write.Stream)
            {
                write.Stream.SetLength(length);
            }
            write.Written = true;
            _engine.Invalidate(NormalizeVirtual(fileName));
            return NtStatus.Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return MapError(ex);
        }
    }

    public NtStatus DeleteFile(string fileName, IDokanFileInfo info)
    {
        var virtualPath = NormalizeVirtual(fileName);
        var backendPath = ToBackend(fileName);
        if (info.Context is WriteContext)
        {
            // 文件仍被打开：等最后一个句柄关闭时再删除
            info.DeletePending = true;
            _engine.Invalidate(virtualPath);
            return NtStatus.Success;
        }

        try
        {
            if (Directory.Exists(backendPath)) return NtStatus.AccessDenied;
            if (!File.Exists(backendPath)) return NtStatus.ObjectNameNotFound;
            _engine.Invalidate(virtualPath);
            File.Delete(backendPath);
            return NtStatus.Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return MapError(ex);
        }
    }

    public NtStatus DeleteDirectory(string fileName, IDokanFileInfo info)
    {
        try
        {
            Directory.Delete(ToBackend(fileName), recursive: false);
            return NtStatus.Success;
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 145 or 183)
        {
            return NtStatus.DirectoryNotEmpty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return MapError(ex);
        }
    }

    public NtStatus MoveFile(string oldName, string newName, bool replace, IDokanFileInfo info)
    {
        var oldBackend = ToBackend(oldName);
        var newBackend = ToBackend(newName);

        try
        {
            if (!File.Exists(oldBackend)) return NtStatus.ObjectNameNotFound;
            _engine.Invalidate(NormalizeVirtual(oldName));
            _engine.Invalidate(NormalizeVirtual(newName));
            File.Move(oldBackend, newBackend, replace);
            return NtStatus.Success;
        }
        catch (IOException ex) when (!replace && (ex.HResult & 0xFFFF) is 183)
        {
            return NtStatus.ObjectNameCollision;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return MapError(ex);
        }
    }

    public NtStatus LockFile(string fileName, long offset, long length, IDokanFileInfo info) => NtStatus.Success;

    public NtStatus UnlockFile(string fileName, long offset, long length, IDokanFileInfo info) => NtStatus.Success;

    public NtStatus GetDiskFreeSpace(out long freeBytesAvailable, out long totalNumberOfBytes, out long totalNumberOfFreeBytes, IDokanFileInfo info)
    {
        freeBytesAvailable = 0;
        totalNumberOfBytes = 0;
        totalNumberOfFreeBytes = 0;

        if (GetDiskFreeSpaceExW(_backendRoot, out var available, out var total, out var free))
        {
            freeBytesAvailable = (long)Math.Min(available, long.MaxValue);
            totalNumberOfBytes = (long)Math.Min(total, long.MaxValue);
            totalNumberOfFreeBytes = (long)Math.Min(free, long.MaxValue);
            return NtStatus.Success;
        }

        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(_options.CacheDirectory)!);
            freeBytesAvailable = drive.AvailableFreeSpace;
            totalNumberOfBytes = drive.TotalSize;
            totalNumberOfFreeBytes = drive.TotalFreeSpace;
            return NtStatus.Success;
        }
        catch
        {
            return NtStatus.Error;
        }
    }

    public NtStatus GetVolumeInformation(out string volumeLabel, out FileSystemFeatures features, out string fileSystemName,
        out uint maximumComponentLength, IDokanFileInfo info)
    {
        volumeLabel = "NasCache";
        features = FileSystemFeatures.CasePreservedNames | FileSystemFeatures.UnicodeOnDisk |
                   FileSystemFeatures.CaseSensitiveSearch | FileSystemFeatures.PersistentAcls;
        fileSystemName = "NTFS";
        maximumComponentLength = 255;
        return NtStatus.Success;
    }

    public NtStatus GetFileSecurity(string fileName, out FileSystemSecurity security, AccessControlSections sections, IDokanFileInfo info)
    {
        security = _security;
        return NtStatus.Success;
    }

    public NtStatus SetFileSecurity(string fileName, FileSystemSecurity security, AccessControlSections sections, IDokanFileInfo info) =>
        NtStatus.Success;

    public NtStatus FindStreams(string fileName, out IList<FileInformation> streams, IDokanFileInfo info)
    {
        streams = new List<FileInformation>();
        return NtStatus.Success;
    }

    public NtStatus Mounted(string mountPoint, IDokanFileInfo info)
    {
        _log.Info($"虚拟盘已挂载：{mountPoint}");
        return NtStatus.Success;
    }

    public NtStatus Unmounted(IDokanFileInfo info)
    {
        _log.Info("虚拟盘已卸载");
        return NtStatus.Success;
    }

    // ---------- 辅助 ----------

    private static NtStatus MapError(Exception ex) => ex switch
    {
        UnauthorizedAccessException => NtStatus.AccessDenied,
        FileNotFoundException => NtStatus.ObjectNameNotFound,
        DirectoryNotFoundException => NtStatus.ObjectPathNotFound,
        IOException io when (io.HResult & 0xFFFF) is 32 or 33 => NtStatus.SharingViolation,
        IOException => NtStatus.Error,
        _ => NtStatus.Error,
    };

    private static FileSystemSecurity CreateDefaultSecurity()
    {
        var security = new FileSecurity();
        var world = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        security.AddAccessRule(new FileSystemAccessRule(
            world,
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        return security;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetDiskFreeSpaceExW(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailableToCaller,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);
}
