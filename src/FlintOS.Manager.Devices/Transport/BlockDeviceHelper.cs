using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace FlintOS.Manager.Devices.Transport;

public sealed record BlockDeviceInfo(
    bool IsHotplug,
    string Vendor,
    string Model,
    string Label,
    long SizeBytes,
    string KernelName,
    string? MountPoint);

public static partial class BlockDeviceHelper
{
    [GeneratedRegex(@"([A-Z]+)=""" + @"([^""]*)" + @"""")]
    private static partial Regex KeyValueRegex();

    public static async Task<IReadOnlyList<BlockDeviceInfo>> EnumerateLinuxAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsLinux())
        {
            return Array.Empty<BlockDeviceInfo>();
        }

        var (exitCode, stdout, _) = await RunProcessAsync(
            "lsblk",
            ["-b", "-P", "-p", "-o", "HOTPLUG,VENDOR,MODEL,LABEL,SIZE,KNAME,MOUNTPOINTS,TYPE,PKNAME"],
            ct).ConfigureAwait(false);

        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return Array.Empty<BlockDeviceInfo>();
        }

        return ParseLsblkOutput(stdout);
    }

    public static IReadOnlyList<BlockDeviceInfo> ParseLsblkOutput(string stdout)
    {
        var rawRows = new List<(BlockDeviceInfo Info, string Type, string ParentKernelName)>();
        foreach (string line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match match in KeyValueRegex().Matches(line))
            {
                dict[match.Groups[1].Value] = match.Groups[2].Value.Trim();
            }

            if (!dict.TryGetValue("KNAME", out string? kname) || string.IsNullOrEmpty(kname))
            {
                continue;
            }

            bool hotplug = dict.TryGetValue("HOTPLUG", out string? hp) && hp == "1";
            long size = dict.TryGetValue("SIZE", out string? sz) && long.TryParse(sz, out long parsed) ? parsed : 0;
            string? mount = dict.TryGetValue("MOUNTPOINTS", out string? mp) && !string.IsNullOrWhiteSpace(mp)
                ? mp.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].Trim()
                : null;
            string type = dict.GetValueOrDefault("TYPE", "disk");
            string pkname = dict.GetValueOrDefault("PKNAME", string.Empty);

            rawRows.Add((
                new BlockDeviceInfo(
                    IsHotplug: hotplug,
                    Vendor: dict.GetValueOrDefault("VENDOR", string.Empty),
                    Model: dict.GetValueOrDefault("MODEL", string.Empty),
                    Label: dict.GetValueOrDefault("LABEL", string.Empty),
                    SizeBytes: size,
                    KernelName: kname,
                    MountPoint: mount),
                type,
                pkname));
        }

        var disksByName = rawRows
            .Where(r => string.Equals(r.Type, "disk", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(r => r.Info.KernelName, r => r.Info, StringComparer.Ordinal);

        var disksWithPartitions = new HashSet<string>(
            rawRows
                .Where(r => string.Equals(r.Type, "part", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(r.ParentKernelName))
                .Select(r => r.ParentKernelName),
            StringComparer.Ordinal);

        var list = new List<BlockDeviceInfo>();
        foreach (var (info, type, pkname) in rawRows)
        {
            if (string.Equals(type, "part", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(pkname) && disksByName.TryGetValue(pkname, out var parent))
                {
                    list.Add(info with
                    {
                        IsHotplug = info.IsHotplug || parent.IsHotplug,
                        Vendor = string.IsNullOrEmpty(info.Vendor) ? parent.Vendor : info.Vendor,
                        Model = string.IsNullOrEmpty(info.Model) ? parent.Model : info.Model,
                    });
                }
                else
                {
                    list.Add(info);
                }
            }
            else if (!disksWithPartitions.Contains(info.KernelName))
            {
                list.Add(info);
            }
        }

        return list;
    }

    public static bool IsFlintOrExistVendor(BlockDeviceInfo d) =>
        ContainsKnownTag(d.Vendor) ||
        ContainsKnownTag(d.Model) ||
        ContainsKnownLabel(d.Label);

    private static bool ContainsKnownTag(string text) =>
        text.Contains("FlintOS", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("ExistOS", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsKnownLabel(string label) =>
        label.Contains("EOSRECDISK", StringComparison.OrdinalIgnoreCase) ||
        label.Contains("FLINTDATA", StringComparison.OrdinalIgnoreCase) ||
        label.Contains("FLINTOS", StringComparison.OrdinalIgnoreCase) ||
        label.Contains("EXISTOS", StringComparison.OrdinalIgnoreCase);

    public static bool IsEdbVirtualDisk(BlockDeviceInfo d) =>
        d.IsHotplug &&
        IsFlintOrExistVendor(d) &&
        d.SizeBytes is > 0 and <= 1024 * 1024;

    public static bool IsUserDataMscDisk(BlockDeviceInfo d) =>
        d.IsHotplug &&
        IsFlintOrExistVendor(d) &&
        d.SizeBytes > 1024 * 1024;

    public static bool IsPrimeRecoveryDisk(BlockDeviceInfo d) =>
        d.IsHotplug &&
        d.Vendor.Contains("HP", StringComparison.OrdinalIgnoreCase) &&
        d.Model.Contains("Prime update", StringComparison.OrdinalIgnoreCase);

    public static async Task<string> MountLinuxDeviceAsync(string blockDevicePath, CancellationToken ct = default)
    {
        var existing = (await EnumerateLinuxAsync(ct).ConfigureAwait(false))
            .FirstOrDefault(d => string.Equals(d.KernelName, blockDevicePath, StringComparison.Ordinal));
        if (!string.IsNullOrEmpty(existing?.MountPoint))
        {
            return existing.MountPoint;
        }

        var (exitCode, stdout, stderr) = await RunProcessAsync(
            "udisksctl",
            ["mount", "-b", blockDevicePath, "--no-user-interaction"],
            ct).ConfigureAwait(false);

        if (exitCode != 0 && !stderr.Contains("already mounted", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException($"udisksctl mount failed for {blockDevicePath}: {stderr.Trim()} {stdout.Trim()}".Trim());
        }

        for (int attempt = 0; attempt < 10; attempt++)
        {
            var refreshed = (await EnumerateLinuxAsync(ct).ConfigureAwait(false))
                .FirstOrDefault(d => string.Equals(d.KernelName, blockDevicePath, StringComparison.Ordinal));
            if (!string.IsNullOrEmpty(refreshed?.MountPoint))
            {
                return refreshed.MountPoint;
            }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }

        throw new IOException($"Mounted {blockDevicePath}, but mount point did not appear.");
    }

    public static async Task UnmountLinuxDeviceAsync(string blockDevicePath, CancellationToken ct = default)
    {
        await RunProcessAsync(
            "udisksctl",
            ["unmount", "-b", blockDevicePath, "--no-user-interaction"],
            ct).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<BlockDeviceInfo>> EnumerateMacOsAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return Array.Empty<BlockDeviceInfo>();
        }

        var (listCode, listXml, _) = await RunProcessAsync(
            "/usr/sbin/diskutil",
            ["list", "-plist", "external"],
            ct).ConfigureAwait(false);
        if (listCode != 0 || string.IsNullOrWhiteSpace(listXml))
        {
            return Array.Empty<BlockDeviceInfo>();
        }

        var diskIds = ParseMacOsDiskUtilListPlist(listXml);
        var list = new List<BlockDeviceInfo>();
        foreach (string diskId in diskIds)
        {
            ct.ThrowIfCancellationRequested();
            var (infoCode, infoXml, _) = await RunProcessAsync(
                "/usr/sbin/diskutil",
                ["info", "-plist", diskId],
                ct).ConfigureAwait(false);
            if (infoCode != 0 || string.IsNullOrWhiteSpace(infoXml))
            {
                continue;
            }
            var parsed = ParseMacOsDiskUtilInfoPlist(infoXml);
            if (parsed is not null)
            {
                list.Add(parsed);
            }
        }
        return list;
    }

    public static IReadOnlyList<string> ParseMacOsDiskUtilListPlist(string plistXml)
    {
        if (string.IsNullOrWhiteSpace(plistXml))
        {
            return Array.Empty<string>();
        }

        var doc = XDocument.Parse(plistXml);
        var rootDict = doc.Root?.Element("dict");
        if (rootDict is null) return Array.Empty<string>();

        var rootMap = ReadPlistDict(rootDict);
        if (!rootMap.TryGetValue("AllDisksAndPartitions", out var allElem) || allElem.Name.LocalName != "array")
        {
            return Array.Empty<string>();
        }

        var result = new List<string>();
        foreach (var diskDict in allElem.Elements("dict"))
        {
            var map = ReadPlistDict(diskDict);
            if (map.TryGetValue("Partitions", out var partsElem) &&
                partsElem.Name.LocalName == "array" &&
                partsElem.Elements("dict").Any())
            {
                foreach (var partDict in partsElem.Elements("dict"))
                {
                    var pmap = ReadPlistDict(partDict);
                    string? partId = GetPlistString(pmap, "DeviceIdentifier");
                    if (!string.IsNullOrWhiteSpace(partId))
                    {
                        result.Add(partId);
                    }
                }
            }
            else
            {
                string? diskId = GetPlistString(map, "DeviceIdentifier");
                if (!string.IsNullOrWhiteSpace(diskId))
                {
                    result.Add(diskId);
                }
            }
        }
        return result;
    }

    public static BlockDeviceInfo? ParseMacOsDiskUtilInfoPlist(string plistXml)
    {
        if (string.IsNullOrWhiteSpace(plistXml))
        {
            return null;
        }

        var doc = XDocument.Parse(plistXml);
        var rootDict = doc.Root?.Element("dict");
        if (rootDict is null) return null;

        var map = ReadPlistDict(rootDict);
        string? devNode = GetPlistString(map, "DeviceNode");
        if (string.IsNullOrWhiteSpace(devNode))
        {
            string? devId = GetPlistString(map, "DeviceIdentifier");
            if (string.IsNullOrWhiteSpace(devId)) return null;
            devNode = $"/dev/{devId}";
        }

        string label = GetPlistString(map, "VolumeName") ?? string.Empty;
        string model = GetPlistString(map, "MediaName")
                       ?? GetPlistString(map, "IORegistryEntryName")
                       ?? string.Empty;
        string? mount = GetPlistString(map, "MountPoint");
        if (string.IsNullOrWhiteSpace(mount)) mount = null;

        long size = GetPlistLong(map, "TotalSize") ?? GetPlistLong(map, "Size") ?? 0;
        bool isInternal = GetPlistBool(map, "Internal") ?? false;
        bool removableOrExternal = (GetPlistBool(map, "RemovableMediaOrExternalDevice") ?? false) ||
                                   (GetPlistBool(map, "Ejectable") ?? false) ||
                                   !isInternal;

        return new BlockDeviceInfo(
            IsHotplug: removableOrExternal,
            Vendor: string.Empty,
            Model: model,
            Label: label,
            SizeBytes: size,
            KernelName: devNode,
            MountPoint: mount);
    }

    public static async Task<string> MountMacOsDeviceAsync(string devicePath, CancellationToken ct = default)
    {
        var existing = (await EnumerateMacOsAsync(ct).ConfigureAwait(false))
            .FirstOrDefault(d => string.Equals(d.KernelName, devicePath, StringComparison.Ordinal));
        if (!string.IsNullOrEmpty(existing?.MountPoint))
        {
            return existing.MountPoint;
        }

        var (exitCode, stdout, stderr) = await RunProcessAsync(
            "/usr/sbin/diskutil",
            ["mount", devicePath],
            ct).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new IOException($"diskutil mount failed for {devicePath}: {stderr.Trim()} {stdout.Trim()}".Trim());
        }

        for (int attempt = 0; attempt < 10; attempt++)
        {
            var refreshed = (await EnumerateMacOsAsync(ct).ConfigureAwait(false))
                .FirstOrDefault(d => string.Equals(d.KernelName, devicePath, StringComparison.Ordinal));
            if (!string.IsNullOrEmpty(refreshed?.MountPoint))
            {
                return refreshed.MountPoint;
            }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }

        throw new IOException($"Mounted {devicePath}, but mount point did not appear.");
    }

    public static async Task UnmountMacOsDeviceAsync(string devicePath, CancellationToken ct = default)
    {
        await RunProcessAsync("/usr/sbin/diskutil", ["unmount", devicePath], ct).ConfigureAwait(false);
    }

    public static async Task EjectMacOsDeviceAsync(string devicePath, CancellationToken ct = default)
    {
        var (exitCode, stdout, stderr) = await RunProcessAsync(
            "/usr/sbin/diskutil",
            ["eject", devicePath],
            ct).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new IOException($"diskutil eject failed for {devicePath}: {stderr.Trim()} {stdout.Trim()}".Trim());
        }
    }

    private static Dictionary<string, XElement> ReadPlistDict(XElement dictElement)
    {
        var map = new Dictionary<string, XElement>(StringComparer.Ordinal);
        XElement? cur = dictElement.Elements().FirstOrDefault();
        while (cur is not null)
        {
            if (cur.Name.LocalName == "key")
            {
                var next = cur.ElementsAfterSelf().FirstOrDefault();
                if (next is not null)
                {
                    map[cur.Value.Trim()] = next;
                    cur = next.ElementsAfterSelf().FirstOrDefault();
                    continue;
                }
            }
            cur = cur.ElementsAfterSelf().FirstOrDefault();
        }
        return map;
    }

    private static string? GetPlistString(Dictionary<string, XElement> map, string key) =>
        map.TryGetValue(key, out var elem) && elem.Name.LocalName == "string"
            ? elem.Value.Trim()
            : null;

    private static long? GetPlistLong(Dictionary<string, XElement> map, string key) =>
        map.TryGetValue(key, out var elem) &&
        elem.Name.LocalName == "integer" &&
        long.TryParse(elem.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long val)
            ? val
            : null;

    private static bool? GetPlistBool(Dictionary<string, XElement> map, string key)
    {
        if (!map.TryGetValue(key, out var elem)) return null;
        return elem.Name.LocalName switch
        {
            "true" => true,
            "false" => false,
            _ => null,
        };
    }

    public static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> args,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi) ?? throw new IOException($"Failed to launch '{fileName}'.");
        var outTask = proc.StandardOutput.ReadToEndAsync(ct);
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return (proc.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
    }
}
