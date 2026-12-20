using System.Diagnostics;
using System.Text.RegularExpressions;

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
        d.Vendor.Contains("FlintOS", StringComparison.OrdinalIgnoreCase) ||
        d.Vendor.Contains("ExistOS", StringComparison.OrdinalIgnoreCase) ||
        d.Label.Contains("EOSRECDISK", StringComparison.OrdinalIgnoreCase);

    public static bool IsEdbVirtualDisk(BlockDeviceInfo d) =>
        d.IsHotplug &&
        IsFlintOrExistVendor(d) &&
        d.SizeBytes is > 0 and <= 1024 * 1024;

    public static bool IsUserDataMscDisk(BlockDeviceInfo d) =>
        d.IsHotplug &&
        IsFlintOrExistVendor(d) &&
        d.SizeBytes > 1024 * 1024;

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
