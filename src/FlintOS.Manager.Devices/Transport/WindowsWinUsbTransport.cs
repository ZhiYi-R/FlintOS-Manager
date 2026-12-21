using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FlintOS.Manager.Devices.Transport;

public sealed class WindowsWinUsbTransport : IUsbBulkTransport
{
    public static readonly Guid FlintOsPrimeWinUsbGuid = new("8E4C7A31-9B2D-4F6E-A152-3C7D5E8F9012");

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;

    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_ALLCLASSES = 0x00000004;
    private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    private const uint SPDRP_SERVICE = 0x00000004;
    private const uint DICS_FLAG_GLOBAL = 0x00000001;
    private const uint DIREG_DEV = 0x00000001;
    private const uint KEY_READ = 0x00020019;
    private const uint REG_SZ = 1;
    private const uint REG_MULTI_SZ = 7;

    private const uint PIPE_TRANSFER_TIMEOUT = 0x03;
    private const byte USB_DEVICE_DESCRIPTOR_TYPE = 0x01;
    private const byte USB_STRING_DESCRIPTOR_TYPE = 0x03;
    private const int MaxChunkBytes = 65536;
    private static readonly nint InvalidHandleValue = new(-1);

    public IReadOnlyList<UsbBulkDeviceDescriptor> Enumerate(
        ushort? vendorId = null,
        ushort? productId = null,
        (byte Class, byte SubClass, byte Protocol)? interfaceFilter = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Array.Empty<UsbBulkDeviceDescriptor>();
        }

