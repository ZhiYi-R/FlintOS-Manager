using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace FlintOS.Manager.Devices.Transport;

public sealed class LibUsbBulkTransport : IUsbBulkTransport
{
    private const string LibUsbName = "libusb-1.0";
    private const int LIBUSB_SUCCESS = 0;
    private const int LIBUSB_ERROR_ACCESS = -3;
    private const int LIBUSB_ERROR_NOT_FOUND = -5;
    private const int LIBUSB_ERROR_TIMEOUT = -7;
    private const int LIBUSB_ERROR_NOT_SUPPORTED = -12;
    private const int MaxChunkBytes = 16384;

    // Exposed for ABI verification tests (matched against <libusb-1.0/libusb.h> on 64-bit platforms).
    internal static int DeviceDescriptorSize => Marshal.SizeOf<LibUsbDeviceDescriptor>();
    internal static int ConfigDescriptorSize => Marshal.SizeOf<LibUsbConfigDescriptor>();
    internal static int InterfaceSize => Marshal.SizeOf<LibUsbInterface>();
    internal static int InterfaceDescriptorSize => Marshal.SizeOf<LibUsbInterfaceDescriptor>();

    static LibUsbBulkTransport()
    {
        NativeLibrary.SetDllImportResolver(typeof(LibUsbBulkTransport).Assembly, ResolveLibUsb);
    }

