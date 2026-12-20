using System.Text.Json;
using System.Text.Json.Serialization;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;

namespace FlintOS.Manager.Core.Services;

public interface IBackupArchiveService
{
    Task<string> WriteManifestAsync(string imagePath, FlashBackupManifest manifest, CancellationToken ct = default);
    Task<IReadOnlyList<FlashBackupArchiveEntry>> ScanDirectoryAsync(string directory, CancellationToken ct = default);
    Task<BackupVerificationResult> VerifyArchiveAsync(FlashBackupArchiveEntry entry, CancellationToken ct = default);
    BackupVerificationResult CheckRestoreCompatibility(FlashBackupArchiveEntry entry, CalculatorModel targetModel, FlashGeometry? targetGeometry);
}

public sealed class BackupArchiveService : IBackupArchiveService
{
    public const string ManifestSuffix = ".flintbackup.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string GetManifestPath(string imagePath) => imagePath + ManifestSuffix;

    public async Task<string> WriteManifestAsync(string imagePath, FlashBackupManifest manifest, CancellationToken ct = default)
    {
        string manifestPath = GetManifestPath(imagePath);
        string? dir = Path.GetDirectoryName(manifestPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string json = JsonSerializer.Serialize(manifest, JsonOptions);
        await File.WriteAllTextAsync(manifestPath, json, ct).ConfigureAwait(false);
        return manifestPath;
    }

    public async Task<IReadOnlyList<FlashBackupArchiveEntry>> ScanDirectoryAsync(string directory, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return Array.Empty<FlashBackupArchiveEntry>();
        }

        var results = new List<FlashBackupArchiveEntry>();
        foreach (string manifestPath in Directory.EnumerateFiles(directory, "*" + ManifestSuffix, SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string json = await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false);
                var manifest = JsonSerializer.Deserialize<FlashBackupManifest>(json, JsonOptions);
                if (manifest is null)
                {
                    continue;
                }
                string imagePath = Path.Combine(directory, manifest.ImageFileName);
                results.Add(new FlashBackupArchiveEntry(manifestPath, imagePath, manifest));
            }
            catch
            {
                // Ignore malformed or partial sidecar files in user folders.
            }
        }

        return results.OrderByDescending(x => x.Manifest.CreatedUtc).ToArray();
    }

    public async Task<BackupVerificationResult> VerifyArchiveAsync(FlashBackupArchiveEntry entry, CancellationToken ct = default)
    {
        if (!File.Exists(entry.ImagePath))
        {
            return new BackupVerificationResult(false, $"Image file not found: {entry.ImagePath}", entry.Manifest.Sha256, null);
        }

        var info = new FileInfo(entry.ImagePath);
        if (info.Length != entry.Manifest.ImageSizeBytes)
        {
            return new BackupVerificationResult(
                false,
                $"Size mismatch: expected {entry.Manifest.ImageSizeBytes} bytes, found {info.Length} bytes.",
                entry.Manifest.Sha256,
                null);
        }

        string actualHash = await ChecksumUtils.ComputeFileSha256HexAsync(entry.ImagePath, ct).ConfigureAwait(false);
        bool matches = string.Equals(actualHash, entry.Manifest.Sha256, StringComparison.OrdinalIgnoreCase);
        return matches
            ? new BackupVerificationResult(true, "SHA-256 verified.", entry.Manifest.Sha256, actualHash)
            : new BackupVerificationResult(false, "SHA-256 checksum mismatch.", entry.Manifest.Sha256, actualHash);
    }

    public BackupVerificationResult CheckRestoreCompatibility(
        FlashBackupArchiveEntry entry,
        CalculatorModel targetModel,
        FlashGeometry? targetGeometry)
    {
        if (entry.Manifest.BackupKind != BackupKind.RawNand)
        {
            return new BackupVerificationResult(false, "Only RawNand backups can be restored to Flash.", entry.Manifest.Sha256, null);
        }

        if (entry.Manifest.CalculatorModel != targetModel)
        {
            return new BackupVerificationResult(
                false,
                $"Model mismatch: backup is for {entry.Manifest.CalculatorModel}, target is {targetModel}.",
                entry.Manifest.Sha256,
                null);
        }

        if (entry.Manifest.Geometry is null || targetGeometry is null)
        {
            return new BackupVerificationResult(false, "Flash geometry metadata is missing.", entry.Manifest.Sha256, null);
        }

        var srcGeom = entry.Manifest.Geometry;
        if (srcGeom.PageSizeBytes != targetGeometry.PageSizeBytes ||
            srcGeom.PagesPerBlock != targetGeometry.PagesPerBlock ||
            entry.Manifest.StartBlock + entry.Manifest.BlockCount > targetGeometry.Blocks)
        {
            return new BackupVerificationResult(
                false,
                $"Geometry mismatch: backup expects page={srcGeom.PageSizeBytes}, ppb={srcGeom.PagesPerBlock}, endBlock={entry.Manifest.StartBlock + entry.Manifest.BlockCount}; target has page={targetGeometry.PageSizeBytes}, ppb={targetGeometry.PagesPerBlock}, blocks={targetGeometry.Blocks}.",
                entry.Manifest.Sha256,
                null);
        }

        long expectedSize = (long)entry.Manifest.BlockCount * srcGeom.PagesPerBlock * srcGeom.PageSizeBytes;
        if (entry.Manifest.ImageSizeBytes != expectedSize)
        {
            return new BackupVerificationResult(
                false,
                $"Backup size ({entry.Manifest.ImageSizeBytes} B) does not match block range ({expectedSize} B).",
                entry.Manifest.Sha256,
                null);
        }

        return new BackupVerificationResult(true, "Compatible with target device.", entry.Manifest.Sha256, null);
    }
}
