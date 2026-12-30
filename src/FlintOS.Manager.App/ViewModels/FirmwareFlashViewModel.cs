using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlintOS.Manager.App.Services;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Services;
using FlintOS.Manager.Devices.Hp39gii;

namespace FlintOS.Manager.App.ViewModels;

public sealed partial class FirmwareFlashViewModel : PageViewModelBase
{
    private readonly IDeviceManagerService _deviceManager;
    private readonly IStoragePickerService _picker;
    private readonly IOperationLogService _log;

    public override string PageKey => "flash";
    public LocalizationService L { get; }
    public Func<string, Func<IProgress<FlashOperationProgress>, CancellationToken, Task>, Task>? RunOperation { get; set; }
    public Func<Task>? RefreshRequested { get; set; }

    public ObservableCollection<string> BundleResults { get; } = new();
    public bool HasBundleResults => BundleResults.Count > 0;

    [ObservableProperty] private DeviceDescriptor? _device;
    [ObservableProperty] private bool _isPrimeSelected;
    [ObservableProperty] private bool _isUnsupportedPrimeG2;
    [ObservableProperty] private bool _isBusy;

    public bool Is39giiSelected => !IsPrimeSelected;
    public bool Is39giiBootRom => Device is { Model: CalculatorModel.Hp39gii, Mode: DeviceConnectionMode.BootRomHid };
    public bool CanBoot39giiRam => Is39giiBootRom &&
                                   Device?.HasCapability(DeviceCapabilities.BootRamLoader) == true &&
                                   !IsBusy && !string.IsNullOrWhiteSpace(OsLoaderPath);
    public bool CanFlash39gii => Device is { Model: CalculatorModel.Hp39gii } &&
                                  Device.HasCapability(DeviceCapabilities.FlashFlintOs) &&
                                  !IsUnsupportedPrimeG2 && !IsBusy;
    public bool CanFlashPrimeRecovery => IsPrimeRecoveryDevice && Device?.HasCapability(DeviceCapabilities.FlashFlintOs) == true && !IsBusy;
    public bool IsPrimeRecoveryDevice => Device is { Model: CalculatorModel.HpPrimeRevC, Mode: DeviceConnectionMode.PrimeRecoveryMsc };
    public bool IsPrimeFls2Device => Device is { Model: CalculatorModel.HpPrimeRevC, Mode: DeviceConnectionMode.PrimeStage2Loader or DeviceConnectionMode.PrimeStage3Os };
    public bool IsPrimeFhidDevice => Device is { Model: CalculatorModel.HpPrimeRevC, Mode: DeviceConnectionMode.FlintHidOs or DeviceConnectionMode.FlintHidBootloader };
    public bool CanPrimeOta => IsPrimeFhidDevice && Device?.HasCapability(DeviceCapabilities.OtaFlash) == true &&
                               !IsBusy && !string.IsNullOrWhiteSpace(PrimeOtaRomPath);
    public bool CanPrimeRamBoot => IsPrimeFhidDevice && Device?.HasCapability(DeviceCapabilities.BootRamLoader) == true &&
                                   !IsBusy && !string.IsNullOrWhiteSpace(PrimeOtaRomPath);
    public bool CanPrimeRebootBootloader => IsPrimeFhidDevice && Device?.HasCapability(DeviceCapabilities.RebootBootloader) == true && !IsBusy;
    public bool CanBootPrimeRam => IsPrimeFls2Device && !IsBusy;
    public bool CanFlashPrimeOs => Device?.HasCapability(DeviceCapabilities.FlashPrimeOs) == true && !IsBusy;
    public bool CanFormatPrimeFat => Device?.HasCapability(DeviceCapabilities.FormatFat) == true && !IsBusy;
    public bool ShowPrimeFhidFormatFat => IsPrimeFhidDevice && Device?.HasCapability(DeviceCapabilities.FormatFat) == true;
    public bool IsPrimeConfirmDestructive => _pendingPrimeAction is PrimePendingAction.FormatFat or PrimePendingAction.RestoreStock;
    public bool IsFlashOsPrimary => IsPrimeFls2Device;
    public bool IsFlashLoaderPrimary => !IsPrimeFls2Device;

