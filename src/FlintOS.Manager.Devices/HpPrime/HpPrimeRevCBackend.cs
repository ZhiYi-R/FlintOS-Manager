using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Core.Services;
using FlintOS.Manager.Devices.Transport;

namespace FlintOS.Manager.Devices.HpPrime;

public sealed class HpPrimeRevCBackend : ICalculatorBackend
{
    private readonly IHidTransport _hid;
    private readonly IUsbBulkTransport _usbBulk;
    private readonly IBackupArchiveService _archives;
    private readonly IOperationLogService _log;
    private readonly PrimeHidProtocol _hidProtocol;
    private readonly PrimeFirmwareBundler _bundler = new();

    public CalculatorModel Model => CalculatorModel.HpPrimeRevC;
    public string DisplayName => "HP Prime G1 Rev.C";
    public FlashGeometry DefaultGeometry { get; } = CreateGeometry(blocks: 2048);

    public HpPrimeRevCBackend(
        IHidTransport hid,
        IUsbBulkTransport usbBulk,
        IBackupArchiveService archives,
        IOperationLogService log)
    {
        _hid = hid;
        _usbBulk = usbBulk;
        _archives = archives;
        _log = log;
        _hidProtocol = new PrimeHidProtocol(hid);
    }

    public static FlashGeometry CreateGeometry(uint blocks)
    {
        uint totalBlocks = Math.Max(41U, blocks);
        return new FlashGeometry(
            Blocks: totalBlocks,
            PagesPerBlock: 64,
            PageSizeBytes: 2048,
            Partitions:
            [
                new("PRIME_OS.ROM", 0, 8, 64, 2048, IsProtected: false, "1 MiB OS slot (Stage-2 Loader / stock OS)"),
                new("PRIME_MASTER.DAT", 8, 32, 64, 2048, IsProtected: true, "Stock master system image"),
                new("PRIME_APP / FAT16", 40, totalBlocks - 40, 64, 2048, IsProtected: true, "FAT16 volume starting at 0x00502000 (RO in Stage-2)"),
            ]);
    }

    public bool Supports(DeviceDescriptor device) =>
        device.Model is CalculatorModel.HpPrimeRevC or CalculatorModel.HpPrimeG2;

