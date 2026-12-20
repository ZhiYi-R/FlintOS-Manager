using FlintOS.Manager.Core.Models;

namespace FlintOS.Manager.Devices.Transport;

public sealed class UsbDiagnosticsScanner
{
    private readonly IHidTransport _hid;

    public UsbDiagnosticsScanner(IHidTransport hid)
    {
        _hid = hid;
    }

    public async Task<IReadOnlyList<UsbDiagnosticEntry>> ScanAllAsync(CancellationToken ct = default)
    {
        var entries = new List<UsbDiagnosticEntry>();

        foreach (var h in _hid.Enumerate())
        {
            ct.ThrowIfCancellationRequested();
            string match = DescribeKnownVidPid(h.VendorId, h.ProductId);
            bool hasAccess = CheckReadAccess(h.DevicePath);
            entries.Add(new UsbDiagnosticEntry(
                Transport: "HID",
                VendorId: h.VendorId,
                ProductId: h.ProductId,
                Manufacturer: h.Manufacturer,
                Product: h.Product,
                SerialNumber: h.SerialNumber,
                MatchDescription: match,
                Path: h.DevicePath,
                HasAccess: hasAccess));
        }

        if (OperatingSystem.IsLinux())
        {
            ScanLinuxSysfsUsb(entries, ct);
            var blocks = await BlockDeviceHelper.EnumerateLinuxAsync(ct).ConfigureAwait(false);
            foreach (var b in blocks.Where(x => x.IsHotplug))
            {
                string match = BlockDeviceHelper.IsEdbVirtualDisk(b)
                    ? "HP 39GII EDB Virtual Disk"
                    : BlockDeviceHelper.IsUserDataMscDisk(b)
                        ? "FlintOS/ExistOS User Data MSC"
                        : "Hotplug Block Device";

                entries.Add(new UsbDiagnosticEntry(
                    Transport: "Block",
                    VendorId: 0,
                    ProductId: 0,
                    Manufacturer: b.Vendor,
                    Product: string.IsNullOrEmpty(b.Label) ? b.Model : $"{b.Model} [{b.Label}]",
                    SerialNumber: string.Empty,
                    MatchDescription: match,
                    Path: string.IsNullOrEmpty(b.MountPoint) ? b.KernelName : $"{b.KernelName} -> {b.MountPoint}",
                    HasAccess: true));
            }
        }

        return entries
            .OrderByDescending(e => !string.Equals(e.MatchDescription, "-", StringComparison.Ordinal) &&
                                    !string.Equals(e.MatchDescription, "Hotplug Block Device", StringComparison.Ordinal))
            .ThenBy(e => e.Transport)
            .ThenBy(e => e.VidPid)
            .ToArray();
    }

    public static string DescribeKnownVidPid(ushort vid, ushort pid) => (vid, pid) switch
    {
        (0x066F, 0x3770) => "HP 39GII STMP3770 BootROM HID",
        (0xCAFE, 0x4003) => "FlintOS / ExistOS USB CDC+MSC",
        (0x03F0, 0x0441) => "HP Prime G1 (FW < 8151 / Recovery)",
        (0x03F0, 0x1541) => "HP Prime G1 (FW >= 8151, Rev.A/C)",
        (0x03F0, 0x2441) => "HP Prime G2 (i.MX6ULL - Unsupported)",
        _ => "-",
    };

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

            string match = DescribeKnownVidPid(vid, pid);
            string mfg = ReadSmallFile(Path.Combine(dir, "manufacturer"));
            string prod = ReadSmallFile(Path.Combine(dir, "product"));
            string serial = ReadSmallFile(Path.Combine(dir, "serial"));

            entries.Add(new UsbDiagnosticEntry(
                Transport: "USB",
                VendorId: vid,
                ProductId: pid,
                Manufacturer: mfg,
                Product: prod,
                SerialNumber: serial,
                MatchDescription: match,
                Path: dir,
                HasAccess: true));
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
