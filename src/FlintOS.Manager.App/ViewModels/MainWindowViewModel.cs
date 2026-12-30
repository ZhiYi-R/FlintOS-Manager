using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlintOS.Manager.App.Services;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Services;

namespace FlintOS.Manager.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly IDeviceManagerService _deviceManager;
    private readonly IOperationLogService _log;
    private readonly IThemeService _themeService;
    private readonly IUserSettingsService _settingsService;
    private CancellationTokenSource? _activeCts;
    private bool _syncingNav;
    private bool _suppressThemeSync;

    public LocalizationService L { get; }
    public OverviewViewModel OverviewVm { get; }
    public RemoteCalcViewModel RemoteCalcVm { get; }
    public FlashBackupViewModel BackupVm { get; }
    public FirmwareFlashViewModel FlashVm { get; }
    public FileManagerViewModel FilesVm { get; }
    public DiagnosticsViewModel DiagnosticsVm { get; }

    public ObservableCollection<NavItem> NavItems { get; } = new();
    public ObservableCollection<NavItem> DeviceNavItems { get; } = new();
    public ObservableCollection<NavItem> ToolNavItems { get; } = new();
    public ObservableCollection<DeviceDescriptor> Devices { get; } = new();
    public ObservableCollection<DisplayLogLine> LogLines { get; } = new();

    [ObservableProperty] private NavItem? _selectedNavItem;
    [ObservableProperty] private NavItem? _selectedDeviceNavItem;
    [ObservableProperty] private NavItem? _selectedToolNavItem;
    [ObservableProperty] private PageViewModelBase? _currentPage;
    [ObservableProperty] private DeviceDescriptor? _selectedDevice;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isConsoleExpanded;
    [ObservableProperty] private bool _isDarkTheme;
    [ObservableProperty] private AppThemeMode _themeMode = AppThemeMode.Light;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _statusMessage = "就绪";

    public bool HasDevice => SelectedDevice is not null;
    public string DeviceModeBadgeText => SelectedDevice is null
        ? string.Empty
        : (SelectedDevice.Model == CalculatorModel.HpPrimeG2
            ? L.T("G2 不支持", "G2 Unsupported")
            : FormatHelpers.FormatMode(SelectedDevice.Mode));

    public bool IsToneDanger => SelectedDevice?.Model == CalculatorModel.HpPrimeG2;
    public bool IsToneWarning => !IsToneDanger && (IsBusy || SelectedDevice?.Mode is
        DeviceConnectionMode.BootRomHid or DeviceConnectionMode.PrimeRecoveryMsc or DeviceConnectionMode.PrimeRecoveryHid);
    public bool IsToneInfo => !IsToneDanger && !IsToneWarning && SelectedDevice?.Mode is
        DeviceConnectionMode.EdbLoader or DeviceConnectionMode.PrimeStage2Loader or DeviceConnectionMode.FlintHidBootloader or DeviceConnectionMode.PrimeNormalHid;
    public bool IsToneSuccess => !IsToneDanger && !IsToneWarning && !IsToneInfo && SelectedDevice is not null;

    public int AlertLogCount => LogLines.Count(l => l.IsWarning || l.IsError);
    public bool HasAlertLogs => AlertLogCount > 0;
    public string AlertLogCountText => AlertLogCount.ToString();

    public string ThemeToggleLabel => ThemeMode switch
    {
        AppThemeMode.Dark => L.ThemeDark,
        AppThemeMode.System => L.ThemeAuto,
        _ => L.ThemeLight,
    };

    public string ThemeIconData => ThemeMode switch
    {
        AppThemeMode.Dark => UiIcons.Moon,
        AppThemeMode.System => UiIcons.Monitor,
        _ => UiIcons.Sun,
    };

    public MainWindowViewModel(
        IDeviceManagerService deviceManager,
        IOperationLogService log,
        LocalizationService loc,
        OverviewViewModel overviewVm,
        RemoteCalcViewModel remoteCalcVm,
        FlashBackupViewModel backupVm,
        FirmwareFlashViewModel flashVm,
        FileManagerViewModel filesVm,
        DiagnosticsViewModel diagnosticsVm,
        IThemeService? themeService = null,
        IUserSettingsService? settingsService = null)
    {
        _deviceManager = deviceManager;
        _log = log;
        _settingsService = settingsService ?? new InMemoryUserSettingsService();
        _themeService = themeService ?? new ThemeService(_settingsService);
        L = loc;
        OverviewVm = overviewVm;
        RemoteCalcVm = remoteCalcVm;
        BackupVm = backupVm;
        FlashVm = flashVm;
        FilesVm = filesVm;
        DiagnosticsVm = diagnosticsVm;

        BuildNavItems();
        SelectedNavItem = NavItems.FirstOrDefault();

        Devices.CollectionChanged += (_, _) => UpdateIdleStatus();
        LogLines.CollectionChanged += (_, _) => NotifyLogBadges();
        _log.EntryAdded += OnLogEntryAdded;
        _log.Info("App", L.T("FlintOS Manager 已就绪", "FlintOS Manager ready."));

        WireContextActions();
        UpdateIdleStatus();
    }

    public void RestorePersistedSettings()
    {
        var saved = _settingsService.Load();
        if (saved.IsChinese != L.IsChinese)
        {
            L.IsChinese = saved.IsChinese;
            RefreshAllLocalization();
        }
        ThemeMode = saved.ThemeMode;
        _themeService.Apply(saved.ThemeMode, persist: false);
        _suppressThemeSync = true;
        IsDarkTheme = _themeService.IsDarkEffective;
        _suppressThemeSync = false;
        OnPropertyChanged(nameof(ThemeToggleLabel));
        OnPropertyChanged(nameof(ThemeIconData));
    }

    private void NotifyLogBadges()
    {
        OnPropertyChanged(nameof(AlertLogCount));
        OnPropertyChanged(nameof(HasAlertLogs));
        OnPropertyChanged(nameof(AlertLogCountText));
    }

    private void NotifyDeviceTones()
    {
        OnPropertyChanged(nameof(HasDevice));
        OnPropertyChanged(nameof(DeviceModeBadgeText));
        OnPropertyChanged(nameof(IsToneDanger));
        OnPropertyChanged(nameof(IsToneWarning));
        OnPropertyChanged(nameof(IsToneInfo));
        OnPropertyChanged(nameof(IsToneSuccess));
    }

    private void UpdateIdleStatus()
    {
        if (IsBusy) return;
        StatusMessage = Devices.Count == 0
            ? L.NoDevicePlaceholder
            : L.T($"已连接 {Devices.Count} 台设备 · 就绪", $"{Devices.Count} device(s) · Ready");
    }

    private void WireContextActions()
    {
        OverviewVm.RunOperation = RunTrackedOperationAsync;
        OverviewVm.RefreshRequested = () => RefreshDevicesAsync();
        RemoteCalcVm.RunOperation = RunTrackedOperationAsync;
        BackupVm.RunOperation = RunTrackedOperationAsync;
        FlashVm.RunOperation = RunTrackedOperationAsync;
        FlashVm.RefreshRequested = () => RefreshDevicesAsync();
        FilesVm.RunOperation = RunTrackedOperationAsync;
        DiagnosticsVm.RunOperation = RunTrackedOperationAsync;
        DiagnosticsVm.RefreshRequested = () => RefreshDevicesAsync();
    }

    private void BuildNavItems()
    {
        string prevKey = SelectedNavItem?.Key ?? "overview";
        NavItems.Clear();
        DeviceNavItems.Clear();
        ToolNavItems.Clear();

        var items = new[]
        {
            new NavItem("overview", L.NavOverview, UiIcons.Overview, "device"),
            new NavItem("backup", L.NavBackup, UiIcons.Backup, "device"),
            new NavItem("flash", L.NavFlash, UiIcons.Flash, "device"),
            new NavItem("files", L.NavFiles, UiIcons.Files, "tools"),
            new NavItem("calc", L.NavRemoteCalc, UiIcons.Calc, "tools"),
            new NavItem("diagnostics", L.NavDiagnostics, UiIcons.Diagnostics, "tools"),
        };

        foreach (var item in items)
        {
            NavItems.Add(item);
            if (item.Group == "device") DeviceNavItems.Add(item);
            else ToolNavItems.Add(item);
        }

        SelectedNavItem = NavItems.FirstOrDefault(n => n.Key == prevKey) ?? NavItems[0];
    }

    partial void OnSelectedNavItemChanged(NavItem? value)
    {
        if (!_syncingNav)
        {
            _syncingNav = true;
            SelectedDeviceNavItem = value?.Group == "device" ? value : null;
            SelectedToolNavItem = value?.Group == "tools" ? value : null;
            _syncingNav = false;
        }

        CurrentPage = value?.Key switch
        {
            "calc" => RemoteCalcVm,
            "backup" => BackupVm,
            "flash" => FlashVm,
            "files" => FilesVm,
            "diagnostics" => DiagnosticsVm,
            _ => OverviewVm,
        };
    }

    partial void OnSelectedDeviceNavItemChanged(NavItem? value)
    {
        if (_syncingNav || value is null) return;
        _syncingNav = true;
        SelectedToolNavItem = null;
        SelectedNavItem = value;
        _syncingNav = false;
    }

    partial void OnSelectedToolNavItemChanged(NavItem? value)
    {
        if (_syncingNav || value is null) return;
        _syncingNav = true;
        SelectedDeviceNavItem = null;
        SelectedNavItem = value;
        _syncingNav = false;
    }

    partial void OnIsBusyChanged(bool value)
    {
        OverviewVm.IsBusy = value;
        RemoteCalcVm.IsBusy = value;
        BackupVm.IsBusy = value;
        FlashVm.IsBusy = value;
        DiagnosticsVm.IsBusy = value;
        NotifyDeviceTones();
    }

    partial void OnSelectedDeviceChanged(DeviceDescriptor? value)
    {
        NotifyDeviceTones();
        OverviewVm.SetDevice(value);
        RemoteCalcVm.SetDevice(value);
        BackupVm.SetDevice(value);
        FlashVm.SetDevice(value);
        FilesVm.SetDevice(value);
        DiagnosticsVm.SetDevice(value);
    }

    partial void OnIsDarkThemeChanged(bool value)
    {
        if (_suppressThemeSync) return;
        var mode = value ? AppThemeMode.Dark : AppThemeMode.Light;
        ThemeMode = mode;
        _themeService.Apply(mode, persist: false);
        OnPropertyChanged(nameof(ThemeToggleLabel));
        OnPropertyChanged(nameof(ThemeIconData));
    }

    partial void OnThemeModeChanged(AppThemeMode value)
    {
        OnPropertyChanged(nameof(ThemeToggleLabel));
        OnPropertyChanged(nameof(ThemeIconData));
    }

    [RelayCommand]
    public async Task RefreshDevicesAsync()
    {
        try
        {
            StatusMessage = L.T("扫描中...", "Scanning...");
            string? prevId = SelectedDevice?.Id;
            var found = await _deviceManager.RefreshDevicesAsync().ConfigureAwait(true);

            Devices.Clear();
            foreach (var d in found)
            {
                Devices.Add(d);
            }

            SelectedDevice = found.FirstOrDefault(d => d.Id == prevId) ?? found.FirstOrDefault();
            UpdateIdleStatus();
            await DiagnosticsVm.ScanAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Error("App", $"Device scan failed: {ex.Message}");
            StatusMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void CancelActiveOperation()
    {
        _activeCts?.Cancel();
        _log.Warn("App", "Cancellation requested.");
    }

    [RelayCommand]
    private void ToggleConsole() => IsConsoleExpanded = !IsConsoleExpanded;

    [RelayCommand]
    private void ToggleTheme()
    {
        var next = _themeService.CycleNext();
        ThemeMode = next;
        _suppressThemeSync = true;
        IsDarkTheme = _themeService.IsDarkEffective;
        _suppressThemeSync = false;
        OnPropertyChanged(nameof(ThemeToggleLabel));
        OnPropertyChanged(nameof(ThemeIconData));
    }

    [RelayCommand]
    private void ToggleLanguage()
    {
        L.ToggleLanguage();
        var prev = _settingsService.Load();
        _settingsService.Save(prev with { IsChinese = L.IsChinese });
        RefreshAllLocalization();
    }

    private void RefreshAllLocalization()
    {
        BuildNavItems();
        OnPropertyChanged(nameof(ThemeToggleLabel));
        NotifyDeviceTones();
        UpdateIdleStatus();
        OverviewVm.RefreshLocalizedText();
        RemoteCalcVm.RefreshLocalizedText();
        BackupVm.RefreshLocalizedText();
        FlashVm.RefreshLocalizedText();
        FilesVm.RefreshLocalizedText();
        DiagnosticsVm.RefreshLocalizedText();
    }

    [RelayCommand]
    private void ClearLogs()
    {
        _log.Clear();
        LogLines.Clear();
    }

    public string ExportLogsText() => _log.ExportAsText();

    public async Task RunTrackedOperationAsync(
        string title,
        Func<IProgress<FlashOperationProgress>, CancellationToken, Task> action)
    {
        if (IsBusy)
        {
            _log.Warn("App", "Another operation is already running.");
            return;
        }

        IsBusy = true;
        ProgressPercent = 0;
        StatusMessage = title;
        _activeCts = new CancellationTokenSource();

        var progress = new Progress<FlashOperationProgress>(p =>
        {
            ProgressPercent = p.Percentage;
            StatusMessage = $"{p.Stage} · {p.Message}";
            BackupVm.UpdateProgress(p);
            FlashVm.UpdateProgress(p);
        });

        try
        {
            await _deviceManager.ExecuteExclusiveAsync<bool>(
                async ct =>
                {
                    await Dispatcher.UIThread.InvokeAsync(() => action(progress, ct)).ConfigureAwait(false);
                    return true;
                },
                _activeCts.Token).ConfigureAwait(true);
            StatusMessage = L.T($"{title}完成", $"{title} done");
            ProgressPercent = 100;
        }
        catch (OperationCanceledException)
        {
            _log.Warn("App", $"{title} cancelled.");
            StatusMessage = L.T("已取消", "Cancelled");
        }
        catch (Exception ex)
        {
            _log.Error("App", $"{title} failed: {ex.Message}");
            StatusMessage = ex.Message;
        }
        finally
        {
            _activeCts.Dispose();
            _activeCts = null;
            IsBusy = false;
        }
    }

    private void OnLogEntryAdded(object? sender, OperationLogEntry entry)
    {
        var line = new DisplayLogLine(
            entry.Timestamp.LocalDateTime.ToString("HH:mm:ss"),
            entry.Level switch { LogLevel.Warning => "WRN", LogLevel.Error => "ERR", _ => "INF" },
            entry.Source,
            entry.Message,
            entry.Level == LogLevel.Warning,
            entry.Level == LogLevel.Error);

        void Append()
        {
            if (LogLines.Count >= 500)
            {
                LogLines.RemoveAt(0);
            }
            LogLines.Add(line);
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Append();
        }
        else
        {
            Dispatcher.UIThread.Post(Append);
        }
    }
}
