using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Core.Services;
using FlintOS.Manager.Devices.Transport;

namespace FlintOS.Manager.Devices.HpPrime;

public sealed class HpPrimeRevCBackend : ICalculatorBackend
{
    private readonly IHidTransport _hid;
    private readonly IBackupArchiveService _archives;
    private readonly IOperationLogService _log;
    private readonly PrimeHidProtocol _protocol;
    private readonly PrimeFirmwareBundler _bundler = new();

    public CalculatorModel Model => CalculatorModel.HpPrimeRevC;
    public string DisplayName => "HP Prime G1 Rev.C";
    public FlashGeometry DefaultGeometry { get; } = new(
        Blocks: 2048,
        PagesPerBlock: 64,
        PageSizeBytes: 2048,
        Partitions:
        [
            new("BXCBOOT0", 0, 2, 64, 2048, IsProtected: true, "Primary boot code and Symb+Reset recovery"),
            new("BOOT1.ROM", 2, 8, 64, 2048, IsProtected: true, "Secondary bootloader"),
            new("PRIME_OS / Data", 10, 2037, 64, 2048, IsProtected: false, "Stock OS ROM, MASTER.DAT, and FAT16 user area"),
            new("Factory Calib / SN", 2047, 1, 64, 2048, IsProtected: true, "Factory serial number and calibration data"),
        ]);

    public HpPrimeRevCBackend(IHidTransport hid, IBackupArchiveService archives, IOperationLogService log)
    {
        _hid = hid;
        _archives = archives;
        _log = log;
        _protocol = new PrimeHidProtocol(hid);
    }

    public bool Supports(DeviceDescriptor device) =>
        device.Model is CalculatorModel.HpPrimeRevC or CalculatorModel.HpPrimeG2;

    public Task<IReadOnlyList<DeviceDescriptor>> DiscoverAsync(CancellationToken ct = default)
    {
        var list = new List<DeviceDescriptor>();
        foreach (var h in _hid.Enumerate(PrimeHidProtocol.VendorIdHp))
        {
            if (h.ProductId is PrimeHidProtocol.PidPrimeG1Legacy or PrimeHidProtocol.PidPrimeG1Modern)
            {
                bool legacy = h.ProductId == PrimeHidProtocol.PidPrimeG1Legacy;
                list.Add(new DeviceDescriptor(
                    Id: $"hpprime-g1:{h.DevicePath}",
                    Model: CalculatorModel.HpPrimeRevC,
                    Mode: legacy ? DeviceConnectionMode.PrimeRecoveryHid : DeviceConnectionMode.PrimeNormalHid,
                    DisplayName: legacy ? "HP Prime G1 (0441)" : "HP Prime G1 Rev.C (1541)",
                    VendorId: h.VendorId,
                    ProductId: h.ProductId,
                    TransportPath: h.DevicePath,
                    MountPoint: null,
                    SerialNumber: string.IsNullOrWhiteSpace(h.SerialNumber) ? null : h.SerialNumber,
                    Capabilities: DeviceCapabilities.BackupLogical |
                                  DeviceCapabilities.BundleFirmware |
                                  DeviceCapabilities.DiagnosticProbe,
                    Notes: legacy
                        ? "HP Prime G1 HID (FW < 8151 or Recovery). Raw 256 MiB NAND dump pending endpoint verification."
                        : "HP Prime G1 HID (FW >= 8151). Logical backup, GetInfos probe, and dual-boot bundler available."));
            }
            else if (h.ProductId == PrimeHidProtocol.PidPrimeG2)
            {
                list.Add(new DeviceDescriptor(
                    Id: $"hpprime-g2:{h.DevicePath}",
                    Model: CalculatorModel.HpPrimeG2,
                    Mode: DeviceConnectionMode.PrimeNormalHid,
                    DisplayName: "HP Prime G2 (Unsupported)",
                    VendorId: h.VendorId,
                    ProductId: h.ProductId,
                    TransportPath: h.DevicePath,
                    MountPoint: null,
                    SerialNumber: string.IsNullOrWhiteSpace(h.SerialNumber) ? null : h.SerialNumber,
                    Capabilities: DeviceCapabilities.DiagnosticProbe,
                    Notes: "Detected i.MX6ULL G2 hardware (03F0:2441). Do NOT apply G1 (S3C2416) firmware images."));
            }
        }

        return Task.FromResult<IReadOnlyList<DeviceDescriptor>>(list);
    }

    public Task<FlashGeometry> QueryGeometryAsync(DeviceDescriptor device, CancellationToken ct = default) =>
        Task.FromResult(DefaultGeometry);

    public Task<OperationResult> BootRamLoaderAsync(
        DeviceDescriptor device,
        string loaderPath,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default) =>
        Task.FromResult(OperationResult.Fail("RAM bootloader upload is not yet implemented for HP Prime G1 Rev.C."));

    public Task<FlashBackupResult> BackupRawFlashAsync(
        DeviceDescriptor device,
        string outputDirectory,
        uint? startBlock,
        uint? blockCount,
        string? ramLoaderPath,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default) =>
        Task.FromResult(new FlashBackupResult(false, "", "", null, Array.Empty<uint>(),
            "Raw 256 MiB NAND backup for HP Prime G1 Rev.C is not yet enabled (awaiting BXCBOOT0 recovery endpoint verification via Diagnostics). Use HID Logical Backup meanwhile."));

