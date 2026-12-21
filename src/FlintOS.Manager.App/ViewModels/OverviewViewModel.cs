using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlintOS.Manager.App.Services;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Services;

namespace FlintOS.Manager.App.ViewModels;

public sealed record PartitionRow(
    string Name,
    string BlockRange,
    string StartPage,
    string SizeText,
    string Protection,
    bool IsProtected = false,
    double VisualWeight = 1.0,
    string Tone = "info")
{
    public bool IsWarnTone => Tone == "warning";
    public bool IsPrimaryTone => Tone == "primary";
    public bool IsSubtleTone => Tone == "subtle";
    public bool IsInfoTone => Tone == "info";
    public bool IsSuccessTone => Tone == "success";
}

public sealed partial class OverviewViewModel : PageViewModelBase
{
    private readonly IDeviceManagerService _deviceManager;
    private readonly IOperationLogService _log;
    private CancellationTokenSource? _infoCts;

    public override string PageKey => "overview";
    public LocalizationService L { get; }
    public Func<string, Func<IProgress<FlashOperationProgress>, CancellationToken, Task>, Task>? RunOperation { get; set; }
    public Func<Task>? RefreshRequested { get; set; }

    public ObservableCollection<PartitionRow> Partitions { get; } = new();
    public ObservableCollection<string> CapabilityTags { get; } = new();

    [ObservableProperty] private DeviceDescriptor? _device;
    [ObservableProperty] private bool _hasDevice;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isUnsupportedPrimeG2;
    [ObservableProperty] private string _modelText = "-";
    [ObservableProperty] private string _modeText = "-";
    [ObservableProperty] private string _vidPidText = "-";
    [ObservableProperty] private string _pathText = "-";
    [ObservableProperty] private string _flashSummaryText = string.Empty;
    [ObservableProperty] private string _flashDetailText = string.Empty;
    [ObservableProperty] private bool _canSwitchMsc;
    [ObservableProperty] private bool _canReboot;
    [ObservableProperty] private bool _canRebootBootloader;
    [ObservableProperty] private bool _canPowerOff;
    [ObservableProperty] private bool _hasFlintInfo;
    [ObservableProperty] private bool _isLoadingInfo;
    [ObservableProperty] private string _infoFirmwareText = "-";
    [ObservableProperty] private string _infoStageText = "-";
    [ObservableProperty] private string _infoClocksText = "-";
    [ObservableProperty] private string _infoBatteryText = "-";
    [ObservableProperty] private string _infoMemoryText = "-";
    [ObservableProperty] private string _infoStorageText = "-";
    [ObservableProperty] private string _infoUsbUptimeText = "-";

    public bool IsModeDanger => Device?.Model == CalculatorModel.HpPrimeG2;
    public bool IsModeWarning => !IsModeDanger && Device?.Mode is
        DeviceConnectionMode.BootRomHid or DeviceConnectionMode.PrimeRecoveryMsc or DeviceConnectionMode.PrimeRecoveryHid;
    public bool IsModeInfo => !IsModeDanger && !IsModeWarning && Device?.Mode is
        DeviceConnectionMode.EdbLoader or DeviceConnectionMode.PrimeStage2Loader or DeviceConnectionMode.FlintHidBootloader or DeviceConnectionMode.PrimeNormalHid;
    public bool IsModeSuccess => !IsModeDanger && !IsModeWarning && !IsModeInfo && Device is not null;

    partial void OnIsBusyChanged(bool value)
    {
        CanSwitchMsc = Device?.HasCapability(DeviceCapabilities.SwitchToMsc) == true && !value;
        CanReboot = Device?.HasCapability(DeviceCapabilities.Reboot) == true && !value;
        CanRebootBootloader = Device?.HasCapability(DeviceCapabilities.RebootBootloader) == true && !value;
        CanPowerOff = Device?.HasCapability(DeviceCapabilities.PowerOff) == true && !value;
    }

    public OverviewViewModel(IDeviceManagerService deviceManager, IOperationLogService log, LocalizationService loc)
    {
        _deviceManager = deviceManager;
        _log = log;
        L = loc;
        LoadDefaultPartitions(CalculatorModel.Hp39gii);
    }

