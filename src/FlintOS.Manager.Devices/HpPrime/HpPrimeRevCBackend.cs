using System.IO.Compression;
using System.Text.Json;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Core.Services;
using FlintOS.Manager.Devices.Protocols;
using FlintOS.Manager.Devices.Transport;

namespace FlintOS.Manager.Devices.HpPrime;

public sealed class HpPrimeRevCBackend : ICalculatorBackend
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly IHidTransport _hid;
    private readonly IUsbBulkTransport _usbBulk;
    private readonly IBackupArchiveService _archives;
    private readonly IOperationLogService _log;
    private readonly PrimeHidProtocol _hidProtocol;
    private readonly FlintHidProtocol _fhid;
    private readonly PrimeFirmwareBundler _bundler = new();
    private readonly Func<CancellationToken, Task<IReadOnlyList<BlockDeviceInfo>>> _enumerateBlocks;

    public CalculatorModel Model => CalculatorModel.HpPrimeRevC;
    public string DisplayName => "HP Prime G1 Rev.C";
    public FlashGeometry DefaultGeometry { get; } = CreateGeometry(blocks: 2048);

    public HpPrimeRevCBackend(
        IHidTransport hid,
        IUsbBulkTransport usbBulk,
        IBackupArchiveService archives,
        IOperationLogService log)
        : this(hid, usbBulk, archives, log, blockEnumerator: null)
    {
    }

    internal HpPrimeRevCBackend(
        IHidTransport hid,
        IUsbBulkTransport usbBulk,
        IBackupArchiveService archives,
        IOperationLogService log,
        Func<CancellationToken, Task<IReadOnlyList<BlockDeviceInfo>>>? blockEnumerator)
    {
        _hid = hid;
        _usbBulk = usbBulk;
        _archives = archives;
        _log = log;
        _hidProtocol = new PrimeHidProtocol(hid);
        _fhid = new FlintHidProtocol(hid);
        _enumerateBlocks = blockEnumerator ?? (ct =>
            OperatingSystem.IsLinux()
                ? BlockDeviceHelper.EnumerateLinuxAsync(ct)
                : Task.FromResult<IReadOnlyList<BlockDeviceInfo>>(Array.Empty<BlockDeviceInfo>()));
    }

    public static FlashGeometry CreateGeometry(uint blocks)
    {
        uint totalBlocks = Math.Max(42U, blocks);
        return new FlashGeometry(
            Blocks: totalBlocks,
            PagesPerBlock: 64,
            PageSizeBytes: 2048,
            Partitions:
            [
                new("Bootloader / OS", 0, 8, 64, 2048, IsProtected: false, "1 MiB boot slot (Bootloader / stock OS)"),
                new("PRIME_MASTER.DAT", 8, 32, 64, 2048, IsProtected: true, "Stock master system image"),
                new("FAT16 (FLINTOS.ROM)", 40, totalBlocks - 41, 64, 2048, IsProtected: false, "FAT16 volume starting at 0x00502000"),
                new("Tail Reserved", totalBlocks - 1, 1, 64, 2048, IsProtected: true, "Reserved factory tail block"),
            ]);
    }

    public bool Supports(DeviceDescriptor device) =>
        device.Model is CalculatorModel.HpPrimeRevC or CalculatorModel.HpPrimeG2;

    public async Task<IReadOnlyList<DeviceDescriptor>> DiscoverAsync(CancellationToken ct = default)
    {
        var list = new List<DeviceDescriptor>();

        foreach (var u in EnumerateStage2())
        {
            list.Add(new DeviceDescriptor(
                Id: $"hpprime-stage2:{u.DeviceNodePath}",
                Model: CalculatorModel.HpPrimeRevC,
                Mode: DeviceConnectionMode.PrimeStage2Loader,
                DisplayName: "HP Prime Rev.C (Bootloader)",
                VendorId: u.VendorId,
                ProductId: u.ProductId,
                TransportPath: u.DeviceNodePath,
                MountPoint: null,
                SerialNumber: string.IsNullOrWhiteSpace(u.SerialNumber) ? null : u.SerialNumber,
                Capabilities: DeviceCapabilities.BootRamLoader |
                              DeviceCapabilities.FlashPrimeOs |
                              DeviceCapabilities.FormatFat |
                              DeviceCapabilities.NandSelfTest |
                              DeviceCapabilities.BackupRawFlash |
                              DeviceCapabilities.BundleFirmware |
                              DeviceCapabilities.ManageFiles |
                              DeviceCapabilities.Reboot |
                              DeviceCapabilities.DiagnosticProbe,
                Notes: "FlintOS Bootloader. RAM-boot or flash FLINTOS.ROM, format FAT16, NAND self-test, virtual NAND dump, and RO FAT16 browse."));
        }

        foreach (var u in EnumerateStage3())
        {
            list.Add(new DeviceDescriptor(
                Id: $"hpprime-stage3:{u.DeviceNodePath}",
                Model: CalculatorModel.HpPrimeRevC,
                Mode: DeviceConnectionMode.PrimeStage3Os,
                DisplayName: "HP Prime Rev.C (FlintOS)",
                VendorId: u.VendorId,
                ProductId: u.ProductId,
                TransportPath: u.DeviceNodePath,
                MountPoint: null,
                SerialNumber: string.IsNullOrWhiteSpace(u.SerialNumber) ? null : u.SerialNumber,
                Capabilities: DeviceCapabilities.BootRamLoader |
                              DeviceCapabilities.FlashPrimeOs |
                              DeviceCapabilities.FormatFat |
                              DeviceCapabilities.NandSelfTest |
                              DeviceCapabilities.BackupRawFlash |
                              DeviceCapabilities.BundleFirmware |
                              DeviceCapabilities.Reboot |
                              DeviceCapabilities.RebootBootloader |
                              DeviceCapabilities.DiagnosticProbe,
                Notes: "FlintOS OS. Probe status, reboot to Bootloader, flash FLINTOS.ROM, format FAT16, or run NAND self-test."));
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
                DisplayName: "HP Prime Rev.C (Recovery)",
                VendorId: u.VendorId,
                ProductId: u.ProductId,
                TransportPath: u.DeviceNodePath,
                MountPoint: null,
                SerialNumber: string.IsNullOrWhiteSpace(u.SerialNumber) ? null : u.SerialNumber,
                Capabilities: DeviceCapabilities.FlashFlintOs |
                              DeviceCapabilities.BundleFirmware |
                              DeviceCapabilities.Reboot |
                              DeviceCapabilities.DiagnosticProbe,
                Notes: "USB MSC recovery (Symb+Reset). Safe 1 MiB boot slot write and stock OS restore."));
        }

        if (OperatingSystem.IsWindows() && !list.Any(d => d.Mode == DeviceConnectionMode.PrimeRecoveryMsc))
        {
            foreach (var (diskPath, instanceId) in WindowsScsiPassThroughTransport.EnumeratePrimeRecoveryDisks())
            {
                list.Add(new DeviceDescriptor(
                    Id: $"hpprime-rec-sptd:{diskPath}",
                    Model: CalculatorModel.HpPrimeRevC,
                    Mode: DeviceConnectionMode.PrimeRecoveryMsc,
                    DisplayName: "HP Prime Rev.C (Recovery)",
                    VendorId: PrimeBxcBoot0Client.RecoveryVid,
                    ProductId: PrimeBxcBoot0Client.RecoveryPid,
                    TransportPath: diskPath,
                    MountPoint: null,
                    SerialNumber: null,
                    Capabilities: DeviceCapabilities.FlashFlintOs |
                                  DeviceCapabilities.BundleFirmware |
                                  DeviceCapabilities.Reboot |
                                  DeviceCapabilities.DiagnosticProbe,
                    Notes: $"USBSTOR SCSI pass-through recovery ({instanceId}). Safe 1 MiB boot slot write and stock OS restore."));
            }
        }

        foreach (var h in _hid.Enumerate(FlintHidProtocol.VendorId))
        {
            if (h.ProductId == FlintHidProtocol.PidPrimeOs)
            {
                list.Add(new DeviceDescriptor(
                    Id: $"hpprime-fhid-os:{h.DevicePath}",
                    Model: CalculatorModel.HpPrimeRevC,
                    Mode: DeviceConnectionMode.FlintHidOs,
                    DisplayName: "HP Prime Rev.C (FlintOS HID)",
                    VendorId: h.VendorId,
                    ProductId: h.ProductId,
                    TransportPath: h.DevicePath,
                    MountPoint: null,
                    SerialNumber: string.IsNullOrWhiteSpace(h.SerialNumber) ? null : h.SerialNumber,
                    Capabilities: DeviceCapabilities.FlintInfo |
                                  DeviceCapabilities.RemoteCalc |
                                  DeviceCapabilities.OtaFlash |
                                  DeviceCapabilities.Reboot |
                                  DeviceCapabilities.RebootBootloader |
                                  DeviceCapabilities.PowerOff |
                                  DeviceCapabilities.DiagnosticProbe,
                    Notes: "FlintOS pure USB HID (FHID v1, CAFE:4004). Supports live telemetry, foreground remote calc, and auto-reboot OTA."));
            }
            else if (h.ProductId == FlintHidProtocol.PidPrimeBootloader)
            {
                list.Add(new DeviceDescriptor(
                    Id: $"hpprime-fhid-bl:{h.DevicePath}",
                    Model: CalculatorModel.HpPrimeRevC,
                    Mode: DeviceConnectionMode.FlintHidBootloader,
                    DisplayName: "HP Prime Rev.C (Bootloader HID)",
                    VendorId: h.VendorId,
                    ProductId: h.ProductId,
                    TransportPath: h.DevicePath,
                    MountPoint: null,
                    SerialNumber: string.IsNullOrWhiteSpace(h.SerialNumber) ? null : h.SerialNumber,
                    Capabilities: DeviceCapabilities.FlintInfo |
                                  DeviceCapabilities.BootRamLoader |
                                  DeviceCapabilities.OtaFlash |
                                  DeviceCapabilities.Reboot |
                                  DeviceCapabilities.PowerOff |
                                  DeviceCapabilities.DiagnosticProbe,
                    Notes: "FlintOS Stage-2 Bootloader pure USB HID (FHID v1, CAFE:4005). Ready for RAM boot and verified FLINTOS.ROM OTA."));
            }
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
                    DisplayName: legacy ? "HP Prime G1 Legacy HID (0441)" : "HP Prime G1 Rev.C (1541)",
                    VendorId: h.VendorId,
                    ProductId: h.ProductId,
                    TransportPath: h.DevicePath,
                    MountPoint: null,
                    SerialNumber: string.IsNullOrWhiteSpace(h.SerialNumber) ? null : h.SerialNumber,
                    Capabilities: DeviceCapabilities.BackupLogical |
                                  DeviceCapabilities.BundleFirmware |
                                  DeviceCapabilities.DiagnosticProbe,
                    Notes: legacy
                        ? "HP Prime G1 legacy HID (FW < 8151). Logical backup, GetInfos probe, and dual-boot bundler available."
                        : "HP Prime G1 HID (FW >= 8151). Logical backup, GetInfos probe, and dual-boot bundler available. Enter Symb+Reset for BXCBOOT0 flashing."));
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

        if (!list.Any(d => d.Mode == DeviceConnectionMode.PrimeRecoveryMsc))
        {
            var blocks = await _enumerateBlocks(ct).ConfigureAwait(false);
            foreach (var b in blocks.Where(BlockDeviceHelper.IsPrimeRecoveryDisk))
            {
                list.Add(new DeviceDescriptor(
                    Id: $"hpprime-rec-block:{b.KernelName}",
                    Model: CalculatorModel.HpPrimeRevC,
                    Mode: DeviceConnectionMode.PrimeRecoveryMsc,
                    DisplayName: "HP Prime G1 Recovery (0441)",
                    VendorId: PrimeHidProtocol.VendorIdHp,
                    ProductId: PrimeHidProtocol.PidPrimeG1Legacy,
                    TransportPath: b.KernelName,
                    MountPoint: null,
                    SerialNumber: null,
                    Capabilities: DeviceCapabilities.BundleFirmware |
                                  DeviceCapabilities.DiagnosticProbe,
                    Notes: "BXCBOOT0 Recovery Mode (03F0:0441, USB Mass Storage 'HP Prime update'). Exposes virtual FAT16 ('HP CALC DEV') without raw NAND read; press Reset to return to Normal HID (1541) for logical backup."));
            }
        }

        return list;
    }

    public async Task<FlashGeometry> QueryGeometryAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (device.Mode is not (DeviceConnectionMode.PrimeStage2Loader or DeviceConnectionMode.PrimeStage3Os))
        {
            return DefaultGeometry;
        }

        var usbDev = FindFls2Device(device);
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
        if (device.Mode is DeviceConnectionMode.FlintHidOs or DeviceConnectionMode.FlintHidBootloader)
        {
            return await BootRamLoaderHidAsync(device, loaderPath, progress, ct).ConfigureAwait(false);
        }

        if (device.Mode is not (DeviceConnectionMode.PrimeStage2Loader or DeviceConnectionMode.PrimeStage3Os))
        {
            return OperationResult.Fail("RAM boot requires HP Prime Rev.C in Bootloader or FlintOS mode.");
        }
        if (string.IsNullOrWhiteSpace(loaderPath) || !File.Exists(loaderPath))
        {
            return OperationResult.Fail($"FLINTOS.ROM not found: {loaderPath}");
        }

        byte[] romData = await File.ReadAllBytesAsync(loaderPath, ct).ConfigureAwait(false);
        PrimePreamble.ParseAndValidate(romData, allowStage2: false, requireStage3: true);
        uint crc32 = ChecksumUtils.ComputeCrc32(romData);

        using var stream = await EnsureStage2StreamAsync(device, progress, ct).ConfigureAwait(false);
        _log.Info("HPPrime", $"RAM-booting {Path.GetFileName(loaderPath)} ({romData.Length} B, crc32=0x{crc32:X8})...");
        await Task.Run(() => new PrimeFls2Client(stream).RamBootOs(romData, progress, ct), ct).ConfigureAwait(false);

        _log.Info("HPPrime", $"RAM boot accepted ({romData.Length} B, crc32=0x{crc32:X8}).");
        return OperationResult.Ok($"Booted {Path.GetFileName(loaderPath)} in DDR RAM (CRC32 0x{crc32:X8}).");
    }

    private async Task<OperationResult> BootRamLoaderHidAsync(
        DeviceDescriptor device,
        string loaderPath,
        IProgress<FlashOperationProgress>? progress,
        CancellationToken ct)
    {
        if (!File.Exists(loaderPath))
        {
            return OperationResult.Fail($"Image not found: {loaderPath}");
        }

        HidDeviceDescriptor? blDev = await EnsureStage2HidAsync(device, ct).ConfigureAwait(false);
        if (blDev is null)
        {
            return OperationResult.Fail("Timed out waiting for Stage-2 Bootloader HID (CAFE:4005).");
        }

        byte[] image = await File.ReadAllBytesAsync(loaderPath, ct).ConfigureAwait(false);
        var res = await _fhid.StreamOtaAsync(blDev, image, flashToNand: false, bootAfterFlash: true, progress, ct).ConfigureAwait(false);
        if (res.Success) _log.Info("HPPrime", res.Message);
        else _log.Error("HPPrime", res.Message);
        return res;
    }

    public async Task<OperationResult> OtaFlashAsync(
        DeviceDescriptor device,
        string imagePath,
        bool bootAfterFlash = true,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (device.Mode is not (DeviceConnectionMode.FlintHidBootloader or DeviceConnectionMode.FlintHidOs))
        {
            return OperationResult.Fail("Connect HP Prime Rev.C running FlintOS HID (CAFE:4004/4005) for OTA flash.");
        }
        if (!File.Exists(imagePath))
        {
            return OperationResult.Fail($"FLINTOS.ROM not found: {imagePath}");
        }

        byte[] image = await File.ReadAllBytesAsync(imagePath, ct).ConfigureAwait(false);
        if (!FlintHidProtocol.ValidatePrimePreamble(image, out _, out _))
        {
            return OperationResult.Fail("Invalid HP Prime Rev.C Stage-3 OS preamble.");
        }

        HidDeviceDescriptor? blDev = await EnsureStage2HidAsync(device, ct).ConfigureAwait(false);
        if (blDev is null)
        {
            return OperationResult.Fail("Timed out waiting for Stage-2 Bootloader HID (CAFE:4005).");
        }

        var res = await _fhid.StreamOtaAsync(blDev, image, flashToNand: true, bootAfterFlash: bootAfterFlash, progress, ct).ConfigureAwait(false);
        if (res.Success) _log.Info("HPPrime", res.Message);
        else _log.Error("HPPrime", res.Message);
        return res;
    }

    public async Task<FlintDeviceInfo?> QueryFlintInfoAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (device.Mode is not (DeviceConnectionMode.FlintHidOs or DeviceConnectionMode.FlintHidBootloader))
        {
            return null;
        }
        var hidDev = FindAnyHidDevice(device);
        if (hidDev is null) return null;
        return await _fhid.GetInfoAsync(hidDev, ct).ConfigureAwait(false);
    }

    public async Task<RemoteCalcResult> EvaluateRemoteCalcAsync(
        DeviceDescriptor device,
        RemoteCalcRequest request,
        CancellationToken ct = default)
    {
        if (device.Mode != DeviceConnectionMode.FlintHidOs)
        {
            return new RemoteCalcResult(false, 255, false, string.Empty, string.Empty, 0,
                "Switch device to FlintOS OS HID (CAFE:4004) to run remote calculations.");
        }
        var hidDev = FindAnyHidDevice(device);
        if (hidDev is null)
        {
            return new RemoteCalcResult(false, 255, false, string.Empty, string.Empty, 0,
                "FlintOS HID device is no longer connected.");
        }
        return await _fhid.EvaluateCalcAsync(hidDev, request, ct).ConfigureAwait(false);
    }

    public async Task<OperationResult> AbortRemoteCalcAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        var hidDev = FindAnyHidDevice(device);
        if (hidDev is null) return OperationResult.Fail("FlintOS HID device is no longer connected.");
        return await _fhid.AbortCalcAsync(hidDev, ct).ConfigureAwait(false);
    }

    private async Task<OperationResult> RebootToHidBootloaderAsync(DeviceDescriptor device, CancellationToken ct)
    {
        if (device.Mode == DeviceConnectionMode.FlintHidBootloader)
        {
            return OperationResult.Ok("Already in Stage-2 Bootloader HID mode.");
        }
        var hidDev = FindAnyHidDevice(device);
        if (hidDev is null) return OperationResult.Fail("FlintOS HID device is no longer connected.");
        return await _fhid.SendPowerCommandAsync(hidDev, FhidCmd.RebootBootloader,
            "Rebooting into Stage-2 Bootloader HID...", ct).ConfigureAwait(false);
    }

    public async Task<OperationResult> PowerOffAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        var hidDev = FindAnyHidDevice(device);
        if (hidDev is null) return OperationResult.Fail("FlintOS HID device is no longer connected.");
        return await _fhid.SendPowerCommandAsync(hidDev, FhidCmd.PowerOff,
            "Power-off command sent.", ct).ConfigureAwait(false);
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
        if (device.Mode is not (DeviceConnectionMode.PrimeStage2Loader or DeviceConnectionMode.PrimeStage3Os))
        {
            return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(),
                "Virtual NAND dump requires HP Prime Rev.C in Bootloader or FlintOS mode.");
        }

        Directory.CreateDirectory(outputDirectory);
        using var stream = await EnsureStage2StreamAsync(device, progress, ct).ConfigureAwait(false);
        var client = new PrimeFls2Client(stream);
        var info = await Task.Run(() => client.GetInfo(), ct).ConfigureAwait(false);
        if (!info.IsNandOk || info.NandVirtBytes < PrimeFls2Client.BlockSizeBytes)
        {
            return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(),
                "Bootloader reported NAND BFX is not ready.");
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
            Notes: "Read-only virtual NAND dump via FlintOS Bootloader (per-128 KiB CRC32 verified).");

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
        Task.FromResult(OperationResult.Fail("Full raw NAND restore is disabled on HP Prime Rev.C for safety; only the 1 MiB boot slot is writable via BXCBOOT0 recovery."));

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

        if (device.Mode == DeviceConnectionMode.PrimeRecoveryMsc)
        {
            return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(),
                "HP Prime is in Recovery Mass Storage mode (03F0:0441). Press Reset to reboot into Normal HID mode (03F0:1541) before running logical backup.");
        }

        var hidDev = FindHidDevice(device);
        if (hidDev is null)
        {
            return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(), "HP Prime HID device is no longer connected.");
        }

        Directory.CreateDirectory(outputDirectory);
        _log.Info("HPPrime", "Requesting logical backup (CMD 0xF9) over USB HID...");
        PrimeBackupResult backup = await _hidProtocol.ReceiveBackupAsync(hidDev, progress, ct).ConfigureAwait(false);

        string stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
        string fileName = $"hpprime-revc-backup-{stamp}.hpbackup.zip";
        string imagePath = Path.Combine(outputDirectory, fileName);
        WriteBackupZip(imagePath, device, backup);

        long archiveSize = new FileInfo(imagePath).Length;
        string sha256 = await ChecksumUtils.ComputeFileSha256HexAsync(imagePath, ct).ConfigureAwait(false);
        var manifest = new FlashBackupManifest(
            SchemaVersion: FlashBackupManifest.CurrentSchemaVersion,
            CalculatorModel: CalculatorModel.HpPrimeRevC,
            BackupKind: BackupKind.LogicalArchive,
            CreatedUtc: DateTimeOffset.UtcNow,
            SourceMode: device.Mode,
            ImageFileName: fileName,
            ImageSizeBytes: archiveSize,
            Sha256: sha256,
            Geometry: null,
            StartBlock: 0,
            BlockCount: 0,
            BadEccPages: Array.Empty<uint>(),
            Notes: backup.Note);

        string manifestPath = await _archives.WriteManifestAsync(imagePath, manifest, ct).ConfigureAwait(false);
        if (backup.AllCrcsVerified)
        {
            _log.Info("HPPrime", $"Logical backup saved ({archiveSize} B): {backup.Note}");
        }
        else
        {
            _log.Warn("HPPrime", $"Logical backup saved ({archiveSize} B): {backup.Note}");
        }
        return new FlashBackupResult(true, imagePath, manifestPath, manifest, Array.Empty<uint>(), backup.Note);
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

        if (spec.FlashOsToNand)
        {
            if (device.Mode is not (DeviceConnectionMode.PrimeStage2Loader or DeviceConnectionMode.PrimeStage3Os))
            {
                return OperationResult.Fail("Flashing FLINTOS.ROM to NAND requires HP Prime Rev.C in Bootloader or FlintOS mode.");
            }
            string? osPath = spec.CustomPayloadPath;
            if (string.IsNullOrWhiteSpace(osPath) || !File.Exists(osPath))
            {
                return OperationResult.Fail($"FLINTOS.ROM file not found: {osPath}");
            }

            byte[] osData = await File.ReadAllBytesAsync(osPath, ct).ConfigureAwait(false);
            PrimePreamble.ParseAndValidate(osData, allowStage2: false, requireStage3: true);

            using var s2Stream = await EnsureStage2StreamAsync(device, progress, ct).ConfigureAwait(false);
            var cli = new PrimeFls2Client(s2Stream);
            var info = await Task.Run(() => cli.GetInfo(), ct).ConfigureAwait(false);
            if (!info.IsNandWritable)
            {
                return OperationResult.Fail("Bootloader NAND is read-only; flash an RW Bootloader first.");
            }
            if (!info.IsFatMounted)
            {
                return OperationResult.Fail("FAT16 volume is not mounted; run Format FAT16 first.");
            }

            _log.Info("HPPrime", $"Flashing 0:/FLINTOS.ROM from {osPath} ({osData.Length} B)...");
            uint rbCrc = await Task.Run(
                () => cli.FlashOsToNand(osData, spec.RebootAfterFlash, progress, ct),
                ct).ConfigureAwait(false);

            string okMsg = $"Flashed 0:/FLINTOS.ROM and verified readback CRC32 0x{rbCrc:X8}.";
            _log.Info("HPPrime", okMsg);
            return OperationResult.Ok(okMsg);
        }

        if (device.Mode != DeviceConnectionMode.PrimeRecoveryMsc)
        {
            return OperationResult.Fail("Direct Bootloader flashing requires Recovery Mode (03F0:0441 MSC; hold Symb + Reset).");
        }

        byte[] romData;
        string label;
        string note;
        if (spec.RestoreStockFromSource)
        {
            (romData, label, note) = PrimeBxcBoot0Client.LoadStockPrimeOsRom(spec.StockFirmwareDirectory ?? string.Empty);
            _log.Info("HPPrime", $"Restoring stock HP Prime OS from {label} ({note})...");
        }
        else
        {
            string? path = !string.IsNullOrWhiteSpace(spec.Stage2LoaderPath)
                ? spec.Stage2LoaderPath
                : spec.Images.FirstOrDefault(i => i.Enabled && !string.IsNullOrWhiteSpace(i.FilePath))?.FilePath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return OperationResult.Fail($"Bootloader image not found: {path}");
            }
            romData = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            label = path;
            note = $"MD5 {ChecksumUtils.ComputeMd5Hex(romData)}";
            _log.Info("HPPrime", $"Flashing 1 MiB boot slot from {label} ({note})...");
        }

        bool found = await Task.Run(() =>
        {
            var opened = OpenBxcBoot0Client(device);
            if (opened is null) return false;
            using var lease = opened.Value.Lease;
            opened.Value.Client.Flash1MiBSlot(romData, spec.RebootAfterFlash, progress, ct);
            return true;
        }, ct).ConfigureAwait(false);

        if (!found)
        {
            return OperationResult.Fail("HP Prime recovery device is no longer connected.");
        }

        string msg = spec.RestoreStockFromSource
            ? $"Restored stock HP Prime OS ({note})."
            : $"Flashed Bootloader to 1 MiB boot slot ({note}).";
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
            throw new NotSupportedException("File browsing requires HP Prime Rev.C in Bootloader mode.");
        }
        var usbDev = FindStage2Device(device)
            ?? throw new IOException("HP Prime Bootloader device is no longer connected.");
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
        if (device.Mode is DeviceConnectionMode.FlintHidOs or DeviceConnectionMode.FlintHidBootloader)
        {
            var hidDev = FindAnyHidDevice(device);
            if (hidDev is null) return OperationResult.Fail("FlintOS HID device is no longer connected.");
            return await _fhid.SendPowerCommandAsync(hidDev, FhidCmd.Reboot, "Reboot command sent.", ct).ConfigureAwait(false);
        }

        if (device.Mode is DeviceConnectionMode.PrimeStage2Loader or DeviceConnectionMode.PrimeStage3Os)
        {
            var usbDev = FindFls2Device(device);
            if (usbDev is null) return OperationResult.Fail("HP Prime device is no longer connected.");
            await Task.Run(() =>
            {
                using var stream = _usbBulk.Open(usbDev, detachKernelDriver: false);
                new PrimeFls2Client(stream).Reboot();
            }, ct).ConfigureAwait(false);
            _log.Info("HPPrime", "Sent REBOOT command.");
            return OperationResult.Ok(
                device.Mode == DeviceConnectionMode.PrimeStage3Os
                    ? "Sent REBOOT command to HP Prime FlintOS."
                    : "Sent REBOOT command to HP Prime Bootloader.");
        }

        if (device.Mode == DeviceConnectionMode.PrimeRecoveryMsc)
        {
            bool found = await Task.Run(() =>
            {
                var opened = OpenBxcBoot0Client(device);
                if (opened is null) return false;
                using var lease = opened.Value.Lease;
                opened.Value.Client.Reboot();
                return true;
            }, ct).ConfigureAwait(false);
            if (!found) return OperationResult.Fail("HP Prime recovery device is no longer connected.");
            _log.Info("HPPrime", "Sent BXCBOOT0 REBOOT command (0x0000BEC1).");
            return OperationResult.Ok("Sent REBOOT command to HP Prime recovery mode.");
        }

        return OperationResult.Fail("Remote reboot command is not implemented for HP Prime stock HID mode.");
    }

    public async Task<OperationResult> RebootToBootloaderAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (device.Mode is DeviceConnectionMode.FlintHidOs or DeviceConnectionMode.FlintHidBootloader)
        {
            return await RebootToHidBootloaderAsync(device, ct).ConfigureAwait(false);
        }

        if (device.Mode == DeviceConnectionMode.PrimeStage2Loader)
        {
            return OperationResult.Ok("Bootloader is already active.");
        }
        if (device.Mode != DeviceConnectionMode.PrimeStage3Os)
        {
            return OperationResult.Fail("Reboot to Bootloader requires HP Prime Rev.C in FlintOS mode.");
        }

        using var stream = await EnsureStage2StreamAsync(device, null, ct).ConfigureAwait(false);
        return OperationResult.Ok("HP Prime Rev.C entered Bootloader.");
    }

    public async Task<OperationResult> FormatFatAsync(
        DeviceDescriptor device,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (device.Mode is not (DeviceConnectionMode.PrimeStage2Loader or DeviceConnectionMode.PrimeStage3Os))
        {
            return OperationResult.Fail("Format FAT16 requires HP Prime Rev.C in Bootloader or FlintOS mode.");
        }

        using var stream = await EnsureStage2StreamAsync(device, progress, ct).ConfigureAwait(false);
        var cli = new PrimeFls2Client(stream);
        var info = await Task.Run(() => cli.GetInfo(), ct).ConfigureAwait(false);
        if (!info.IsNandWritable)
        {
            return OperationResult.Fail("Bootloader NAND is read-only; flash an RW PRIME_OS.ROM first.");
        }

        progress?.Report(new FlashOperationProgress("Format FAT16", 20, 100, 0, 0, 0, null, "Formatting FAT16 volume..."));
        _log.Info("HPPrime", "Formatting HP Prime FAT16 volume...");
        uint sectors = await Task.Run(() => cli.FormatFat(timeoutMs: 60000), ct).ConfigureAwait(false);
        double mib = (sectors * 512.0) / (1024.0 * 1024.0);
        string msg = $"FAT16 formatted OK: {sectors} sectors ({mib:F1} MiB).";
        _log.Info("HPPrime", msg);
        progress?.Report(new FlashOperationProgress("Format FAT16", 100, 100, 0, 0, 0, null, msg));
        return OperationResult.Ok(msg);
    }

    public async Task<OperationResult> RunNandSelfTestAsync(
        DeviceDescriptor device,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (device.Mode is not (DeviceConnectionMode.PrimeStage2Loader or DeviceConnectionMode.PrimeStage3Os))
        {
            return OperationResult.Fail("NAND self-test requires HP Prime Rev.C in Bootloader or FlintOS mode.");
        }

        using var stream = await EnsureStage2StreamAsync(device, progress, ct).ConfigureAwait(false);
        var cli = new PrimeFls2Client(stream);
        progress?.Report(new FlashOperationProgress("NAND Self-Test", 50, 100, 0, 0, 0, null, "Running tail-block ECC self-test..."));
        var diag = await Task.Run(() => cli.RunNandSelfTest(timeoutMs: 15000), ct).ConfigureAwait(false);

        string summary = diag.Passed
            ? $"NAND self-test PASS (LockMode={diag.LockMode}, NAND_ST=0x{diag.NandStatus:X2})"
            : $"NAND self-test FAIL at step 0x{diag.Step:X} (LockMode={diag.LockMode}, NAND_ST=0x{diag.NandStatus:X2})";
        string detail =
            $"Status     : {(diag.Passed ? "PASS" : "FAIL")} (st={diag.Status}, step=0x{diag.Step:X}, resp_step=0x{diag.RespStep:X}, LockMode={diag.LockMode})\n" +
            $"NFSTAT     : 0x{diag.NfStat:X8}  NAND_ST=0x{diag.NandStatus:X2}  ECCERR0=0x{diag.EccErr0:X8}\n" +
            $"Lock       : NFSBLK=0x{diag.NfSblk:X8}  NFEBLK=0x{diag.NfEblk:X8}  NFCONT=0x{diag.NfCont:X8}  GPLDAT=0x{diag.GplDat:X8}\n" +
            $"Config     : NFCONF=0x{diag.NfConf:X8}  BootNFCONT=0x{diag.BootNfCont:X8}  BootNFCONF=0x{diag.BootNfConf:X8}";

        progress?.Report(new FlashOperationProgress("NAND Self-Test", 100, 100, 0, 0, 0, null, summary));
        if (diag.Passed) _log.Info("HPPrime", summary);
        else _log.Error("HPPrime", summary);
        return diag.Passed ? OperationResult.Ok(summary, detail) : OperationResult.Fail(summary, detail);
    }

    public async Task<OperationResult> ProbeDiagnosticsAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (device.Mode is DeviceConnectionMode.PrimeStage2Loader or DeviceConnectionMode.PrimeStage3Os)
        {
            var usbDev = FindFls2Device(device);
            if (usbDev is null) return OperationResult.Fail("HP Prime device is no longer connected.");
            var info = await Task.Run(() =>
            {
                using var stream = _usbBulk.Open(usbDev, detachKernelDriver: false);
                var cli = new PrimeFls2Client(stream);
                _ = cli.Ping();
                return cli.GetInfo();
            }, ct).ConfigureAwait(false);

            string modeName = (device.Mode == DeviceConnectionMode.PrimeStage3Os || info.IsStage3Os)
                ? "FlintOS"
                : "Bootloader";
            string rw = info.IsNandWritable ? "RW" : "RO";
            string summary = $"{modeName} | FLS2 {info.VersionText} | {(info.IsHighSpeed ? "HS" : "FS")} | {info.ArmMhz}/{info.HclkMhz}/{info.PclkMhz} MHz | BAT {info.BatteryMv} mV";
            string detail =
                $"RAM map  : OS 0x{info.DramBase:X8}..0x{info.DramLimit - 1:X8}, Loader @ 0x{info.LoaderBase:X8}\n" +
                $"NAND BFX : {(info.IsNandOk ? "OK" : "ERR")} ({info.NandVirtBytes / (1024 * 1024)} MiB virtual, {rw})\n" +
                $"FAT16    : {(info.IsFatMounted ? $"Mounted ({rw})" : "Not mounted")} ({info.FatSectors} sectors)\n" +
                $"Files    : FLINTOS.ROM={info.FlintOsSize} B  STOCK_OS.ROM={info.StockOsSize} B" +
                (info.LastLoadSize > 0 ? $"\nLast RAM : 0x{info.LastLoadAddr:X8} size={info.LastLoadSize} B crc32=0x{info.LastLoadCrc32:X8}" : string.Empty);

            _log.Info("HPPrime", summary);
            return OperationResult.Ok(summary, detail);
        }

        if (device.Mode is DeviceConnectionMode.FlintHidOs or DeviceConnectionMode.FlintHidBootloader)
        {
            var fhidInfo = await QueryFlintInfoAsync(device, ct).ConfigureAwait(false);
            if (fhidInfo is null) return OperationResult.Fail("Failed to query FHID device info.");
            string s = $"FHID v{fhidInfo.ProtocolVersion >> 8}.{fhidInfo.ProtocolVersion & 0xFF} | {fhidInfo.PlatformName} ({fhidInfo.Stage}) | {fhidInfo.FirmwareVersion}";
            string d = $"CPU: {fhidInfo.CpuHz / 1_000_000} MHz | HCLK: {fhidInfo.HclkHz / 1_000_000} MHz | Batt: {fhidInfo.BatteryMv} mV\n" +
                       $"RAM: {fhidInfo.HeapFreeBytes / 1024} / {fhidInfo.HeapTotalBytes / 1024} KiB free | Storage: {fhidInfo.StorageFreeKb} / {fhidInfo.StorageTotalKb} KiB free\n" +
                       $"NAND: {fhidInfo.NandVirtualBytes / (1024 * 1024)} MiB ({(fhidInfo.IsNandWritable ? "RW" : "RO")}) | FLINTOS.ROM: {fhidInfo.FlintOsRomSize} B | STOCK_OS.ROM: {fhidInfo.StockRomSize} B";
            _log.Info("HPPrime", s);
            return OperationResult.Ok(s, d);
        }
        if (device.Mode == DeviceConnectionMode.PrimeRecoveryMsc)
        {
            if (device.Id.StartsWith("hpprime-rec-block:", StringComparison.Ordinal))
            {
                string summaryRec = $"HP Prime G1 Recovery Mass Storage (03F0:0441) at {device.TransportPath}";
                string detailRec =
                    "Stock BXCBOOT0 Recovery Mode ('HP Prime update') exposes a virtual SCSI disk with an empty 8 MiB FAT16 partition ('HP CALC DEV').\n" +
                    "Raw NAND readout is not supported over standard SCSI READ(10); press Reset on the back to return to Normal HID (03F0:1541) for logical backup and GetInfos.";
                _log.Info("HPPrime", summaryRec);
                return OperationResult.Ok(summaryRec, detailRec);
            }

            var p = await Task.Run(() =>
            {
                var opened = OpenBxcBoot0Client(device);
                if (opened is null) return null;
                using var lease = opened.Value.Lease;
                return opened.Value.Client.Probe(ct);
            }, ct).ConfigureAwait(false);
            if (p is null) return OperationResult.Fail("HP Prime recovery device is no longer connected.");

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

        string namePart = string.IsNullOrEmpty(parsed.CalculatorName) ? string.Empty : $" | Name={parsed.CalculatorName}";
        string hidSummary = $"CheckReady={Convert.ToHexString(ready)}{namePart} | GetInfos={parsed.RawLength} B";
        string hidDetail = parsed.ExtractedStrings.Count > 0
            ? $"Strings: {string.Join(" | ", parsed.ExtractedStrings)}\n\n{parsed.HexPreview}"
            : parsed.HexPreview;

        _log.Info("HPPrime", hidSummary);
        return OperationResult.Ok(hidSummary, hidDetail);
    }

    private async Task<IUsbBulkStream> EnsureStage2StreamAsync(
        DeviceDescriptor device,
        IProgress<FlashOperationProgress>? progress,
        CancellationToken ct)
    {
        if (device.Mode == DeviceConnectionMode.PrimeStage2Loader)
        {
            var s2 = FindStage2Device(device)
                ?? throw new IOException("HP Prime Bootloader device is no longer connected.");
            return _usbBulk.Open(s2, detachKernelDriver: false);
        }

        var existing = EnumerateStage2().FirstOrDefault();
        if (existing is not null)
        {
            return _usbBulk.Open(existing, detachKernelDriver: false);
        }

        var osDev = FindStage3Device(device)
            ?? throw new IOException("HP Prime FlintOS device is no longer connected.");
        progress?.Report(new FlashOperationProgress(
            "Enter Bootloader",
            0,
            100,
            0,
            0,
            0,
            null,
            "Rebooting FlintOS into Bootloader..."));
        _log.Info("HPPrime", "Rebooting running FlintOS into Bootloader...");

        await Task.Run(() =>
        {
            using var osStream = _usbBulk.Open(osDev, detachKernelDriver: false);
            new PrimeFls2Client(osStream).RebootToBootloader();
        }, ct).ConfigureAwait(false);

        await Task.Delay(400, ct).ConfigureAwait(false);
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var s2 = EnumerateStage2().FirstOrDefault();
            if (s2 is not null)
            {
                IUsbBulkStream? stream = null;
                try
                {
                    stream = _usbBulk.Open(s2, detachKernelDriver: false);
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    var cli = new PrimeFls2Client(stream);
                    _ = await Task.Run(() => cli.Ping(timeoutMs: 2000), ct).ConfigureAwait(false);
                    return stream;
                }
                catch (UnauthorizedAccessException)
                {
                    stream?.Dispose();
                }
                catch (IOException)
                {
                    stream?.Dispose();
                }
            }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }

        throw new TimeoutException("Timed out waiting for HP Prime Bootloader (CAFE:4003 FF/F1/01).");
    }

    private IReadOnlyList<UsbBulkDeviceDescriptor> EnumerateStage2() =>
        _usbBulk.Enumerate(
            PrimeFls2Client.Stage2Vid,
            PrimeFls2Client.Stage2Pid,
            (PrimeFls2Client.Stage2Class, PrimeFls2Client.Stage2SubClass, PrimeFls2Client.Stage2Proto));

    private IReadOnlyList<UsbBulkDeviceDescriptor> EnumerateStage3() =>
        _usbBulk.Enumerate(
            PrimeFls2Client.Stage2Vid,
            PrimeFls2Client.Stage2Pid,
            (PrimeFls2Client.Stage3Class, PrimeFls2Client.Stage3SubClass, PrimeFls2Client.Stage3Proto));

    private UsbBulkDeviceDescriptor? FindStage2Device(DeviceDescriptor device) =>
        EnumerateStage2().FirstOrDefault(d => string.Equals(d.DeviceNodePath, device.TransportPath, StringComparison.Ordinal));

    private UsbBulkDeviceDescriptor? FindStage3Device(DeviceDescriptor device) =>
        EnumerateStage3().FirstOrDefault(d => string.Equals(d.DeviceNodePath, device.TransportPath, StringComparison.Ordinal));

    private UsbBulkDeviceDescriptor? FindFls2Device(DeviceDescriptor device) =>
        device.Mode == DeviceConnectionMode.PrimeStage3Os
            ? FindStage3Device(device)
            : FindStage2Device(device);

    private (PrimeBxcBoot0Client Client, IDisposable Lease)? OpenBxcBoot0Client(DeviceDescriptor device)
    {
        if (device.Id.StartsWith("hpprime-rec-sptd:", StringComparison.Ordinal))
        {
            var sptd = new WindowsScsiPassThroughTransport(device.TransportPath);
            return (new PrimeBxcBoot0Client(sptd), sptd);
        }
        var usbDev = FindRecoveryDevice(device);
        if (usbDev is null) return null;
        var stream = _usbBulk.Open(usbDev, detachKernelDriver: true);
        return (new PrimeBxcBoot0Client(stream), stream);
    }

    private UsbBulkDeviceDescriptor? FindRecoveryDevice(DeviceDescriptor device) =>
        _usbBulk.Enumerate(
            PrimeBxcBoot0Client.RecoveryVid,
            PrimeBxcBoot0Client.RecoveryPid,
            (PrimeBxcBoot0Client.MscClass, PrimeBxcBoot0Client.MscSubClass, PrimeBxcBoot0Client.MscProtocol))
            .FirstOrDefault(d => string.Equals(d.DeviceNodePath, device.TransportPath, StringComparison.Ordinal));

    private static void WriteBackupZip(string zipPath, DeviceDescriptor device, PrimeBackupResult backup)
    {
        using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var indexEntries = new List<object>();

        for (int i = 0; i < backup.Files.Count; i++)
        {
            var file = backup.Files[i];
            string safeBase = SanitizeArchiveFileName(file.FileName, i);
            string uniqueName = MakeUniqueFileName(safeBase, usedNames);

            string contentEntryPath = $"files/{uniqueName}";
            var contentEntry = zip.CreateEntry(contentEntryPath, CompressionLevel.Optimal);
            using (var es = contentEntry.Open())
            {
                es.Write(file.Content, 0, file.Content.Length);
            }

            string rawEntryPath = $"raw/{i:D3}_{uniqueName}.pkt";
            var rawEntry = zip.CreateEntry(rawEntryPath, CompressionLevel.Optimal);
            using (var rs = rawEntry.Open())
            {
                rs.Write(file.RawPacket, 0, file.RawPacket.Length);
            }

            indexEntries.Add(new
            {
                index = i,
                fileType = $"0x{file.FileType:X2}",
                fileName = file.FileName,
                archiveFile = contentEntryPath,
                rawPacketFile = rawEntryPath,
                contentBytes = file.Content.Length,
                rawPacketBytes = file.RawPacket.Length,
                embeddedCrc16 = $"0x{file.EmbeddedCrc16:X4}",
                computedCrc16 = $"0x{file.ComputedCrc16:X4}",
                crcVerified = file.CrcVerified,
            });
        }

        var indexObj = new
        {
            schemaVersion = 1,
            deviceVidPid = device.VidPid,
            createdUtc = DateTimeOffset.UtcNow,
            receivedEndMarker = backup.ReceivedEndMarker,
            allCrcsVerified = backup.AllCrcsVerified,
            fileCount = backup.Files.Count,
            files = indexEntries,
        };

        var idxEntry = zip.CreateEntry("backup-index.json", CompressionLevel.Optimal);
        using var idxStream = idxEntry.Open();
        JsonSerializer.Serialize(idxStream, indexObj, JsonOptions);
    }

    private static string SanitizeArchiveFileName(string name, int index)
    {
        string replaced = name.Replace('\\', '_').Replace('/', '_').Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var chars = replaced.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray();
        string cleaned = new string(chars).Trim().Trim('.');
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned is "." or "..")
        {
            return $"file_{index:D3}.bin";
        }
        return cleaned;
    }

    private static string MakeUniqueFileName(string baseName, HashSet<string> used)
    {
        if (used.Add(baseName))
        {
            return baseName;
        }

        string stem = Path.GetFileNameWithoutExtension(baseName);
        string ext = Path.GetExtension(baseName);
        for (int n = 1; ; n++)
        {
            string candidate = $"{stem}_{n}{ext}";
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private async Task<HidDeviceDescriptor?> EnsureStage2HidAsync(DeviceDescriptor device, CancellationToken ct)
    {
        if (device.Mode == DeviceConnectionMode.FlintHidBootloader)
        {
            return FindAnyHidDevice(device);
        }

        var existingBl = _hid.Enumerate(FlintHidProtocol.VendorId, FlintHidProtocol.PidPrimeBootloader).FirstOrDefault();
        if (existingBl is not null)
        {
            return existingBl;
        }

        var osDev = FindAnyHidDevice(device);
        if (osDev is not null)
        {
            _log.Info("HPPrime", "Rebooting FlintOS into Stage-2 Bootloader HID (CAFE:4005)...");
            await _fhid.SendPowerCommandAsync(osDev, FhidCmd.RebootBootloader, "Reboot to bootloader sent.", ct).ConfigureAwait(false);
        }

        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        await Task.Delay(400, ct).ConfigureAwait(false);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var candidate = _hid.Enumerate(FlintHidProtocol.VendorId, FlintHidProtocol.PidPrimeBootloader).FirstOrDefault();
            if (candidate is not null)
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
                try
                {
                    var ping = await _fhid.PingAsync(candidate, ct).ConfigureAwait(false);
                    if (ping.Status == FhidStatus.Ok && ping.Stage == FlintStage.Bootloader)
                    {
                        return candidate;
                    }
                }
                catch
                {
                    // Retry until device finishes enumerating.
                }
            }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        return null;
    }

    private HidDeviceDescriptor? FindAnyHidDevice(DeviceDescriptor device) =>
        _hid.Enumerate(device.VendorId)
            .FirstOrDefault(h => string.Equals(h.DevicePath, device.TransportPath, StringComparison.Ordinal));

    private HidDeviceDescriptor? FindHidDevice(DeviceDescriptor device) =>
        _hid.Enumerate(PrimeHidProtocol.VendorIdHp)
            .FirstOrDefault(h => string.Equals(h.DevicePath, device.TransportPath, StringComparison.Ordinal));
}