    private enum PrimePendingAction
    {
        None = 0,
        FlashLoader,
        RestoreStock,
        FlashOs,
        FormatFat,
    }

    private PrimePendingAction _pendingPrimeAction;

    partial void OnIsBusyChanged(bool value)
    {
        if (value)
        {
            ConfirmFlashVisible = false;
            ConfirmPrimeActionVisible = false;
            ConfirmPrimeOtaVisible = false;
        }
        NotifyActionStates();
    }

    private void NotifyActionStates()
    {
        OnPropertyChanged(nameof(CanFlash39gii));
        OnPropertyChanged(nameof(CanBoot39giiRam));
        OnPropertyChanged(nameof(CanFlashPrimeRecovery));
        OnPropertyChanged(nameof(CanBootPrimeRam));
        OnPropertyChanged(nameof(CanFlashPrimeOs));
        OnPropertyChanged(nameof(CanFormatPrimeFat));
        OnPropertyChanged(nameof(CanPrimeOta));
        OnPropertyChanged(nameof(CanPrimeRamBoot));
        OnPropertyChanged(nameof(CanPrimeRebootBootloader));
    }

    // HP 39GII fields
    [ObservableProperty] private bool _flashOsLoader = true;
    [ObservableProperty] private string _osLoaderPath = string.Empty;
    [ObservableProperty] private bool _flashSystem = true;
    [ObservableProperty] private string _systemPath = string.Empty;
    [ObservableProperty] private bool _rebootAfterFlash = true;
    [ObservableProperty] private bool _confirmFlashVisible;

    // HP Prime Rev.C HID OTA fields
    [ObservableProperty] private string _primeOtaRomPath = string.Empty;
    [ObservableProperty] private bool _primeBootAfterOta = true;
    [ObservableProperty] private bool _confirmPrimeOtaVisible;

    // HP Prime Rev.C fields
    [ObservableProperty] private string _primeLoaderPath = string.Empty;
    [ObservableProperty] private string _primeCustomPayloadPath = string.Empty;
    [ObservableProperty] private bool _primeRebootAfterFlash = true;
    [ObservableProperty] private bool _confirmPrimeActionVisible;
    [ObservableProperty] private string _confirmPrimePrompt = string.Empty;
    [ObservableProperty] private string _primeStockDir = string.Empty;
    [ObservableProperty] private string _primeOutputDir;
    [ObservableProperty] private bool _primeCreateZip = true;

    partial void OnPrimeOtaRomPathChanged(string value) => NotifyActionStates();
    partial void OnOsLoaderPathChanged(string value) => NotifyActionStates();

    [ObservableProperty] private bool _hasProgress;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _progressDetail = string.Empty;