    public void SetDevice(DeviceDescriptor? device)
    {
        _infoCts?.Cancel();
        _infoCts?.Dispose();
        _infoCts = null;

        Device = device;
        HasDevice = device is not null;
        IsUnsupportedPrimeG2 = device?.Model == CalculatorModel.HpPrimeG2;
        CapabilityTags.Clear();
        ResetFlintInfo();

        if (device is null)
        {
            ModelText = "-";
            ModeText = "-";
            VidPidText = "-";
            PathText = "-";
            CanSwitchMsc = false;
            CanReboot = false;
            CanRebootBootloader = false;
            CanPowerOff = false;
            HasFlintInfo = false;
            LoadDefaultPartitions(CalculatorModel.Hp39gii);
            NotifyModeTones();
            return;
        }

        ModelText = FormatHelpers.FormatModel(device.Model);
        ModeText = FormatHelpers.FormatMode(device.Mode);
        VidPidText = device.VidPid;
        PathText = string.IsNullOrEmpty(device.MountPoint) ? device.TransportPath : $"{device.TransportPath} ({device.MountPoint})";
        CanSwitchMsc = device.HasCapability(DeviceCapabilities.SwitchToMsc) && !IsBusy;
        CanReboot = device.HasCapability(DeviceCapabilities.Reboot) && !IsBusy;
        CanRebootBootloader = device.HasCapability(DeviceCapabilities.RebootBootloader) && !IsBusy;
        CanPowerOff = device.HasCapability(DeviceCapabilities.PowerOff) && !IsBusy;
        HasFlintInfo = device.HasCapability(DeviceCapabilities.FlintInfo);

        PopulateCapabilityTags(device);
        LoadDefaultPartitions(device.Model);
        NotifyModeTones();

        if (HasFlintInfo)
        {
            _ = RefreshFlintInfoAsync();
        }
    }

    private void NotifyModeTones()
    {
        OnPropertyChanged(nameof(IsModeDanger));
        OnPropertyChanged(nameof(IsModeWarning));
        OnPropertyChanged(nameof(IsModeInfo));
        OnPropertyChanged(nameof(IsModeSuccess));
    }

    private void PopulateCapabilityTags(DeviceDescriptor device)
    {
        if (device.Model == CalculatorModel.HpPrimeG2)
        {
            CapabilityTags.Add("READ-ONLY DETECT");
            return;
        }

        if (device.HasCapability(DeviceCapabilities.BackupRawFlash)) CapabilityTags.Add("RAW NAND");
        if (device.HasCapability(DeviceCapabilities.BackupLogical)) CapabilityTags.Add("LOGICAL BACKUP");
        if (device.HasCapability(DeviceCapabilities.RestoreRawFlash)) CapabilityTags.Add("RESTORE");
        if (device.HasCapability(DeviceCapabilities.BootRamLoader)) CapabilityTags.Add("RAM BOOT");
        if (device.HasCapability(DeviceCapabilities.FlashFlintOs) || device.HasCapability(DeviceCapabilities.FlashPrimeOs)) CapabilityTags.Add("FLASH");
        if (device.HasCapability(DeviceCapabilities.FormatFat)) CapabilityTags.Add("FAT16");
        if (device.HasCapability(DeviceCapabilities.NandSelfTest)) CapabilityTags.Add("SELF-TEST");
        if (device.HasCapability(DeviceCapabilities.ManageFiles))
        {
            CapabilityTags.Add(device.Mode == DeviceConnectionMode.PrimeStage2Loader ? "FAT16 RO" : "FILES RW");
        }
        if (device.HasCapability(DeviceCapabilities.SwitchToMsc)) CapabilityTags.Add("MSC");
    }

    private void ResetFlintInfo()
    {
        InfoFirmwareText = "-";
        InfoStageText = "-";
        InfoClocksText = "-";
        InfoBatteryText = "-";
        InfoMemoryText = "-";
        InfoStorageText = "-";
        InfoUsbUptimeText = "-";
    }

