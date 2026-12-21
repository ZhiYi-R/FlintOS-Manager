using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Core.Services;
using FlintOS.Manager.Devices.Protocols;
using FlintOS.Manager.Devices.Transport;

namespace FlintOS.Manager.Devices.Hp39gii;

public sealed class Hp39giiBackend : ICalculatorBackend
{
    private readonly IHidTransport _hid;
    private readonly IBlockEdbTransportFactory _edbFactory;
    private readonly IBackupArchiveService _archives;
    private readonly IOperationLogService _log;
    private readonly Stmp3770Sbloader _sbloader;
    private readonly FlintHidProtocol _fhid;

    public CalculatorModel Model => CalculatorModel.Hp39gii;
    public string DisplayName => "HP 39GII";
    public FlashGeometry DefaultGeometry => Hp39giiFlashLayout.DefaultGeometry;

    public Hp39giiBackend(
        IHidTransport hid,
        IBlockEdbTransportFactory edbFactory,
        IBackupArchiveService archives,
        IOperationLogService log)
    {
        _hid = hid;
        _edbFactory = edbFactory;
        _archives = archives;
        _log = log;
        _sbloader = new Stmp3770Sbloader(hid);
        _fhid = new FlintHidProtocol(hid);
    }

    public bool Supports(DeviceDescriptor device) => device.Model == CalculatorModel.Hp39gii;

