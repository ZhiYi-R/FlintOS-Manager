namespace FlintOS.Manager.Core.Models;

public sealed record RemoteFileEntry(
    string Name,
    string RelativePath,
    bool IsDirectory,
    long SizeBytes,
    DateTimeOffset? LastModified);

public sealed record FirmwareImageItem(
    string Label,
    string FilePath,
    uint TargetPage,
    bool IsBootImage,
    bool Enabled = true);

public sealed record FirmwarePackageSpec(
    CalculatorModel Model,
    IReadOnlyList<FirmwareImageItem> Images,
    bool BootLoaderToRamFirst,
    bool RebootAfterFlash,
    string? StockFirmwareDirectory = null,
    string? CustomPayloadPath = null,
    string? OutputDirectory = null,
    string? Stage2LoaderPath = null,
    string? OutputZipPath = null,
    bool RestoreStockFromSource = false,
    bool FlashOsToNand = false);

public sealed record PrimeBundleResult(
    bool Success,
    string OutputDirectory,
    string ManifestPath,
    IReadOnlyList<string> VerifiedFiles,
    string Message);

public sealed record UsbDiagnosticEntry(
    string Transport,
    ushort VendorId,
    ushort ProductId,
    string Manufacturer,
    string Product,
    string SerialNumber,
    string MatchDescription,
    string Path,
    bool HasAccess = true)
{
    public bool IsCalculatorRelated { get; init; }
    public string VidPid => VendorId == 0 && ProductId == 0 ? "----:----" : $"{VendorId:X4}:{ProductId:X4}";
}

public enum LogLevel
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

public sealed record OperationLogEntry(
    DateTimeOffset Timestamp,
    LogLevel Level,
    string Source,
    string Message);
