using System.Globalization;
using System.Runtime.InteropServices;

namespace FlintOS.Manager.Devices.Transport;

public sealed class LinuxUsbDevFsTransport : IUsbBulkTransport
{
    private const int O_RDWR = 2;
    private const int ENOENT = 2;
    private const int EINTR = 4;
    private const int EACCES = 13;
    private const int ENODATA = 61;
    private const int MaxBulkIoctl = 16384;

    private static nuint Ioc(uint dir, byte type, byte nr, uint size) =>
        (nuint)((dir << 30) | (size << 16) | ((uint)type << 8) | nr);

    private static readonly nuint UsbDevFsBulk = Ioc(3, (byte)'U', 2, (uint)Marshal.SizeOf<UsbDevFsBulkTransfer>());
    private static readonly nuint UsbDevFsClaimInterface = Ioc(2, (byte)'U', 15, sizeof(uint));
    private static readonly nuint UsbDevFsReleaseInterface = Ioc(2, (byte)'U', 16, sizeof(uint));
    private static readonly nuint UsbDevFsIoctlCode = Ioc(3, (byte)'U', 18, (uint)Marshal.SizeOf<UsbDevFsIoctl>());
    private static readonly nuint UsbDevFsDisconnect = Ioc(0, (byte)'U', 22, 0);

    public IReadOnlyList<UsbBulkDeviceDescriptor> Enumerate(
        ushort? vendorId = null,
        ushort? productId = null,
        (byte Class, byte SubClass, byte Protocol)? interfaceFilter = null)
    {
        if (!OperatingSystem.IsLinux())
        {
            return Array.Empty<UsbBulkDeviceDescriptor>();
        }

        const string usbRoot = "/sys/bus/usb/devices";
        if (!Directory.Exists(usbRoot))
        {
            return Array.Empty<UsbBulkDeviceDescriptor>();
        }

        string[] allDirs;
        try
        {
            allDirs = Directory.GetDirectories(usbRoot).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }
        catch
        {
            return Array.Empty<UsbBulkDeviceDescriptor>();
        }

        var results = new List<UsbBulkDeviceDescriptor>();
        foreach (string devDir in allDirs)
        {
            string vidText = ReadSmallFile(Path.Combine(devDir, "idVendor"));
            string pidText = ReadSmallFile(Path.Combine(devDir, "idProduct"));
            if (!ushort.TryParse(vidText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort vid) ||
                !ushort.TryParse(pidText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort pid))
            {
                continue;
            }
            if (vendorId.HasValue && vid != vendorId.Value) continue;
            if (productId.HasValue && pid != productId.Value) continue;

            string busText = ReadSmallFile(Path.Combine(devDir, "busnum"));
            string devText = ReadSmallFile(Path.Combine(devDir, "devnum"));
            if (!int.TryParse(busText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int busnum) ||
                !int.TryParse(devText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int devnum))
            {
                continue;
            }

            string nodePath = $"/dev/bus/usb/{busnum:D3}/{devnum:D3}";
            string manuf = ReadSmallFile(Path.Combine(devDir, "manufacturer"));
            string prod = ReadSmallFile(Path.Combine(devDir, "product"));
            string serial = ReadSmallFile(Path.Combine(devDir, "serial"));

            if (interfaceFilter is null)
            {
                results.Add(new UsbBulkDeviceDescriptor(vid, pid, 0, 0, 0, 0, nodePath, devDir, manuf, prod, serial));
                continue;
            }

            string prefix = Path.GetFileName(devDir) + ":";
            var want = interfaceFilter.Value;
            foreach (string child in allDirs)
            {
                if (!Path.GetFileName(child).StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }
                if (!TryReadHexByte(Path.Combine(child, "bInterfaceClass"), out byte cls) ||
                    !TryReadHexByte(Path.Combine(child, "bInterfaceSubClass"), out byte sub) ||
                    !TryReadHexByte(Path.Combine(child, "bInterfaceProtocol"), out byte proto) ||
                    !TryReadHexByte(Path.Combine(child, "bInterfaceNumber"), out byte ifNo))
                {
                    continue;
                }
                if (cls == want.Class && sub == want.SubClass && proto == want.Protocol)
                {
                    results.Add(new UsbBulkDeviceDescriptor(vid, pid, cls, sub, proto, ifNo, nodePath, devDir, manuf, prod, serial));
                    break;
                }
            }
        }

        return results;
    }

