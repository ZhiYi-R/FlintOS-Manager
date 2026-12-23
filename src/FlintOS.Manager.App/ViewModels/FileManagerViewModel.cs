using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlintOS.Manager.App.Services;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Services;

namespace FlintOS.Manager.App.ViewModels;

public sealed record FileRow(
    RemoteFileEntry Entry,
    string Name,
    string KindText,
    string SizeText,
    string ModifiedText)
{
    public bool IsDirectory => Entry.IsDirectory;
}

public sealed partial class FileManagerViewModel : PageViewModelBase
{
    private readonly IDeviceManagerService _deviceManager;
    private readonly IStoragePickerService _picker;
    private readonly IOperationLogService _log;
    private ICalculatorFileSystem? _fs;
    private bool _isRenamePrompt;

    public override string PageKey => "files";
    public LocalizationService L { get; }
    public Func<string, Func<IProgress<FlashOperationProgress>, CancellationToken, Task>, Task>? RunOperation { get; set; }

    public ObservableCollection<FileRow> Entries { get; } = new();

    [ObservableProperty] private DeviceDescriptor? _device;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isReadOnlyFs;
    [ObservableProperty] private bool _canSwitchToMsc;
    public bool ShowHeaderSwitchMsc => CanSwitchToMsc && IsConnected;
    public bool CanModifyFiles => IsConnected && !IsReadOnlyFs;
    public bool HasSelectedEntry => SelectedEntry is not null;
    public bool CanOpenSelected => SelectedEntry?.IsDirectory == true;
    public bool CanDownloadSelected => SelectedEntry is { IsDirectory: false };
    public bool CanModifySelected => CanModifyFiles && SelectedEntry is not null;
    public string EmptyHintText => CanSwitchToMsc ? L.NoFileSystemEdbHint : L.NoFileSystemHint;

