using System.Security.AccessControl;
using System.Security.Principal;
using DokanNet;
using NasCache.Core;
using DokanAccess = DokanNet.FileAccess;

namespace NasCache.App;

/// <summary>
/// 多路径聚合盘的 Dokan 适配层。
/// 目录语义完全由索引提供（后端离线不影响目录可见性），文件读写交给各后端自己的缓存引擎。
/// </summary>
public sealed class AggregateFileSystem : IDokanOperations
{
    private readonly PoolRouter _router;
    private readonly Log _log;
    private readonly FileSystemSecurity _security;

    public AggregateFileSystem(PoolRouter router, Log log)
    {
        _router = router;
        _log = log;
        _security = CreateDefaultSecurity();
    }

    public PoolRouter Router => _router;

    // ---------- 打开上下文 ----------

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
        public ReadContext(ICachedReadHandle handle, string relativePath)
        {
            Handle = handle;
            RelativePath = relativePath;
        }

        public ICachedReadHandle Handle { get; }
        public string RelativePath { get; }
        public long LastEnd { get; set; } = -1;
        public bool CountedOpen { get; set; }
        public bool ProcessResolved { get; set; }
        public string? ProcessName { get; set; }

        protected override void DisposeCore()
        {
            try { Handle.Dispose(); } catch { /* ignore */ }
        }
    }

    private sealed class WriteContext : OpenContext
    {
        public WriteContext(FileStream stream, string relativePath)
        {
            Stream = stream;
            RelativePath = relativePath;
        }

        public FileStream Stream { get; }
        public string RelativePath { get; }
        public bool Dirty { get; set; }

        protected override void DisposeCore()
        {
            try { Stream.Dispose(); } catch { /* ignore */ }
        }
    }

    // ---------- 打开 ----------

    public NtStatus CreateFile(string fileName, DokanAccess access, FileShare share, FileMode mode,
        FileOptions options, FileAttributes attributes, IDokanFileInfo info)
    {
        var rel = PoolRouter.ToRelative(fileName);

        try
        {
            if (info.IsDirectory) return OpenDirectory(rel, mode);

            // 索引里已有同名目录：直接按目录打开（Explorer 有时先不带 IsDirectory 探测）。
            if (_router.DirectoryExists(rel))
            {
                if (mode == FileMode.CreateNew) return NtStatus.ObjectNameCollision;
                info.IsDirectory = true;
                return NtStatus.Success;
            }

            if (WantsWrite(access, mode))
            {
                var stream = _router.OpenWrite(rel, mode, ToFileAccess(access, mode), share, options);
                info.Context = new WriteContext(stream, rel);
                return NtStatus.Success;
            }

            if (!_router.TryGetRecord(rel, out _))
            {
                if (mode is FileMode.CreateNew or FileMode.Create or FileMode.OpenOrCreate or FileMode.Append)
                {
                    var stream = _router.OpenWrite(rel, mode, System.IO.FileAccess.ReadWrite, share, options);
                    info.Context = new WriteContext(stream, rel);
                    return NtStatus.Success;
                }

                return NtStatus.ObjectNameNotFound;
            }

            // 只取属性时不打开读句柄，避免每次 Explorer 查询都触发一次预取。
            if (!WantsDataRead(access))
            {
                info.Context = null;
                return NtStatus.Success;
            }

            var profile = _router.Profile;
            var processName = profile is { Enabled: true } ? profile.ResolveProcess(info.ProcessId) : null;
            info.Context = new ReadContext(_router.OpenRead(rel, processName), rel)
            {
                ProcessName = processName,
                ProcessResolved = true,
            };
            return NtStatus.Success;
        }
        catch (PoolException ex)
        {
            return Map(ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            _log.Warn($"打开失败 {fileName}：{ex.Message}");
            return Map(ex);
        }
    }

    private NtStatus OpenDirectory(string rel, FileMode mode)
    {
        try
        {
            switch (mode)
            {
                case FileMode.CreateNew:
                    if (_router.DirectoryExists(rel) || _router.TryGetRecord(rel, out _))
                        return NtStatus.ObjectNameCollision;
                    _router.CreateDirectory(rel);
                    return NtStatus.Success;

                case FileMode.Open:
                case FileMode.OpenOrCreate:
                    if (_router.DirectoryExists(rel)) return NtStatus.Success;
                    if (mode == FileMode.OpenOrCreate)
                    {
                        _router.CreateDirectory(rel);
                        return NtStatus.Success;
                    }
                    return NtStatus.ObjectPathNotFound;

                default:
                    return _router.DirectoryExists(rel) ? NtStatus.Success : NtStatus.ObjectPathNotFound;
            }
        }
        catch (PoolException ex)
        {
            return Map(ex);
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

    private static bool WantsDataRead(DokanAccess access) =>
        (access & (DokanAccess.ReadData | DokanAccess.GenericRead | DokanAccess.GenericAll)) != 0;

    private static System.IO.FileAccess ToFileAccess(DokanAccess access, FileMode mode)
    {
        if (mode == FileMode.Append) return System.IO.FileAccess.Write;

        var wantsData = (access & (DokanAccess.WriteData | DokanAccess.AppendData |
                                   DokanAccess.GenericWrite | DokanAccess.GenericAll)) != 0;
        return wantsData ? System.IO.FileAccess.ReadWrite : System.IO.FileAccess.Read;
    }

    // ---------- 读写 ----------

    public NtStatus ReadFile(string fileName, byte[] buffer, out int bytesRead, long offset, IDokanFileInfo info)
    {
        bytesRead = 0;
        try
        {
            switch (info.Context)
            {
                case ReadContext read:
                    bytesRead = read.Handle.Read(offset, buffer, buffer.Length);
                    if (bytesRead > 0) RecordProfileRead(read, info.ProcessId, offset, bytesRead);
                    return NtStatus.Success;

                case WriteContext write:
                    lock (write.Stream)
                    {
                        if (offset > write.Stream.Length) return NtStatus.Success;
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
            return Map(ex);
        }
    }

    /// <summary>把一次真实的文件读取记入访问画像（预热/校验/索引扫描不经过这里）。</summary>
    private void RecordProfileRead(ReadContext context, int processId, long offset, int bytes)
    {
        var profile = _router.Profile;
        if (profile == null || !profile.Enabled) return;
        try
        {
            if (!context.ProcessResolved)
            {
                context.ProcessName = profile.ResolveProcess(processId);
                context.ProcessResolved = true;
            }

            var sequential = context.LastEnd == offset;
            context.LastEnd = offset + bytes;
            var stamp = context.Handle.Stamp;
            profile.RecordFileRead(context.RelativePath, context.ProcessName, stamp.Length, stamp.LastWriteUtcTicks,
                offset, bytes, sequential, firstReadOnHandle: !context.CountedOpen);
            context.CountedOpen = true;
        }
        catch (Exception ex)
        {
            _log.Debug($"访问画像记录异常：{ex.Message}");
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
            write.Dirty = true;
            bytesWritten = buffer.Length;
            return NtStatus.Success;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 后端中途掉线：长度可能已经变了，登记残片等后端恢复后清理。
            _router.NotifyPartialWrite(write.RelativePath);
            _log.Warn($"写入失败 {fileName} offset={offset}：{ex.Message}");
            return Map(ex);
        }
    }

    public NtStatus FlushFileBuffers(string fileName, IDokanFileInfo info)
    {
        if (info.Context is not WriteContext write) return NtStatus.Success;

        try
        {
            lock (write.Stream)
            {
                write.Stream.Flush(true);
                _router.CommitWrite(write.RelativePath, write.Stream.Length);
            }
            return NtStatus.Success;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return Map(ex);
        }
    }

    public void Cleanup(string fileName, IDokanFileInfo info)
    {
        if (info.Context is not WriteContext write) return;

        try
        {
            lock (write.Stream) write.Stream.Flush();
            if (write.Dirty) _router.CommitWrite(write.RelativePath, write.Stream.Length);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _log.Warn($"清理失败 {fileName}：{ex.Message}");
        }
    }

    public void CloseFile(string fileName, IDokanFileInfo info)
    {
        var context = info.Context as OpenContext;
        context?.Dispose();
        info.Context = null;

        if (!info.DeletePending || info.IsDirectory) return;

        try
        {
            _router.Delete(fileName);
        }
        catch (PoolException ex)
        {
            _log.Warn($"关闭时删除失败 {fileName}：{ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"关闭时删除失败 {fileName}：{ex.Message}");
        }
    }

    // ---------- 元数据 ----------

    public NtStatus GetFileInformation(string fileName, out FileInformation fileInfo, IDokanFileInfo info)
    {
        var rel = PoolRouter.ToRelative(fileName);
        fileInfo = new FileInformation();

        try
        {
            switch (info.Context)
            {
                case ReadContext read:
                    fileInfo = BuildFileInfo(_router, rel, read.Handle.Length, read.Handle.Stamp.LastWriteUtcTicks);
                    return NtStatus.Success;

                case WriteContext write:
                {
                    long ticks;
                    lock (write.Stream) ticks = write.Stream.Length;
                    _router.TryGetRecord(rel, out var record);
                    fileInfo = BuildFileInfo(_router, rel, ticks, record?.LastWriteUtcTicks ?? 0);
                    return NtStatus.Success;
                }
            }

            if (_router.DirectoryExists(rel))
            {
                var ticks = _router.Index.DirectoryTimeUtcTicks(rel);
                fileInfo = BuildDirectoryInfo(rel, ticks);
                return NtStatus.Success;
            }

            if (_router.TryGetRecord(rel, out var file))
            {
                fileInfo = BuildFileInfo(_router, rel, file!.Length, file.LastWriteUtcTicks);
                return NtStatus.Success;
            }

            return NtStatus.ObjectNameNotFound;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Debug($"读取属性失败 {fileName}：{ex.Message}");
            return Map(ex);
        }
    }

    private static FileInformation BuildDirectoryInfo(string rel, long ticks)
    {
        var time = ticks > 0 ? FromUtcTicks(ticks) : DateTime.Now;
        return new FileInformation
        {
            FileName = PoolIndex.NameOf(rel),
            Attributes = FileAttributes.Directory,
            CreationTime = time,
            LastAccessTime = time,
            LastWriteTime = time,
            Length = 0,
        };
    }

    private static FileInformation BuildFileInfo(PoolRouter router, string rel, long length, long ticks)
    {
        var time = ticks > 0 ? FromUtcTicks(ticks) : DateTime.Now;
        var attributes = FileAttributes.Archive;
        if (router.TryGetRecord(rel, out var record) && IsReadOnly(router, record!.BackendId))
            attributes |= FileAttributes.ReadOnly;

        return new FileInformation
        {
            FileName = PoolIndex.NameOf(rel),
            Attributes = attributes,
            CreationTime = time,
            LastAccessTime = time,
            LastWriteTime = time,
            Length = length,
        };
    }

    private static bool IsReadOnly(PoolRouter router, string backendId) =>
        router.Backends.FirstOrDefault(b => string.Equals(b.Id, backendId, StringComparison.OrdinalIgnoreCase))
            ?.Options.ReadOnly ?? false;

    private static DateTime FromUtcTicks(long ticks)
    {
        try
        {
            return new DateTime(ticks, DateTimeKind.Utc).ToLocalTime();
        }
        catch (ArgumentOutOfRangeException)
        {
            return DateTime.Now;
        }
    }

    public NtStatus FindFiles(string fileName, out IList<FileInformation> files, IDokanFileInfo info) =>
        FindFilesCore(fileName, null, out files);

    public NtStatus FindFilesWithPattern(string fileName, string searchPattern, out IList<FileInformation> files, IDokanFileInfo info) =>
        FindFilesCore(fileName, string.IsNullOrEmpty(searchPattern) ? null : searchPattern, out files);

    private NtStatus FindFilesCore(string fileName, string? pattern, out IList<FileInformation> files)
    {
        files = new List<FileInformation>();
        var rel = PoolRouter.ToRelative(fileName);

        try
        {
            foreach (var entry in _router.List(rel))
            {
                if (pattern != null && !DokanHelper.DokanIsNameInExpression(pattern, entry.Name, ignoreCase: true))
                    continue;

                var childRel = rel.Length == 0 ? entry.Name : rel + "\\" + entry.Name;
                files.Add(entry.IsDirectory
                    ? BuildDirectoryInfo(childRel, _router.Index.DirectoryTimeUtcTicks(childRel))
                    : BuildFileInfo(_router, childRel, entry.Length, entry.LastWriteUtcTicks));
            }

            return NtStatus.Success;
        }
        catch (PoolException ex)
        {
            return Map(ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Debug($"目录列举失败 {fileName}：{ex.Message}");
            return Map(ex);
        }
    }

    public NtStatus SetFileAttributes(string fileName, FileAttributes attributes, IDokanFileInfo info) =>
        NtStatus.Success;

    public NtStatus SetFileTime(string fileName, DateTime? creationTime, DateTime? lastAccessTime,
        DateTime? lastWriteTime, IDokanFileInfo info)
    {
        if (!lastWriteTime.HasValue || info.IsDirectory) return NtStatus.Success;

        var rel = PoolRouter.ToRelative(fileName);
        try
        {
            if (_router.TryGetRecord(rel, out var record))
                _router.CommitWrite(rel, record!.Length, lastWriteTime.Value);
            return NtStatus.Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Map(ex);
        }
    }

    public NtStatus SetEndOfFile(string fileName, long length, IDokanFileInfo info) =>
        SetLengthCore(fileName, length, info);

    public NtStatus SetAllocationSize(string fileName, long length, IDokanFileInfo info) =>
        SetLengthCore(fileName, length, info);

    private NtStatus SetLengthCore(string fileName, long length, IDokanFileInfo info)
    {
        if (info.Context is not WriteContext write) return NtStatus.AccessDenied;
        if (length < 0) return NtStatus.InvalidParameter;

        try
        {
            lock (write.Stream) write.Stream.SetLength(length);
            write.Dirty = true;
            _router.CommitWrite(write.RelativePath, length);
            return NtStatus.Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Map(ex);
        }
    }

    // ---------- 删除与移动 ----------

    public NtStatus DeleteFile(string fileName, IDokanFileInfo info)
    {
        var rel = PoolRouter.ToRelative(fileName);

        if (_router.DirectoryExists(rel)) return NtStatus.AccessDenied;
        if (!_router.TryGetRecord(rel, out _)) return NtStatus.ObjectNameNotFound;

        var resolved = _router.Locate(rel);
        if (resolved != null)
        {
            if (resolved.Backend.Options.ReadOnly) return NtStatus.AccessDenied;
            if (!resolved.Backend.Online) return NtStatus.NoSuchDevice;
        }

        // 真正删除放到 CloseFile，保证最后一个句柄关闭后才落盘。
        info.DeletePending = true;
        return NtStatus.Success;
    }

    public NtStatus DeleteDirectory(string fileName, IDokanFileInfo info)
    {
        try
        {
            _router.DeleteDirectory(fileName);
            return NtStatus.Success;
        }
        catch (PoolException ex)
        {
            return Map(ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Map(ex);
        }
    }

    public NtStatus MoveFile(string oldName, string newName, bool replace, IDokanFileInfo info)
    {
        try
        {
            if (info.IsDirectory)
                _router.MoveDirectory(oldName, newName, replace);
            else
                _router.Move(oldName, newName, replace);

            return NtStatus.Success;
        }
        catch (PoolException ex)
        {
            return Map(ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Map(ex);
        }
    }

    // ---------- 其它 ----------

    public NtStatus LockFile(string fileName, long offset, long length, IDokanFileInfo info) => NtStatus.Success;

    public NtStatus UnlockFile(string fileName, long offset, long length, IDokanFileInfo info) => NtStatus.Success;

    public NtStatus GetDiskFreeSpace(out long freeBytesAvailable, out long totalNumberOfBytes,
        out long totalNumberOfFreeBytes, IDokanFileInfo info)
    {
        var (free, total) = _router.GetFreeSpace();
        freeBytesAvailable = Math.Max(0, free);
        totalNumberOfBytes = Math.Max(0, total);
        totalNumberOfFreeBytes = Math.Max(0, free);
        return total > 0 ? NtStatus.Success : NtStatus.Error;
    }

    public NtStatus GetVolumeInformation(out string volumeLabel, out FileSystemFeatures features,
        out string fileSystemName, out uint maximumComponentLength, IDokanFileInfo info)
    {
        volumeLabel = "NasCache";
        features = FileSystemFeatures.CasePreservedNames | FileSystemFeatures.UnicodeOnDisk |
                   FileSystemFeatures.CaseSensitiveSearch | FileSystemFeatures.PersistentAcls;
        fileSystemName = "NTFS";
        maximumComponentLength = 255;
        return NtStatus.Success;
    }

    public NtStatus GetFileSecurity(string fileName, out FileSystemSecurity security, AccessControlSections sections,
        IDokanFileInfo info)
    {
        security = _security;
        return NtStatus.Success;
    }

    public NtStatus SetFileSecurity(string fileName, FileSystemSecurity security, AccessControlSections sections,
        IDokanFileInfo info) => NtStatus.Success;

    public NtStatus FindStreams(string fileName, out IList<FileInformation> streams, IDokanFileInfo info)
    {
        streams = new List<FileInformation>();
        return NtStatus.Success;
    }

    public NtStatus Mounted(string mountPoint, IDokanFileInfo info)
    {
        _log.Info($"聚合盘已挂载：{mountPoint}（后端 {_router.Backends.Count} 个）");
        return NtStatus.Success;
    }

    public NtStatus Unmounted(IDokanFileInfo info)
    {
        _log.Info("聚合盘已卸载");
        return NtStatus.Success;
    }

    // ---------- 映射 ----------

    private static NtStatus Map(PoolException ex) => ex.Error switch
    {
        PoolError.NotFound => NtStatus.ObjectNameNotFound,
        PoolError.PathNotFound => NtStatus.ObjectPathNotFound,
        PoolError.InvalidPath => NtStatus.ObjectPathSyntaxBad,
        PoolError.AccessDenied => NtStatus.AccessDenied,
        PoolError.DiskFull => NtStatus.DiskFull,
        PoolError.BackendOffline => NtStatus.NoSuchDevice,
        PoolError.AlreadyExists => NtStatus.ObjectNameCollision,
        PoolError.DirectoryNotEmpty => NtStatus.DirectoryNotEmpty,
        PoolError.Sharing => NtStatus.SharingViolation,
        PoolError.NotSupported => NtStatus.NotImplemented,
        _ => NtStatus.Error,
    };

    internal static NtStatus Map(Exception ex) => ex switch
    {
        UnauthorizedAccessException => NtStatus.AccessDenied,
        FileNotFoundException => NtStatus.ObjectNameNotFound,
        DirectoryNotFoundException => NtStatus.ObjectPathNotFound,
        ObjectDisposedException => NtStatus.InvalidHandle,
        IOException io when (io.HResult & 0xFFFF) is 183 or 80 => NtStatus.ObjectNameCollision,
        IOException io when (io.HResult & 0xFFFF) is 32 or 33 => NtStatus.SharingViolation,
        IOException io when (io.HResult & 0xFFFF) is 39 or 112 => NtStatus.DiskFull,

        // 物理写保护（U 盘 / SD 卡开关）和「设备未就绪」（读卡器没插卡）：
        // 前者是权限类拒绝，后者是设备不在，都不要落成通用错误。
        IOException io when (io.HResult & 0xFFFF) is 19 => NtStatus.AccessDenied,
        IOException io when (io.HResult & 0xFFFF) is 21 => NtStatus.NoSuchDevice,

        // 后端掉线在网络路径上的几种常见码：53 找不到网络路径、59 意外网络错误、
        // 64 网络名不再可用、67 找不到网络名、121 信号灯超时、1231 网络不可达、
        // 1232 主机不可达、12002 请求超时。这些全都应该表现为「设备未就绪」，
        // 而不是一个让程序无法解释的通用错误——NAS 关机时最常见的就是 1231。
        IOException io when (io.HResult & 0xFFFF) is 59 or 64 or 67 or 53 or 121 or 1231 or 1232 or 12002
            => NtStatus.NoSuchDevice,
        IOException => NtStatus.Error,
        _ => NtStatus.Error,
    };

    private static FileSystemSecurity CreateDefaultSecurity()
    {
        var security = new FileSecurity();
        var world = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        security.AddAccessRule(new FileSystemAccessRule(world, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }
}