    public Task<IReadOnlyList<DeviceDescriptor>> DiscoverAsync(CancellationToken ct = default)
    {
        var list = new List<DeviceDescriptor>();

        foreach (var u in _usbBulk.Enumerate(
            PrimeFls2Client.Stage2Vid,
            PrimeFls2Client.Stage2Pid,
            (PrimeFls2Client.Stage2Class, PrimeFls2Client.Stage2SubClass, PrimeFls2Client.Stage2Proto)))
        {
            list.Add(new DeviceDescriptor(
                Id: $"hpprime-stage2:{u.DeviceNodePath}",
                Model: CalculatorModel.HpPrimeRevC,
                Mode: DeviceConnectionMode.PrimeStage2Loader,
                DisplayName: "HP Prime Rev.C (Stage-2 FLS2)",
                VendorId: u.VendorId,
                ProductId: u.ProductId,
                TransportPath: u.DeviceNodePath,
                MountPoint: null,
                SerialNumber: string.IsNullOrWhiteSpace(u.SerialNumber) ? null : u.SerialNumber,
                Capabilities: DeviceCapabilities.BootRamLoader |
                              DeviceCapabilities.BackupRawFlash |
                              DeviceCapabilities.BundleFirmware |
                              DeviceCapabilities.ManageFiles |
                              DeviceCapabilities.Reboot |
                              DeviceCapabilities.DiagnosticProbe,
                Notes: "FlintOS Stage-2 Loader (FF/F1/01). RAM-boot FLINTOS.ROM, RO virtual NAND dump, and RO FAT16 browse."));
        }

        foreach (var u in _usbBulk.Enumerate(
            PrimeBxcBoot0Client.RecoveryVid,
            PrimeBxcBoot0Client.RecoveryPid,
            (PrimeBxcBoot0Client.MscClass, PrimeBxcBoot0Client.MscSubClass, PrimeBxcBoot0Client.MscProtocol)))
        {
            list.Add(new DeviceDescriptor(
                Id: $"hpprime-rec:{u.DeviceNodePath}",
                Model: CalculatorModel.HpPrimeRevC,
                Mode: DeviceConnectionMode.PrimeRecoveryMsc,
                DisplayName: "HP Prime Rev.C (BXCBOOT0 Recovery)",
                VendorId: u.VendorId,
                ProductId: u.ProductId,
                TransportPath: u.DeviceNodePath,
                MountPoint: null,
                SerialNumber: string.IsNullOrWhiteSpace(u.SerialNumber) ? null : u.SerialNumber,
                Capabilities: DeviceCapabilities.FlashFlintOs |
                              DeviceCapabilities.BundleFirmware |
                              DeviceCapabilities.Reboot |
                              DeviceCapabilities.DiagnosticProbe,
                Notes: "BXCBOOT0 USB MSC recovery (Symb+Reset). Safe 1 MiB PRIME_OS.ROM write and stock restore."));
        }

        foreach (var h in _hid.Enumerate(PrimeHidProtocol.VendorIdHp))
        {
            if (h.ProductId is PrimeHidProtocol.PidPrimeG1Legacy or PrimeHidProtocol.PidPrimeG1Modern)
            {
                bool legacy = h.ProductId == PrimeHidProtocol.PidPrimeG1Legacy;
                list.Add(new DeviceDescriptor(
                    Id: $"hpprime-g1:{h.DevicePath}",
                    Model: CalculatorModel.HpPrimeRevC,
                    Mode: legacy ? DeviceConnectionMode.PrimeRecoveryHid : DeviceConnectionMode.PrimeNormalHid,
                    DisplayName: legacy ? "HP Prime G1 (0441 HID)" : "HP Prime G1 Rev.C (1541 HID)",
                    VendorId: h.VendorId,
                    ProductId: h.ProductId,
                    TransportPath: h.DevicePath,
                    MountPoint: null,
                    SerialNumber: string.IsNullOrWhiteSpace(h.SerialNumber) ? null : h.SerialNumber,
                    Capabilities: DeviceCapabilities.BackupLogical |
                                  DeviceCapabilities.BundleFirmware |
                                  DeviceCapabilities.DiagnosticProbe,
                    Notes: legacy
                        ? "HP Prime G1 HID (FW < 8151)."
                        : "HP Prime G1 stock HID (FW >= 8151). Enter Symb+Reset for BXCBOOT0 flashing."));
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

    public async Task<FlashGeometry> QueryGeometryAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (device.Mode != DeviceConnectionMode.PrimeStage2Loader)
        {
            return DefaultGeometry;
        }

        var usbDev = FindStage2Device(device);
        if (usbDev is null)
        {
            return DefaultGeometry;
        }

        return await Task.Run(() =>
        {
            using var stream = _usbBulk.Open(usbDev, detachKernelDriver: false);
            var info = new PrimeFls2Client(stream).GetInfo();
            return info.NandVirtBytes >= PrimeFls2Client.BlockSizeBytes
                ? CreateGeometry(info.NandVirtBytes / PrimeFls2Client.BlockSizeBytes)
                : DefaultGeometry;
        }, ct).ConfigureAwait(false);
    }

    public async Task<OperationResult> BootRamLoaderAsync(
        DeviceDescriptor device,
        string loaderPath,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (device.Mode != DeviceConnectionMode.PrimeStage2Loader)
        {
            return OperationResult.Fail("RAM boot requires HP Prime Rev.C in Stage-2 FLS2 mode (CAFE:4003 FF/F1/01).");
        }
        if (string.IsNullOrWhiteSpace(loaderPath) || !File.Exists(loaderPath))
        {
            return OperationResult.Fail($"FLINTOS.ROM not found: {loaderPath}");
        }

        var usbDev = FindStage2Device(device);
        if (usbDev is null)
        {
            return OperationResult.Fail("HP Prime Stage-2 device is no longer connected.");
        }

        byte[] romData = await File.ReadAllBytesAsync(loaderPath, ct).ConfigureAwait(false);
        uint crc32 = ChecksumUtils.ComputeCrc32(romData);
        _log.Info("HPPrime", $"RAM-booting {Path.GetFileName(loaderPath)} ({romData.Length} B, crc32=0x{crc32:X8})...");

        await Task.Run(() =>
        {
            using var stream = _usbBulk.Open(usbDev, detachKernelDriver: false);
            new PrimeFls2Client(stream).RamBootOs(romData, progress, ct);
        }, ct).ConfigureAwait(false);

        _log.Info("HPPrime", $"RAM boot accepted ({romData.Length} B, crc32=0x{crc32:X8}).");
        return OperationResult.Ok($"Booted {Path.GetFileName(loaderPath)} in DDR RAM (CRC32 0x{crc32:X8}).");
    }

    public async Task<FlashBackupResult> BackupRawFlashAsync(
        DeviceDescriptor device,
        string outputDirectory,
        uint? startBlock,
        uint? blockCount,
        string? ramLoaderPath,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (device.Mode != DeviceConnectionMode.PrimeStage2Loader)
        {
            return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(),
                "Virtual NAND dump requires HP Prime Rev.C in Stage-2 FLS2 mode.");
        }

        var usbDev = FindStage2Device(device);
        if (usbDev is null)
        {
            return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(),
                "HP Prime Stage-2 device is no longer connected.");
        }

        Directory.CreateDirectory(outputDirectory);
        using var stream = _usbBulk.Open(usbDev, detachKernelDriver: false);
        var client = new PrimeFls2Client(stream);
        var info = await Task.Run(() => client.GetInfo(), ct).ConfigureAwait(false);
        if (!info.IsNandOk || info.NandVirtBytes < PrimeFls2Client.BlockSizeBytes)
        {
            return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(),
                "Stage-2 reported NAND BFX is not ready.");
        }