        var candidateGuids = new HashSet<Guid> { FlintOsPrimeWinUsbGuid };
        CollectBoundWinUsbInterfaceGuids(candidateGuids);

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Guid guid in candidateGuids)
        {
            foreach (string path in EnumerateInterfacePaths(guid))
            {
                paths.Add(path);
            }
        }

        var results = new List<UsbBulkDeviceDescriptor>();
        foreach (string path in paths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            if (vendorId.HasValue && !ContainsVidPidToken(path, "vid_", vendorId.Value))
            {
                continue;
            }
            if (productId.HasValue && !ContainsVidPidToken(path, "pid_", productId.Value))
            {
                continue;
            }

            if (TryInspectWinUsbDevice(path, out var desc))
            {
                if (vendorId.HasValue && desc.VendorId != vendorId.Value) continue;
                if (productId.HasValue && desc.ProductId != productId.Value) continue;
                if (interfaceFilter is { } f &&
                    (desc.InterfaceClass != f.Class ||
                     desc.InterfaceSubClass != f.SubClass ||
                     desc.InterfaceProtocol != f.Protocol))
                {
                    continue;
                }
                results.Add(desc);
            }
        }

        return results;
    }

    public IUsbBulkStream Open(UsbBulkDeviceDescriptor device, bool detachKernelDriver = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WinUSB transport is supported on Windows only.");
        }

        var fileHandle = CreateFileW(
            device.DeviceNodePath,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OVERLAPPED,
            IntPtr.Zero);

        if (fileHandle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            throw new IOException($"Failed to open WinUSB device {device.DeviceNodePath} (Win32 error={err}).");
        }

        if (!WinUsb_Initialize(fileHandle, out nint winUsbHandle))
        {
            int err = Marshal.GetLastWin32Error();
            fileHandle.Dispose();
            throw new IOException($"WinUsb_Initialize failed for {device.DeviceNodePath} (Win32 error={err}).");
        }

        return new WindowsWinUsbStream(fileHandle, winUsbHandle);
    }

    private static bool ContainsVidPidToken(string path, string prefix, ushort value) =>
        path.Contains($"{prefix}{value:x4}", StringComparison.OrdinalIgnoreCase);

    private static void CollectBoundWinUsbInterfaceGuids(HashSet<Guid> target)
    {
        nint devInfoSet = SetupDiGetClassDevsW(IntPtr.Zero, "USB", IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
        if (devInfoSet == IntPtr.Zero || devInfoSet == InvalidHandleValue)
        {
            return;
        }

        try
        {
            var devInfo = new SpDevInfoData { CbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
            for (uint index = 0; SetupDiEnumDeviceInfo(devInfoSet, index, ref devInfo); index++)
            {
                string service = ReadDeviceRegistryPropertyString(devInfoSet, ref devInfo, SPDRP_SERVICE);
                if (!service.Equals("WinUSB", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                nint hKey = SetupDiOpenDevRegKey(devInfoSet, ref devInfo, DICS_FLAG_GLOBAL, 0, DIREG_DEV, KEY_READ);
                if (hKey == IntPtr.Zero || hKey == InvalidHandleValue)
                {
                    continue;
                }

                try
                {
                    foreach (string rawGuid in ReadRegistryGuids(hKey, "DeviceInterfaceGUIDs"))
                    {
                        if (Guid.TryParse(rawGuid, out Guid g)) target.Add(g);
                    }
                    foreach (string rawGuid in ReadRegistryGuids(hKey, "DeviceInterfaceGUID"))
                    {
                        if (Guid.TryParse(rawGuid, out Guid g)) target.Add(g);
                    }
                }
                finally
                {
                    _ = RegCloseKey(hKey);
                }
            }
        }
        finally
        {
            _ = SetupDiDestroyDeviceInfoList(devInfoSet);
        }
    }

    private static List<string> EnumerateInterfacePaths(Guid interfaceGuid)
    {
        var list = new List<string>();
        Guid guid = interfaceGuid;
        nint devInfoSet = SetupDiGetClassDevsW(ref guid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfoSet == IntPtr.Zero || devInfoSet == InvalidHandleValue)
        {
            return list;
        }

        try
        {
            var ifaceData = new SpDeviceInterfaceData { CbSize = (uint)Marshal.SizeOf<SpDeviceInterfaceData>() };
            for (uint index = 0; SetupDiEnumDeviceInterfaces(devInfoSet, IntPtr.Zero, ref guid, index, ref ifaceData); index++)
            {
                uint required = 0;
                _ = SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref ifaceData, IntPtr.Zero, 0, out required, IntPtr.Zero);
                if (required < 8)
                {
                    continue;
                }

                nint detailBuf = Marshal.AllocHGlobal((int)required);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref ifaceData, detailBuf, required, out _, IntPtr.Zero))
                    {
                        string? path = Marshal.PtrToStringUni(nint.Add(detailBuf, 4));
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            list.Add(path);
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            _ = SetupDiDestroyDeviceInfoList(devInfoSet);
        }

        return list;
    }

    private static bool TryInspectWinUsbDevice(string devicePath, out UsbBulkDeviceDescriptor descriptor)
    {
        descriptor = default!;
        using var fileHandle = CreateFileW(
            devicePath,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OVERLAPPED,
            IntPtr.Zero);

        if (fileHandle.IsInvalid)
        {
            return false;
        }

        if (!WinUsb_Initialize(fileHandle, out nint winUsbHandle))
        {
            return false;
        }

        try
        {
            byte[] devDesc = new byte[18];
            if (!WinUsb_GetDescriptor(winUsbHandle, USB_DEVICE_DESCRIPTOR_TYPE, 0, 0, devDesc, (uint)devDesc.Length, out uint len) || len < 18)
            {
                return false;
            }
            if (!WinUsb_QueryInterfaceSettings(winUsbHandle, 0, out UsbInterfaceDescriptor ifaceDesc))
            {
                return false;
            }

            ushort vid = BinaryPrimitives.ReadUInt16LittleEndian(devDesc.AsSpan(8, 2));
            ushort pid = BinaryPrimitives.ReadUInt16LittleEndian(devDesc.AsSpan(10, 2));
            string manuf = ReadStringDescriptor(winUsbHandle, devDesc[14]);
            string prod = ReadStringDescriptor(winUsbHandle, devDesc[15]);
            string serial = ReadStringDescriptor(winUsbHandle, devDesc[16]);

            descriptor = new UsbBulkDeviceDescriptor(
                vid,
                pid,
                ifaceDesc.BInterfaceClass,
                ifaceDesc.BInterfaceSubClass,
                ifaceDesc.BInterfaceProtocol,
                ifaceDesc.BInterfaceNumber,
                devicePath,
                string.Empty,
                manuf,
                prod,
                serial);
            return true;
        }
        finally
        {
            _ = WinUsb_Free(winUsbHandle);
        }
    }

    private static string ReadStringDescriptor(nint winUsbHandle, byte index)
    {
        if (index == 0) return string.Empty;
        byte[] buf = new byte[256];
        if (!WinUsb_GetDescriptor(winUsbHandle, USB_STRING_DESCRIPTOR_TYPE, index, 0x0409, buf, (uint)buf.Length, out uint len) || len < 2)
        {
            return string.Empty;
        }
        int strLen = Math.Min(buf[0], (int)len) - 2;
        return strLen > 0 ? Encoding.Unicode.GetString(buf, 2, strLen).Trim('\0', ' ') : string.Empty;
    }

    private static string ReadDeviceRegistryPropertyString(nint devInfoSet, ref SpDevInfoData devInfo, uint property)
    {
        uint bufSize = 512;
        nint buf = Marshal.AllocHGlobal((int)bufSize);
        try
        {
            if (SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfo, property, out _, buf, bufSize, out _))
            {
                return Marshal.PtrToStringUni(buf)?.Trim() ?? string.Empty;
            }
            return string.Empty;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static IEnumerable<string> ReadRegistryGuids(nint hKey, string valueName)
    {
        uint type = 0;
        uint size = 0;
        if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, out type, IntPtr.Zero, ref size) != 0 || size == 0)
        {
            return Array.Empty<string>();
        }

        byte[] data = new byte[size];
        nint buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, out type, buf, ref size) != 0)
            {
                return Array.Empty<string>();
            }
            Marshal.Copy(buf, data, 0, (int)size);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }

        if (type == REG_MULTI_SZ)
        {
            return Encoding.Unicode.GetString(data)
                .Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        if (type == REG_SZ)
        {
            string s = Encoding.Unicode.GetString(data).Trim('\0', ' ');
            return string.IsNullOrEmpty(s) ? Array.Empty<string>() : [s];
        }
        return Array.Empty<string>();
    }

    private sealed class WindowsWinUsbStream : IUsbBulkStream
    {
        private SafeFileHandle? _fileHandle;
        private nint _winUsbHandle;
        private readonly Dictionary<byte, int> _timeouts = new();

        public WindowsWinUsbStream(SafeFileHandle fileHandle, nint winUsbHandle)
        {
            _fileHandle = fileHandle;
            _winUsbHandle = winUsbHandle;
        }

        public int BulkWrite(byte endpoint, ReadOnlySpan<byte> data, int timeoutMs = 5000)
        {
            ObjectDisposedException.ThrowIf(_winUsbHandle == IntPtr.Zero, this);
            ApplyTimeout(endpoint, timeoutMs);

            int total = 0;
            byte[] scratch = new byte[Math.Min(Math.Max(data.Length, 1), MaxChunkBytes)];
            while (total < data.Length)
            {
                int chunk = Math.Min(data.Length - total, scratch.Length);
                data.Slice(total, chunk).CopyTo(scratch);
                if (!WinUsb_WritePipe(_winUsbHandle, endpoint, scratch, (uint)chunk, out uint transferred, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new IOException($"WinUSB write failed on EP 0x{endpoint:X2} (Win32 error={err}).");
                }
                total += (int)transferred;
                if (transferred < chunk) break;
            }
            return total;
        }

        public int BulkRead(byte endpoint, Span<byte> buffer, int timeoutMs = 5000)
        {
            ObjectDisposedException.ThrowIf(_winUsbHandle == IntPtr.Zero, this);
            ApplyTimeout(endpoint, timeoutMs);

            int total = 0;
            byte[] scratch = new byte[Math.Min(Math.Max(buffer.Length, 1), MaxChunkBytes)];
            while (total < buffer.Length)
            {
                int want = Math.Min(buffer.Length - total, scratch.Length);
                if (!WinUsb_ReadPipe(_winUsbHandle, endpoint, scratch, (uint)want, out uint transferred, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new IOException($"WinUSB read failed on EP 0x{endpoint:X2} (Win32 error={err}).");
                }
                if (transferred == 0) break;
                scratch.AsSpan(0, (int)transferred).CopyTo(buffer.Slice(total, (int)transferred));
                total += (int)transferred;
                if (transferred < want) break;
            }
            return total;
        }

        public void BulkReadExact(byte endpoint, Span<byte> buffer, int timeoutMs = 5000)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int n = BulkRead(endpoint, buffer[offset..], timeoutMs);
                if (n <= 0)
                {
                    throw new IOException($"Short WinUSB bulk read on EP 0x{endpoint:X2}: got {offset}/{buffer.Length} byte(s).");
                }
                offset += n;
            }
        }

        private void ApplyTimeout(byte endpoint, int timeoutMs)
        {
            int clamped = Math.Max(0, timeoutMs);
            if (_timeouts.TryGetValue(endpoint, out int prev) && prev == clamped)
            {
                return;
            }
            uint value = (uint)clamped;
            if (WinUsb_SetPipePolicy(_winUsbHandle, endpoint, PIPE_TRANSFER_TIMEOUT, sizeof(uint), ref value))
            {
                _timeouts[endpoint] = clamped;
            }
        }

        public void Dispose()
        {
            if (_winUsbHandle != IntPtr.Zero)
            {
                _ = WinUsb_Free(_winUsbHandle);
                _winUsbHandle = IntPtr.Zero;
            }
            _fileHandle?.Dispose();
            _fileHandle = null;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct UsbInterfaceDescriptor
    {
        public byte BLength;
        public byte BDescriptorType;
        public byte BInterfaceNumber;
        public byte BAlternateSetting;
        public byte BNumEndpoints;
        public byte BInterfaceClass;
        public byte BInterfaceSubClass;
        public byte BInterfaceProtocol;
        public byte IInterface;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public uint CbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public nint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public uint CbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public nint Reserved;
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

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint SetupDiGetClassDevsW(
        ref Guid classGuid,
        IntPtr enumerator,
        IntPtr hwndParent,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint SetupDiGetClassDevsW(
        IntPtr classGuid,
        string? enumerator,
        IntPtr hwndParent,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(
        nint deviceInfoSet,
        uint memberIndex,
        ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        nint deviceInfoSet,
        IntPtr deviceInfoData,
        ref Guid interfaceClassGuid,
        uint memberIndex,
        ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        nint deviceInfoSet,
        ref SpDeviceInterfaceData deviceInterfaceData,
        nint deviceInterfaceDetailData,
        uint deviceInterfaceDetailDataSize,
        out uint requiredSize,
        IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(
        nint deviceInfoSet,
        ref SpDevInfoData deviceInfoData,
        uint property,
        out uint propertyRegDataType,
        nint propertyBuffer,
        uint propertyBufferSize,
        out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern nint SetupDiOpenDevRegKey(
        nint deviceInfoSet,
        ref SpDevInfoData deviceInfoData,
        uint scope,
        uint hwProfile,
        uint keyType,
        uint samDesired);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(nint deviceInfoSet);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(
        nint hKey,
        string lpValueName,
        IntPtr lpReserved,
        out uint lpType,
        nint lpData,
        ref uint lpcbData);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int RegCloseKey(nint hKey);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_Initialize(SafeFileHandle deviceHandle, out nint interfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_Free(nint interfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_QueryInterfaceSettings(
        nint interfaceHandle,
        byte alternateInterfaceNumber,
        out UsbInterfaceDescriptor usbAltInterfaceDescriptor);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_GetDescriptor(
        nint interfaceHandle,
        byte descriptorType,
        byte index,
        ushort languageId,
        byte[] buffer,
        uint bufferLength,
        out uint lengthTransferred);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_SetPipePolicy(
        nint interfaceHandle,
        byte pipeId,
        uint policyType,
        uint valueLength,
        ref uint value);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_WritePipe(
        nint interfaceHandle,
        byte pipeId,
        byte[] buffer,
        uint bufferLength,
        out uint lengthTransferred,
        IntPtr overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_ReadPipe(
        nint interfaceHandle,
        byte pipeId,
        byte[] buffer,
        uint bufferLength,
        out uint lengthTransferred,
        IntPtr overlapped);
}
