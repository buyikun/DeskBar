using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeskBar.Services;

/// <summary>A single, already-filtered HID collection used by a known vendor reader.</summary>
internal sealed record HidBatteryChannel(
    string Path,
    Guid ContainerId,
    ushort VendorId,
    ushort ProductId,
    ushort UsagePage,
    ushort Usage,
    ushort InputLength,
    ushort OutputLength);

/// <summary>Opens one known HID collection with cancellable overlapped stream I/O.</summary>
internal static class HidBatteryTransport
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x40000000;

    internal static FileStream? Open(HidBatteryChannel channel, bool writable = true)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (string.IsNullOrWhiteSpace(channel.Path)) return null;

        uint access = GenericRead | (writable ? GenericWrite : 0);
        SafeFileHandle handle = CreateFileW(channel.Path, access, FileShareReadWrite,
            IntPtr.Zero, OpenExisting, FileFlagOverlapped, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        try
        {
            return new FileStream(handle, writable ? FileAccess.ReadWrite : FileAccess.Read, 1, isAsync: true);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);
}