        uint totalBlocks = info.NandVirtBytes / PrimeFls2Client.BlockSizeBytes;
        uint sBlock = startBlock ?? 0;
        if (sBlock >= totalBlocks)
        {
            return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(),
                $"Start block {sBlock} exceeds virtual NAND block count ({totalBlocks}).");
        }
        uint bCount = blockCount ?? (totalBlocks - sBlock);
        if (bCount == 0 || (ulong)sBlock + bCount > totalBlocks)
        {
            return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(),
                $"Block range {sBlock}..{(ulong)sBlock + bCount - 1} exceeds virtual NAND ({totalBlocks} blocks).");
        }

        var geometry = CreateGeometry(totalBlocks);
        uint startOffset = checked(sBlock * PrimeFls2Client.BlockSizeBytes);
        long totalBytes = (long)bCount * PrimeFls2Client.BlockSizeBytes;
        string stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
        string fileName = $"hpprime-revc-vnand-b{sBlock}-{sBlock + bCount - 1}-{stamp}.bin";
        string imagePath = Path.Combine(outputDirectory, fileName);

        _log.Info("HPPrime", $"Dumping virtual NAND blocks {sBlock}..{sBlock + bCount - 1} ({totalBytes / (1024 * 1024.0):F2} MiB) -> {imagePath}");
        long written;
        await using (var fs = new FileStream(imagePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
        {
            written = await client.DumpVirtualNandAsync(fs, startOffset, totalBytes, progress, ct).ConfigureAwait(false);
        }

        progress?.Report(new FlashOperationProgress("Verify SHA-256", written, written, 0, 0, 0, null, "Computing SHA-256 digest..."));
        string sha256 = await ChecksumUtils.ComputeFileSha256HexAsync(imagePath, ct).ConfigureAwait(false);
        var manifest = new FlashBackupManifest(
            SchemaVersion: FlashBackupManifest.CurrentSchemaVersion,
            CalculatorModel: CalculatorModel.HpPrimeRevC,
            BackupKind: BackupKind.RawNand,
            CreatedUtc: DateTimeOffset.UtcNow,
            SourceMode: device.Mode,
            ImageFileName: fileName,
            ImageSizeBytes: written,
            Sha256: sha256,
            Geometry: geometry,
            StartBlock: sBlock,
            BlockCount: bCount,
            BadEccPages: Array.Empty<uint>(),
            Notes: "Read-only virtual NAND dump via FlintOS Stage-2 FLS2 (per-128 KiB CRC32 verified).");

        string manifestPath = await _archives.WriteManifestAsync(imagePath, manifest, ct).ConfigureAwait(false);
        _log.Info("HPPrime", $"Virtual NAND dump saved ({written / (1024 * 1024.0):F2} MiB, SHA-256={sha256[..12]}...).");
        return new FlashBackupResult(true, imagePath, manifestPath, manifest, Array.Empty<uint>(),
            $"Saved {fileName} ({written / (1024 * 1024.0):F2} MiB).");
    }

    public Task<OperationResult> RestoreRawFlashAsync(
        DeviceDescriptor device,
        FlashBackupArchiveEntry archive,
        bool allowProtectedBlocks,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default) =>
        Task.FromResult(OperationResult.Fail("Full raw NAND restore is disabled on HP Prime Rev.C for safety; only the 1 MiB PRIME_OS.ROM slot is writable via BXCBOOT0 recovery."));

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
        var (data, crcOk, note) = await _hidProtocol.ReceiveBackupAsync(hidDev, progress, ct).ConfigureAwait(false);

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

    public async Task<OperationResult> FlashFirmwareAsync(
        DeviceDescriptor device,
        FirmwarePackageSpec spec,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (device.Model == CalculatorModel.HpPrimeG2)
        {
            return OperationResult.Fail("Refusing G1 firmware flash on HP Prime G2 (03F0:2441).");
        }
        if (device.Mode != DeviceConnectionMode.PrimeRecoveryMsc)
        {
            return OperationResult.Fail("Direct PRIME_OS.ROM flashing requires BXCBOOT0 Recovery Mode (03F0:0441 MSC; hold Symb + Reset).");
        }

        var usbDev = FindRecoveryDevice(device);
        if (usbDev is null)
        {
            return OperationResult.Fail("HP Prime BXCBOOT0 recovery device is no longer connected.");
        }

        byte[] romData;
        string label;
        string note;
        if (spec.RestoreStockFromSource)
        {
            (romData, label, note) = PrimeBxcBoot0Client.LoadStockPrimeOsRom(spec.StockFirmwareDirectory ?? string.Empty);
            _log.Info("HPPrime", $"Restoring stock PRIME_OS.ROM from {label} ({note})...");
        }
        else
        {
            string? path = !string.IsNullOrWhiteSpace(spec.Stage2LoaderPath)
                ? spec.Stage2LoaderPath
                : spec.Images.FirstOrDefault(i => i.Enabled && !string.IsNullOrWhiteSpace(i.FilePath))?.FilePath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return OperationResult.Fail($"PRIME_OS.ROM file not found: {path}");
            }
            romData = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            label = path;
            note = $"MD5 {ChecksumUtils.ComputeMd5Hex(romData)}";
            _log.Info("HPPrime", $"Flashing 1 MiB PRIME_OS.ROM slot from {label} ({note})...");
        }

        await Task.Run(() =>
        {
            using var stream = _usbBulk.Open(usbDev, detachKernelDriver: true);
            new PrimeBxcBoot0Client(stream).Flash1MiBSlot(romData, spec.RebootAfterFlash, progress, ct);
        }, ct).ConfigureAwait(false);

        string msg = spec.RestoreStockFromSource
            ? $"Restored stock PRIME_OS.ROM ({note})."
            : $"Flashed PRIME_OS.ROM to 1 MiB slot ({note}).";
        _log.Info("HPPrime", msg);
        return OperationResult.Ok(msg);
    }

    public async Task<PrimeBundleResult> BundleFirmwareAsync(
        FirmwarePackageSpec spec,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(spec.StockFirmwareDirectory) || string.IsNullOrWhiteSpace(spec.OutputDirectory))
        {
            return new PrimeBundleResult(false, "", "", Array.Empty<string>(),
                "Specify both stock firmware source (.zip or folder) and output folder.");
        }

        var result = await _bundler.BuildDualBootBundleAsync(
            spec.StockFirmwareDirectory,
            spec.Stage2LoaderPath,
            spec.CustomPayloadPath,
            spec.OutputDirectory,
            spec.OutputZipPath,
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

    public async Task<ICalculatorFileSystem> OpenFileSystemAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (device.Mode != DeviceConnectionMode.PrimeStage2Loader)
        {
            throw new NotSupportedException("File browsing requires HP Prime Rev.C in Stage-2 FLS2 mode.");
        }
        var usbDev = FindStage2Device(device)
            ?? throw new IOException("HP Prime Stage-2 device is no longer connected.");
        var stream = _usbBulk.Open(usbDev, detachKernelDriver: false);
        try
        {
            return await PrimeStage2FileSystem.OpenAsync(stream, ct).ConfigureAwait(false);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public Task<OperationResult> SwitchToMscAsync(DeviceDescriptor device, CancellationToken ct = default) =>
        Task.FromResult(OperationResult.Fail("USB MSC switch is not used on HP Prime Rev.C."));

    public async Task<OperationResult> RebootAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (device.Mode == DeviceConnectionMode.PrimeStage2Loader)
        {
            var usbDev = FindStage2Device(device);
            if (usbDev is null) return OperationResult.Fail("HP Prime Stage-2 device is no longer connected.");
            await Task.Run(() =>
            {
                using var stream = _usbBulk.Open(usbDev, detachKernelDriver: false);
                new PrimeFls2Client(stream).Reboot();
            }, ct).ConfigureAwait(false);
            _log.Info("HPPrime", "Sent FLS2 REBOOT command.");
            return OperationResult.Ok("Sent REBOOT command to HP Prime Stage-2 Loader.");
        }

        if (device.Mode == DeviceConnectionMode.PrimeRecoveryMsc)
        {
            var usbDev = FindRecoveryDevice(device);
            if (usbDev is null) return OperationResult.Fail("HP Prime recovery device is no longer connected.");
            await Task.Run(() =>
            {
                using var stream = _usbBulk.Open(usbDev, detachKernelDriver: true);
                new PrimeBxcBoot0Client(stream).Reboot();
            }, ct).ConfigureAwait(false);
            _log.Info("HPPrime", "Sent BXCBOOT0 REBOOT command (0x0000BEC1).");
            return OperationResult.Ok("Sent REBOOT command to HP Prime recovery mode.");
        }

        return OperationResult.Fail("Remote reboot command is not implemented for HP Prime stock HID mode.");
    }

    public async Task<OperationResult> ProbeDiagnosticsAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (device.Mode == DeviceConnectionMode.PrimeStage2Loader)
        {
            var usbDev = FindStage2Device(device);
            if (usbDev is null) return OperationResult.Fail("HP Prime Stage-2 device is no longer connected.");
            var info = await Task.Run(() =>
            {
                using var stream = _usbBulk.Open(usbDev, detachKernelDriver: false);
                var cli = new PrimeFls2Client(stream);
                _ = cli.Ping();
                return cli.GetInfo();
            }, ct).ConfigureAwait(false);

            string summary = $"FLS2 {info.VersionText} | {(info.IsHighSpeed ? "HS" : "FS")} | {info.ArmMhz}/{info.HclkMhz}/{info.PclkMhz} MHz | BAT {info.BatteryMv} mV";
            string detail =
                $"RAM map  : OS 0x{info.DramBase:X8}..0x{info.DramLimit - 1:X8}, Stage-2 @ 0x{info.LoaderBase:X8}\n" +
                $"NAND BFX : {(info.IsNandOk ? "OK" : "ERR")} ({info.NandVirtBytes / (1024 * 1024)} MiB virtual, RO)\n" +
                $"FAT16    : {(info.IsFatMounted ? "Mounted (RO)" : "Not mounted")} ({info.FatSectors} sectors)\n" +
                $"Files    : FLINTOS.ROM={info.FlintOsSize} B  STOCK_OS.ROM={info.StockOsSize} B" +
                (info.LastLoadSize > 0 ? $"\nLast RAM : 0x{info.LastLoadAddr:X8} size={info.LastLoadSize} B crc32=0x{info.LastLoadCrc32:X8}" : string.Empty);

            _log.Info("HPPrime", summary);
            return OperationResult.Ok(summary, detail);
        }

        if (device.Mode == DeviceConnectionMode.PrimeRecoveryMsc)
        {
            var usbDev = FindRecoveryDevice(device);
            if (usbDev is null) return OperationResult.Fail("HP Prime recovery device is no longer connected.");
            var p = await Task.Run(() =>
            {
                using var stream = _usbBulk.Open(usbDev, detachKernelDriver: true);
                return new PrimeBxcBoot0Client(stream).Probe(ct);
            }, ct).ConfigureAwait(false);

            string summary = $"BXCBOOT0 OK | {p.Vendor} {p.Product} rev {p.Revision} | {p.SizeMiB:F2} MiB";
            string detail =
                $"TUR CSW    : {p.TurStatus}\n" +
                $"INQUIRY CSW: {p.InquiryStatus}\n" +
                $"CAPACITY   : last_lba={p.LastLba}, block_size={p.BlockSize}\n" +
                $"UNLOCK     : 0x0000BECD/0x0000BEAD -> OK\n" +
                $"QUERY_CH(0): cmd=0x{p.QueryChannelCmd:X8} param=0x{p.QueryChannelParam:X8}\n" +
                "Read-only probe complete (0 bytes written).";

            _log.Info("HPPrime", summary);
            return OperationResult.Ok(summary, detail);
        }

        var hidDev = FindHidDevice(device);
        if (hidDev is null)
        {
            return OperationResult.Fail("HP Prime HID device is no longer connected.");
        }

        byte[] ready = await _hidProtocol.CheckReadyAsync(hidDev, ct).ConfigureAwait(false);
        byte[] infoRaw = await _hidProtocol.GetInfosAsync(hidDev, ct).ConfigureAwait(false);
        var parsed = PrimeInfoParser.Parse(infoRaw);

        string hidSummary = $"CheckReady={Convert.ToHexString(ready)} | GetInfos={parsed.RawLength} B";
        string hidDetail = parsed.ExtractedStrings.Count > 0
            ? $"Strings: {string.Join(" | ", parsed.ExtractedStrings)}\n\n{parsed.HexPreview}"
            : parsed.HexPreview;

        _log.Info("HPPrime", hidSummary);
        return OperationResult.Ok(hidSummary, hidDetail);
    }

    private UsbBulkDeviceDescriptor? FindStage2Device(DeviceDescriptor device) =>
        _usbBulk.Enumerate(
            PrimeFls2Client.Stage2Vid,
            PrimeFls2Client.Stage2Pid,
            (PrimeFls2Client.Stage2Class, PrimeFls2Client.Stage2SubClass, PrimeFls2Client.Stage2Proto))
            .FirstOrDefault(d => string.Equals(d.DeviceNodePath, device.TransportPath, StringComparison.Ordinal));

    private UsbBulkDeviceDescriptor? FindRecoveryDevice(DeviceDescriptor device) =>
        _usbBulk.Enumerate(
            PrimeBxcBoot0Client.RecoveryVid,
            PrimeBxcBoot0Client.RecoveryPid,
            (PrimeBxcBoot0Client.MscClass, PrimeBxcBoot0Client.MscSubClass, PrimeBxcBoot0Client.MscProtocol))
            .FirstOrDefault(d => string.Equals(d.DeviceNodePath, device.TransportPath, StringComparison.Ordinal));

    private HidDeviceDescriptor? FindHidDevice(DeviceDescriptor device) =>
        _hid.Enumerate(PrimeHidProtocol.VendorIdHp)
            .FirstOrDefault(h => string.Equals(h.DevicePath, device.TransportPath, StringComparison.Ordinal));
}
