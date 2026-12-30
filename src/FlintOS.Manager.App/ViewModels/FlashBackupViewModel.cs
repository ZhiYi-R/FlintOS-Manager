using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlintOS.Manager.App.Services;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Services;

namespace FlintOS.Manager.App.ViewModels;

public sealed record BackupRow(
    FlashBackupArchiveEntry Entry,
    string CreatedText,
    string ModelText,
    string KindText,
    string SizeText,
    string RangeText,
    string BadEccText,
    string ShortSha)
{
    public bool HasBadEcc => BadEccText != "0" && BadEccText != "-";
}

public sealed partial class FlashBackupViewModel : PageViewModelBase
{
    private readonly IDeviceManagerService _deviceManager;
    private readonly IBackupArchiveService _archives;
    private readonly IStoragePickerService _picker;
    private readonly IOperationLogService _log;

    public override string PageKey => "backup";
    public LocalizationService L { get; }
    public Func<string, Func<IProgress<FlashOperationProgress>, CancellationToken, Task>, Task>? RunOperation { get; set; }

    public ObservableCollection<BackupRow> Archives { get; } = new();

    [ObservableProperty] private DeviceDescriptor? _device;
    [ObservableProperty] private string _outputDirectory;
    [ObservableProperty] private string _ramLoaderPath = string.Empty;
    [ObservableProperty] private bool _useCustomBlockRange;
    [ObservableProperty] private string _startBlockText = "0";
    [ObservableProperty] private string _blockCountText = "1024";
    [ObservableProperty] private bool _allowProtectedRestore;
    [ObservableProperty] private bool _confirmRestoreVisible;
    [ObservableProperty] private BackupRow? _selectedArchive;
    [ObservableProperty] private bool _hasProgress;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _telemetryText = string.Empty;
    [ObservableProperty] private bool _isRawSupported;
    [ObservableProperty] private bool _isRestoreSupported;
    [ObservableProperty] private bool _canBackup;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _showRamLoaderRow;

    public bool CanStartBackupNow => CanBackup && !IsBusy;
    public bool CanRestoreNow => IsRestoreSupported && !IsBusy && SelectedArchive is not null;
    public bool CanVerifySelected => !IsBusy && SelectedArchive is not null;
    public bool CanToggleProtectedRestore => Device?.Mode == DeviceConnectionMode.EdbLoader;
    public bool IsHighDangerRestore => CanToggleProtectedRestore && AllowProtectedRestore;
    public string ActiveRestorePrompt => IsHighDangerRestore ? L.ConfirmRestoreDangerPrompt : L.ConfirmRestorePrompt;
    public string ArchiveCountText => Archives.Count.ToString();

    partial void OnIsBusyChanged(bool value)
    {
        if (value) ConfirmRestoreVisible = false;
        OnPropertyChanged(nameof(CanStartBackupNow));
        OnPropertyChanged(nameof(CanRestoreNow));
        OnPropertyChanged(nameof(CanVerifySelected));
    }

    partial void OnSelectedArchiveChanged(BackupRow? value)
    {
        OnPropertyChanged(nameof(CanRestoreNow));
        OnPropertyChanged(nameof(CanVerifySelected));
    }

    partial void OnAllowProtectedRestoreChanged(bool value)
    {
        OnPropertyChanged(nameof(IsHighDangerRestore));
        OnPropertyChanged(nameof(ActiveRestorePrompt));
    }

