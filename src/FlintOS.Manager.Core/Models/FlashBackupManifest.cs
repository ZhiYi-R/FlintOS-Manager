namespace FlintOS.Manager.Core.Models;

public enum BackupKind
{
    RawNand = 0,
    LogicalArchive = 1,
}

public sealed record FlashBackupManifest(
    int SchemaVersion,
    CalculatorModel CalculatorModel,
    BackupKind BackupKind,
    DateTimeOffset CreatedUtc,
    DeviceConnectionMode SourceMode,
    string ImageFileName,
    long ImageSizeBytes,
    string Sha256,
    FlashGeometry? Geometry,
    uint StartBlock,
    uint BlockCount,
    IReadOnlyList<uint> BadEccPages,
    string Notes)
{
    public const int CurrentSchemaVersion = 1;
}

public sealed record FlashBackupArchiveEntry(
    string ManifestPath,
    string ImagePath,
    FlashBackupManifest Manifest)
{
    public string ShortSha256 =>
        Manifest.Sha256.Length > 12 ? Manifest.Sha256[..12] : Manifest.Sha256;
}

public sealed record BackupVerificationResult(
    bool IsValid,
    string Message,
    string? ExpectedSha256,
    string? ActualSha256);
