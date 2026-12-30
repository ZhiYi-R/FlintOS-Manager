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
    private IReadOnlyList<UsbDiagnosticEntry> _scanEntries = [];

    public override string PageKey => "diagnostics";
    public LocalizationService L { get; }
    public Func<string, Func<IProgress<FlashOperationProgress>, CancellationToken, Task>, Task>? RunOperation { get; set; }
    public Func<Task>? RefreshRequested { get; set; }

    public IReadOnlyList<UsbDiagnosticEntry> Entries { get; private set; } = [];

    [ObservableProperty] private DeviceDescriptor? _device;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _showAllDevices;
    [ObservableProperty] private string _probeOutput = string.Empty;

    public bool HasProbeOutput => !string.IsNullOrWhiteSpace(ProbeOutput);
    public bool IsProbePass => HasProbeOutput && ProbeOutput.Contains("PASS", StringComparison.OrdinalIgnoreCase);
    public bool IsProbeFail => HasProbeOutput && !IsProbePass && ProbeOutput.Contains("FAIL", StringComparison.OrdinalIgnoreCase);
    public bool ShowNandSelfTest => Device?.HasCapability(DeviceCapabilities.NandSelfTest) == true;
    public bool CanRunNandSelfTest => ShowNandSelfTest && !IsBusy;
    public bool CanProbeDevice => Device is not null && !IsBusy;
    public string EntryCountText => Entries.Count == _scanEntries.Count
        ? Entries.Count.ToString()
        : $"{Entries.Count} / {_scanEntries.Count}";
    public bool ShowCalculatorEmptyState => !ShowAllDevices && Entries.Count == 0;

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRunNandSelfTest));
        OnPropertyChanged(nameof(CanProbeDevice));
    }

    private const string UdevRulesContent = """
# FlintOS Manager Linux udev rules
# Priority 55 runs after 50-udev-default.rules and before 60-persistent-storage.rules
# (so blkid probing is disabled for HP Prime Recovery Mass Storage) and 73-seat-late.rules.
# Install:
#   sudo install -m 0644 udev/55-flintos-calculators.rules /etc/udev/rules.d/
#   sudo udevadm control --reload-rules
#   sudo udevadm trigger --subsystem-match=usb --subsystem-match=hidraw --subsystem-match=tty --subsystem-match=block --subsystem-match=scsi_generic

ACTION=="remove", GOTO="flintos_calculators_end"

# HP 39GII STMP3770 BootROM HID recovery (ON + C)
SUBSYSTEM=="usb", ENV{DEVTYPE}=="usb_device", ATTR{idVendor}=="066f", ATTR{idProduct}=="3770", MODE="0666", TAG+="uaccess", ENV{ID_MM_DEVICE_IGNORE}="1", ENV{ID_MM_PORT_IGNORE}="1"
SUBSYSTEM=="hidraw", KERNEL=="hidraw*", SUBSYSTEMS=="usb", ATTRS{idVendor}=="066f", ATTRS{idProduct}=="3770", MODE="0666", TAG+="uaccess"

# FlintOS / ExistOS USB (HP 39GII CDC+MSC and HP Prime Rev.C FLS2)
SUBSYSTEM=="usb", ENV{DEVTYPE}=="usb_device", ATTR{idVendor}=="cafe", ATTR{idProduct}=="4003", MODE="0666", TAG+="uaccess", ENV{ID_MM_DEVICE_IGNORE}="1", ENV{ID_MM_PORT_IGNORE}="1"
SUBSYSTEM=="tty", SUBSYSTEMS=="usb", ATTRS{idVendor}=="cafe", ATTRS{idProduct}=="4003", MODE="0666", TAG+="uaccess", ENV{ID_MM_PORT_IGNORE}="1"

# FlintOS HP Prime Rev.C HID (FHID v1: OS=4004, Bootloader=4005)
SUBSYSTEM=="usb", ENV{DEVTYPE}=="usb_device", ATTR{idVendor}=="cafe", ATTR{idProduct}=="4004", MODE="0666", TAG+="uaccess", ENV{ID_MM_DEVICE_IGNORE}="1", ENV{ID_MM_PORT_IGNORE}="1"
SUBSYSTEM=="hidraw", KERNEL=="hidraw*", SUBSYSTEMS=="usb", ATTRS{idVendor}=="cafe", ATTRS{idProduct}=="4004", MODE="0666", TAG+="uaccess"
SUBSYSTEM=="usb", ENV{DEVTYPE}=="usb_device", ATTR{idVendor}=="cafe", ATTR{idProduct}=="4005", MODE="0666", TAG+="uaccess", ENV{ID_MM_DEVICE_IGNORE}="1", ENV{ID_MM_PORT_IGNORE}="1"
SUBSYSTEM=="hidraw", KERNEL=="hidraw*", SUBSYSTEMS=="usb", ATTRS{idVendor}=="cafe", ATTRS{idProduct}=="4005", MODE="0666", TAG+="uaccess"

# FlintOS HP 39GII composite CDC + MSC + HID (FHID v1: 4007)
SUBSYSTEM=="usb", ENV{DEVTYPE}=="usb_device", ATTR{idVendor}=="cafe", ATTR{idProduct}=="4007", MODE="0666", TAG+="uaccess", ENV{ID_MM_DEVICE_IGNORE}="1", ENV{ID_MM_PORT_IGNORE}="1"
SUBSYSTEM=="hidraw", KERNEL=="hidraw*", SUBSYSTEMS=="usb", ATTRS{idVendor}=="cafe", ATTRS{idProduct}=="4007", MODE="0666", TAG+="uaccess"
SUBSYSTEM=="tty", SUBSYSTEMS=="usb", ATTRS{idVendor}=="cafe", ATTRS{idProduct}=="4007", MODE="0666", TAG+="uaccess", ENV{ID_MM_PORT_IGNORE}="1"

# FlintOS USB HID (FHID v2: HP 39GII=4008, Prime OS=4009, Prime Bootloader=400A)
SUBSYSTEM=="usb", ENV{DEVTYPE}=="usb_device", ATTR{idVendor}=="cafe", ATTR{idProduct}=="4008", MODE="0666", TAG+="uaccess", ENV{ID_MM_DEVICE_IGNORE}="1", ENV{ID_MM_PORT_IGNORE}="1"
SUBSYSTEM=="hidraw", KERNEL=="hidraw*", SUBSYSTEMS=="usb", ATTRS{idVendor}=="cafe", ATTRS{idProduct}=="4008", MODE="0666", TAG+="uaccess"
SUBSYSTEM=="usb", ENV{DEVTYPE}=="usb_device", ATTR{idVendor}=="cafe", ATTR{idProduct}=="4009", MODE="0666", TAG+="uaccess", ENV{ID_MM_DEVICE_IGNORE}="1", ENV{ID_MM_PORT_IGNORE}="1"
SUBSYSTEM=="hidraw", KERNEL=="hidraw*", SUBSYSTEMS=="usb", ATTRS{idVendor}=="cafe", ATTRS{idProduct}=="4009", MODE="0666", TAG+="uaccess"
SUBSYSTEM=="usb", ENV{DEVTYPE}=="usb_device", ATTR{idVendor}=="cafe", ATTR{idProduct}=="400a", MODE="0666", TAG+="uaccess", ENV{ID_MM_DEVICE_IGNORE}="1", ENV{ID_MM_PORT_IGNORE}="1"
SUBSYSTEM=="hidraw", KERNEL=="hidraw*", SUBSYSTEMS=="usb", ATTRS{idVendor}=="cafe", ATTRS{idProduct}=="400a", MODE="0666", TAG+="uaccess"

# HP Prime G1 (Rev.A / Rev.C) firmware < 8151 HID and Recovery Mass Storage (Symb + Reset)
# Note: BXCBOOT0 Recovery Mode (03f0:0441, "HP Prime update") exposes a virtual SCSI disk
# where blkid/udisks2 probing tail sectors causes a ~7s USB reset loop; skip blkid & udisks2.
SUBSYSTEM=="usb", ENV{DEVTYPE}=="usb_device", ATTR{idVendor}=="03f0", ATTR{idProduct}=="0441", MODE="0666", TAG+="uaccess", ENV{ID_MM_DEVICE_IGNORE}="1", ENV{ID_MM_PORT_IGNORE}="1"
SUBSYSTEM=="hidraw", KERNEL=="hidraw*", SUBSYSTEMS=="usb", ATTRS{idVendor}=="03f0", ATTRS{idProduct}=="0441", MODE="0666", TAG+="uaccess"
SUBSYSTEM=="block", SUBSYSTEMS=="usb", ATTRS{idVendor}=="03f0", ATTRS{idProduct}=="0441", MODE="0666", TAG+="uaccess", ENV{UDEV_DISABLE_PERSISTENT_STORAGE_BLKID_FLAG}="1", ENV{UDISKS_IGNORE}="1", ENV{UDISKS_AUTO}="0"
SUBSYSTEM=="scsi_generic", SUBSYSTEMS=="usb", ATTRS{idVendor}=="03f0", ATTRS{idProduct}=="0441", MODE="0666", TAG+="uaccess"

# HP Prime G1 (Rev.A / Rev.C) firmware >= 8151 HID
SUBSYSTEM=="usb", ENV{DEVTYPE}=="usb_device", ATTR{idVendor}=="03f0", ATTR{idProduct}=="1541", MODE="0666", TAG+="uaccess", ENV{ID_MM_DEVICE_IGNORE}="1", ENV{ID_MM_PORT_IGNORE}="1"
SUBSYSTEM=="hidraw", KERNEL=="hidraw*", SUBSYSTEMS=="usb", ATTRS{idVendor}=="03f0", ATTRS{idProduct}=="1541", MODE="0666", TAG+="uaccess"

# HP Prime G2 (i.MX6ULL) — detected for warning only
SUBSYSTEM=="usb", ENV{DEVTYPE}=="usb_device", ATTR{idVendor}=="03f0", ATTR{idProduct}=="2441", MODE="0666", TAG+="uaccess", ENV{ID_MM_DEVICE_IGNORE}="1", ENV{ID_MM_PORT_IGNORE}="1"
SUBSYSTEM=="hidraw", KERNEL=="hidraw*", SUBSYSTEMS=="usb", ATTRS{idVendor}=="03f0", ATTRS{idProduct}=="2441", MODE="0666", TAG+="uaccess"

LABEL="flintos_calculators_end"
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

    partial void OnShowAllDevicesChanged(bool value) => ApplyEntryFilter();

    public void SetScanResults(IReadOnlyList<UsbDiagnosticEntry> entries)
    {
        _scanEntries = entries;
        ApplyEntryFilter();
    }

    private void ApplyEntryFilter()
    {
        Entries = ShowAllDevices ? _scanEntries : _scanEntries.Where(entry => entry.IsCalculatorRelated).ToArray();
        OnPropertyChanged(nameof(Entries));
        OnPropertyChanged(nameof(EntryCountText));
        OnPropertyChanged(nameof(ShowCalculatorEmptyState));
    }

    [RelayCommand]
    public async Task ScanAsync()
    {
        try
        {
            SetScanResults(await _scanner.ScanAllAsync().ConfigureAwait(true));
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
            "55-flintos-calculators.rules",
            "rules").ConfigureAwait(true);
        if (string.IsNullOrEmpty(savePath)) return;

        await File.WriteAllTextAsync(savePath, UdevRulesContent).ConfigureAwait(true);
        ProbeOutput = $"Saved: {savePath}\nsudo install -m 0644 \"{savePath}\" /etc/udev/rules.d/ && sudo udevadm control --reload-rules && sudo udevadm trigger --subsystem-match=usb --subsystem-match=hidraw --subsystem-match=tty --subsystem-match=block --subsystem-match=scsi_generic";
        _log.Info("Diagnostics", $"Exported udev rules to {savePath}");
    }
}
