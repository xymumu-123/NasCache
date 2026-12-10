using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace NasCache.Core;

/// <summary>
/// 后端易失性识别。决定默认是否只读：
/// 网络共享（UNC / 映射盘）和 USB 移动硬盘属于易失性后端，默认只读。
/// </summary>
public static class BackendClassifier
{
    private const int IoctlStorageQueryProperty = 0x002D1400;
    private const int StorageDeviceProperty = 0;
    private const int PropertyStandardQuery = 0;
    private const int BusTypeUsb = 7;
    private const int BusTypeOffset = 28;
    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;

    public static BackendKind Detect(string? path)
    {
        var normalized = PathValidator.Normalize(path);
        if (normalized.Length == 0) return BackendKind.Local;
        if (PathValidator.IsUnc(normalized)) return BackendKind.Network;

        var root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root) || root.Length < 2) return BackendKind.Local;

        var drive = char.ToUpperInvariant(root[0]);
        if (IsMappedNetworkDrive(drive)) return BackendKind.Network;
        if (IsUsbVolume(root)) return BackendKind.Usb;

        try
        {
            // 兜底：IOCTL 不可用时（权限/虚拟盘）退回 DriveType，至少能识别 U 盘。
            if (new DriveInfo(root).DriveType == DriveType.Removable) return BackendKind.Usb;
        }
        catch
        {
            // 忽略
        }

        return BackendKind.Local;
    }

    public static bool IsVolatile(string? path) => Detect(path) is BackendKind.Usb or BackendKind.Network;

    /// <summary>映射网络盘的真实来源在注册表里，盘符本身看不出来。</summary>
    private static bool IsMappedNetworkDrive(char drive)
    {
        if (!OperatingSystem.IsWindows()) return false;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"Network\{drive}");
            return key?.GetValue("RemotePath") is string remote &&
                   remote.StartsWith(@"\\", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 大多数 USB 移动硬盘在 Windows 里报 Fixed，只有 U 盘才报 Removable，
    /// 所以必须查总线类型：STORAGE_DEVICE_DESCRIPTOR.BusType == Usb。
    /// </summary>
    private static bool IsUsbVolume(string root)
    {
        var device = @"\\.\" + root.TrimEnd('\\');

        SafeFileHandle? handle = null;
        IntPtr buffer = IntPtr.Zero;

        try
        {
            handle = CreateFileW(device, 0, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (handle.IsInvalid) return false;

            var query = new StoragePropertyQuery
            {
                PropertyId = StorageDeviceProperty,
                QueryType = PropertyStandardQuery,
            };

            const int size = 1024;
            buffer = Marshal.AllocHGlobal(size);

            if (!DeviceIoControl(handle, IoctlStorageQueryProperty, ref query,
                    Marshal.SizeOf<StoragePropertyQuery>(), buffer, size, out var returned, IntPtr.Zero) ||
                returned <= BusTypeOffset)
            {
                return false;
            }

            return Marshal.ReadInt32(buffer, BusTypeOffset) == BusTypeUsb;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            handle?.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public int PropertyId;
        public int QueryType;
        public byte AdditionalParameters;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flags, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint controlCode,
        ref StoragePropertyQuery inBuffer, int inBufferSize, IntPtr outBuffer, int outBufferSize,
        out int bytesReturned, IntPtr overlapped);
}