    [RelayCommand]
    private async Task RefreshFlintInfoAsync()
    {
        var dev = Device;
        if (dev is null || !HasFlintInfo) return;
        var backend = _deviceManager.GetBackend(dev);
        if (backend is null) return;

        _infoCts?.Cancel();
        _infoCts?.Dispose();
        var cts = new CancellationTokenSource();
        _infoCts = cts;
        string devId = dev.Id;

        IsLoadingInfo = true;
        try
        {
            var info = await backend.QueryFlintInfoAsync(dev, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested || Device?.Id != devId || info is null)
            {
                return;
            }
            InfoFirmwareText = string.IsNullOrWhiteSpace(info.FirmwareVersion) ? "-" : info.FirmwareVersion;
            InfoStageText = $"{info.Stage} · FHID v{info.ProtocolVersion >> 8}.{info.ProtocolVersion & 0xFF}";
            InfoClocksText = $"{info.CpuHz / 1_000_000} / {info.HclkHz / 1_000_000} / {info.PclkHz / 1_000_000} MHz";
            InfoBatteryText = info.BatteryMv > 0 ? $"{info.BatteryMv} mV" : "-";
            InfoMemoryText = info.HeapTotalBytes > 0
                ? $"{info.HeapFreeBytes / 1024} / {info.HeapTotalBytes / 1024} KiB"
                : "-";
            InfoStorageText = info.StorageTotalKb > 0
                ? $"{info.StorageFreeKb} / {info.StorageTotalKb} KiB"
                : "-";
            string speed = info.IsUsbHighSpeed ? "HS" : "FS";
            InfoUsbUptimeText = info.UptimeMs > 0
                ? $"{TimeSpan.FromMilliseconds(info.UptimeMs):hh\\:mm\\:ss} · USB {speed}"
                : $"USB {speed}";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log.Warn("Overview", $"Failed to query FlintOS runtime info: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_infoCts, cts))
            {
                IsLoadingInfo = false;
            }
        }
    }

    public void RefreshLocalizedText() => SetDevice(Device);

    private void LoadDefaultPartitions(CalculatorModel model)
    {
        Partitions.Clear();
        var backend = _deviceManager.GetBackend(model is CalculatorModel.Unknown or CalculatorModel.HpPrimeG2
            ? CalculatorModel.Hp39gii
            : model);
        var geom = backend?.DefaultGeometry;
        if (geom is null)
        {
            FlashSummaryText = string.Empty;
            FlashDetailText = string.Empty;
            return;
        }

        FlashSummaryText = $"{FormatHelpers.FormatBytes(geom.TotalSizeBytes)} · {geom.Blocks} Blocks";
        FlashDetailText = L.T(
            $"页大小 {geom.PageSizeBytes} B · {geom.PagesPerBlock} 页/块",
            $"{geom.PageSizeBytes} B/page · {geom.PagesPerBlock} pages/block");

        int idx = 0;
        int total = geom.Partitions.Count;
        foreach (var p in geom.Partitions)
        {
            // Log-scaled visual weight so small boot/loader partitions stay clearly legible alongside 100+ MiB user partitions
            double weight = Math.Max(4.0, Math.Log2(Math.Max(1.0, p.SizeBytes / 65536.0)) * 5.0);
            string tone;
            if (p.IsProtected)
            {
                tone = "warning";
            }
            else if (idx == total - 1)
            {
                tone = "success";
            }
            else if (p.Name.Contains("System", StringComparison.OrdinalIgnoreCase) ||
                     p.Name.Contains("FlintOS", StringComparison.OrdinalIgnoreCase) ||
                     p.Name.Contains("OS", StringComparison.OrdinalIgnoreCase))
            {
                tone = p.Name.Contains("Loader", StringComparison.OrdinalIgnoreCase) ? "primary" : "info";
            }
            else
            {
                tone = "subtle";
            }

            Partitions.Add(new PartitionRow(
                p.Name,
                $"{p.StartBlock}..{p.EndBlockInclusive}",
                p.StartPage.ToString(),
                FormatHelpers.FormatBytes(p.SizeBytes),
                p.IsProtected ? L.T("写保护", "Protected") : L.T("读写", "RW"),
                p.IsProtected,
                weight,
                tone));
            idx++;
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (RefreshRequested is not null)
        {
            await RefreshRequested().ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private async Task SwitchToMscAsync()
    {
        if (Device is null || RunOperation is null) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        await RunOperation(L.EnterMsc, async (_, ct) =>
        {
            var res = await backend.SwitchToMscAsync(Device, ct).ConfigureAwait(true);
            if (!res.Success) _log.Error("Overview", res.Message);
            await Task.Delay(1200, ct).ConfigureAwait(true);
            if (RefreshRequested is not null) await RefreshRequested().ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RebootAsync()
    {
        if (Device is null || RunOperation is null) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        await RunOperation(L.Reboot, async (_, ct) =>
        {
            var res = await backend.RebootAsync(Device, ct).ConfigureAwait(true);
            if (!res.Success) _log.Error("Overview", res.Message);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RebootToBootloaderAsync()
    {
        if (Device is null || RunOperation is null) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        await RunOperation(L.EnterBootloader, async (_, ct) =>
        {
            var res = await backend.RebootToBootloaderAsync(Device, ct).ConfigureAwait(true);
            if (!res.Success) _log.Error("Overview", res.Message);
            else _log.Info("Overview", res.Message);
            if (res.Success && Device?.Mode == DeviceConnectionMode.FlintHidOs) await Task.Delay(1200, ct).ConfigureAwait(true);
            if (RefreshRequested is not null) await RefreshRequested().ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task PowerOffAsync()
    {
        if (Device is null || RunOperation is null) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        await RunOperation(L.PowerOff, async (_, ct) =>
        {
            var res = await backend.PowerOffAsync(Device, ct).ConfigureAwait(true);
            if (!res.Success) _log.Error("Overview", res.Message);
        }).ConfigureAwait(true);
    }
}
