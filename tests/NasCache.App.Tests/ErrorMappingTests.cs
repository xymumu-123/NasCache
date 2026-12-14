using System.IO;
using DokanNet;
using NasCache.App;
using Xunit;

namespace NasCache.App.Tests;

/// <summary>
/// 网络/设备类错误码的映射：这些码只有真机上才出现（NAS 关机、U 盘拔掉、写保护），
/// 本地磁盘与 SMB 回环都测不出来，所以这里直接按 HResult 断言。
/// </summary>
public sealed class ErrorMappingTests
{
    private static IOException WithCode(int code) =>
        new IOException("模拟错误", unchecked((int)(0x80070000 | (uint)code)));

    [Theory]
    [InlineData(1231)] // ERROR_NETWORK_UNREACHABLE —— NAS 关机最常见
    [InlineData(1232)] // ERROR_HOST_UNREACHABLE
    [InlineData(121)]  // ERROR_SEM_TIMEOUT
    [InlineData(12002)] // ERROR_INTERNET_TIMEOUT
    [InlineData(59)]   // ERROR_UNEXP_NET_ERR
    [InlineData(64)]   // ERROR_NETNAME_DELETED —— 会话中途被断
    [InlineData(67)]   // ERROR_BAD_NET_NAME
    [InlineData(53)]   // ERROR_BAD_NETPATH
    public void NetworkErrorsMeanDeviceNotReady(int code)
    {
        Assert.Equal(NtStatus.NoSuchDevice, AggregateFileSystem.Map(WithCode(code)));
    }

    [Fact]
    public void WriteProtectedDeviceIsAccessDenied()
    {
        Assert.Equal(NtStatus.AccessDenied, AggregateFileSystem.Map(WithCode(19)));
    }

    [Fact]
    public void NotReadyDeviceMeansDeviceNotReady()
    {
        Assert.Equal(NtStatus.NoSuchDevice, AggregateFileSystem.Map(WithCode(21)));
    }

    [Fact]
    public void DiskFullIsStillDiskFull()
    {
        Assert.Equal(NtStatus.DiskFull, AggregateFileSystem.Map(WithCode(112)));
    }

    [Fact]
    public void UnknownIoErrorStaysGeneric()
    {
        Assert.Equal(NtStatus.Error, AggregateFileSystem.Map(WithCode(1)));
    }
}