    private static nint ResolveLibUsb(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibUsbName, StringComparison.Ordinal))
        {
            return IntPtr.Zero;
        }

        string[] candidates;
        if (OperatingSystem.IsMacOS())
        {
            candidates =
            [
                Path.Combine(AppContext.BaseDirectory, "libusb-1.0.dylib"),
                "/opt/homebrew/lib/libusb-1.0.dylib",
                "/usr/local/lib/libusb-1.0.dylib",
                "libusb-1.0.dylib",
                "libusb-1.0.0.dylib",
            ];
        }
        else if (OperatingSystem.IsLinux())
        {
            candidates =
            [
                Path.Combine(AppContext.BaseDirectory, "libusb-1.0.so.0"),
                "libusb-1.0.so.0",
                "libusb-1.0.so",
            ];
        }
        else if (OperatingSystem.IsWindows())
        {
            candidates =
            [
                Path.Combine(AppContext.BaseDirectory, "libusb-1.0.dll"),
                "libusb-1.0.dll",
            ];
        }
        else
        {
            return IntPtr.Zero;
        }

        foreach (string candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out nint handle))
            {
                return handle;
            }
        }
        return IntPtr.Zero;
    }

    public unsafe IReadOnlyList<UsbBulkDeviceDescriptor> Enumerate(
        ushort? vendorId = null,
        ushort? productId = null,
        (byte Class, byte SubClass, byte Protocol)? interfaceFilter = null)
    {
        nint ctx;
        try
        {
            if (libusb_init(out ctx) != LIBUSB_SUCCESS)
            {
                return Array.Empty<UsbBulkDeviceDescriptor>();
            }
        }
        catch (DllNotFoundException)
        {
            return Array.Empty<UsbBulkDeviceDescriptor>();
        }
        catch (BadImageFormatException)
        {
            return Array.Empty<UsbBulkDeviceDescriptor>();
        }

        try
        {
            nint listPtr = IntPtr.Zero;
            nint count = libusb_get_device_list(ctx, out listPtr);
            if (count < 0 || listPtr == IntPtr.Zero)
            {
                return Array.Empty<UsbBulkDeviceDescriptor>();
            }

            try
            {
                var results = new List<UsbBulkDeviceDescriptor>();
                nint* devs = (nint*)listPtr;
                for (long i = 0; i < count; i++)
                {
                    nint dev = devs[i];
                    if (dev == IntPtr.Zero) continue;

                    if (libusb_get_device_descriptor(dev, out LibUsbDeviceDescriptor desc) != LIBUSB_SUCCESS)
                    {
                        continue;
                    }
                    if (vendorId.HasValue && desc.IdVendor != vendorId.Value) continue;
                    if (productId.HasValue && desc.IdProduct != productId.Value) continue;

                    byte bus = libusb_get_bus_number(dev);
                    byte addr = libusb_get_device_address(dev);

                    if (libusb_get_active_config_descriptor(dev, out nint cfgPtr) != LIBUSB_SUCCESS || cfgPtr == IntPtr.Zero)
                    {
                        continue;
                    }

                    string manuf = string.Empty;
                    string prod = string.Empty;
                    string serial = string.Empty;
                    bool stringsLoaded = false;

                    try
                    {
                        ref var cfg = ref *(LibUsbConfigDescriptor*)cfgPtr;
                        LibUsbInterface* ifaces = (LibUsbInterface*)cfg.InterfacePtr;
                        if (ifaces == null) continue;

                        for (int ifIdx = 0; ifIdx < cfg.BNumInterfaces; ifIdx++)
                        {
                            ref var iface = ref ifaces[ifIdx];
                            LibUsbInterfaceDescriptor* alts = (LibUsbInterfaceDescriptor*)iface.AltSettingPtr;
                            if (alts == null || iface.NumAltSetting <= 0) continue;

                            ref var alt = ref alts[0];
                            if (interfaceFilter is { } f &&
                                (alt.BInterfaceClass != f.Class ||
                                 alt.BInterfaceSubClass != f.SubClass ||
                                 alt.BInterfaceProtocol != f.Protocol))
                            {
                                continue;
                            }

                            if (!stringsLoaded)
                            {
                                stringsLoaded = true;
                                TryReadStrings(dev, in desc, out manuf, out prod, out serial);
                            }

                            string nodePath = $"libusb:{bus:D3}:{addr:D3}:if{alt.BInterfaceNumber}";
                            results.Add(new UsbBulkDeviceDescriptor(
                                desc.IdVendor,
                                desc.IdProduct,
                                alt.BInterfaceClass,
                                alt.BInterfaceSubClass,
                                alt.BInterfaceProtocol,
                                alt.BInterfaceNumber,
                                nodePath,
                                string.Empty,
                                manuf,
                                prod,
                                serial));
                        }
                    }
                    finally
                    {
                        libusb_free_config_descriptor(cfgPtr);
                    }
                }
                return results;
            }
            finally
            {
                libusb_free_device_list(listPtr, 1);
            }
        }
        finally
        {
            libusb_exit(ctx);
        }
    }

    public unsafe IUsbBulkStream Open(UsbBulkDeviceDescriptor device, bool detachKernelDriver = false)
    {
        if (!TryParseNodePath(device.DeviceNodePath, out byte targetBus, out byte targetAddr, out int parsedIf))
        {
            parsedIf = device.InterfaceNumber;
        }

        int initRc = libusb_init(out nint ctx);
        if (initRc != LIBUSB_SUCCESS)
        {
            throw new IOException($"libusb_init failed (code={initRc}).");
        }

        nint handle = IntPtr.Zero;
        try
        {
            nint count = libusb_get_device_list(ctx, out nint listPtr);
            if (count < 0 || listPtr == IntPtr.Zero)
            {
                throw new IOException($"libusb_get_device_list failed (code={count}).");
            }

            try
            {
                nint* devs = (nint*)listPtr;
                nint found = IntPtr.Zero;
                for (long i = 0; i < count; i++)
                {
                    nint dev = devs[i];
                    if (dev == IntPtr.Zero) continue;
                    if (libusb_get_device_descriptor(dev, out LibUsbDeviceDescriptor desc) != LIBUSB_SUCCESS)
                    {
                        continue;
                    }
                    if (desc.IdVendor != device.VendorId || desc.IdProduct != device.ProductId)
                    {
                        continue;
                    }
                    byte bus = libusb_get_bus_number(dev);
                    byte addr = libusb_get_device_address(dev);
                    if (bus == targetBus && addr == targetAddr)
                    {
                        found = dev;
                        break;
                    }
                }

                if (found == IntPtr.Zero)
                {
                    throw new IOException($"USB device {device.VendorId:X4}:{device.ProductId:X4} ({device.DeviceNodePath}) is no longer connected.");
                }

                int openRc = libusb_open(found, out handle);
                if (openRc != LIBUSB_SUCCESS || handle == IntPtr.Zero)
                {
                    if (openRc == LIBUSB_ERROR_ACCESS)
                    {
                        throw new UnauthorizedAccessException(
                            $"Permission denied opening USB device {device.VendorId:X4}:{device.ProductId:X4} via libusb.");
                    }
                    throw new IOException($"libusb_open failed for {device.DeviceNodePath} (code={openRc}).");
                }
            }
            finally
            {
                libusb_free_device_list(listPtr, 1);
            }

            int ifNo = parsedIf;
            if (detachKernelDriver)
            {
                _ = libusb_set_auto_detach_kernel_driver(handle, 1);
                int active = libusb_kernel_driver_active(handle, ifNo);
                if (active == 1)
                {
                    int detachRc = libusb_detach_kernel_driver(handle, ifNo);
                    if (detachRc != LIBUSB_SUCCESS && detachRc != LIBUSB_ERROR_NOT_SUPPORTED && detachRc != LIBUSB_ERROR_NOT_FOUND)
                    {
                        if (OperatingSystem.IsMacOS() &&
                            device.InterfaceClass == 0x08 && device.InterfaceSubClass == 0x06 && device.InterfaceProtocol == 0x50)
                        {
                            throw new UnauthorizedAccessException(
                                $"macOS IOUSBMassStorageDriver holds interface {ifNo} ({device.VendorId:X4}:{device.ProductId:X4}). Unmount the volume or run FlintOS Manager with root privileges for BXCBOOT0 Recovery access.");
                        }
                        throw new IOException($"libusb_detach_kernel_driver failed on interface {ifNo} (code={detachRc}).");
                    }
                }
            }

            int claimRc = libusb_claim_interface(handle, ifNo);
            if (claimRc != LIBUSB_SUCCESS)
            {
                if (OperatingSystem.IsMacOS() &&
                    device.InterfaceClass == 0x08 && device.InterfaceSubClass == 0x06 && device.InterfaceProtocol == 0x50)
                {
                    throw new UnauthorizedAccessException(
                        $"Failed to claim MSC interface {ifNo} on macOS (libusb code={claimRc}). IOUSBMassStorageDriver may be holding the device; unmount it or run with elevated privileges.");
                }
                throw new IOException($"libusb_claim_interface({ifNo}) failed (code={claimRc}).");
            }

            return new LibUsbBulkStream(ctx, handle, ifNo);
        }
        catch
        {
            if (handle != IntPtr.Zero)
            {
                libusb_close(handle);
            }
            libusb_exit(ctx);
            throw;
        }
    }

    private static bool TryParseNodePath(string path, out byte bus, out byte addr, out int ifNo)
    {
        bus = 0;
        addr = 0;
        ifNo = 0;
        if (!path.StartsWith("libusb:", StringComparison.Ordinal))
        {
            return false;
        }
        string[] parts = path.Split(':');
        if (parts.Length != 4 || !parts[3].StartsWith("if", StringComparison.Ordinal))
        {
            return false;
        }
        return byte.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out bus) &&
               byte.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out addr) &&
               int.TryParse(parts[3][2..], NumberStyles.Integer, CultureInfo.InvariantCulture, out ifNo);
    }

    private static void TryReadStrings(
        nint dev,
        in LibUsbDeviceDescriptor desc,
        out string manuf,
        out string prod,
        out string serial)
    {
        manuf = string.Empty;
        prod = string.Empty;
        serial = string.Empty;
        if (libusb_open(dev, out nint handle) != LIBUSB_SUCCESS || handle == IntPtr.Zero)
        {
            return;
        }
        try
        {
            manuf = ReadAsciiString(handle, desc.IManufacturer);
            prod = ReadAsciiString(handle, desc.IProduct);
            serial = ReadAsciiString(handle, desc.ISerialNumber);
        }
        finally
        {
            libusb_close(handle);
        }
    }

    private static unsafe string ReadAsciiString(nint handle, byte index)
    {
        if (index == 0) return string.Empty;
        byte* buf = stackalloc byte[256];
        int len = libusb_get_string_descriptor_ascii(handle, index, buf, 256);
        return len > 0 ? Encoding.ASCII.GetString(buf, len).Trim() : string.Empty;
    }

    private sealed class LibUsbBulkStream : IUsbBulkStream
    {
        private nint _ctx;
        private nint _handle;
        private readonly int _ifNo;
        private bool _claimed = true;

        public LibUsbBulkStream(nint ctx, nint handle, int ifNo)
        {
            _ctx = ctx;
            _handle = handle;
            _ifNo = ifNo;
        }

        public unsafe int BulkWrite(byte endpoint, ReadOnlySpan<byte> data, int timeoutMs = 5000)
        {
            ObjectDisposedException.ThrowIf(_handle == IntPtr.Zero, this);
            int total = 0;
            uint timeout = (uint)Math.Max(0, timeoutMs);
            while (total < data.Length)
            {
                int chunk = Math.Min(data.Length - total, MaxChunkBytes);
                fixed (byte* ptr = data.Slice(total, chunk))
                {
                    int rc = libusb_bulk_transfer(_handle, endpoint, ptr, chunk, out int transferred, timeout);
                    if (rc != LIBUSB_SUCCESS)
                    {
                        throw new IOException($"libusb bulk write failed on EP 0x{endpoint:X2} (code={rc}).");
                    }
                    total += transferred;
                    if (transferred < chunk) break;
                }
            }
            return total;
        }

        public unsafe int BulkRead(byte endpoint, Span<byte> buffer, int timeoutMs = 5000)
        {
            ObjectDisposedException.ThrowIf(_handle == IntPtr.Zero, this);
            int total = 0;
            uint timeout = (uint)Math.Max(0, timeoutMs);
            while (total < buffer.Length)
            {
                int want = Math.Min(buffer.Length - total, MaxChunkBytes);
                fixed (byte* ptr = buffer.Slice(total, want))
                {
                    int rc = libusb_bulk_transfer(_handle, endpoint, ptr, want, out int transferred, timeout);
                    if (rc != LIBUSB_SUCCESS)
                    {
                        if (rc == LIBUSB_ERROR_TIMEOUT && total > 0)
                        {
                            break;
                        }
                        throw new IOException($"libusb bulk read failed on EP 0x{endpoint:X2} (code={rc}).");
                    }
                    if (transferred == 0) break;
                    total += transferred;
                    if (transferred < want) break;
                }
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
                    throw new IOException($"Short libusb bulk read on EP 0x{endpoint:X2}: got {offset}/{buffer.Length} byte(s).");
                }
                offset += n;
            }
        }

        public void Dispose()
        {
            if (_handle != IntPtr.Zero)
            {
                if (_claimed)
                {
                    _ = libusb_release_interface(_handle, _ifNo);
                    _claimed = false;
                }
                libusb_close(_handle);
                _handle = IntPtr.Zero;
            }
            if (_ctx != IntPtr.Zero)
            {
                libusb_exit(_ctx);
                _ctx = IntPtr.Zero;
            }
        }
    }

    // Verified 64-bit layouts against <libusb-1.0/libusb.h>.
    [StructLayout(LayoutKind.Explicit, Size = 18)]
    private struct LibUsbDeviceDescriptor
    {
        [FieldOffset(8)] public ushort IdVendor;
        [FieldOffset(10)] public ushort IdProduct;
        [FieldOffset(14)] public byte IManufacturer;
        [FieldOffset(15)] public byte IProduct;
        [FieldOffset(16)] public byte ISerialNumber;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct LibUsbConfigDescriptor
    {
        [FieldOffset(4)] public byte BNumInterfaces;
        [FieldOffset(16)] public nint InterfacePtr;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct LibUsbInterface
    {
        [FieldOffset(0)] public nint AltSettingPtr;
        [FieldOffset(8)] public int NumAltSetting;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct LibUsbInterfaceDescriptor
    {
        [FieldOffset(2)] public byte BInterfaceNumber;
        [FieldOffset(5)] public byte BInterfaceClass;
        [FieldOffset(6)] public byte BInterfaceSubClass;
        [FieldOffset(7)] public byte BInterfaceProtocol;
    }

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int libusb_init(out nint ctx);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void libusb_exit(nint ctx);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint libusb_get_device_list(nint ctx, out nint list);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void libusb_free_device_list(nint list, int unrefDevices);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern byte libusb_get_bus_number(nint dev);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern byte libusb_get_device_address(nint dev);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int libusb_get_device_descriptor(nint dev, out LibUsbDeviceDescriptor desc);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int libusb_get_active_config_descriptor(nint dev, out nint config);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void libusb_free_config_descriptor(nint config);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int libusb_open(nint dev, out nint devHandle);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void libusb_close(nint devHandle);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int libusb_get_string_descriptor_ascii(nint devHandle, byte descIndex, byte* data, int length);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int libusb_set_auto_detach_kernel_driver(nint devHandle, int enable);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int libusb_kernel_driver_active(nint devHandle, int interfaceNumber);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int libusb_detach_kernel_driver(nint devHandle, int interfaceNumber);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int libusb_claim_interface(nint devHandle, int interfaceNumber);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int libusb_release_interface(nint devHandle, int interfaceNumber);

    [DllImport(LibUsbName, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int libusb_bulk_transfer(
        nint devHandle,
        byte endpoint,
        byte* data,
        int length,
        out int actualLength,
        uint timeout);
}