    public Task<OperationResult> RestoreRawFlashAsync(
        DeviceDescriptor device,
        FlashBackupArchiveEntry archive,
        bool allowProtectedBlocks,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default) =>
        Task.FromResult(OperationResult.Fail("Raw NAND restore is not yet enabled for HP Prime G1 Rev.C."));

    public async Task<FlashBackupResult> BackupLogicalAsync(
        DeviceDescriptor device,
        string outputDirectory,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (device.Model == CalculatorModel.HpPrimeG2)
        {
            return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(),
                "HP Prime G2 (03F0:2441) is detected for warning only.");
        }

        var hidDev = FindHidDevice(device);
        if (hidDev is null)
        {
            return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(), "HP Prime HID device is no longer connected.");
        }

        Directory.CreateDirectory(outputDirectory);
        _log.Info("HPPrime", "Requesting logical backup (CMD 0xF9) over USB HID...");
        var (data, crcOk, note) = await _protocol.ReceiveBackupAsync(hidDev, progress, ct).ConfigureAwait(false);

        string stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
        string fileName = $"hpprime-revc-backup-{stamp}.hpbackup";
        string imagePath = Path.Combine(outputDirectory, fileName);
        await File.WriteAllBytesAsync(imagePath, data, ct).ConfigureAwait(false);

        string sha256 = await ChecksumUtils.ComputeFileSha256HexAsync(imagePath, ct).ConfigureAwait(false);
        var manifest = new FlashBackupManifest(
            SchemaVersion: FlashBackupManifest.CurrentSchemaVersion,
            CalculatorModel: CalculatorModel.HpPrimeRevC,
            BackupKind: BackupKind.LogicalArchive,
            CreatedUtc: DateTimeOffset.UtcNow,
            SourceMode: device.Mode,
            ImageFileName: fileName,
            ImageSizeBytes: data.Length,
            Sha256: sha256,
            Geometry: null,
            StartBlock: 0,
            BlockCount: 0,
            BadEccPages: Array.Empty<uint>(),
            Notes: note);

        string manifestPath = await _archives.WriteManifestAsync(imagePath, manifest, ct).ConfigureAwait(false);
        if (crcOk)
        {
            _log.Info("HPPrime", $"Logical backup saved ({data.Length} B): {note}");
        }
        else
        {
            _log.Warn("HPPrime", $"Logical backup saved ({data.Length} B): {note}");
        }
        return new FlashBackupResult(true, imagePath, manifestPath, manifest, Array.Empty<uint>(), note);
    }

    public Task<OperationResult> FlashFirmwareAsync(
        DeviceDescriptor device,
        FirmwarePackageSpec spec,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default) =>
        Task.FromResult(OperationResult.Fail(
            "Direct BXCBOOT0 USB flashing is not yet enabled for HP Prime Rev.C. Use 'Stage Dual-Boot Bundle' to verify and prepare files safely."));

    public async Task<PrimeBundleResult> BundleFirmwareAsync(
        FirmwarePackageSpec spec,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(spec.StockFirmwareDirectory) || string.IsNullOrWhiteSpace(spec.OutputDirectory))
        {
            return new PrimeBundleResult(false, "", "", Array.Empty<string>(),
                "Specify both stock firmware folder and output staging folder.");
        }

        var result = await _bundler.StageBundleAsync(
            spec.StockFirmwareDirectory,
            spec.CustomPayloadPath,
            spec.OutputDirectory,
            progress,
            ct).ConfigureAwait(false);

        if (result.Success)
        {
            _log.Info("HPPrime", result.Message);
        }
        else
        {
            _log.Error("HPPrime", result.Message);
        }
        return result;
    }

    public Task<ICalculatorFileSystem> OpenFileSystemAsync(DeviceDescriptor device, CancellationToken ct = default) =>
        throw new NotSupportedException("HP Prime Rev.C direct file browsing over HID is planned after recovery endpoint verification.");

    public Task<OperationResult> SwitchToMscAsync(DeviceDescriptor device, CancellationToken ct = default) =>
        Task.FromResult(OperationResult.Fail("USB MSC switch is not supported on HP Prime stock firmware."));

    public Task<OperationResult> RebootAsync(DeviceDescriptor device, CancellationToken ct = default) =>
        Task.FromResult(OperationResult.Fail("Remote reboot command is not implemented for HP Prime HID."));

    public async Task<OperationResult> ProbeDiagnosticsAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        var hidDev = FindHidDevice(device);
        if (hidDev is null)
        {
            return OperationResult.Fail("HP Prime HID device is no longer connected.");
        }

        byte[] ready = await _protocol.CheckReadyAsync(hidDev, ct).ConfigureAwait(false);
        byte[] infoRaw = await _protocol.GetInfosAsync(hidDev, ct).ConfigureAwait(false);
        var info = PrimeInfoParser.Parse(infoRaw);

        string summary = $"CheckReady={Convert.ToHexString(ready)} | GetInfos={info.RawLength} B";
        string detail = info.ExtractedStrings.Count > 0
            ? $"Strings: {string.Join(" | ", info.ExtractedStrings)}\n\n{info.HexPreview}"
            : info.HexPreview;

        _log.Info("HPPrime", summary);
        return OperationResult.Ok(summary, detail);
    }

    private HidDeviceDescriptor? FindHidDevice(DeviceDescriptor device) =>
        _hid.Enumerate(PrimeHidProtocol.VendorIdHp)
            .FirstOrDefault(h => string.Equals(h.DevicePath, device.TransportPath, StringComparison.Ordinal));
}
