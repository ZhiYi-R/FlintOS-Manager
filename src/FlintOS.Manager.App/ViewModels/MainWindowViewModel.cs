using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Styling;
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
    private CancellationTokenSource? _activeCts;

    public LocalizationService L { get; }
    public OverviewViewModel OverviewVm { get; }
    public FlashBackupViewModel BackupVm { get; }
    public FirmwareFlashViewModel FlashVm { get; }
    public FileManagerViewModel FilesVm { get; }
    public DiagnosticsViewModel DiagnosticsVm { get; }

    public ObservableCollection<NavItem> NavItems { get; } = new();
    public ObservableCollection<DeviceDescriptor> Devices { get; } = new();
    public ObservableCollection<DisplayLogLine> LogLines { get; } = new();

    [ObservableProperty] private NavItem? _selectedNavItem;
    [ObservableProperty] private PageViewModelBase? _currentPage;
    [ObservableProperty] private DeviceDescriptor? _selectedDevice;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isConsoleExpanded;
    [ObservableProperty] private bool _isDarkTheme;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _statusMessage = "就绪";

    public IBrush ConnectionDotBrush =>
        SelectedDevice is null
            ? Brushes.Gray
            : new SolidColorBrush(Color.Parse("#3BB346"));

    public string ThemeToggleLabel => IsDarkTheme ? L.T("浅色", "Light") : L.T("深色", "Dark");

    public MainWindowViewModel(
        IDeviceManagerService deviceManager,
        IOperationLogService log,
        LocalizationService loc,
        OverviewViewModel overviewVm,
        FlashBackupViewModel backupVm,
        FirmwareFlashViewModel flashVm,
        FileManagerViewModel filesVm,
        DiagnosticsViewModel diagnosticsVm)
    {
        _deviceManager = deviceManager;
        _log = log;
        L = loc;
        OverviewVm = overviewVm;
        BackupVm = backupVm;
        FlashVm = flashVm;
        FilesVm = filesVm;
        DiagnosticsVm = diagnosticsVm;

        BuildNavItems();
        SelectedNavItem = NavItems.FirstOrDefault();

        Devices.CollectionChanged += (_, _) => UpdateIdleStatus();
        _log.EntryAdded += OnLogEntryAdded;
        _log.Info("App", L.T("FlintOS Manager 已就绪", "FlintOS Manager ready."));

        WireContextActions();
        UpdateIdleStatus();
    }

    private void UpdateIdleStatus()
    {
        if (IsBusy) return;
        StatusMessage = Devices.Count == 0
            ? L.NoDevicePlaceholder
            : L.T($"已连接 {Devices.Count} 台设备", $"{Devices.Count} device(s)");
    }

    private void WireContextActions()
    {
        OverviewVm.RunOperation = RunTrackedOperationAsync;
        OverviewVm.RefreshRequested = () => RefreshDevicesAsync();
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
        NavItems.Add(new NavItem("overview", L.NavOverview, UiIcons.Overview));
        NavItems.Add(new NavItem("backup", L.NavBackup, UiIcons.Backup));
        NavItems.Add(new NavItem("flash", L.NavFlash, UiIcons.Flash));
        NavItems.Add(new NavItem("files", L.NavFiles, UiIcons.Files));
        NavItems.Add(new NavItem("diagnostics", L.NavDiagnostics, UiIcons.Diagnostics));
        SelectedNavItem = NavItems.FirstOrDefault(n => n.Key == prevKey) ?? NavItems[0];
    }

    partial void OnSelectedNavItemChanged(NavItem? value)
    {
        CurrentPage = value?.Key switch
        {
            "backup" => BackupVm,
            "flash" => FlashVm,
            "files" => FilesVm,
            "diagnostics" => DiagnosticsVm,
            _ => OverviewVm,
        };
    }

    partial void OnIsBusyChanged(bool value)
    {
        OverviewVm.IsBusy = value;
        BackupVm.IsBusy = value;
        FlashVm.IsBusy = value;
        DiagnosticsVm.IsBusy = value;
    }

    partial void OnSelectedDeviceChanged(DeviceDescriptor? value)
    {
        OnPropertyChanged(nameof(ConnectionDotBrush));
        OverviewVm.SetDevice(value);
        BackupVm.SetDevice(value);
        FlashVm.SetDevice(value);
        FilesVm.SetDevice(value);
        DiagnosticsVm.SetDevice(value);
    }

    partial void OnIsDarkThemeChanged(bool value)
    {
        if (Avalonia.Application.Current is not null)
        {
            Avalonia.Application.Current.RequestedThemeVariant = value
                ? ThemeVariant.Dark
                : ThemeVariant.Light;
        }
        OnPropertyChanged(nameof(ThemeToggleLabel));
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
    private void ToggleTheme() => IsDarkTheme = !IsDarkTheme;

    [RelayCommand]
    private void ToggleLanguage()
    {
        L.ToggleLanguage();
        BuildNavItems();
        OnPropertyChanged(nameof(ThemeToggleLabel));
        UpdateIdleStatus();
        OverviewVm.RefreshLocalizedText();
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