    public async Task<IReadOnlyList<DeviceDescriptor>> DiscoverAsync(CancellationToken ct = default)
    {
        var devices = new List<DeviceDescriptor>();

        foreach (var h in _hid.Enumerate(FlintHidProtocol.VendorId, FlintHidProtocol.PidHp39giiComposite))
        {
            FlintStage stage = FlintStage.Os;
            try
            {
                var ping = await _fhid.PingAsync(h, ct).ConfigureAwait(false);
                if (ping.Status == FhidStatus.Ok)
                {
                    stage = ping.Stage;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Default to OS stage so enumeration remains resilient.
            }

            if (stage == FlintStage.Bootloader)
            {
                devices.Add(new DeviceDescriptor(
                    Id: $"hp39gii-fhid-bl:{h.DevicePath}",
                    Model: CalculatorModel.Hp39gii,
                    Mode: DeviceConnectionMode.FlintHidBootloader,
                    DisplayName: "HP 39GII (Bootloader HID)",
                    VendorId: h.VendorId,
                    ProductId: h.ProductId,
                    TransportPath: h.DevicePath,
                    MountPoint: null,
                    SerialNumber: string.IsNullOrWhiteSpace(h.SerialNumber) ? null : h.SerialNumber,
                    Capabilities: DeviceCapabilities.FlintInfo |
                                  DeviceCapabilities.Reboot |
                                  DeviceCapabilities.PowerOff |
                                  DeviceCapabilities.DiagnosticProbe,
                    Notes: "HP 39GII composite USB HID (CAFE:4007) in OSLoader bootloader mode."));
            }
            else
            {
                devices.Add(new DeviceDescriptor(
                    Id: $"hp39gii-fhid-os:{h.DevicePath}",
                    Model: CalculatorModel.Hp39gii,
                    Mode: DeviceConnectionMode.FlintHidOs,
                    DisplayName: "HP 39GII (FlintOS HID)",
                    VendorId: h.VendorId,
                    ProductId: h.ProductId,
                    TransportPath: h.DevicePath,
                    MountPoint: null,
                    SerialNumber: string.IsNullOrWhiteSpace(h.SerialNumber) ? null : h.SerialNumber,
                    Capabilities: DeviceCapabilities.FlintInfo |
                                  DeviceCapabilities.RemoteCalc |
                                  DeviceCapabilities.Reboot |
                                  DeviceCapabilities.RebootBootloader |
                                  DeviceCapabilities.PowerOff |
                                  DeviceCapabilities.DiagnosticProbe,
                    Notes: "HP 39GII composite USB HID (CAFE:4007). Supports live telemetry and foreground remote calc."));
            }
        }

        foreach (var h in _hid.Enumerate(Hp39giiFlashLayout.BootRomVid, Hp39giiFlashLayout.BootRomPid))
        {
            devices.Add(new DeviceDescriptor(
                Id: $"hp39gii-rom:{h.DevicePath}",
                Model: CalculatorModel.Hp39gii,
                Mode: DeviceConnectionMode.BootRomHid,
                DisplayName: "HP 39GII (BootROM)",
                VendorId: h.VendorId,
                ProductId: h.ProductId,
                TransportPath: h.DevicePath,
                MountPoint: null,
                SerialNumber: string.IsNullOrWhiteSpace(h.SerialNumber) ? null : h.SerialNumber,
                Capabilities: DeviceCapabilities.BootRamLoader |
                              DeviceCapabilities.BackupRawFlash |
                              DeviceCapabilities.FlashFlintOs |
                              DeviceCapabilities.DiagnosticProbe,
                Notes: "STMP3770 USB HID recovery mode (ON+C). Can RAM-boot OSLoader.sb for lossless backup or flashing."));
        }

        if (OperatingSystem.IsLinux())
        {
            var blocks = await BlockDeviceHelper.EnumerateLinuxAsync(ct).ConfigureAwait(false);
            foreach (var b in blocks)
            {
                if (BlockDeviceHelper.IsEdbVirtualDisk(b))
                {
                    devices.Add(new DeviceDescriptor(
                        Id: $"hp39gii-edb:{b.KernelName}",
                        Model: CalculatorModel.Hp39gii,
                        Mode: DeviceConnectionMode.EdbLoader,
                        DisplayName: "HP 39GII (EDB Loader)",
                        VendorId: Hp39giiFlashLayout.FlintUsbVid,
                        ProductId: Hp39giiFlashLayout.FlintUsbPid,
                        TransportPath: b.KernelName,
                        MountPoint: b.MountPoint,
                        SerialNumber: null,
                        Capabilities: DeviceCapabilities.BackupRawFlash |
                                      DeviceCapabilities.RestoreRawFlash |
                                      DeviceCapabilities.FlashFlintOs |
                                      DeviceCapabilities.SwitchToMsc |
                                      DeviceCapabilities.Reboot |
                                      DeviceCapabilities.DiagnosticProbe,
                        Notes: "FlintOS/ExistOS OSLoader EDB interface (cmd_port/dat_port)."));
                }
                else if (BlockDeviceHelper.IsUserDataMscDisk(b))
                {
                    devices.Add(new DeviceDescriptor(
                        Id: $"hp39gii-msc:{b.KernelName}",
                        Model: CalculatorModel.Hp39gii,
                        Mode: DeviceConnectionMode.MassStorage,
                        DisplayName: "HP 39GII (MSC Data)",
                        VendorId: Hp39giiFlashLayout.FlintUsbVid,
                        ProductId: Hp39giiFlashLayout.FlintUsbPid,
                        TransportPath: b.KernelName,
                        MountPoint: b.MountPoint,
                        SerialNumber: null,
                        Capabilities: DeviceCapabilities.ManageFiles,
                        Notes: "FlintOS user FatFs volume exposed over USB Mass Storage."));
                }
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            foreach (var b in WindowsVolumeHelper.EnumerateWindowsRemovableVolumes())
            {
                AddVolumeDevice(devices, b);
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            var blocks = await BlockDeviceHelper.EnumerateMacOsAsync(ct).ConfigureAwait(false);
            foreach (var b in blocks)
            {
                AddVolumeDevice(devices, b);
            }
        }

        return devices;
    }

    private static void AddVolumeDevice(List<DeviceDescriptor> devices, BlockDeviceInfo b)
    {
        if (BlockDeviceHelper.IsEdbVirtualDisk(b))
        {
            devices.Add(new DeviceDescriptor(
                Id: $"hp39gii-edb:{b.KernelName}",
                Model: CalculatorModel.Hp39gii,
                Mode: DeviceConnectionMode.EdbLoader,
                DisplayName: "HP 39GII (EDB Loader)",
                VendorId: Hp39giiFlashLayout.FlintUsbVid,
                ProductId: Hp39giiFlashLayout.FlintUsbPid,
                TransportPath: b.KernelName,
                MountPoint: b.MountPoint,
                SerialNumber: null,
                Capabilities: DeviceCapabilities.BackupRawFlash |
                              DeviceCapabilities.RestoreRawFlash |
                              DeviceCapabilities.FlashFlintOs |
                              DeviceCapabilities.SwitchToMsc |
                              DeviceCapabilities.Reboot |
                              DeviceCapabilities.DiagnosticProbe,
                Notes: "FlintOS/ExistOS OSLoader EDB interface (cmd_port/dat_port)."));
        }
        else if (BlockDeviceHelper.IsUserDataMscDisk(b))
        {
            devices.Add(new DeviceDescriptor(
                Id: $"hp39gii-msc:{b.KernelName}",
                Model: CalculatorModel.Hp39gii,
                Mode: DeviceConnectionMode.MassStorage,
                DisplayName: "HP 39GII (MSC Data)",
                VendorId: Hp39giiFlashLayout.FlintUsbVid,
                ProductId: Hp39giiFlashLayout.FlintUsbPid,
                TransportPath: b.KernelName,
                MountPoint: b.MountPoint,
                SerialNumber: null,
                Capabilities: DeviceCapabilities.ManageFiles,
                Notes: "FlintOS user FatFs volume exposed over USB Mass Storage."));
        }
    }

    public async Task<FlashGeometry> QueryGeometryAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (device.Mode != DeviceConnectionMode.EdbLoader)
        {
            return DefaultGeometry;
        }

        await using var transport = await _edbFactory.OpenAsync(device.TransportPath, device.MountPoint, ct).ConfigureAwait(false);
        var client = new EdbProtocolClient(transport);
        if (!await client.PingAsync(3, ct).ConfigureAwait(false))
        {
            return DefaultGeometry;
        }
        var (geom, _) = await client.GetFlashInfoAsync(ct).ConfigureAwait(false);
        return geom;
    }

    public async Task<OperationResult> BootRamLoaderAsync(
        DeviceDescriptor device,
        string loaderPath,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (device.Mode != DeviceConnectionMode.BootRomHid)
        {
            return OperationResult.Fail("Device is not in STMP3770 BootROM HID mode (066F:3770).");
        }
        if (!File.Exists(loaderPath))
        {
            return OperationResult.Fail($"OSLoader image not found: {loaderPath}");
        }

        var hidDev = _hid.Enumerate(Hp39giiFlashLayout.BootRomVid, Hp39giiFlashLayout.BootRomPid)
            .FirstOrDefault(d => string.Equals(d.DevicePath, device.TransportPath, StringComparison.Ordinal));
        if (hidDev is null)
        {
            return OperationResult.Fail("BootROM HID device is no longer connected.");
        }

        byte[] data = await File.ReadAllBytesAsync(loaderPath, ct).ConfigureAwait(false);
        _log.Info("HP39GII", $"Sending {Path.GetFileName(loaderPath)} ({data.Length} B) to STMP3770 RAM...");
        var result = await _sbloader.DownloadAsync(hidDev, data, progress: progress, ct: ct).ConfigureAwait(false);
        if (result.Success)
        {
            _log.Info("HP39GII", result.Message);
        }
        else
        {
            _log.Error("HP39GII", result.Message);
        }
        return result;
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
        DeviceDescriptor edbDevice = device;
        if (device.Mode == DeviceConnectionMode.BootRomHid)
        {
            if (string.IsNullOrWhiteSpace(ramLoaderPath) || !File.Exists(ramLoaderPath))
            {
                return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(),
                    "Select a valid OSLoader.sb with READP/FLASHINFO support to RAM-boot first.");
            }

            var bootRes = await BootRamLoaderAsync(device, ramLoaderPath, progress, ct).ConfigureAwait(false);
            if (!bootRes.Success)
            {
                return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(), bootRes.Message);
            }

            progress?.Report(new FlashOperationProgress("Wait EDB", 0, 1, 0, 0, 0, null, "Waiting for OSLoader EDB USB enumeration..."));
            edbDevice = await WaitForEdbDeviceAsync(TimeSpan.FromSeconds(25), ct).ConfigureAwait(false)
                ?? throw new TimeoutException("Timed out waiting for HP 39GII EDB disk after RAM-booting OSLoader.sb.");
        }

        if (edbDevice.Mode != DeviceConnectionMode.EdbLoader)
        {
            return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(),
                "Connect HP 39GII in EDB Loader mode or BootROM mode (with OSLoader.sb).");
        }