    partial void OnIsConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowHeaderSwitchMsc));
        OnPropertyChanged(nameof(CanModifyFiles));
        OnPropertyChanged(nameof(CanModifySelected));
    }
    partial void OnIsReadOnlyFsChanged(bool value)
    {
        OnPropertyChanged(nameof(CanModifyFiles));
        OnPropertyChanged(nameof(CanModifySelected));
    }
    partial void OnCanSwitchToMscChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowHeaderSwitchMsc));
        OnPropertyChanged(nameof(EmptyHintText));
    }
    partial void OnSelectedEntryChanged(FileRow? value)
    {
        OnPropertyChanged(nameof(HasSelectedEntry));
        OnPropertyChanged(nameof(CanOpenSelected));
        OnPropertyChanged(nameof(CanDownloadSelected));
        OnPropertyChanged(nameof(CanModifySelected));
    }
    [ObservableProperty] private string _currentPath = "/";
    [ObservableProperty] private string _spaceText = string.Empty;
    [ObservableProperty] private double _usedSpacePercent;
    [ObservableProperty] private FileRow? _selectedEntry;
    [ObservableProperty] private string _newItemName = string.Empty;
    [ObservableProperty] private bool _isNamePromptVisible;
    [ObservableProperty] private string _namePromptPlaceholder = string.Empty;
    [ObservableProperty] private bool _confirmDeleteVisible;

    public FileManagerViewModel(
        IDeviceManagerService deviceManager,
        IStoragePickerService picker,
        IOperationLogService log,
        LocalizationService loc)
    {
        _deviceManager = deviceManager;
        _picker = picker;
        _log = log;
        L = loc;
    }

    public void SetDevice(DeviceDescriptor? device)
    {
        _ = SetDeviceInternalAsync(device);
    }

    public void RefreshLocalizedText()
    {
        SetDevice(Device);
        OnPropertyChanged(nameof(EmptyHintText));
    }

    private async Task SetDeviceInternalAsync(DeviceDescriptor? device)
    {
        if (_fs is not null)
        {
            await _fs.DisposeAsync().ConfigureAwait(true);
            _fs = null;
        }

        Device = device;
        Entries.Clear();
        CurrentPath = "/";
        ConfirmDeleteVisible = false;
        IsNamePromptVisible = false;
        IsConnected = false;
        IsReadOnlyFs = false;
        CanSwitchToMsc = device?.HasCapability(DeviceCapabilities.SwitchToMsc) == true;
        SpaceText = string.Empty;
        UsedSpacePercent = 0;

        if (device is null || !device.HasCapability(DeviceCapabilities.ManageFiles))
        {
            return;
        }

        var backend = _deviceManager.GetBackend(device);
        if (backend is null) return;

        try
        {
            _fs = await backend.OpenFileSystemAsync(device).ConfigureAwait(true);
            IsReadOnlyFs = _fs.IsReadOnly;
            IsConnected = true;
            await ReloadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Error("Files", ex.Message);
        }
    }

    [RelayCommand]
    private async Task ReloadAsync()
    {
        if (_fs is null) return;
        try
        {
            var list = await _fs.ListAsync(CurrentPath).ConfigureAwait(true);
            Entries.Clear();
            foreach (var item in list)
            {
                Entries.Add(new FileRow(
                    item,
                    item.Name,
                    item.IsDirectory ? L.T("目录", "Dir") : L.T("文件", "File"),
                    item.IsDirectory ? "-" : FormatHelpers.FormatBytes(item.SizeBytes),
                    item.LastModified?.LocalDateTime.ToString("yyyy-MM-dd HH:mm") ?? "-"));
            }

            long total = _fs.TotalBytes;
            long free = _fs.FreeBytes;
            if (total > 0)
            {
                long used = Math.Max(0, total - free);
                UsedSpacePercent = (double)used / total * 100.0;
                SpaceText = $"{FormatHelpers.FormatBytes(used)} / {FormatHelpers.FormatBytes(total)}";
            }
        }
        catch (Exception ex)
        {
            _log.Error("Files", $"List failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task EnterSelectedDirectoryAsync()
    {
        if (SelectedEntry?.Entry.IsDirectory == true)
        {
            CurrentPath = "/" + SelectedEntry.Entry.RelativePath.TrimStart('/');
            await ReloadAsync().ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private async Task GoUpAsync()
    {
        string trimmed = CurrentPath.Trim('/');
        if (string.IsNullOrEmpty(trimmed)) return;
        int idx = trimmed.LastIndexOf('/');
        CurrentPath = idx < 0 ? "/" : "/" + trimmed[..idx];
        await ReloadAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task UploadFileAsync()
    {
        if (_fs is null || RunOperation is null) return;
        string? localFile = await _picker.PickOpenFileAsync(L.Upload).ConfigureAwait(true);
        if (string.IsNullOrEmpty(localFile)) return;

        await RunOperation(L.Upload, async (progress, ct) =>
        {
            await _fs.UploadAsync(localFile, CurrentPath, progress, ct).ConfigureAwait(true);
            await ReloadAsync().ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DownloadSelectedAsync()
    {
        if (_fs is null || SelectedEntry is null || SelectedEntry.Entry.IsDirectory || RunOperation is null) return;
        string? savePath = await _picker.PickSaveFileAsync(L.Download, SelectedEntry.Name).ConfigureAwait(true);
        if (string.IsNullOrEmpty(savePath)) return;

        await RunOperation(L.Download, async (progress, ct) =>
        {
            await _fs.DownloadAsync(SelectedEntry.Entry.RelativePath, savePath, progress, ct).ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private void ShowNewFolderPrompt()
    {
        _isRenamePrompt = false;
        NewItemName = string.Empty;
        NamePromptPlaceholder = L.NewFolder;
        IsNamePromptVisible = true;
    }

    [RelayCommand]
    private void ShowRenamePrompt()
    {
        if (SelectedEntry is null) return;
        _isRenamePrompt = true;
        NewItemName = SelectedEntry.Name;
        NamePromptPlaceholder = L.Rename;
        IsNamePromptVisible = true;
    }

    [RelayCommand]
    private void CancelNamePrompt() => IsNamePromptVisible = false;

    [RelayCommand]
    private async Task ConfirmNamePromptAsync()
    {
        if (_fs is null || string.IsNullOrWhiteSpace(NewItemName)) return;
        string name = NewItemName.Trim();
        IsNamePromptVisible = false;
        try
        {
            if (_isRenamePrompt && SelectedEntry is not null)
            {
                await _fs.RenameAsync(SelectedEntry.Entry.RelativePath, name).ConfigureAwait(true);
            }
            else
            {
                await _fs.CreateDirectoryAsync(Combine(CurrentPath, name)).ConfigureAwait(true);
            }
            NewItemName = string.Empty;
            await ReloadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Error("Files", ex.Message);
        }
    }

    [RelayCommand]
    private void RequestDelete()
    {
        if (SelectedEntry is not null) ConfirmDeleteVisible = true;
    }

    [RelayCommand]
    private void CancelDelete() => ConfirmDeleteVisible = false;

    [RelayCommand]
    private async Task ConfirmDeleteAsync()
    {
        ConfirmDeleteVisible = false;
        if (_fs is null || SelectedEntry is null) return;
        try
        {
            await _fs.DeleteAsync(SelectedEntry.Entry.RelativePath, SelectedEntry.Entry.IsDirectory).ConfigureAwait(true);
            await ReloadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Error("Files", ex.Message);
        }
    }

    [RelayCommand]
    private async Task SwitchToMscAsync()
    {
        if (Device is null || RunOperation is null) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        await RunOperation(L.SwitchToMsc, async (_, ct) =>
        {
            var res = await backend.SwitchToMscAsync(Device, ct).ConfigureAwait(true);
            if (!res.Success) throw new IOException(res.Message);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task EjectAsync()
    {
        if (_fs is null) return;
        try
        {
            await _fs.EjectAsync().ConfigureAwait(true);
            await _fs.DisposeAsync().ConfigureAwait(true);
            _fs = null;
            IsConnected = false;
            IsReadOnlyFs = false;
            SpaceText = string.Empty;
            Entries.Clear();
            _log.Info("Files", "Device ejected.");
        }
        catch (Exception ex)
        {
            _log.Error("Files", $"Eject failed: {ex.Message}");
        }
    }

    private static string Combine(string dir, string name) =>
        string.IsNullOrWhiteSpace(dir.Trim('/')) ? name : $"{dir.Trim('/')}/{name}";
}
