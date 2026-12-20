namespace FlintOS.Manager.Core.Models;

public sealed record FlashOperationProgress(
    string Stage,
    long BytesProcessed,
    long TotalBytes,
    uint CurrentPage,
    uint CurrentBlock,
    double SpeedBytesPerSec,
    TimeSpan? EstimatedRemaining,
    string Message)
{
    public double Percentage =>
        TotalBytes <= 0 ? 0.0 : Math.Clamp((double)BytesProcessed / TotalBytes * 100.0, 0.0, 100.0);
}

public sealed record FlashBackupResult(
    bool Success,
    string ImagePath,
    string ManifestPath,
    FlashBackupManifest? Manifest,
    IReadOnlyList<uint> BadEccPages,
    string Message);

public sealed record OperationResult(bool Success, string Message, string? Detail = null)
{
    public static OperationResult Ok(string message, string? detail = null) => new(true, message, detail);
    public static OperationResult Fail(string message, string? detail = null) => new(false, message, detail);
}
