using FlintOS.Manager.Core.Models;

namespace FlintOS.Manager.Core.Services;

public interface ICalculatorBackend
{
    CalculatorModel Model { get; }
    string DisplayName { get; }
    FlashGeometry DefaultGeometry { get; }

    bool Supports(DeviceDescriptor device);

    Task<IReadOnlyList<DeviceDescriptor>> DiscoverAsync(CancellationToken ct = default);
    Task<FlashGeometry> QueryGeometryAsync(DeviceDescriptor device, CancellationToken ct = default);
    Task<OperationResult> BootRamLoaderAsync(DeviceDescriptor device, string loaderPath, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default);
    Task<FlashBackupResult> BackupRawFlashAsync(
        DeviceDescriptor device,
        string outputDirectory,
        uint? startBlock,
        uint? blockCount,
        string? ramLoaderPath,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default);
    Task<OperationResult> RestoreRawFlashAsync(
        DeviceDescriptor device,
        FlashBackupArchiveEntry archive,
        bool allowProtectedBlocks,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default);
    Task<FlashBackupResult> BackupLogicalAsync(
        DeviceDescriptor device,
        string outputDirectory,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default);
    Task<OperationResult> FlashFirmwareAsync(
        DeviceDescriptor device,
        FirmwarePackageSpec spec,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default);
    Task<PrimeBundleResult> BundleFirmwareAsync(
        FirmwarePackageSpec spec,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default);
    Task<ICalculatorFileSystem> OpenFileSystemAsync(DeviceDescriptor device, CancellationToken ct = default);
    Task<OperationResult> SwitchToMscAsync(DeviceDescriptor device, CancellationToken ct = default);
    Task<OperationResult> RebootAsync(DeviceDescriptor device, CancellationToken ct = default);
    Task<OperationResult> RebootToBootloaderAsync(DeviceDescriptor device, CancellationToken ct = default);
    Task<OperationResult> FormatFatAsync(DeviceDescriptor device, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default);
    Task<OperationResult> RunNandSelfTestAsync(DeviceDescriptor device, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default);
    Task<OperationResult> PowerOffAsync(DeviceDescriptor device, CancellationToken ct = default) =>
        Task.FromResult(OperationResult.Fail("Power off is not supported on this device/mode."));
    Task<FlintDeviceInfo?> QueryFlintInfoAsync(DeviceDescriptor device, CancellationToken ct = default) =>
        Task.FromResult<FlintDeviceInfo?>(null);
    Task<RemoteCalcResult> EvaluateRemoteCalcAsync(DeviceDescriptor device, RemoteCalcRequest request, CancellationToken ct = default) =>
        Task.FromResult(new RemoteCalcResult(false, 255, false, string.Empty, string.Empty, 0, "Remote calculation is not supported on this device/mode."));
    Task<OperationResult> AbortRemoteCalcAsync(DeviceDescriptor device, CancellationToken ct = default) =>
        Task.FromResult(OperationResult.Fail("Abort remote calculation is not supported on this device/mode."));
    Task<OperationResult> OtaFlashAsync(DeviceDescriptor device, string imagePath, bool bootAfterFlash = true, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default) =>
        Task.FromResult(OperationResult.Fail("HID OTA flash is not supported on this device/mode."));
    Task<OperationResult> ProbeDiagnosticsAsync(DeviceDescriptor device, CancellationToken ct = default);
}
