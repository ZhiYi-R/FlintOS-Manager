using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlintOS.Manager.App.Services;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Services;

namespace FlintOS.Manager.App.ViewModels;

public sealed record PartitionRow(string Name, string BlockRange, string StartPage, string SizeText, string Protection);

public sealed partial class OverviewViewModel : PageViewModelBase
{
    private readonly IDeviceManagerService _deviceManager;
    private readonly IOperationLogService _log;

    public override string PageKey => "overview";
    public LocalizationService L { get; }
    public Func<string, Func<IProgress<FlashOperationProgress>, CancellationToken, Task>, Task>? RunOperation { get; set; }
    public Func<Task>? RefreshRequested { get; set; }

    public ObservableCollection<PartitionRow> Partitions { get; } = new();

    [ObservableProperty] private DeviceDescriptor? _device;
    [ObservableProperty] private bool _hasDevice;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _modelText = "-";
    [ObservableProperty] private string _modeText = "-";
    [ObservableProperty] private string _vidPidText = "-";
    [ObservableProperty] private string _pathText = "-";
    [ObservableProperty] private bool _canSwitchMsc;
    [ObservableProperty] private bool _canReboot;
    [ObservableProperty] private bool _canRebootBootloader;

    partial void OnIsBusyChanged(bool value)
    {
        CanSwitchMsc = Device?.HasCapability(DeviceCapabilities.SwitchToMsc) == true && !value;
        CanReboot = Device?.HasCapability(DeviceCapabilities.Reboot) == true && !value;
        CanRebootBootloader = Device?.HasCapability(DeviceCapabilities.RebootBootloader) == true && !value;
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
        Device = device;
        HasDevice = device is not null;
        if (device is null)
        {
            ModelText = "-";
            ModeText = "-";
            VidPidText = "-";
            PathText = "-";
            CanSwitchMsc = false;
            CanReboot = false;
            CanRebootBootloader = false;
            LoadDefaultPartitions(CalculatorModel.Hp39gii);
            return;
        }

        ModelText = FormatHelpers.FormatModel(device.Model);
        ModeText = FormatHelpers.FormatMode(device.Mode);
        VidPidText = device.VidPid;
        PathText = string.IsNullOrEmpty(device.MountPoint) ? device.TransportPath : $"{device.TransportPath} ({device.MountPoint})";
        CanSwitchMsc = device.HasCapability(DeviceCapabilities.SwitchToMsc) && !IsBusy;
        CanReboot = device.HasCapability(DeviceCapabilities.Reboot) && !IsBusy;
        CanRebootBootloader = device.HasCapability(DeviceCapabilities.RebootBootloader) && !IsBusy;
        LoadDefaultPartitions(device.Model);
    }

    public void RefreshLocalizedText() => SetDevice(Device);

    private void LoadDefaultPartitions(CalculatorModel model)
    {
        Partitions.Clear();
        var backend = _deviceManager.GetBackend(model == CalculatorModel.Unknown ? CalculatorModel.Hp39gii : model);
        var geom = backend?.DefaultGeometry;
        if (geom is null)
        {
            return;
        }
        foreach (var p in geom.Partitions)
        {
            Partitions.Add(new PartitionRow(
                p.Name,
                $"{p.StartBlock}..{p.EndBlockInclusive}",
                p.StartPage.ToString(),
                FormatHelpers.FormatBytes(p.SizeBytes),
                p.IsProtected ? L.T("保护", "Protected") : L.T("读写", "RW")));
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
            if (RefreshRequested is not null) await RefreshRequested().ConfigureAwait(true);
        }).ConfigureAwait(true);
    }
}
