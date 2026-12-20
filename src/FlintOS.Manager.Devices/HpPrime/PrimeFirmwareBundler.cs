using System.Text.Json;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;

namespace FlintOS.Manager.Devices.HpPrime;

public sealed class PrimeFirmwareBundler
{
    private static readonly string[] KnownStockFiles =
    [
        "BXCBOOT0.BIN",
        "PRIME_OS.ROM",
        "PRIME_APP.DAT",
        "PRIME_MASTER.DAT",
        "MASTER.DAT",
        "APPSDISK.DAT",
    ];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public async Task<PrimeBundleResult> StageBundleAsync(
        string stockDirectory,
        string? customPayloadPath,
        string outputDirectory,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stockDirectory) || !Directory.Exists(stockDirectory))
        {
            return new PrimeBundleResult(false, "", "", Array.Empty<string>(),
                "Stock HP Prime G1 firmware folder not found.");
        }

        if (!string.IsNullOrWhiteSpace(customPayloadPath) && !File.Exists(customPayloadPath))
        {
            return new PrimeBundleResult(false, "", "", Array.Empty<string>(),
                $"Custom G1 payload file not found: {customPayloadPath}");
        }

        Directory.CreateDirectory(outputDirectory);
        var entries = new List<object>();
        var verifiedNames = new List<string>();

        string[] stockFiles = Directory.EnumerateFiles(stockDirectory, "*", SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        int idx = 0;
        foreach (string src in stockFiles)
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(src);
            bool isKnown = KnownStockFiles.Any(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            string dst = Path.Combine(outputDirectory, name);
            File.Copy(src, dst, overwrite: true);
            string sha = await ChecksumUtils.ComputeFileSha256HexAsync(dst, ct).ConfigureAwait(false);
            long size = new FileInfo(dst).Length;
            entries.Add(new { file = name, role = isKnown ? "stock" : "extra", sizeBytes = size, sha256 = sha });
            verifiedNames.Add($"{name} ({size} B, sha256:{sha[..12]})");
            idx++;
            progress?.Report(new FlashOperationProgress("Stage Stock", idx, stockFiles.Length + 1, 0, 0, 0, null, name));
        }

        bool hasBoot0 = verifiedNames.Any(n => n.StartsWith("BXCBOOT0", StringComparison.OrdinalIgnoreCase));
        bool hasOsRom = verifiedNames.Any(n => n.StartsWith("PRIME_OS", StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(customPayloadPath))
        {
            string payloadName = Path.GetFileName(customPayloadPath);
            string dstPayload = Path.Combine(outputDirectory, payloadName);
            File.Copy(customPayloadPath, dstPayload, overwrite: true);
            string sha = await ChecksumUtils.ComputeFileSha256HexAsync(dstPayload, ct).ConfigureAwait(false);
            long size = new FileInfo(dstPayload).Length;
            entries.Add(new { file = payloadName, role = "custom-payload", sizeBytes = size, sha256 = sha });
            verifiedNames.Add($"{payloadName} [payload] ({size} B, sha256:{sha[..12]})");
        }

        var manifest = new
        {
            schemaVersion = 1,
            target = "HP Prime G1 Rev.C (S3C2416)",
            createdUtc = DateTimeOffset.UtcNow,
            hasBxcBoot0 = hasBoot0,
            hasPrimeOsRom = hasOsRom,
            files = entries,
            safetyNotes = new[]
            {
                "Keep stock BXCBOOT0.BIN unmodified so '+' + '-' + RESET and Symb + RESET recovery stay intact.",
                "Raw 256 MiB NAND dump and direct BXCBOOT0 flashing require verifying Rev.C recovery USB endpoints via Diagnostics.",
                "Until direct flashing is enabled, use the staged payload with the newRPL G1 Firmware Bundler + HP Connectivity Kit.",
            },
        };

        string manifestPath = Path.Combine(outputDirectory, "prime-bundle-manifest.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, JsonOptions), ct).ConfigureAwait(false);

        string summary = hasBoot0 || hasOsRom
            ? $"Staged {entries.Count} file(s) with SHA-256 inventory to {outputDirectory}."
            : $"Staged {entries.Count} file(s), but neither BXCBOOT0.BIN nor PRIME_OS.ROM was found in the source folder.";

        return new PrimeBundleResult(true, outputDirectory, manifestPath, verifiedNames, summary);
    }
}
