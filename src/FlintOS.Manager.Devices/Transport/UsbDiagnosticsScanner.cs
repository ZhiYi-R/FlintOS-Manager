using FlintOS.Manager.Core.Models;

namespace FlintOS.Manager.Devices.Transport;

public sealed class UsbDiagnosticsScanner
{
    private readonly IHidTransport _hid;
    private readonly IUsbBulkTransport? _usbBulk;

    public UsbDiagnosticsScanner(IHidTransport hid, IUsbBulkTransport? usbBulk = null)
    {
        _hid = hid;
        _usbBulk = usbBulk;
    }

    public async Task<IReadOnlyList<UsbDiagnosticEntry>> ScanAllAsync(CancellationToken ct = default)
    {
        var entries = new List<UsbDiagnosticEntry>();

        foreach (var h in _hid.Enumerate())
        {
            ct.ThrowIfCancellationRequested();
            string? match = DescribeCalculatorVidPid(h.VendorId, h.ProductId);
            bool hasAccess = CheckReadAccess(h.DevicePath);
            entries.Add(new UsbDiagnosticEntry(
                Transport: "HID",
                VendorId: h.VendorId,
                ProductId: h.ProductId,
                Manufacturer: h.Manufacturer,
                Product: h.Product,
                SerialNumber: h.SerialNumber,
                MatchDescription: match ?? "-",
                Path: h.DevicePath,
                HasAccess: hasAccess)
            { IsCalculatorRelated = match is not null });
        }

        if (OperatingSystem.IsLinux())
        {
            ScanLinuxSysfsUsb(entries, ct);
            var blocks = await BlockDeviceHelper.EnumerateLinuxAsync(ct).ConfigureAwait(false);
            AddBlockEntries(entries, blocks);
        }
        else if (OperatingSystem.IsWindows())
        {
            ScanBulkTransport(entries, ct);
            foreach (var (diskPath, instanceId) in WindowsScsiPassThroughTransport.EnumeratePrimeRecoveryDisks())
            {
                entries.Add(new UsbDiagnosticEntry(
                    Transport: "USBSTOR",
                    VendorId: 0x03F0,
                    ProductId: 0x0441,
                    Manufacturer: "HP",
                    Product: "HP Prime Recovery (SCSI Pass-Through)",
                    SerialNumber: string.Empty,
                    MatchDescription: "HP Prime G1 Recovery (MSC)",
                    Path: $"{diskPath} ({instanceId})",
                    HasAccess: true)
                { IsCalculatorRelated = true });
            }
            AddBlockEntries(entries, WindowsVolumeHelper.EnumerateWindowsRemovableVolumes());
        }
        else if (OperatingSystem.IsMacOS())
        {
            ScanBulkTransport(entries, ct);
            var blocks = await BlockDeviceHelper.EnumerateMacOsAsync(ct).ConfigureAwait(false);
            AddBlockEntries(entries, blocks);
        }

        return entries
            .OrderByDescending(e => e.IsCalculatorRelated)
            .ThenBy(e => e.Transport)
            .ThenBy(e => e.VidPid)
            .ToArray();
    }

    public static string DescribeKnownVidPid(ushort vid, ushort pid) => DescribeCalculatorVidPid(vid, pid) ?? "-";

    private static string? DescribeCalculatorVidPid(ushort vid, ushort pid) => (vid, pid) switch
    {
        (0x066F, 0x3770) => "HP 39GII STMP3770 BootROM HID",
        (0xCAFE, 0x4003) => "FlintOS / ExistOS USB",
        (0xCAFE, 0x4004) => "FlintOS HP Prime Rev.C OS (FHID v1)",
        (0xCAFE, 0x4005) => "FlintOS HP Prime Rev.C Bootloader (FHID v1)",
        (0xCAFE, 0x4007) => "FlintOS HP 39GII Composite (FHID v1)",
        (0xCAFE, 0x4008) => "FlintOS HP 39GII HID (FHID v2)",
        (0xCAFE, 0x4009) => "FlintOS HP Prime Rev.C OS HID (FHID v2)",
        (0xCAFE, 0x400A) => "FlintOS HP Prime Rev.C Bootloader HID (FHID v2)",
        (0x03F0, 0x0441) => "HP Prime G1 (Recovery MSC / FW < 8151 HID)",
        (0x03F0, 0x1541) => "HP Prime G1 (FW >= 8151, Rev.A/C)",
        (0x03F0, 0x2441) => "HP Prime G2 (i.MX6ULL - Unsupported)",
        _ => null,
    };

