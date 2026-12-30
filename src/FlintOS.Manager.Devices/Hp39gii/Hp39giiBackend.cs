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
    private readonly FlintHidClient _fhid2;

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
        _fhid2 = new FlintHidClient(hid);
    }

    public bool Supports(DeviceDescriptor device) => device.Model == CalculatorModel.Hp39gii;

    public async Task<IReadOnlyList<DeviceDescriptor>> DiscoverAsync(CancellationToken ct = default)
    {
        var devices = new List<DeviceDescriptor>();

        var v2Candidates = _hid.Enumerate(FlintHidClient.VendorId, FlintHidClient.Hp39Pid);
        var activeV2Paths = new HashSet<string>(v2Candidates.Select(h => h.DevicePath), StringComparer.Ordinal);
        FlintHidClient.PruneHelloCacheForModel(FlintModelId.Hp39gii, activeV2Paths);

        foreach (var h in v2Candidates)
        {
            FlintHidHello? hello = await _fhid2.TryHelloAsync(h, ct).ConfigureAwait(false);
            if (hello is null || hello.Value.Model != FlintModelId.Hp39gii ||
                hello.Value.Stage is not (FlintStage.Os or FlintStage.Bootloader))
            {
                continue;
            }
            var mode = hello.Value.Stage == FlintStage.Bootloader
                ? DeviceConnectionMode.FlintHidBootloader
                : DeviceConnectionMode.FlintHidOs;
            devices.Add(new DeviceDescriptor(
                Id: $"hp39gii-fhid2-{(mode == DeviceConnectionMode.FlintHidOs ? "os" : "bl")}:{h.DevicePath}",
                Model: CalculatorModel.Hp39gii,
                Mode: mode,
                DisplayName: mode == DeviceConnectionMode.FlintHidOs
                    ? "HP 39GII (FlintOS HID v2)"
                    : "HP 39GII (Bootloader HID v2)",
                VendorId: h.VendorId,
                ProductId: h.ProductId,
                TransportPath: h.DevicePath,
                MountPoint: null,
                SerialNumber: string.IsNullOrWhiteSpace(h.SerialNumber) ? null : h.SerialNumber,
                Capabilities: FlintHidClient.MapCaps(hello.Value) |
                              ((hello.Value.Caps & (FlintHidCaps.Ota | FlintHidCaps.LoaderImage)) != 0
                                  ? DeviceCapabilities.FlashFlintOs
                                  : DeviceCapabilities.None),
                Notes: "HP 39GII USB HID (CAFE:4008)."));
        }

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
                              DeviceCapabilities.DiagnosticProbe,
                Notes: "STMP3770 BootROM recovery mode (ON+C). RAM-boot OSLoader.sb, then refresh and select the maintenance loader."));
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
                        Capabilities: DeviceCapabilities.ManageFiles | DeviceCapabilities.WriteFiles,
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
                Capabilities: DeviceCapabilities.ManageFiles | DeviceCapabilities.WriteFiles,
                Notes: "FlintOS user FatFs volume exposed over USB Mass Storage."));
        }
    }

    public async Task<FlashGeometry> QueryGeometryAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (FlintHidClient.IsV2(device) && device.Mode == DeviceConnectionMode.FlintHidBootloader)
        {
            var v2HidDev = _fhid2.RequireDevice(device);
            return await _fhid2.UseAsync(v2HidDev, s =>
            {
                var disk = FlintHidClient.Disk(s, ct);
                return Hp39giiFlashLayout.CreateGeometry(disk.Blocks, disk.PagesPerBlock, disk.PageSize);
            }, ct).ConfigureAwait(false);
        }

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
        if (FlintHidClient.IsV2(device))
        {
            if (device.Mode != DeviceConnectionMode.FlintHidBootloader)
            {
                return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(),
                    "Switch HP 39GII to Bootloader maintenance mode, refresh, and select it before backing up raw NAND.");
            }
            Directory.CreateDirectory(outputDirectory);
            string v2PartialPath = "";
            string v2ImagePath = "";
            bool ownsPartial = false;
            bool ownsImage = false;
            try
            {
                var v2HidDev = _fhid2.RequireDevice(device);
                return await _fhid2.UseAsync(v2HidDev, s =>
                {
                    var hello = FlintHidClient.ReadHello(s, ct);
                    if (hello.Model != FlintModelId.Hp39gii || hello.Stage != FlintStage.Bootloader)
                        throw new IOException("Device is not in HP 39GII Bootloader mode.");
                    if ((hello.Caps & FlintHidCaps.NandRead) == 0)
                        throw new IOException("Bootloader does not support NAND read.");
                    var disk = FlintHidClient.Disk(s, ct);
                    if (disk.AddressKind != 0 || disk.PageSize != Hp39giiFlashLayout.PageSizeBytes ||
                        disk.PagesPerBlock != Hp39giiFlashLayout.PagesPerBlock ||
                        disk.Blocks < Hp39giiFlashLayout.DataBlock)
                        throw new IOException("Unsupported HP 39GII NAND geometry.");
                    var geometry = Hp39giiFlashLayout.CreateGeometry(disk.Blocks, disk.PagesPerBlock, disk.PageSize);
                    uint sBlock = startBlock ?? 0;
                    if (sBlock >= disk.Blocks) throw new IOException($"Start block {sBlock} exceeds NAND block count ({disk.Blocks}).");
                    uint bCount = blockCount ?? (disk.Blocks - sBlock);
                    if (bCount == 0 || (ulong)sBlock + bCount > disk.Blocks)
                        throw new IOException($"Block range {sBlock}..{(ulong)sBlock + bCount - 1} exceeds NAND ({disk.Blocks} blocks).");
                    ulong startOffset64 = (ulong)sBlock * (ulong)geometry.BlockSizeBytes;
                    ulong size64 = (ulong)bCount * (ulong)geometry.BlockSizeBytes;
                    if (startOffset64 > uint.MaxValue || size64 == 0 || size64 > uint.MaxValue)
                        throw new IOException("FHID v2 backup range does not fit a 32-bit stream.");
                    string stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
                    string fileName = $"hp39gii-nand-b{sBlock}-{sBlock + bCount - 1}-{stamp}.bin";
                    v2ImagePath = Path.Combine(outputDirectory, fileName);
                    v2PartialPath = v2ImagePath + "." + Guid.NewGuid().ToString("N") + ".partial";
                    var badPages = new SortedSet<uint>();
                    void OnFlags(uint offset, uint count)
                    {
                        ulong end = (ulong)offset + count;
                        for (ulong pos = offset; pos < end; pos += disk.PageSize)
                        {
                            ulong absolutePage = ((ulong)sBlock * geometry.PagesPerBlock) + (pos / disk.PageSize);
                            if (absolutePage <= uint.MaxValue) badPages.Add((uint)absolutePage);
                        }
                    }
                    long written;
                    using (var output = new FileStream(v2PartialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        ownsPartial = true;
                        written = FlintHidClient.Download(s, FlintHidResource.Nand, (uint)startOffset64,
                            (uint)size64, ReadOnlySpan<byte>.Empty, output, OnFlags, progress, ct);
                    }
                    if ((ulong)written != size64) throw new IOException($"NAND backup short write: {written}/{size64} bytes.");
                    File.Move(v2PartialPath, v2ImagePath, overwrite: false);
                    ownsPartial = false;
                    ownsImage = true;
                    progress?.Report(new FlashOperationProgress("Verify SHA-256", written, written, 0, 0, 0, null, "Computing SHA-256 digest..."));
                    string sha256 = ChecksumUtils.ComputeFileSha256HexAsync(v2ImagePath, ct).GetAwaiter().GetResult();
                    var badList = badPages.ToArray();
                    var manifest = new FlashBackupManifest(
                        SchemaVersion: FlashBackupManifest.CurrentSchemaVersion,
                        CalculatorModel: CalculatorModel.Hp39gii,
                        BackupKind: BackupKind.RawNand,
                        CreatedUtc: DateTimeOffset.UtcNow,
                        SourceMode: device.Mode,
                        ImageFileName: fileName,
                        ImageSizeBytes: written,
                        Sha256: sha256,
                        Geometry: geometry,
                        StartBlock: sBlock,
                        BlockCount: bCount,
                        BadEccPages: badList,
                        Notes: badList.Length == 0
                            ? "Physical NAND dump verified with CRC32."
                            : $"{badList.Length} page(s) reported uncorrectable ECC during read.");
                    string manifestPath = _archives.WriteManifestAsync(v2ImagePath, manifest, ct).GetAwaiter().GetResult();
                    return new FlashBackupResult(true, v2ImagePath, manifestPath, manifest, badList,
                        $"Backup saved to {fileName} ({badList.Length} bad ECC page(s)).");
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or OperationCanceledException)
            {
                try { if (ownsPartial && File.Exists(v2PartialPath)) File.Delete(v2PartialPath); } catch { }
                try { if (ownsImage && File.Exists(v2ImagePath)) File.Delete(v2ImagePath); } catch { }
                return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(), ex.Message);
            }
        }

        DeviceDescriptor edbDevice = device;
        if (device.Mode == DeviceConnectionMode.BootRomHid)
        {
            return new FlashBackupResult(false, "", "", null, Array.Empty<uint>(),
                "Boot OSLoader.sb to RAM first, then refresh and select the maintenance loader.");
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
        if (FlintHidClient.IsV2(device))
        {
            if (device.Mode != DeviceConnectionMode.FlintHidBootloader)
            {
                return OperationResult.Fail("Switch HP 39GII to Bootloader maintenance mode before restoring NAND.");
            }
            var v2Verify = await _archives.VerifyArchiveAsync(archive, ct).ConfigureAwait(false);
            if (!v2Verify.IsValid) return OperationResult.Fail($"Backup verification failed: {v2Verify.Message}");
            try
            {
                var v2HidDev = _fhid2.RequireDevice(device);
                return await _fhid2.UseAsync(v2HidDev, s =>
                {
                    var hello = FlintHidClient.ReadHello(s, ct);
                    if (hello.Model != FlintModelId.Hp39gii || hello.Stage != FlintStage.Bootloader)
                        throw new IOException("Device is not in HP 39GII Bootloader mode.");
                    if ((hello.Caps & FlintHidCaps.NandRestore) == 0)
                        throw new IOException("Bootloader does not support raw NAND restore.");
                    var disk = FlintHidClient.Disk(s, ct);
                    if (disk.AddressKind != 0 || disk.PageSize != Hp39giiFlashLayout.PageSizeBytes ||
                        disk.PagesPerBlock != Hp39giiFlashLayout.PagesPerBlock ||
                        disk.Blocks < Hp39giiFlashLayout.DataBlock)
                        throw new IOException("Unsupported HP 39GII NAND geometry.");
                    var geometry = Hp39giiFlashLayout.CreateGeometry(disk.Blocks, disk.PagesPerBlock, disk.PageSize);
                    ValidateHp39RestoreRange(archive.Manifest, geometry);
                    ulong baseOffset64 = (ulong)archive.Manifest.StartBlock * (ulong)geometry.BlockSizeBytes;
                    if (baseOffset64 > uint.MaxValue || archive.Manifest.ImageSizeBytes > uint.MaxValue)
                        throw new IOException("Restore range exceeds 32-bit stream limit.");
                    using var input = new FileStream(archive.ImagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (input.Length != archive.Manifest.ImageSizeBytes)
                        throw new IOException("Backup image file length differs from its manifest.");
                    uint written = FlintHidClient.Upload(s, FlintHidResource.Nand, (uint)baseOffset64,
                        ReadOnlySpan<byte>.Empty, input, (uint)input.Length, boot: false, progress, ct);
                    if ((long)written != input.Length) throw new IOException($"Restore short write: {written}/{input.Length} bytes.");
                    return OperationResult.Ok($"Restored {archive.Manifest.BlockCount} block(s) starting at block {archive.Manifest.StartBlock}.");
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or OperationCanceledException)
            {
                return OperationResult.Fail(ex.Message);
            }
        }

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

        try
        {
            ValidateHp39RestoreRange(archive.Manifest, geometry);
        }
        catch (InvalidDataException ex)
        {
            return OperationResult.Fail(ex.Message);
        }
        uint startBlock = archive.Manifest.StartBlock;

        await using var fs = new FileStream(archive.ImagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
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
            "HP 39GII does not support HID logical archive backup; use raw NAND backup instead."));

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

        if (FlintHidClient.IsV2(device))
        {
            if (device.Mode != DeviceConnectionMode.FlintHidBootloader)
            {
                return OperationResult.Fail("Switch HP 39GII to Bootloader maintenance mode, refresh, and select it before flashing.");
            }
            try
            {
                var prepared = new List<(FirmwareImageItem Item, byte[] Data, FlintHidResource Resource)>();
                foreach (var item in enabledImages)
                {
                    byte[] data = await File.ReadAllBytesAsync(item.FilePath, ct).ConfigureAwait(false);
                    if (item.IsBootImage)
                    {
                        if (item.TargetPage != Hp39giiFlashLayout.OsLoaderPage)
                            return OperationResult.Fail($"Boot image target page must be {Hp39giiFlashLayout.OsLoaderPage}; got {item.TargetPage}.");
                        ValidateHp39LoaderImage(data, item.FilePath);
                        prepared.Add((item, data, FlintHidResource.LoaderImage));
                    }
                    else
                    {
                        if (item.TargetPage != Hp39giiFlashLayout.SystemPage)
                            return OperationResult.Fail($"System image target page must be {Hp39giiFlashLayout.SystemPage}; got {item.TargetPage}.");
                        ValidateHp39SystemImage(data, item.FilePath);
                        prepared.Add((item, data, FlintHidResource.SystemImage));
                    }
                }

                var v2HidDev = _fhid2.RequireDevice(device);
                return await _fhid2.UseAsync(v2HidDev, s =>
                {
                    var hello = FlintHidClient.ReadHello(s, ct);
                    if (hello.Model != FlintModelId.Hp39gii || hello.Stage != FlintStage.Bootloader)
                        throw new IOException("Device is not in HP 39GII Bootloader mode.");
                    foreach (var entry in prepared)
                    {
                        var needed = entry.Resource == FlintHidResource.LoaderImage ? FlintHidCaps.LoaderImage : FlintHidCaps.Ota;
                        if ((hello.Caps & needed) == 0)
                            throw new IOException($"Bootloader does not support {entry.Resource} writes.");
                    }
                    bool systemIsLast = prepared.Count > 0 && prepared[^1].Resource == FlintHidResource.SystemImage;
                    for (int i = 0; i < prepared.Count; i++)
                    {
                        var entry = prepared[i];
                        bool boot = spec.RebootAfterFlash && i == prepared.Count - 1 && entry.Resource == FlintHidResource.SystemImage;
                        using var input = new MemoryStream(entry.Data, writable: false);
                        uint written = FlintHidClient.Upload(s, entry.Resource, 0, ReadOnlySpan<byte>.Empty,
                            input, checked((uint)entry.Data.Length), boot, progress, ct);
                        if (written != entry.Data.Length)
                            throw new IOException($"{entry.Item.Label} short write: {written}/{entry.Data.Length} bytes.");
                        _log.Info("HP39GII", $"Flashed {entry.Item.Label} ({written} bytes).");
                    }
                    if (spec.RebootAfterFlash && !systemIsLast)
                    {
                        FlintHidClient.Power(s, FlintHidPower.Reboot, ct);
                    }
                    return OperationResult.Ok($"Flashed {prepared.Count} image(s).");
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or OperationCanceledException)
            {
                return OperationResult.Fail(ex.Message);
            }
        }

        DeviceDescriptor edbDevice = device;
        if (device.Mode == DeviceConnectionMode.BootRomHid)
        {
            return OperationResult.Fail("Boot OSLoader.sb to RAM first, then refresh and select the maintenance loader.");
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
        if (FlintHidClient.IsV2(device))
        {
            var v2HidDev = _fhid2.RequireDevice(device);
            var metadata = await _fhid2.UseAsync(v2HidDev, s =>
            {
                var hello = FlintHidClient.ReadHello(s, ct);
                if ((hello.Caps & FlintHidCaps.FileRead) == 0)
                    throw new IOException("Device does not support file browsing in this mode.");
                FlintDeviceInfo? info = null;
                try { if ((hello.Caps & FlintHidCaps.Info) != 0) info = FlintHidClient.Info(s, ct); } catch { }
                return (hello, info);
            }, ct).ConfigureAwait(false);
            long total = metadata.info?.StorageTotalKb * 1024L ?? 0;
            long free = metadata.info?.StorageFreeKb * 1024L ?? 0;
            bool readOnly = (metadata.hello.Caps & FlintHidCaps.FileWrite) == 0;
            return new FlintHidFileSystem(_fhid2, v2HidDev, "HP 39GII FHID", total, free, readOnly);
        }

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
        if (FlintHidClient.IsV2(device))
        {
            return await SendV2PowerAsync(device, FlintHidPower.Reboot, "Sent FHID v2 REBOOT to HP 39GII.", ct).ConfigureAwait(false);
        }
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
        if (FlintHidClient.IsV2(device))
        {
            var v2HidDev = _fhid2.RequireDevice(device);
            return await _fhid2.UseAsync(v2HidDev, s => FlintHidClient.Info(s, ct), ct).ConfigureAwait(false);
        }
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
        if (FlintHidClient.IsV2(device))
        {
            if (device.Mode != DeviceConnectionMode.FlintHidOs)
            {
                return new RemoteCalcResult(false, 255, false, string.Empty, string.Empty, 0,
                    "Select HP 39GII FlintOS OS HID v2 mode to run remote calculations.");
            }
            var v2HidDev = _fhid2.RequireDevice(device);
            return await _fhid2.EvaluateAsync(v2HidDev, request, ct).ConfigureAwait(false);
        }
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
        if (FlintHidClient.IsV2(device))
        {
            return await _fhid2.AbortCalcAsync(_fhid2.RequireDevice(device), ct).ConfigureAwait(false);
        }
        var hidDev = FindFhidDevice(device);
        if (hidDev is null)
        {
            return OperationResult.Fail("HP 39GII FHID device is no longer connected.");
        }
        return await _fhid.AbortCalcAsync(hidDev, ct).ConfigureAwait(false);
    }

    public async Task<OperationResult> RebootToBootloaderAsync(DeviceDescriptor device, CancellationToken ct = default)
    {
        if (FlintHidClient.IsV2(device))
        {
            if (device.Mode == DeviceConnectionMode.FlintHidBootloader) return OperationResult.Ok("Already in HP 39GII OSLoader HID v2 mode.");
            return await SendV2PowerAsync(device, FlintHidPower.Bootloader,
                "Rebooting HP 39GII into Bootloader; refresh and select it once reconnected.", ct).ConfigureAwait(false);
        }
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
        if (FlintHidClient.IsV2(device))
        {
            return await SendV2PowerAsync(device, FlintHidPower.Off, "Power-off command sent to HP 39GII.", ct).ConfigureAwait(false);
        }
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
        if (FlintHidClient.IsV2(device))
        {
            try
            {
                var info = await QueryFlintInfoAsync(device, ct).ConfigureAwait(false);
                if (info is null) return OperationResult.Fail("FHID v2 GetInfo failed.");
                string v2Summary = $"FHID v{info.ProtocolVersion >> 8}.{info.ProtocolVersion & 0xFF} | {info.PlatformName} | {info.Stage} | FW {info.FirmwareVersion} | CPU {info.CpuHz / 1_000_000} MHz | Batt {info.BatteryMv} mV";
                string v2Detail = $"Heap {info.HeapFreeBytes / 1024}/{info.HeapTotalBytes / 1024} KiB free | Storage {info.StorageFreeKb}/{info.StorageTotalKb} KiB free | NAND {info.NandVirtualBytes / (1024 * 1024)} MiB ({(info.IsNandWritable ? "RW" : "RO")})";
                _log.Info("HP39GII", v2Summary);
                return OperationResult.Ok(v2Summary, v2Detail);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException)
            {
                return OperationResult.Fail(ex.Message);
            }
        }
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

    internal static void ValidateHp39LoaderImage(byte[] data, string path)
    {
        if (data.Length < 32 || data.Length > Hp39giiFlashLayout.BlockSizeBytes)
            throw new InvalidDataException($"Loader image {path} must be 32..131072 bytes.");
        if (data[20] != (byte)'S' || data[21] != (byte)'T' || data[22] != (byte)'M' || data[23] != (byte)'P')
            throw new InvalidDataException($"Loader image {path} lacks the STMP marker at bytes 20..23.");
        uint blocks16 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(28, 4));
        if (blocks16 == 0 || blocks16 > 0xFFFFFFFFU / 16U || blocks16 * 16U != data.Length)
            throw new InvalidDataException($"Loader image {path} STMP block-count header does not match file length.");
    }

    internal static void ValidateHp39SystemImage(byte[] data, string path)
    {
        if (data.Length < 32 || data.Length > 4U * 1024U * 1024U)
            throw new InvalidDataException($"System image {path} must be 32 bytes..4 MiB.");
        uint magic0 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4));
        uint magic1 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4));
        if (magic0 != 0xEF5AE0EFU || magic1 != 0xFECDAFDEU)
            throw new InvalidDataException($"System image {path} lacks the HP 39GII FlintOS first-page magic.");
    }

    private async Task<OperationResult> SendV2PowerAsync(
        DeviceDescriptor device,
        FlintHidPower action,
        string okMessage,
        CancellationToken ct)
    {
        try
        {
            var v2HidDev = _fhid2.RequireDevice(device);
            await _fhid2.UseAsync(v2HidDev, s =>
            {
                FlintHidClient.Power(s, action, ct);
                return true;
            }, ct).ConfigureAwait(false);
            _log.Info("HP39GII", okMessage);
            return OperationResult.Ok(okMessage);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException)
        {
            return OperationResult.Fail($"FHID v2 power command failed: {ex.Message}");
        }
    }

    internal static void ValidateHp39RestoreRange(FlashBackupManifest manifest, FlashGeometry deviceGeometry)
    {
        if (manifest.CalculatorModel != CalculatorModel.Hp39gii || manifest.BackupKind != BackupKind.RawNand)
            throw new InvalidDataException("Archive is not an HP 39GII raw NAND backup.");
        if (manifest.Geometry is null || manifest.Geometry.Blocks != deviceGeometry.Blocks ||
            manifest.Geometry.PagesPerBlock != deviceGeometry.PagesPerBlock ||
            manifest.Geometry.PageSizeBytes != deviceGeometry.PageSizeBytes)
            throw new InvalidDataException("Backup geometry does not exactly match the connected device geometry.");
        if (manifest.BadEccPages.Count != 0)
            throw new InvalidDataException("Backup contains pages with uncorrectable ECC errors.");
        ulong end = (ulong)manifest.StartBlock + manifest.BlockCount;
        if (manifest.BlockCount == 0 || end > deviceGeometry.Blocks)
            throw new InvalidDataException("Backup block range exceeds device geometry.");
        if (manifest.StartBlock < Hp39giiFlashLayout.SystemBlock || end > Hp39giiFlashLayout.DataBlock)
            throw new InvalidDataException("HP 39GII raw restore only supports complete blocks 31..159.");
        long expected = (long)manifest.BlockCount * deviceGeometry.BlockSizeBytes;
        if (manifest.ImageSizeBytes != expected)
            throw new InvalidDataException("Backup image size does not match its block range.");
    }

    private HidDeviceDescriptor? FindFhidDevice(DeviceDescriptor device)
    {
        return _hid.Enumerate(device.VendorId, device.ProductId)
            .FirstOrDefault(d => string.Equals(d.DevicePath, device.TransportPath, StringComparison.Ordinal));
    }
}
