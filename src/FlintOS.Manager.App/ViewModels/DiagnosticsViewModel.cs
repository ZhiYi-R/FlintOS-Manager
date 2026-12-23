using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlintOS.Manager.App.Services;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Services;
using FlintOS.Manager.Devices.Transport;

namespace FlintOS.Manager.App.ViewModels;

public sealed partial class DiagnosticsViewModel : PageViewModelBase
{
    private readonly UsbDiagnosticsScanner _scanner;
    private readonly IDeviceManagerService _deviceManager;
    private readonly IStoragePickerService _picker;
    private readonly IOperationLogService _log;

    public override string PageKey => "diagnostics";
    public LocalizationService L { get; }
    public Func<string, Func<IProgress<FlashOperationProgress>, CancellationToken, Task>, Task>? RunOperation { get; set; }
    public Func<Task>? RefreshRequested { get; set; }

    public ObservableCollection<UsbDiagnosticEntry> Entries { get; } = new();

    [ObservableProperty] private DeviceDescriptor? _device;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _probeOutput = string.Empty;

    public bool HasProbeOutput => !string.IsNullOrWhiteSpace(ProbeOutput);
    public bool IsProbePass => HasProbeOutput && ProbeOutput.Contains("PASS", StringComparison.OrdinalIgnoreCase);
    public bool IsProbeFail => HasProbeOutput && !IsProbePass && ProbeOutput.Contains("FAIL", StringComparison.OrdinalIgnoreCase);
    public bool ShowNandSelfTest => Device?.HasCapability(DeviceCapabilities.NandSelfTest) == true;
    public bool CanRunNandSelfTest => ShowNandSelfTest && !IsBusy;
    public bool CanProbeDevice => Device is not null && !IsBusy;
    public string EntryCountText => Entries.Count.ToString();

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRunNandSelfTest));
        OnPropertyChanged(nameof(CanProbeDevice));
    }

    private const string UdevRulesContent = """
# FlintOS Manager Linux udev rules
# Install to: /etc/udev/rules.d/99-flintos-calculators.rules
# Then run: sudo udevadm control --reload-rules && sudo udevadm trigger

SUBSYSTEM=="usb", ATTRS{idVendor}=="066f", ATTRS{idProduct}=="3770", MODE="0666", ENV{ID_MM_DEVICE_IGNORE}="1", ENV{ID_MM_PORT_IGNORE}="1"
KERNEL=="hidraw*", ATTRS{idVendor}=="066f", ATTRS{idProduct}=="3770", MODE="0666"
SUBSYSTEM=="usb", ATTRS{idVendor}=="cafe", ATTRS{idProduct}=="4003", MODE="0666", ENV{ID_MM_DEVICE_IGNORE}="1", ENV{ID_MM_PORT_IGNORE}="1"
SUBSYSTEM=="usb", ATTRS{idVendor}=="03f0", ATTRS{idProduct}=="0441", MODE="0666", ENV{ID_MM_DEVICE_IGNORE}="1", ENV{ID_MM_PORT_IGNORE}="1", ENV{UDISKS_IGNORE}="1"
KERNEL=="hidraw*", ATTRS{idVendor}=="03f0", ATTRS{idProduct}=="0441", MODE="0666"
SUBSYSTEM=="usb", ATTRS{idVendor}=="03f0", ATTRS{idProduct}=="1541", MODE="0666", ENV{ID_MM_DEVICE_IGNORE}="1", ENV{ID_MM_PORT_IGNORE}="1"
KERNEL=="hidraw*", ATTRS{idVendor}=="03f0", ATTRS{idProduct}=="1541", MODE="0666"
SUBSYSTEM=="usb", ATTRS{idVendor}=="03f0", ATTRS{idProduct}=="2441", MODE="0666", ENV{ID_MM_DEVICE_IGNORE}="1", ENV{ID_MM_PORT_IGNORE}="1"
KERNEL=="hidraw*", ATTRS{idVendor}=="03f0", ATTRS{idProduct}=="2441", MODE="0666"
""";

    public DiagnosticsViewModel(
        UsbDiagnosticsScanner scanner,
        IDeviceManagerService deviceManager,
        IStoragePickerService picker,
        IOperationLogService log,
        LocalizationService loc)
    {
        _scanner = scanner;
        _deviceManager = deviceManager;
        _picker = picker;
        _log = log;
        L = loc;
        Entries.CollectionChanged += (_, _) => OnPropertyChanged(nameof(EntryCountText));
    }

    partial void OnProbeOutputChanged(string value)
    {
        OnPropertyChanged(nameof(HasProbeOutput));
        OnPropertyChanged(nameof(IsProbePass));
        OnPropertyChanged(nameof(IsProbeFail));
    }

    public void SetDevice(DeviceDescriptor? device)
    {
        Device = device;
        OnPropertyChanged(nameof(ShowNandSelfTest));
        OnPropertyChanged(nameof(CanRunNandSelfTest));
        OnPropertyChanged(nameof(CanProbeDevice));
    }

    public void RefreshLocalizedText() => SetDevice(Device);

    [RelayCommand]
    public async Task ScanAsync()
    {
        try
        {
            var items = await _scanner.ScanAllAsync().ConfigureAwait(true);
            Entries.Clear();
            foreach (var item in items)
            {
                Entries.Add(item);
            }
        }
        catch (Exception ex)
        {
            _log.Error("Diagnostics", $"Scan failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ProbeSelectedDeviceAsync()
    {
        if (Device is null || RunOperation is null) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        await RunOperation(L.ProtocolProbe, async (_, ct) =>
        {
            var res = await backend.ProbeDiagnosticsAsync(Device, ct).ConfigureAwait(true);
            ProbeOutput = string.IsNullOrEmpty(res.Detail) ? res.Message : $"{res.Message}\n\n{res.Detail}";
            if (!res.Success) _log.Warn("Diagnostics", res.Message);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RunNandSelfTestAsync()
    {
        if (Device is null || RunOperation is null) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        bool wasStage3 = Device.Mode == DeviceConnectionMode.PrimeStage3Os;
        await RunOperation(L.NandSelfTest, async (progress, ct) =>
        {
            var res = await backend.RunNandSelfTestAsync(Device, progress, ct).ConfigureAwait(true);
            ProbeOutput = string.IsNullOrEmpty(res.Detail) ? res.Message : $"{res.Message}\n\n{res.Detail}";
            if (!res.Success) _log.Error("Diagnostics", res.Message);
            if (wasStage3 && RefreshRequested is not null)
            {
                await RefreshRequested().ConfigureAwait(true);
            }
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ExportUdevRulesAsync()
    {
        string? savePath = await _picker.PickSaveFileAsync(
            L.ExportUdev,
            "99-flintos-calculators.rules",
            "rules").ConfigureAwait(true);
        if (string.IsNullOrEmpty(savePath)) return;

        await File.WriteAllTextAsync(savePath, UdevRulesContent).ConfigureAwait(true);
        ProbeOutput = $"Saved: {savePath}\nsudo cp \"{savePath}\" /etc/udev/rules.d/ && sudo udevadm control --reload-rules && sudo udevadm trigger";
        _log.Info("Diagnostics", $"Exported udev rules to {savePath}");
    }
}
