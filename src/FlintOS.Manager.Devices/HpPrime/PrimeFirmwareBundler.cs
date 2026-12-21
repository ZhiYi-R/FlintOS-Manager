using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;

namespace FlintOS.Manager.Devices.HpPrime;

public sealed class PrimeFirmwareBundler
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public async Task<PrimeBundleResult> BuildDualBootBundleAsync(
        string stockSourcePath,
        string? stage2LoaderPath,
        string? flintOsRomPath,
        string outputDirectory,
        string? outputZipPath = null,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stockSourcePath) || (!File.Exists(stockSourcePath) && !Directory.Exists(stockSourcePath)))
        {
            return new PrimeBundleResult(false, "", "", Array.Empty<string>(),
                "Stock HP Prime G1 firmware (.zip or folder) not found.");
        }
        if (string.IsNullOrWhiteSpace(stage2LoaderPath) || !File.Exists(stage2LoaderPath))
        {
            return new PrimeBundleResult(false, "", "", Array.Empty<string>(),
                $"Bootloader PRIME_OS.ROM not found: {stage2LoaderPath}");
        }
        if (string.IsNullOrWhiteSpace(flintOsRomPath) || !File.Exists(flintOsRomPath))
        {
            return new PrimeBundleResult(false, "", "", Array.Empty<string>(),
                $"FlintOS FLINTOS.ROM not found: {flintOsRomPath}");
        }

        progress?.Report(new FlashOperationProgress("Validate ROMs", 0, 5, 0, 0, 0, null, "Reading inputs"));
        byte[] loaderRaw = await File.ReadAllBytesAsync(stage2LoaderPath, ct).ConfigureAwait(false);
        byte[] osRom = await File.ReadAllBytesAsync(flintOsRomPath, ct).ConfigureAwait(false);

        var osPre = PrimePreamble.ParseAndValidate(osRom, allowStage2: false, requireStage3: true);
        var loaderPre = PrimePreamble.ParseAndValidate(loaderRaw, allowStage2: true, requireStage3: false);
        byte[] primeOsOut = PrimePreamble.PadTo1MiB(loaderRaw);

        ct.ThrowIfCancellationRequested();
        progress?.Report(new FlashOperationProgress("Load Stock", 1, 5, 0, 0, 0, null, Path.GetFileName(stockSourcePath)));
        var stockEntries = LoadStockEntries(stockSourcePath);
        var (stockOsName, stockOsBytes) = FindEntryCaseInsensitive(stockEntries, "PRIME_OS.ROM");
        var (stockAppName, stockAppBytes) = FindEntryCaseInsensitive(stockEntries, "PRIME_APP.DAT");
        if (stockOsName is null || stockOsBytes is null)
        {
            return new PrimeBundleResult(false, "", "", Array.Empty<string>(),
                $"Stock firmware missing PRIME_OS.ROM: {stockSourcePath}");
        }
        if (stockAppName is null || stockAppBytes is null)
        {
            return new PrimeBundleResult(false, "", "", Array.Empty<string>(),
                $"Stock firmware missing PRIME_APP.DAT: {stockSourcePath}");
        }
        if (stockOsBytes.Length > PrimePreamble.Slot1MiB)
        {
            return new PrimeBundleResult(false, "", "", Array.Empty<string>(),
                $"Stock PRIME_OS.ROM exceeds 1 MiB ({stockOsBytes.Length} bytes).");
        }
        _ = PrimePreamble.ParseAndValidate(stockOsBytes, allowStage2: true, requireStage3: false);

        ct.ThrowIfCancellationRequested();
        progress?.Report(new FlashOperationProgress("Patch FAT16", 2, 5, 0, 0, 0, null, "Injecting FLINTOS.ROM & STOCK_OS.ROM"));
        byte[] primeAppOut = Fat16ImagePatcher.PatchPrimeAppDat(
            stockAppBytes,
            new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["FLINTOS.ROM"] = osRom,
                ["STOCK_OS.ROM"] = stockOsBytes,
            });

        Directory.CreateDirectory(outputDirectory);
        var written = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var (md5TemplateName, md5TemplateBytes) = FindEntryCaseInsensitive(stockEntries, "Prime_FW.md5");

        progress?.Report(new FlashOperationProgress("Write Bundle", 3, 5, 0, 0, 0, null, outputDirectory));
        foreach (string name in stockEntries.Keys.OrderBy(x => x, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (md5TemplateName is not null && string.Equals(name, md5TemplateName, StringComparison.Ordinal))
            {
                continue;
            }

            byte[] data;
            string outName;
            if (string.Equals(name, stockOsName, StringComparison.Ordinal))
            {
                data = primeOsOut;
                outName = "PRIME_OS.ROM";
            }
            else if (string.Equals(name, stockAppName, StringComparison.Ordinal))
            {
                data = primeAppOut;
                outName = "PRIME_APP.DAT";
            }
            else
            {
                data = stockEntries[name];
                outName = name;
            }

            await File.WriteAllBytesAsync(Path.Combine(outputDirectory, outName), data, ct).ConfigureAwait(false);
            written[outName] = data;
        }

        // Recompute Prime_FW.md5 preserving original order and CRLF line endings; verify untouched stock files.
        var actualMd5 = written.ToDictionary(kv => kv.Key, kv => ChecksumUtils.ComputeMd5Hex(kv.Value), StringComparer.Ordinal);
        string md5OutName = md5TemplateName ?? "Prime_FW.md5";
        var md5Lines = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (md5TemplateBytes is not null)
        {
            foreach (string rawLine in Encoding.UTF8.GetString(md5TemplateBytes).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string stripped = rawLine.Trim();
                if (stripped.Length == 0) continue;
                string[] parts = stripped.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2)
                {
                    md5Lines.Add(rawLine);
                    continue;
                }
                string oldDigest = parts[0].ToLowerInvariant();
                string star = parts[1].StartsWith('*') ? "*" : string.Empty;
                string fname = parts[1].TrimStart('*');
                string? matchName = actualMd5.Keys.FirstOrDefault(n => n.Equals(fname, StringComparison.OrdinalIgnoreCase));
                if (matchName is null)
                {
                    throw new InvalidDataException($"Prime_FW.md5 lists missing file: {fname}");
                }
                string newDigest = actualMd5[matchName];
                if (!matchName.Equals("PRIME_OS.ROM", StringComparison.OrdinalIgnoreCase) &&
                    !matchName.Equals("PRIME_APP.DAT", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(newDigest, oldDigest, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Stock file MD5 mismatch for {matchName}: actual={newDigest} expected={oldDigest}");
                }
                md5Lines.Add($"{newDigest} {star}{matchName}");
                seen.Add(matchName);
            }
        }

        foreach (string name in actualMd5.Keys.OrderBy(x => x, StringComparer.Ordinal))
        {
            if (seen.Add(name))
            {
                md5Lines.Add($"{actualMd5[name]} *{name}");
            }
        }

        byte[] md5Bytes = Encoding.UTF8.GetBytes(string.Join("\r\n", md5Lines) + "\r\n");
        await File.WriteAllBytesAsync(Path.Combine(outputDirectory, md5OutName), md5Bytes, ct).ConfigureAwait(false);
        written[md5OutName] = md5Bytes;

        if (!string.IsNullOrWhiteSpace(outputZipPath))
        {
            progress?.Report(new FlashOperationProgress("Create ZIP", 4, 5, 0, 0, 0, null, Path.GetFileName(outputZipPath)));
            string? zipDir = Path.GetDirectoryName(outputZipPath);
            if (!string.IsNullOrEmpty(zipDir))
            {
                Directory.CreateDirectory(zipDir);
            }
            if (File.Exists(outputZipPath))
            {
                File.Delete(outputZipPath);
            }
            using var zip = ZipFile.Open(outputZipPath, ZipArchiveMode.Create);
            foreach (string name in written.Keys.OrderBy(x => x, StringComparer.Ordinal))
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                using var es = entry.Open();
                es.Write(written[name]);
            }
        }

        var verified = new List<string>
        {
            $"PRIME_OS.ROM ({primeOsOut.Length} B, entry=0x{loaderPre.Entry:X8}, md5={actualMd5["PRIME_OS.ROM"][..12]})",
            $"PRIME_APP.DAT ({primeAppOut.Length} B, md5={actualMd5["PRIME_APP.DAT"][..12]})",
            $"  ::FLINTOS.ROM ({osRom.Length} B, entry=0x{osPre.Entry:X8}, sha256={Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(osRom))[..12]})",
            $"  ::STOCK_OS.ROM ({stockOsBytes.Length} B, sha256={Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stockOsBytes))[..12]})",
            $"{md5OutName} ({md5Lines.Count} entries, CRLF)",
        };
        if (!string.IsNullOrWhiteSpace(outputZipPath) && File.Exists(outputZipPath))
        {
            verified.Add($"ZIP: {outputZipPath} ({new FileInfo(outputZipPath).Length} B)");
        }

        var manifest = new
        {
            schemaVersion = 2,
            target = "HP Prime G1 Rev.C (S3C2416)",
            createdUtc = DateTimeOffset.UtcNow,
            files = written.OrderBy(k => k.Key, StringComparer.Ordinal).Select(kv => new
            {
                file = kv.Key,
                sizeBytes = kv.Value.Length,
                md5 = ChecksumUtils.ComputeMd5Hex(kv.Value),
                sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(kv.Value)),
            }),
            injected = new[]
            {
                new { name = "FLINTOS.ROM", sizeBytes = osRom.Length, entry = $"0x{osPre.Entry:X8}" },
                new { name = "STOCK_OS.ROM", sizeBytes = stockOsBytes.Length, entry = "" },
            },
        };
        string manifestPath = Path.Combine(outputDirectory, "prime-bundle-manifest.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, JsonOptions), ct).ConfigureAwait(false);

        progress?.Report(new FlashOperationProgress("Bundle Ready", 5, 5, 0, 0, 0, null, $"{written.Count} files"));
        return new PrimeBundleResult(
            true,
            outputDirectory,
            manifestPath,
            verified,
            $"Built dual-boot bundle ({written.Count} files) at {outputDirectory}.");
    }

    private static Dictionary<string, byte[]> LoadStockEntries(string stockSourcePath)
    {
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (File.Exists(stockSourcePath) && Path.GetExtension(stockSourcePath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(stockSourcePath);
            foreach (var info in zip.Entries)
            {
                if (string.IsNullOrEmpty(info.Name)) continue;
                using var s = info.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                entries[info.Name] = ms.ToArray();
            }
            return entries;
        }

        if (Directory.Exists(stockSourcePath))
        {
            foreach (string file in Directory.EnumerateFiles(stockSourcePath, "*", SearchOption.TopDirectoryOnly).OrderBy(x => x, StringComparer.Ordinal))
            {
                entries[Path.GetFileName(file)] = File.ReadAllBytes(file);
            }
            return entries;
        }

        throw new InvalidDataException($"Unsupported stock firmware source: {stockSourcePath}");
    }

    private static (string? Name, byte[]? Data) FindEntryCaseInsensitive(Dictionary<string, byte[]> entries, string target)
    {
        foreach (var (name, data) in entries)
        {
            if (name.Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                return (name, data);
            }
        }
        return (null, null);
    }
}