    private static string? DescribeUsbInterfaces(ushort vid, ushort pid, string devDir)
    {
        string devName = Path.GetFileName(devDir);
        string prefix = devName + ":";
        string usbRoot = Path.GetDirectoryName(devDir) ?? "/sys/bus/usb/devices";
        bool hasMscBot = false;
        bool hasFls2 = false;
        bool hasFls3 = false;
        bool hasCdc = false;

        if (Directory.Exists(usbRoot))
        {
            foreach (string child in Directory.EnumerateDirectories(usbRoot))
            {
                if (!Path.GetFileName(child).StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }
                if (TryReadHexByte(Path.Combine(child, "bInterfaceClass"), out byte cls) &&
                    TryReadHexByte(Path.Combine(child, "bInterfaceSubClass"), out byte sub) &&
                    TryReadHexByte(Path.Combine(child, "bInterfaceProtocol"), out byte proto))
                {
                    if ((cls, sub, proto) == (0x08, 0x06, 0x50)) hasMscBot = true;
                    if ((cls, sub, proto) == (0xFF, 0xF1, 0x01)) hasFls2 = true;
                    if ((cls, sub, proto) == (0xFF, 0xF1, 0x02)) hasFls3 = true;
                    if ((cls, sub, proto) == (0x02, 0x02, 0x01)) hasCdc = true;
                }
            }
        }

        if (vid == 0x03F0 && pid == 0x0441 && hasMscBot)
        {
            return "HP Prime G1 Recovery (MSC)";
        }
        if (vid == 0xCAFE && pid == 0x4003)
        {
            if (hasFls2) return "HP Prime Rev.C FlintOS Bootloader";
            if (hasFls3) return "HP Prime Rev.C FlintOS";
            if (hasCdc) return "HP 39GII FlintOS / ExistOS USB CDC+MSC";
        }
        return DescribeCalculatorVidPid(vid, pid);
    }

    private void ScanBulkTransport(List<UsbDiagnosticEntry> entries, CancellationToken ct)
    {
        if (_usbBulk is null) return;
        foreach (var u in _usbBulk.Enumerate())
        {
            ct.ThrowIfCancellationRequested();
            string? match = DescribeInterfaceTuple(u.VendorId, u.ProductId, u.InterfaceClass, u.InterfaceSubClass, u.InterfaceProtocol);
            entries.Add(new UsbDiagnosticEntry(
                Transport: "USB",
                VendorId: u.VendorId,
                ProductId: u.ProductId,
                Manufacturer: u.Manufacturer,
                Product: u.Product,
                SerialNumber: u.SerialNumber,
                MatchDescription: match ?? "-",
                Path: u.DeviceNodePath,
                HasAccess: true)
            { IsCalculatorRelated = match is not null });
        }
    }

    private static void AddBlockEntries(List<UsbDiagnosticEntry> entries, IReadOnlyList<BlockDeviceInfo> blocks)
    {
        foreach (var b in blocks.Where(x => x.IsHotplug))
        {
            string? match = BlockDeviceHelper.IsEdbVirtualDisk(b)
                ? "HP 39GII EDB Virtual Disk"
                : BlockDeviceHelper.IsUserDataMscDisk(b)
                    ? "FlintOS/ExistOS User Data MSC"
                    : BlockDeviceHelper.IsPrimeRecoveryDisk(b)
                        ? "HP Prime G1 Recovery MSC (BXCBOOT0)"
                        : null;

            entries.Add(new UsbDiagnosticEntry(
                Transport: "Block",
                VendorId: 0,
                ProductId: 0,
                Manufacturer: b.Vendor,
                Product: string.IsNullOrEmpty(b.Label) ? b.Model : $"{b.Model} [{b.Label}]",
                SerialNumber: string.Empty,
                MatchDescription: match ?? "Hotplug Block Device",
                Path: string.IsNullOrEmpty(b.MountPoint) ? b.KernelName : $"{b.KernelName} -> {b.MountPoint}",
                HasAccess: true)
            { IsCalculatorRelated = match is not null });
        }
    }