    public FlashBackupViewModel(
        IDeviceManagerService deviceManager,
        IBackupArchiveService archives,
        IStoragePickerService picker,
        IOperationLogService log,
        LocalizationService loc)
    {
        _deviceManager = deviceManager;
        _archives = archives;
        _picker = picker;
        _log = log;
        L = loc;

        _outputDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "FlintOS-Backups");
        _ramLoaderPath = FormatHelpers.TryFindDefaultFlintBuildFile("FlintOS-hp39gii-OSLoader.sb") ?? string.Empty;
        Archives.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ArchiveCountText));
        _ = ReloadArchivesAsync();
    }

    public void SetDevice(DeviceDescriptor? device)
    {
        Device = device;
        IsRawSupported = device?.HasCapability(DeviceCapabilities.BackupRawFlash) == true;
        IsRestoreSupported = device?.HasCapability(DeviceCapabilities.RestoreRawFlash) == true;
        bool isLogical = device?.HasCapability(DeviceCapabilities.BackupLogical) == true;
        CanBackup = IsRawSupported || isLogical;
        ShowRamLoaderRow = device?.Model == CalculatorModel.Hp39gii && device.Mode == DeviceConnectionMode.BootRomHid;
        AllowProtectedRestore = false;
        ConfirmRestoreVisible = false;
        OnPropertyChanged(nameof(CanStartBackupNow));
        OnPropertyChanged(nameof(CanRestoreNow));
        OnPropertyChanged(nameof(CanToggleProtectedRestore));
        OnPropertyChanged(nameof(IsHighDangerRestore));
        OnPropertyChanged(nameof(ActiveRestorePrompt));
    }

    public void UpdateProgress(FlashOperationProgress p)
    {
        HasProgress = true;
        ProgressPercent = p.Percentage;
        string speed = FormatHelpers.FormatSpeed(p.SpeedBytesPerSec);
        string eta = p.EstimatedRemaining is { } rem ? $"{(int)rem.TotalMinutes:D2}:{rem.Seconds:D2}" : "-";
        string stage = L.IsChinese ? LocalizeStage(p.Stage) : p.Stage;
        TelemetryText = $"{stage}  ·  {p.Message}  ·  {speed}  ·  {eta}";
    }

    private static string LocalizeStage(string stage) => stage switch
    {
        "Backup NAND" => "备份 NAND",
        "Backup Prime NAND" => "备份 Prime NAND",
        "Restore NAND" => "还原 NAND",
        "BootROM HID" => "RAM 引导",
        "Wait EDB" => "等待 EDB",
        "Enter Bootloader" => "进入 Bootloader",
        "Verify SHA-256" => "校验 SHA-256",
        "Reading" => "读取中",
        "Writing" => "写入中",
        _ => stage,
    };

    public void RefreshLocalizedText()
    {
        SetDevice(Device);
        OnPropertyChanged(nameof(ActiveRestorePrompt));
    }

    [RelayCommand]
    private async Task BrowseOutputFolderAsync()
    {
        string? folder = await _picker.PickFolderAsync(L.OutputDirectory).ConfigureAwait(true);
        if (!string.IsNullOrEmpty(folder))
        {
            OutputDirectory = folder;
            await ReloadArchivesAsync().ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private async Task BrowseRamLoaderAsync()
    {
        string? file = await _picker.PickOpenFileAsync("OSLoader.sb", ["sb"]).ConfigureAwait(true);
        if (!string.IsNullOrEmpty(file))
        {
            RamLoaderPath = file;
        }
    }

    [RelayCommand]
    public async Task ReloadArchivesAsync()
    {
        var list = await _archives.ScanDirectoryAsync(OutputDirectory).ConfigureAwait(true);
        Archives.Clear();
        foreach (var e in list)
        {
            string range = e.Manifest.BackupKind == BackupKind.RawNand
                ? $"{e.Manifest.StartBlock}..{e.Manifest.StartBlock + e.Manifest.BlockCount - 1}"
                : "-";
            Archives.Add(new BackupRow(
                e,
                e.Manifest.CreatedUtc.LocalDateTime.ToString("yyyy-MM-dd HH:mm"),
                FormatHelpers.FormatModel(e.Manifest.CalculatorModel),
                FormatHelpers.FormatBackupKind(e.Manifest.BackupKind, L.IsChinese),
                FormatHelpers.FormatBytes(e.Manifest.ImageSizeBytes),
                range,
                e.Manifest.BadEccPages.Count.ToString(),
                e.ShortSha256));
        }
    }

    [RelayCommand]
    private async Task StartBackupAsync()
    {
        if (Device is null || RunOperation is null || !CanBackup) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        uint? startBlock = null;
        uint? blockCount = null;
        if (UseCustomBlockRange && IsRawSupported)
        {
            if (!uint.TryParse(StartBlockText, out uint s) || !uint.TryParse(BlockCountText, out uint c) || c == 0)
            {
                _log.Error("Backup", "Invalid block range values.");
                return;
            }
            startBlock = s;
            blockCount = c;
        }

        HasProgress = true;
        ProgressPercent = 0;
        await RunOperation(L.NavBackup, async (progress, ct) =>
        {
            FlashBackupResult res = IsRawSupported
                ? await backend.BackupRawFlashAsync(Device, OutputDirectory, startBlock, blockCount, RamLoaderPath, progress, ct).ConfigureAwait(true)
                : await backend.BackupLogicalAsync(Device, OutputDirectory, progress, ct).ConfigureAwait(true);

            if (!res.Success)
            {
                throw new IOException(res.Message);
            }
            await ReloadArchivesAsync().ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task VerifySelectedAsync()
    {
        if (SelectedArchive is null) return;
        var res = await _archives.VerifyArchiveAsync(SelectedArchive.Entry).ConfigureAwait(true);
        if (res.IsValid)
        {
            _log.Info("Backup", $"{SelectedArchive.Entry.Manifest.ImageFileName}: {res.Message}");
        }
        else
        {
            _log.Error("Backup", $"{SelectedArchive.Entry.Manifest.ImageFileName}: {res.Message}");
        }
    }

    [RelayCommand]
    private void RequestRestoreConfirmation()
    {
        if (SelectedArchive is not null && Device is not null)
        {
            ConfirmRestoreVisible = true;
        }
    }

    [RelayCommand]
    private void CancelRestoreConfirmation() => ConfirmRestoreVisible = false;

    [RelayCommand]
    private async Task ConfirmRestoreAsync()
    {
        ConfirmRestoreVisible = false;
        if (SelectedArchive is null || Device is null || RunOperation is null) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        HasProgress = true;
        ProgressPercent = 0;
        await RunOperation(L.Restore, async (progress, ct) =>
        {
            var res = await backend.RestoreRawFlashAsync(Device, SelectedArchive.Entry, AllowProtectedRestore, progress, ct).ConfigureAwait(true);
            if (!res.Success)
            {
                throw new IOException(res.Message);
            }
        }).ConfigureAwait(true);
    }
}