        Directory.CreateDirectory(outputDirectory);
        await using var transport = await _edbFactory.OpenAsync(edbDevice.TransportPath, edbDevice.MountPoint, ct).ConfigureAwait(false);
        var client = new EdbProtocolClient(transport);
        if (!await client.PingAsync(5, ct).ConfigureAwait(false))
        {
            return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(), "EDB device did not respond to PING.");
        }

        var (geometry, hasFlashInfo) = await client.GetFlashInfoAsync(ct).ConfigureAwait(false);
        if (!hasFlashInfo)
        {
            _log.Warn("HP39GII", "OSLoader did not respond to FLASHINFO; assuming default 128 MiB geometry (1024x64x2048).");
        }

        uint sBlock = startBlock ?? 0;
        uint bCount = blockCount ?? (geometry.Blocks - sBlock);
        string stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
        string fileName = $"hp39gii-nand-b{sBlock}-{sBlock + bCount - 1}-{stamp}.bin";
        string imagePath = Path.Combine(outputDirectory, fileName);

        _log.Info("HP39GII", $"Starting NAND backup blocks {sBlock}..{sBlock + bCount - 1} -> {imagePath}");
        EdbBackupSummary summary;
        await using (var fs = new FileStream(imagePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
        {
            summary = await client.BackupFlashRangeAsync(fs, geometry, sBlock, bCount, progress, ct).ConfigureAwait(false);
        }

        progress?.Report(new FlashOperationProgress("Verify SHA-256", summary.BytesRead, summary.BytesRead, 0, 0, 0, null, "Computing SHA-256 digest..."));
        string sha256 = await ChecksumUtils.ComputeFileSha256HexAsync(imagePath, ct).ConfigureAwait(false);
        var manifest = new FlashBackupManifest(
            SchemaVersion: FlashBackupManifest.CurrentSchemaVersion,
            CalculatorModel: CalculatorModel.Hp39gii,
            BackupKind: BackupKind.RawNand,
            CreatedUtc: DateTimeOffset.UtcNow,
            SourceMode: edbDevice.Mode,
            ImageFileName: fileName,
            ImageSizeBytes: summary.BytesRead,
            Sha256: sha256,
            Geometry: geometry,
            StartBlock: sBlock,
            BlockCount: bCount,
            BadEccPages: summary.BadEccPages,
            Notes: summary.BadEccPages.Count == 0
                ? "Clean NAND dump with zero uncorrectable ECC pages."
                : $"{summary.BadEccPages.Count} page(s) reported uncorrectable ECC during read.");

        string manifestPath = await _archives.WriteManifestAsync(imagePath, manifest, ct).ConfigureAwait(false);
        _log.Info("HP39GII", $"Backup complete ({summary.BytesRead / (1024 * 1024.0):F2} MiB, SHA-256={sha256[..12]}..., bad ECC={summary.BadEccPages.Count}).");
        return new FlashBackupResult(true, imagePath, manifestPath, manifest, summary.BadEccPages,
            $"Backup saved to {fileName} ({summary.BadEccPages.Count} bad ECC page(s)).");
    }

    public async Task<OperationResult> RestoreRawFlashAsync(
        DeviceDescriptor device,
        FlashBackupArchiveEntry archive,
        bool allowProtectedBlocks,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (device.Mode != DeviceConnectionMode.EdbLoader)
        {
            return OperationResult.Fail("Connect HP 39GII in EDB Loader mode to restore raw NAND.");
        }

        var verify = await _archives.VerifyArchiveAsync(archive, ct).ConfigureAwait(false);
        if (!verify.IsValid)
        {
            return OperationResult.Fail($"Backup verification failed: {verify.Message}");
        }

        await using var transport = await _edbFactory.OpenAsync(device.TransportPath, device.MountPoint, ct).ConfigureAwait(false);
        var client = new EdbProtocolClient(transport);
        if (!await client.PingAsync(5, ct).ConfigureAwait(false))
        {
            return OperationResult.Fail("EDB device did not respond to PING.");
        }

        var (geometry, _) = await client.GetFlashInfoAsync(ct).ConfigureAwait(false);
        var compat = _archives.CheckRestoreCompatibility(archive, CalculatorModel.Hp39gii, geometry);
        if (!compat.IsValid)
        {
            return OperationResult.Fail(compat.Message);
        }

        uint startBlock = archive.Manifest.StartBlock;
        uint offsetBytes = 0;
        if (!allowProtectedBlocks && startBlock < 22)
        {
            uint skipBlocks = 22 - startBlock;
            if (skipBlocks >= archive.Manifest.BlockCount)
            {
                return OperationResult.Fail("Archive contains only protected NCB/boot blocks (0..21). Enable protected block override explicitly if intended.");
            }
            offsetBytes = skipBlocks * (uint)geometry.BlockSizeBytes;
            startBlock = 22;
            _log.Warn("HP39GII", $"Skipping protected blocks 0..21; restoring starting from block {startBlock}.");
        }

        await using var fs = new FileStream(archive.ImagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        if (offsetBytes > 0)
        {
            fs.Seek(offsetBytes, SeekOrigin.Begin);
        }

        await client.FlashImageAsync(
            fs,
            startBlock * geometry.PagesPerBlock,
            isBootImage: false,
            geometry.PagesPerBlock,
            label: "Restore NAND",
            progress: progress,
            ct: ct).ConfigureAwait(false);

        _log.Info("HP39GII", $"Restore completed starting at block {startBlock}.");
        return OperationResult.Ok($"Restored backup starting at block {startBlock}.");
    }

    public Task<FlashBackupResult> BackupLogicalAsync(
        DeviceDescriptor device,
        string outputDirectory,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default) =>
        Task.FromResult(new FlashBackupResult(false, "", "", null, Array.Empty<uint>(),
            "HP 39GII uses raw NAND backup or MSC file copy rather than HID logical archive backup."));

    public async Task<OperationResult> FlashFirmwareAsync(
        DeviceDescriptor device,
        FirmwarePackageSpec spec,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        var enabledImages = spec.Images.Where(i => i.Enabled && !string.IsNullOrWhiteSpace(i.FilePath)).ToArray();
        if (enabledImages.Length == 0)
        {
            return OperationResult.Fail("Select at least one firmware image to flash.");
        }

        foreach (var item in enabledImages)
        {
            if (!File.Exists(item.FilePath))
            {
                return OperationResult.Fail($"Firmware file not found: {item.FilePath}");
            }
        }

        DeviceDescriptor edbDevice = device;
        if (device.Mode == DeviceConnectionMode.BootRomHid)
        {
            if (!spec.BootLoaderToRamFirst)
            {
                return OperationResult.Fail("Device is in BootROM mode; enable 'RAM-boot OSLoader first' or switch to EDB mode.");
            }
            var loaderImg = enabledImages.FirstOrDefault(i => i.IsBootImage)
                ?? enabledImages.First();
            var bootRes = await BootRamLoaderAsync(device, loaderImg.FilePath, progress, ct).ConfigureAwait(false);
            if (!bootRes.Success)
            {
                return bootRes;
            }
            edbDevice = await WaitForEdbDeviceAsync(TimeSpan.FromSeconds(25), ct).ConfigureAwait(false)
                ?? throw new TimeoutException("Timed out waiting for EDB Loader after RAM-boot.");
        }

        if (edbDevice.Mode != DeviceConnectionMode.EdbLoader)
        {
            return OperationResult.Fail("Connect HP 39GII in EDB Loader or BootROM mode to flash firmware.");
        }

        await using var transport = await _edbFactory.OpenAsync(edbDevice.TransportPath, edbDevice.MountPoint, ct).ConfigureAwait(false);
        var client = new EdbProtocolClient(transport);
        foreach (var img in enabledImages)
        {
            _log.Info("HP39GII", $"Flashing {img.Label} ({Path.GetFileName(img.FilePath)}) -> page {img.TargetPage} (bootImg={img.IsBootImage})");
            await using var fs = new FileStream(img.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            await client.FlashImageAsync(fs, img.TargetPage, img.IsBootImage, label: $"Flash {img.Label}", progress: progress, ct: ct).ConfigureAwait(false);
        }

        if (spec.RebootAfterFlash)
        {
            _log.Info("HP39GII", "Sending REBOOT command...");
            await client.RebootAsync(ct).ConfigureAwait(false);
        }

        _log.Info("HP39GII", "Flashing completed successfully.");
        return OperationResult.Ok($"Flashed {enabledImages.Length} image(s) successfully.");
    }

    public Task<PrimeBundleResult> BundleFirmwareAsync(
        FirmwarePackageSpec spec,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default) =>
        Task.FromResult(new PrimeBundleResult(false, "", "", Array.Empty<string>(), "Firmware bundling is only used for HP Prime G1."));

    public async Task<ICalculatorFileSystem> OpenFileSystemAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (device.Mode != DeviceConnectionMode.MassStorage)
        {
            throw new InvalidOperationException("Switch HP 39GII to USB MSC Data mode first.");
        }
        return await MountedDirectoryFileSystem.OpenBlockDeviceAsync(
            device.TransportPath,
            device.MountPoint,
            "HP 39GII Data",
            ct).ConfigureAwait(false);
    }

    public async Task<OperationResult> SwitchToMscAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (device.Mode != DeviceConnectionMode.EdbLoader)
        {
            return OperationResult.Fail("Switch to MSC requires EDB Loader mode.");
        }
        await using var transport = await _edbFactory.OpenAsync(device.TransportPath, device.MountPoint, ct).ConfigureAwait(false);
        var client = new EdbProtocolClient(transport);
        if (!await client.PingAsync(3, ct).ConfigureAwait(false))
        {
            return OperationResult.Fail("EDB device did not respond to PING.");
        }
        await client.SwitchToMscDataAsync(ct).ConfigureAwait(false);
        _log.Info("HP39GII", "Sent MSCDATA command; wait a moment and click Refresh.");
        return OperationResult.Ok("Sent MSCDATA command. Device will re-enumerate as USB Mass Storage.");
    }

    public async Task<OperationResult> RebootAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (device.Mode is DeviceConnectionMode.FlintHidOs or DeviceConnectionMode.FlintHidBootloader)
        {
            var hidDev = FindFhidDevice(device);
            if (hidDev is null)
            {
                return OperationResult.Fail("HP 39GII FHID device is no longer connected.");
            }
            return await _fhid.SendPowerCommandAsync(hidDev, FhidCmd.Reboot, "Sent FHID REBOOT to HP 39GII.", ct).ConfigureAwait(false);
        }
        if (device.Mode != DeviceConnectionMode.EdbLoader)
        {
            return OperationResult.Fail("Reboot command requires EDB Loader or FlintOS HID mode.");
        }
        await using var transport = await _edbFactory.OpenAsync(device.TransportPath, device.MountPoint, ct).ConfigureAwait(false);
        var client = new EdbProtocolClient(transport);
        await client.RebootAsync(ct).ConfigureAwait(false);
        _log.Info("HP39GII", "Sent REBOOT command.");
        return OperationResult.Ok("Sent REBOOT command to HP 39GII.");
    }

    public Task<OperationResult> FormatFatAsync(DeviceDescriptor device, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default) =>
        Task.FromResult(OperationResult.Fail("FAT16 format command is only supported on HP Prime Rev.C."));

    public Task<OperationResult> RunNandSelfTestAsync(DeviceDescriptor device, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default) =>
        Task.FromResult(OperationResult.Fail("NAND self-test command is only supported on HP Prime Rev.C."));

    public async Task<FlintDeviceInfo?> QueryFlintInfoAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (device.Mode is not (DeviceConnectionMode.FlintHidOs or DeviceConnectionMode.FlintHidBootloader))
        {
            return null;
        }
        var hidDev = FindFhidDevice(device);
        if (hidDev is null)
        {
            return null;
        }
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
                "Switch HP 39GII to FlintOS OS HID (CAFE:4007) to run remote calculations.");
        }
        var hidDev = FindFhidDevice(device);
        if (hidDev is null)
        {
            return new RemoteCalcResult(false, 255, false, string.Empty, string.Empty, 0,
                "HP 39GII FHID device is no longer connected.");
        }
        return await _fhid.EvaluateCalcAsync(hidDev, request, ct).ConfigureAwait(false);
    }

    public async Task<OperationResult> AbortRemoteCalcAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        var hidDev = FindFhidDevice(device);
        if (hidDev is null)
        {
            return OperationResult.Fail("HP 39GII FHID device is no longer connected.");
        }
        return await _fhid.AbortCalcAsync(hidDev, ct).ConfigureAwait(false);
    }

    public async Task<OperationResult> RebootToBootloaderAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (device.Mode == DeviceConnectionMode.FlintHidBootloader)
        {
            return OperationResult.Ok("Already in HP 39GII OSLoader HID mode.");
        }
        if (device.Mode != DeviceConnectionMode.FlintHidOs)
        {
            return OperationResult.Fail("Reboot to bootloader requires HP 39GII FlintOS HID mode.");
        }
        var hidDev = FindFhidDevice(device);
        if (hidDev is null)
        {
            return OperationResult.Fail("HP 39GII FHID device is no longer connected.");
        }
        return await _fhid.SendPowerCommandAsync(hidDev, FhidCmd.RebootBootloader,
            "Rebooting HP 39GII into OSLoader...", ct).ConfigureAwait(false);
    }

    public async Task<OperationResult> PowerOffAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (device.Mode is not (DeviceConnectionMode.FlintHidOs or DeviceConnectionMode.FlintHidBootloader))
        {
            return OperationResult.Fail("Power off requires HP 39GII FlintOS HID mode.");
        }
        var hidDev = FindFhidDevice(device);
        if (hidDev is null)
        {
            return OperationResult.Fail("HP 39GII FHID device is no longer connected.");
        }
        return await _fhid.SendPowerCommandAsync(hidDev, FhidCmd.PowerOff,
            "Power-off command sent to HP 39GII.", ct).ConfigureAwait(false);
    }

    public async Task<OperationResult> ProbeDiagnosticsAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (device.Mode is DeviceConnectionMode.FlintHidOs or DeviceConnectionMode.FlintHidBootloader)
        {
            var hidDev = FindFhidDevice(device);
            if (hidDev is null)
            {
                return OperationResult.Fail("HP 39GII FHID device is no longer connected.");
            }
            var info = await _fhid.GetInfoAsync(hidDev, ct).ConfigureAwait(false);
            string fhidSummary =
                $"FHID v{info.ProtocolVersion >> 8}.{info.ProtocolVersion & 0xFF} | {info.PlatformName} | {info.Stage} | " +
                $"FW {info.FirmwareVersion} | CPU {info.CpuHz / 1_000_000} MHz | Batt {info.BatteryMv} mV | " +
                $"Heap {info.HeapFreeBytes / 1024}/{info.HeapTotalBytes / 1024} KiB";
            _log.Info("HP39GII", fhidSummary);
            return OperationResult.Ok(fhidSummary);
        }
        if (device.Mode == DeviceConnectionMode.BootRomHid)
        {
            return OperationResult.Ok("HP 39GII detected in STMP3770 BootROM HID mode (066F:3770). Ready for OSLoader.sb RAM boot.");
        }
        if (device.Mode != DeviceConnectionMode.EdbLoader)
        {
            return OperationResult.Fail("Probe requires HP 39GII EDB Loader, FlintOS HID, or BootROM mode.");
        }

        await using var transport = await _edbFactory.OpenAsync(device.TransportPath, device.MountPoint, ct).ConfigureAwait(false);
        var client = new EdbProtocolClient(transport);
        bool pong = await client.PingAsync(3, ct).ConfigureAwait(false);
        if (!pong)
        {
            return OperationResult.Fail("PING failed (no PONG response).");
        }
        var (geom, hasInfo) = await client.GetFlashInfoAsync(ct).ConfigureAwait(false);
        string summary = hasInfo
            ? $"PING: PONG | FLASHINFO: {geom.Blocks} blocks × {geom.PagesPerBlock} pages × {geom.PageSizeBytes} B ({geom.TotalSizeBytes / (1024 * 1024)} MiB) | READP ready"
            : "PING: PONG | FLASHINFO: unsupported (legacy OSLoader detected; upgrade OSLoader.sb for NAND backup)";
        _log.Info("HP39GII", summary);
        return OperationResult.Ok(summary);
    }

    private HidDeviceDescriptor? FindFhidDevice(DeviceDescriptor device)
    {
        var matches = _hid.Enumerate(FlintHidProtocol.VendorId, FlintHidProtocol.PidHp39giiComposite);
        return matches.FirstOrDefault(d => string.Equals(d.DevicePath, device.TransportPath, StringComparison.Ordinal))
            ?? matches.FirstOrDefault();
    }

    private async Task<DeviceDescriptor?> WaitForEdbDeviceAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var list = await DiscoverAsync(ct).ConfigureAwait(false);
            var edb = list.FirstOrDefault(d => d.Mode == DeviceConnectionMode.EdbLoader);
            if (edb is not null)
            {
                return edb;
            }
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        return null;
    }
}