    private static string? DescribeInterfaceTuple(ushort vid, ushort pid, byte cls, byte sub, byte proto)
    {
        if (vid == 0x03F0 && pid == 0x0441 && (cls, sub, proto) == (0x08, 0x06, 0x50))
        {
            return "HP Prime G1 Recovery (MSC)";
        }
        if (vid == 0xCAFE && pid == 0x4003)
        {
            if ((cls, sub, proto) == (0xFF, 0xF1, 0x01)) return "HP Prime Rev.C FlintOS Bootloader";
            if ((cls, sub, proto) == (0xFF, 0xF1, 0x02)) return "HP Prime Rev.C FlintOS";
            if ((cls, sub, proto) == (0x02, 0x02, 0x01)) return "HP 39GII FlintOS / ExistOS USB CDC+MSC";
        }
        return DescribeCalculatorVidPid(vid, pid);
    }

    private static bool TryReadHexByte(string path, out byte value) =>
        byte.TryParse(ReadSmallFile(path), System.Globalization.NumberStyles.HexNumber, null, out value);

    private static void ScanLinuxSysfsUsb(List<UsbDiagnosticEntry> entries, CancellationToken ct)
    {
        const string usbRoot = "/sys/bus/usb/devices";
        if (!Directory.Exists(usbRoot))
        {
            return;
        }

        foreach (string dir in Directory.EnumerateDirectories(usbRoot))
        {
            ct.ThrowIfCancellationRequested();
            string vidPath = Path.Combine(dir, "idVendor");
            string pidPath = Path.Combine(dir, "idProduct");
            if (!File.Exists(vidPath) || !File.Exists(pidPath))
            {
                continue;
            }

            string vidStr = ReadSmallFile(vidPath);
            string pidStr = ReadSmallFile(pidPath);
            if (!ushort.TryParse(vidStr, System.Globalization.NumberStyles.HexNumber, null, out ushort vid) ||
                !ushort.TryParse(pidStr, System.Globalization.NumberStyles.HexNumber, null, out ushort pid))
            {
                continue;
            }

            string? match = DescribeUsbInterfaces(vid, pid, dir);
            string mfg = ReadSmallFile(Path.Combine(dir, "manufacturer"));
            string prod = ReadSmallFile(Path.Combine(dir, "product"));
            string serial = ReadSmallFile(Path.Combine(dir, "serial"));
            string busStr = ReadSmallFile(Path.Combine(dir, "busnum"));
            string devStr = ReadSmallFile(Path.Combine(dir, "devnum"));
            bool hasAccess = true;
            if (int.TryParse(busStr, out int busnum) && int.TryParse(devStr, out int devnum))
            {
                hasAccess = CheckReadAccess($"/dev/bus/usb/{busnum:D3}/{devnum:D3}");
            }

            entries.Add(new UsbDiagnosticEntry(
                Transport: "USB",
                VendorId: vid,
                ProductId: pid,
                Manufacturer: mfg,
                Product: prod,
                SerialNumber: serial,
                MatchDescription: match ?? "-",
                Path: dir,
                HasAccess: hasAccess)
            { IsCalculatorRelated = match is not null });
        }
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

    private static bool CheckReadAccess(string devicePath)
    {
        if (!OperatingSystem.IsLinux() || !devicePath.StartsWith("/dev/", StringComparison.Ordinal))
        {
            return true;
        }
        try
        {
            using var _ = File.Open(devicePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }
}
