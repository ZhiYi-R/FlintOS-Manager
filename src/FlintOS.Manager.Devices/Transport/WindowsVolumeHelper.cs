using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FlintOS.Manager.Devices.Transport;

public static class WindowsVolumeHelper
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;

    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
    private const uint FSCTL_LOCK_VOLUME = 0x00090018;
    private const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;
    private const uint IOCTL_STORAGE_MEDIA_REMOVAL = 0x002D4804;
    private const uint IOCTL_STORAGE_EJECT_MEDIA = 0x002D4808;

    public static IReadOnlyList<BlockDeviceInfo> EnumerateWindowsRemovableVolumes()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Array.Empty<BlockDeviceInfo>();
        }

        var list = new List<BlockDeviceInfo>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Removable || !drive.IsReady)
                {
                    continue;
                }
                string root = drive.Name;
                string label = drive.VolumeLabel ?? string.Empty;
                long size = drive.TotalSize;
                var (vendor, product, _) = QueryStorageIdentity(ToVolumeDevicePath(root));
                list.Add(new BlockDeviceInfo(
                    IsHotplug: true,
                    Vendor: vendor,
                    Model: product,
                    Label: label,
                    SizeBytes: size,
                    KernelName: root,
                    MountPoint: root));
            }
            catch
            {
                // Ignore inaccessible removable drives (e.g. empty card readers).
            }
        }
        return list;
    }

    public static void EjectWindowsVolume(string rootPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string volPath = ToVolumeDevicePath(rootPath);
        using var handle = CreateFileW(
            volPath,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            throw new IOException($"Failed to open volume {volPath} for eject (Win32 error={Marshal.GetLastWin32Error()}).");
        }

        _ = DeviceIoControl(handle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        _ = DeviceIoControl(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);

        var pmr = new PreventMediaRemoval { Prevent = 0 };
        nint pmrPtr = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.WriteByte(pmrPtr, pmr.Prevent);
            _ = DeviceIoControl(handle, IOCTL_STORAGE_MEDIA_REMOVAL, pmrPtr, 1, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        finally
        {
            Marshal.FreeHGlobal(pmrPtr);
        }

        if (!DeviceIoControl(handle, IOCTL_STORAGE_EJECT_MEDIA, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
        {
            int err = Marshal.GetLastWin32Error();
            throw new IOException($"Failed to eject {volPath} (Win32 error={err}).");
        }
    }

    private static string ToVolumeDevicePath(string rootPath)
    {
        string trimmed = rootPath.Trim().TrimEnd('\\', '/');
        if (trimmed.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return trimmed;
        }
        return $@"\\.\{trimmed}";
    }

    private static (string Vendor, string Product, string Serial) QueryStorageIdentity(string volumePath)
    {
        using var handle = CreateFileW(
            volumePath,
            0, // Metadata query only: works without Administrator rights.
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return (string.Empty, string.Empty, string.Empty);
        }

        var query = new StoragePropertyQuery { PropertyId = 0, QueryType = 0, AdditionalParameters = 0 };
        const int outSize = 4096;
        nint outPtr = Marshal.AllocHGlobal(outSize);
        try
        {
            if (!DeviceIoControl(handle, IOCTL_STORAGE_QUERY_PROPERTY, ref query, (uint)Marshal.SizeOf<StoragePropertyQuery>(), outPtr, outSize, out uint returned, IntPtr.Zero) || returned < 36)
            {
                return (string.Empty, string.Empty, string.Empty);
            }

            var desc = Marshal.PtrToStructure<StorageDeviceDescriptor>(outPtr);
            return (
                ReadAnsiAt(outPtr, returned, desc.VendorIdOffset),
                ReadAnsiAt(outPtr, returned, desc.ProductIdOffset),
                ReadAnsiAt(outPtr, returned, desc.SerialNumberOffset));
        }
        finally
        {
            Marshal.FreeHGlobal(outPtr);
        }
    }

    private static string ReadAnsiAt(nint basePtr, uint maxLen, uint offset)
    {
        if (offset == 0 || offset >= maxLen) return string.Empty;
        return Marshal.PtrToStringAnsi(nint.Add(basePtr, (int)offset))?.Trim() ?? string.Empty;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public int PropertyId;
        public int QueryType;
        public byte AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StorageDeviceDescriptor
    {
        public uint Version;
        public uint Size;
        public byte DeviceType;
        public byte DeviceTypeModifier;
        public byte RemovableMedia;
        public byte CommandQueueing;
        public uint VendorIdOffset;
        public uint ProductIdOffset;
        public uint ProductRevisionOffset;
        public uint SerialNumberOffset;
        public int BusType;
        public uint RawPropertiesLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PreventMediaRemoval
    {
        public byte Prevent;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref StoragePropertyQuery lpInBuffer,
        uint nInBufferSize,
        nint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        nint lpInBuffer,
        uint nInBufferSize,
        nint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);
}