    public IUsbBulkStream Open(UsbBulkDeviceDescriptor device, bool detachKernelDriver = false)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("Native usbdevfs USB bulk transport is currently supported on Linux only.");
        }

        int fd = -1;
        int errno = 0;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            fd = OpenFile(device.DeviceNodePath, O_RDWR, 0);
            if (fd >= 0) break;
            errno = Marshal.GetLastPInvokeError();
            if (errno is not (EACCES or ENOENT) || attempt == 5) break;
            Thread.Sleep(80);
        }
        if (fd < 0)
        {
            if (errno == EACCES)
            {
                throw new UnauthorizedAccessException(
                    $"Permission denied opening {device.DeviceNodePath}. Install /etc/udev/rules.d/99-flintos-calculators.rules and reload udev rules.");
            }
            throw new IOException($"Failed to open USB device {device.DeviceNodePath} (errno={errno}).");
        }

        try
        {
            if (detachKernelDriver)
            {
                DetachKernelDriver(fd, device.InterfaceNumber);
            }
            ClaimInterface(fd, device.InterfaceNumber);
            return new LinuxUsbDevFsStream(fd, device.InterfaceNumber);
        }
        catch
        {
            CloseFd(fd);
            throw;
        }
    }

    private static unsafe void DetachKernelDriver(int fd, int ifNo)
    {
        var ctl = new UsbDevFsIoctl
        {
            IfNo = ifNo,
            IoctlCode = unchecked((int)UsbDevFsDisconnect),
            Data = 0,
        };
        while (true)
        {
            int rc = Ioctl(fd, UsbDevFsIoctlCode, (nint)(&ctl));
            if (rc >= 0) return;
            int errno = Marshal.GetLastPInvokeError();
            if (errno == EINTR) continue;
            if (errno == ENODATA) return; // No kernel driver attached
            throw new IOException($"USBDEVFS_DISCONNECT failed on interface {ifNo} (errno={errno}).");
        }
    }

    private static unsafe void ClaimInterface(int fd, int ifNo)
    {
        uint ifArg = (uint)ifNo;
        while (true)
        {
            int rc = Ioctl(fd, UsbDevFsClaimInterface, (nint)(&ifArg));
            if (rc >= 0) return;
            int errno = Marshal.GetLastPInvokeError();
            if (errno == EINTR) continue;
            throw new IOException($"USBDEVFS_CLAIMINTERFACE failed on interface {ifNo} (errno={errno}).");
        }
    }

    private sealed class LinuxUsbDevFsStream : IUsbBulkStream
    {
        private int _fd;
        private readonly int _ifNo;
        private bool _claimed = true;

        public LinuxUsbDevFsStream(int fd, int ifNo)
        {
            _fd = fd;
            _ifNo = ifNo;
        }

        public unsafe int BulkWrite(byte endpoint, ReadOnlySpan<byte> data, int timeoutMs = 5000)
        {
            ObjectDisposedException.ThrowIf(_fd < 0, this);
            int total = 0;
            while (total < data.Length)
            {
                int chunk = Math.Min(data.Length - total, MaxBulkIoctl);
                fixed (byte* ptr = data.Slice(total, chunk))
                {
                    var bt = new UsbDevFsBulkTransfer
                    {
                        Ep = endpoint,
                        Len = (uint)chunk,
                        Timeout = (uint)Math.Max(0, timeoutMs),
                        Data = (nint)ptr,
                    };
                    int n = InvokeBulk(ref bt);
                    if (n < 0)
                    {
                        throw new IOException($"USB bulk write failed on EP 0x{endpoint:X2} (errno={-n}).");
                    }
                    total += n;
                    if (n < chunk) break;
                }
            }
            return total;
        }

        public unsafe int BulkRead(byte endpoint, Span<byte> buffer, int timeoutMs = 5000)
        {
            ObjectDisposedException.ThrowIf(_fd < 0, this);
            int total = 0;
            while (total < buffer.Length)
            {
                int want = Math.Min(buffer.Length - total, MaxBulkIoctl);
                fixed (byte* ptr = buffer.Slice(total, want))
                {
                    var bt = new UsbDevFsBulkTransfer
                    {
                        Ep = endpoint,
                        Len = (uint)want,
                        Timeout = (uint)Math.Max(0, timeoutMs),
                        Data = (nint)ptr,
                    };
                    int n = InvokeBulk(ref bt);
                    if (n < 0)
                    {
                        throw new IOException($"USB bulk read failed on EP 0x{endpoint:X2} (errno={-n}).");
                    }
                    if (n == 0) break;
                    total += n;
                    if (n < want) break;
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
                    throw new IOException($"Short USB bulk read on EP 0x{endpoint:X2}: got {offset}/{buffer.Length} byte(s).");
                }
                offset += n;
            }
        }

        private unsafe int InvokeBulk(ref UsbDevFsBulkTransfer bt)
        {
            fixed (UsbDevFsBulkTransfer* p = &bt)
            {
                while (true)
                {
                    int rc = Ioctl(_fd, UsbDevFsBulk, (nint)p);
                    if (rc >= 0) return rc;
                    int errno = Marshal.GetLastPInvokeError();
                    if (errno == EINTR) continue;
                    return -errno;
                }
            }
        }

        public unsafe void Dispose()
        {
            if (_fd < 0) return;
            if (_claimed)
            {
                uint ifArg = (uint)_ifNo;
                try
                {
                    _ = Ioctl(_fd, UsbDevFsReleaseInterface, (nint)(&ifArg));
                }
                catch
                {
                    // Ignore release failure during teardown.
                }
                _claimed = false;
            }
            _ = CloseFd(_fd);
            _fd = -1;
        }
    }

    private static bool TryReadHexByte(string path, out byte value)
    {
        string text = ReadSmallFile(path);
        return byte.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    private static string ReadSmallFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UsbDevFsBulkTransfer
    {
        public uint Ep;
        public uint Len;
        public uint Timeout;
        public nint Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UsbDevFsIoctl
    {
        public int IfNo;
        public int IoctlCode;
        public nint Data;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int OpenFile(string pathname, int flags, int mode);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int CloseFd(int fd);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int Ioctl(int fd, nuint request, nint arg);
}