    public FirmwareFlashViewModel(
        IDeviceManagerService deviceManager,
        IStoragePickerService picker,
        IOperationLogService log,
        LocalizationService loc)
    {
        _deviceManager = deviceManager;
        _picker = picker;
        _log = log;
        L = loc;

        _osLoaderPath = FormatHelpers.TryFindDefaultFlintBuildFile("FlintOS-hp39gii-OSLoader.sb") ?? string.Empty;
        _systemPath = FormatHelpers.TryFindDefaultFlintBuildFile("FlintOS-hp39gii.sys") ?? string.Empty;
        _primeLoaderPath = FormatHelpers.TryFindDefaultFlintBuildFile("FlintOS-prime-revc-bootloader.rom") ?? string.Empty;
        _primeCustomPayloadPath = FormatHelpers.TryFindDefaultFlintBuildFile("FLINTOS.ROM") ?? string.Empty;
        _primeOtaRomPath = FormatHelpers.TryFindDefaultFlintBuildFile("FLINTOS.ROM") ?? string.Empty;
        _primeOutputDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "FlintOS-PrimeBundle");
        BundleResults.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasBundleResults));
    }

    partial void OnIsPrimeSelectedChanged(bool value) => OnPropertyChanged(nameof(Is39giiSelected));

    public void SetDevice(DeviceDescriptor? device)
    {
        Device = device;
        IsUnsupportedPrimeG2 = device?.Model == CalculatorModel.HpPrimeG2;
        if (device?.Model == CalculatorModel.HpPrimeRevC)
        {
            IsPrimeSelected = true;
        }
        else if (device?.Model == CalculatorModel.Hp39gii)
        {
            IsPrimeSelected = false;
        }
        ConfirmFlashVisible = false;
        ConfirmPrimeActionVisible = false;
        ConfirmPrimeOtaVisible = false;
        OnPropertyChanged(nameof(IsPrimeRecoveryDevice));
        OnPropertyChanged(nameof(IsPrimeFls2Device));
        OnPropertyChanged(nameof(IsFlashOsPrimary));
        OnPropertyChanged(nameof(IsFlashLoaderPrimary));
        OnPropertyChanged(nameof(IsPrimeFhidDevice));
        OnPropertyChanged(nameof(ShowPrimeFhidFormatFat));
        OnPropertyChanged(nameof(Is39giiBootRom));
        NotifyActionStates();
    }

    public void UpdateProgress(FlashOperationProgress p)
    {
        HasProgress = true;
        ProgressPercent = p.Percentage;
        string stage = L.IsChinese ? LocalizeFlashStage(p.Stage) : p.Stage;
        ProgressDetail = $"{stage}  ·  {p.Message}";
    }

    private static string LocalizeFlashStage(string stage) => stage switch
    {
        "Enter Bootloader" => "进入 Bootloader",
        "RAM Load FLINTOS.ROM" => "加载 FLINTOS.ROM 至 RAM",
        "RAM Boot FLINTOS.ROM" => "RAM 引导 FLINTOS.ROM",
        "Flash NAND" => "写入 NAND",
        "Format FAT16" => "格式化 FAT16",
        "NAND Self-Test" => "NAND 自检",
        "Writing" => "写入中",
        "Reading" => "读取中",
        _ => stage.Replace("Flash ", "烧录 ", StringComparison.Ordinal),
    };

    public void RefreshLocalizedText() => SetDevice(Device);

    [RelayCommand]
    private void Select39gii() => IsPrimeSelected = false;

    [RelayCommand]
    private void SelectPrime() => IsPrimeSelected = true;

    [RelayCommand]
    private async Task BrowseOsLoaderAsync()
    {
        string? file = await _picker.PickOpenFileAsync("OSLoader.sb", ["sb"]).ConfigureAwait(true);
        if (!string.IsNullOrEmpty(file)) OsLoaderPath = file;
    }

    [RelayCommand]
    private async Task BrowseSystemImageAsync()
    {
        string? file = await _picker.PickOpenFileAsync("FlintOS.sys", ["sys", "bin"]).ConfigureAwait(true);
        if (!string.IsNullOrEmpty(file)) SystemPath = file;
    }

    [RelayCommand]
    private void AutoFill39giiBuild()
    {
        OsLoaderPath = FormatHelpers.TryFindDefaultFlintBuildFile("FlintOS-hp39gii-OSLoader.sb") ?? OsLoaderPath;
        SystemPath = FormatHelpers.TryFindDefaultFlintBuildFile("FlintOS-hp39gii.sys") ?? SystemPath;
        _log.Info("Flash", "Loaded local HP 39GII build paths.");
    }

    [RelayCommand]
    private void RequestFlashConfirmation()
    {
        if (CanFlash39gii) ConfirmFlashVisible = true;
    }

    [RelayCommand]
    private void CancelFlashConfirmation() => ConfirmFlashVisible = false;

    [RelayCommand]
    private async Task ConfirmFlashAsync()
    {
        ConfirmFlashVisible = false;
        if (Device is null || RunOperation is null) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        var images = new List<FirmwareImageItem>();
        if (FlashOsLoader && !string.IsNullOrWhiteSpace(OsLoaderPath))
        {
            images.Add(new FirmwareImageItem("OSLoader.sb", OsLoaderPath, Hp39giiFlashLayout.OsLoaderPage, IsBootImage: true, Enabled: true));
        }
        if (FlashSystem && !string.IsNullOrWhiteSpace(SystemPath))
        {
            images.Add(new FirmwareImageItem("FlintOS.sys", SystemPath, Hp39giiFlashLayout.SystemPage, IsBootImage: false, Enabled: true));
        }

        var spec = new FirmwarePackageSpec(Device.Model, images, BootLoaderToRamFirst: false, RebootAfterFlash);
        HasProgress = true;
        ProgressPercent = 0;

        await RunOperation(L.NavFlash, async (progress, ct) =>
        {
            var res = await backend.FlashFirmwareAsync(Device, spec, progress, ct).ConfigureAwait(true);
            if (!res.Success) throw new IOException(res.Message);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task BrowsePrimeLoaderAsync()
    {
        string? file = await _picker.PickOpenFileAsync("FlintOS Bootloader (.rom)", ["rom", "bin"]).ConfigureAwait(true);
        if (!string.IsNullOrEmpty(file)) PrimeLoaderPath = file;
    }

    [RelayCommand]
    private async Task BrowsePrimeStockZipAsync()
    {
        string? file = await _picker.PickOpenFileAsync(L.StockDir, ["zip"]).ConfigureAwait(true);
        if (!string.IsNullOrEmpty(file)) PrimeStockDir = file;
    }

    [RelayCommand]
    private async Task BrowsePrimeOtaRomAsync()
    {
        string? file = await _picker.PickOpenFileAsync("FLINTOS.ROM", ["rom", "bin"]).ConfigureAwait(true);
        if (!string.IsNullOrEmpty(file)) PrimeOtaRomPath = file;
    }

    [RelayCommand]
    private void RequestPrimeOtaConfirmation()
    {
        if (CanPrimeOta) ConfirmPrimeOtaVisible = true;
    }

    [RelayCommand]
    private void CancelPrimeOtaConfirmation() => ConfirmPrimeOtaVisible = false;

    [RelayCommand]
    private async Task ConfirmPrimeOtaAsync()
    {
        ConfirmPrimeOtaVisible = false;
        if (Device is null || RunOperation is null || !CanPrimeOta) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        HasProgress = true;
        ProgressPercent = 0;
        var targetDevice = Device;
        string romPath = PrimeOtaRomPath;
        bool bootAfter = PrimeBootAfterOta;

        await RunOperation(L.PrimeOtaFlash, async (progress, ct) =>
        {
            var res = await backend.OtaFlashAsync(targetDevice, romPath, bootAfter, progress, ct).ConfigureAwait(true);
            if (!res.Success) throw new IOException(res.Message);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task PrimeRamBootAsync()
    {
        if (Device is null || RunOperation is null || !CanPrimeRamBoot) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        HasProgress = true;
        ProgressPercent = 0;
        var targetDevice = Device;
        string romPath = PrimeOtaRomPath;

        await RunOperation(L.PrimeRamBoot, async (progress, ct) =>
        {
            var res = await backend.BootRamLoaderAsync(targetDevice, romPath, progress, ct).ConfigureAwait(true);
            if (!res.Success) throw new IOException(res.Message);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task PrimeRebootBootloaderAsync()
    {
        if (Device is null || RunOperation is null || !CanPrimeRebootBootloader) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        var targetDevice = Device;
        await RunOperation(L.EnterBootloader, async (_, ct) =>
        {
            var res = await backend.RebootToBootloaderAsync(targetDevice, ct).ConfigureAwait(true);
            if (!res.Success) throw new IOException(res.Message);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task Boot39giiRamAsync()
    {
        if (!CanBoot39giiRam || Device is not { } device || RunOperation is null) return;
        var backend = _deviceManager.GetBackend(device);
        if (backend is null) return;
        string path = OsLoaderPath;
        await RunOperation(L.BootRam, async (progress, ct) =>
        {
            var res = await backend.BootRamLoaderAsync(device, path, progress, ct).ConfigureAwait(true);
            if (!res.Success) throw new IOException(res.Message);
        }).ConfigureAwait(true);
        if (RefreshRequested is not null) await RefreshRequested().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task BrowsePrimeStockDirAsync()
    {
        string? folder = await _picker.PickFolderAsync(L.StockDir).ConfigureAwait(true);
        if (!string.IsNullOrEmpty(folder)) PrimeStockDir = folder;
    }

    [RelayCommand]
    private async Task BrowsePrimePayloadAsync()
    {
        string? file = await _picker.PickOpenFileAsync("FLINTOS.ROM", ["rom", "bin"]).ConfigureAwait(true);
        if (!string.IsNullOrEmpty(file)) PrimeCustomPayloadPath = file;
    }

    [RelayCommand]
    private void AutoFillPrimeBuild()
    {
        PrimeLoaderPath = FormatHelpers.TryFindDefaultFlintBuildFile("FlintOS-prime-revc-bootloader.rom") ?? PrimeLoaderPath;
        PrimeOtaRomPath = FormatHelpers.TryFindDefaultFlintBuildFile("FLINTOS.ROM") ?? PrimeOtaRomPath;
        PrimeCustomPayloadPath = FormatHelpers.TryFindDefaultFlintBuildFile("FLINTOS.ROM") ?? PrimeCustomPayloadPath;
        _log.Info("Flash", "Loaded local HP Prime Rev.C build paths.");
    }

    [RelayCommand]
    private void RequestPrimeFlashLoader()
    {
        if (!CanFlashPrimeRecovery) return;
        _pendingPrimeAction = PrimePendingAction.FlashLoader;
        OnPropertyChanged(nameof(IsPrimeConfirmDestructive));
        ConfirmPrimePrompt = L.ConfirmPrimeFlashPrompt;
        ConfirmPrimeActionVisible = true;
    }

    [RelayCommand]
    private void RequestPrimeRestoreStock()
    {
        if (!CanFlashPrimeRecovery) return;
        _pendingPrimeAction = PrimePendingAction.RestoreStock;
        OnPropertyChanged(nameof(IsPrimeConfirmDestructive));
        ConfirmPrimePrompt = L.ConfirmPrimeRestorePrompt;
        ConfirmPrimeActionVisible = true;
    }

    [RelayCommand]
    private void RequestPrimeFlashOs()
    {
        if (!CanFlashPrimeOs) return;
        _pendingPrimeAction = PrimePendingAction.FlashOs;
        OnPropertyChanged(nameof(IsPrimeConfirmDestructive));
        ConfirmPrimePrompt = L.ConfirmPrimeFlashOsPrompt;
        ConfirmPrimeActionVisible = true;
    }

    [RelayCommand]
    private void RequestPrimeFormatFat()
    {
        if (!CanFormatPrimeFat) return;
        _pendingPrimeAction = PrimePendingAction.FormatFat;
        OnPropertyChanged(nameof(IsPrimeConfirmDestructive));
        ConfirmPrimePrompt = L.ConfirmPrimeFormatFatPrompt;
        ConfirmPrimeActionVisible = true;
    }

    [RelayCommand]
    private void CancelPrimeAction()
    {
        _pendingPrimeAction = PrimePendingAction.None;
        OnPropertyChanged(nameof(IsPrimeConfirmDestructive));
        ConfirmPrimeActionVisible = false;
    }

    [RelayCommand]
    private async Task ConfirmPrimeActionAsync()
    {
        var action = _pendingPrimeAction;
        _pendingPrimeAction = PrimePendingAction.None;
        ConfirmPrimeActionVisible = false;
        if (action == PrimePendingAction.None || Device is null || RunOperation is null) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        HasProgress = true;
        ProgressPercent = 0;

        switch (action)
        {
            case PrimePendingAction.FormatFat:
                await RunOperation(L.FormatFat, async (progress, ct) =>
                {
                    var res = await backend.FormatFatAsync(Device, progress, ct).ConfigureAwait(true);
                    if (!res.Success) throw new IOException(res.Message);
                    if (RefreshRequested is not null) await RefreshRequested().ConfigureAwait(true);
                }).ConfigureAwait(true);
                break;

            case PrimePendingAction.FlashOs:
            {
                var spec = new FirmwarePackageSpec(
                    CalculatorModel.HpPrimeRevC,
                    Array.Empty<FirmwareImageItem>(),
                    BootLoaderToRamFirst: false,
                    RebootAfterFlash: PrimeRebootAfterFlash,
                    CustomPayloadPath: PrimeCustomPayloadPath,
                    FlashOsToNand: true);
                await RunOperation(L.FlashOs, async (progress, ct) =>
                {
                    var res = await backend.FlashFirmwareAsync(Device, spec, progress, ct).ConfigureAwait(true);
                    if (!res.Success) throw new IOException(res.Message);
                    if (PrimeRebootAfterFlash) await Task.Delay(800, ct).ConfigureAwait(true);
                    if (RefreshRequested is not null) await RefreshRequested().ConfigureAwait(true);
                }).ConfigureAwait(true);
                break;
            }

            case PrimePendingAction.FlashLoader:
            case PrimePendingAction.RestoreStock:
            {
                bool restoreStock = action == PrimePendingAction.RestoreStock;
                var spec = new FirmwarePackageSpec(
                    CalculatorModel.HpPrimeRevC,
                    Array.Empty<FirmwareImageItem>(),
                    BootLoaderToRamFirst: false,
                    RebootAfterFlash: PrimeRebootAfterFlash,
                    StockFirmwareDirectory: restoreStock ? PrimeStockDir : null,
                    Stage2LoaderPath: restoreStock ? null : PrimeLoaderPath,
                    RestoreStockFromSource: restoreStock);
                string opName = restoreStock ? L.RestoreStock : L.FlashLoader;
                await RunOperation(opName, async (progress, ct) =>
                {
                    var res = await backend.FlashFirmwareAsync(Device, spec, progress, ct).ConfigureAwait(true);
                    if (!res.Success) throw new IOException(res.Message);
                    if (PrimeRebootAfterFlash) await Task.Delay(800, ct).ConfigureAwait(true);
                    if (RefreshRequested is not null) await RefreshRequested().ConfigureAwait(true);
                }).ConfigureAwait(true);
                break;
            }
        }
    }

    [RelayCommand]
    private async Task BootPrimeRamAsync()
    {
        if (!CanBootPrimeRam || Device is null || RunOperation is null) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        HasProgress = true;
        ProgressPercent = 0;
        await RunOperation(L.BootRam, async (progress, ct) =>
        {
            var res = await backend.BootRamLoaderAsync(Device, PrimeCustomPayloadPath, progress, ct).ConfigureAwait(true);
            if (!res.Success) throw new IOException(res.Message);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task BrowsePrimeOutputDirAsync()
    {
        string? folder = await _picker.PickFolderAsync(L.OutputDirectory).ConfigureAwait(true);
        if (!string.IsNullOrEmpty(folder)) PrimeOutputDir = folder;
    }

    [RelayCommand]
    private async Task StagePrimeBundleAsync()
    {
        if (RunOperation is null) return;
        var backend = _deviceManager.GetBackend(CalculatorModel.HpPrimeRevC);
        if (backend is null) return;

        string? outZip = PrimeCreateZip && !string.IsNullOrWhiteSpace(PrimeOutputDir)
            ? Path.Combine(PrimeOutputDir, "FlintOS-Prime-RevC-Bundle.zip")
            : null;

        var spec = new FirmwarePackageSpec(
            CalculatorModel.HpPrimeRevC,
            Array.Empty<FirmwareImageItem>(),
            BootLoaderToRamFirst: false,
            RebootAfterFlash: false,
            StockFirmwareDirectory: PrimeStockDir,
            CustomPayloadPath: string.IsNullOrWhiteSpace(PrimeCustomPayloadPath) ? null : PrimeCustomPayloadPath,
            OutputDirectory: PrimeOutputDir,
            Stage2LoaderPath: string.IsNullOrWhiteSpace(PrimeLoaderPath) ? null : PrimeLoaderPath,
            OutputZipPath: outZip);

        HasProgress = true;
        ProgressPercent = 0;
        await RunOperation(L.StageBundle, async (progress, ct) =>
        {
            var res = await backend.BundleFirmwareAsync(spec, progress, ct).ConfigureAwait(true);
            if (!res.Success) throw new IOException(res.Message);
            BundleResults.Clear();
            foreach (var f in res.VerifiedFiles)
            {
                BundleResults.Add(f);
            }
            OnPropertyChanged(nameof(HasBundleResults));
        }).ConfigureAwait(true);
    }
}
