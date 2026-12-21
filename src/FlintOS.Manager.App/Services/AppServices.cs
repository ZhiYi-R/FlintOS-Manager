using Avalonia.Controls;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FlintOS.Manager.App.Services;

public interface IStoragePickerService
{
    Task<string?> PickOpenFileAsync(string title, IReadOnlyList<string>? extensions = null);
    Task<string?> PickSaveFileAsync(string title, string suggestedName, string? defaultExtension = null);
    Task<string?> PickFolderAsync(string title);
}

public sealed class StoragePickerService : IStoragePickerService
{
    private Window? _window;

    public void AttachWindow(Window window) => _window = window;

    public async Task<string?> PickOpenFileAsync(string title, IReadOnlyList<string>? extensions = null)
    {
        var provider = _window?.StorageProvider;
        if (provider is null)
        {
            return null;
        }

        var options = new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = extensions is { Count: > 0 }
                ? [new FilePickerFileType("Supported Files") { Patterns = extensions.Select(e => $"*.{e.TrimStart('.')}").ToArray() }, FilePickerFileTypes.All]
                : null,
        };

        var files = await provider.OpenFilePickerAsync(options).ConfigureAwait(true);
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    public async Task<string?> PickSaveFileAsync(string title, string suggestedName, string? defaultExtension = null)
    {
        var provider = _window?.StorageProvider;
        if (provider is null)
        {
            return null;
        }

        var file = await provider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = defaultExtension,
        }).ConfigureAwait(true);
        return file?.TryGetLocalPath();
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        var provider = _window?.StorageProvider;
        if (provider is null)
        {
            return null;
        }

        var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
        }).ConfigureAwait(true);
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }
}

public sealed partial class LocalizationService : ObservableObject
{
    [ObservableProperty]
    private bool _isChinese = true;

    partial void OnIsChineseChanged(bool value) => OnPropertyChanged(string.Empty);

    public string T(string zh, string en) => IsChinese ? zh : en;
    public void ToggleLanguage() => IsChinese = !IsChinese;

    // Shell
    public string LanguageToggle => IsChinese ? "EN" : "中";
    public string NoDevicePlaceholder => T("未连接设备", "No device");
    public string Refresh => T("刷新", "Refresh");
    public string RefreshDevices => T("刷新设备", "Refresh devices");
    public string Cancel => T("取消", "Cancel");
    public string Confirm => T("确认", "Confirm");
    public string Ok => T("确定", "OK");
    public string Browse => T("浏览", "Browse");
    public string Select => T("选择", "Select");
    public string Logs => T("日志", "Logs");
    public string Copy => T("复制", "Copy");
    public string Export => T("导出", "Export");
    public string Clear => T("清空", "Clear");

    // Nav & Page Titles
    public string NavOverview => T("概览", "Overview");
    public string NavBackup => T("Flash 备份", "Flash Backup");
    public string NavFlash => T("固件烧录", "Firmware Flash");
    public string NavFiles => T("文件管理", "File Manager");
    public string NavDiagnostics => T("设备诊断", "Diagnostics");

    // Overview
    public string EnterMsc => T("进入 MSC", "Enter MSC");
    public string EnterBootloader => T("进入 BL", "Enter BL");
    public string Reboot => T("重启", "Reboot");
    public string Model => T("型号", "Model");
    public string Mode => T("模式", "Mode");
    public string PathLabel => T("路径", "Path");
    public string PartitionsTitle => T("分区表", "Partitions");
    public string ColPartition => T("分区", "Partition");
    public string ColBlocks => T("块范围", "Blocks");
    public string ColStartPage => T("起始页", "Start Page");
    public string ColSize => T("容量", "Size");
    public string ColAccess => T("属性", "Access");
    public string OfflineHints => "39GII: ON+C / ON+F5   ·   Prime: FlintOS / Bootloader / Symb+Reset";

    // Backup
    public string StartBackup => T("开始备份", "Start Backup");
    public string OutputDirectory => T("输出目录", "Output Folder");
    public string BlockRange => T("块范围", "Block Range");
    public string StartBlock => T("起始块", "Start");
    public string BlockCount => T("块数量", "Count");
    public string LocalBackups => T("本地备份", "Backups");
    public string Verify => T("校验", "Verify");
    public string Restore => T("还原", "Restore");
    public string ConfirmRestorePrompt => T("写入选中 NAND 备份？", "Write selected NAND backup to device?");
    public string IncludeBootBlocks => T("包含引导块 0..21", "Include boot blocks 0..21");
    public string ColTime => T("时间", "Time");
    public string ColModel => T("机型", "Model");
    public string ColKind => T("类型", "Type");
    public string ColRange => T("范围", "Range");
    public string ColBadPages => T("坏页", "Bad ECC");

    // Flash
    public string StartFlash => T("开始烧录", "Flash");
    public string FillLocalBuild => T("填充本地构建", "Load Local Build");
    public string RamBootFirst => T("BootROM 先 RAM 引导", "RAM-boot loader first");
    public string RebootAfterFlash => T("烧录后重启", "Reboot after flash");
    public string ConfirmFlashPrompt => T("确认写入选中镜像？", "Write selected images to Flash?");
    public string PrimeG2Warning => T("HP Prime G2 (i.MX6ULL) 不兼容 G1 固件", "HP Prime G2 (i.MX6ULL) is incompatible with G1 firmware");
    public string StockDir => T("官方固件", "Stock Firmware");
    public string CustomPayload => T("自定义载荷", "Custom Payload");
    public string StageBundle => T("生成双启动包", "Build Bundle");
    public string ZipFile => T("ZIP", "ZIP");
    public string Folder => T("目录", "Dir");
    public string CreateZip => T("输出 ZIP", "Create ZIP");
    public string FlashLoader => T("刷入 Loader", "Flash Loader");
    public string FlashOs => T("刷入系统", "Flash OS");
    public string FormatFat => T("格式化 FAT16", "Format FAT16");
    public string NandSelfTest => T("NAND 自检", "NAND Self-Test");
    public string RestoreStock => T("恢复官方 OS", "Restore Stock");
    public string BootRam => T("RAM 启动", "RAM Boot");
    public string ConfirmPrimeFlashPrompt => T("确认将 PRIME_OS.ROM 写入 1 MiB 槽位？", "Write PRIME_OS.ROM to the 1 MiB slot?");
    public string ConfirmPrimeRestorePrompt => T("确认从官方固件恢复 PRIME_OS.ROM？", "Restore stock PRIME_OS.ROM from source?");
    public string ConfirmPrimeFlashOsPrompt => T("确认将 FLINTOS.ROM 写入 NAND FAT16？", "Write FLINTOS.ROM to NAND FAT16?");
    public string ConfirmPrimeFormatFatPrompt => T("确认格式化 FAT16 分区？（清空现有文件）", "Format FAT16 volume? (Erases existing files)");
    public string ReadOnlyBadge => T("只读", "RO");

    // Files
    public string SwitchToMsc => T("切换至 MSC", "Switch to MSC");
    public string Eject => T("安全弹出", "Eject");
    public string Up => T("上级", "Up");
    public string Open => T("打开", "Open");
    public string Upload => T("上传", "Upload");
    public string Download => T("下载", "Download");
    public string NewFolder => T("新建目录", "New Folder");
    public string Rename => T("重命名", "Rename");
    public string Delete => T("删除", "Delete");
    public string ConfirmDeletePrompt => T("删除选中项？", "Delete selected item?");
    public string NoFileSystem => T("未挂载文件系统", "No filesystem mounted");
    public string ColName => T("名称", "Name");
    public string ColModified => T("修改时间", "Modified");

    // Diagnostics
    public string Scan => T("扫描", "Scan");
    public string ExportUdev => T("导出 udev 规则", "Export udev rules");
    public string ProtocolProbe => T("协议探测", "Probe");
    public string ColTransport => T("传输", "Transport");
    public string ColVendor => T("厂商", "Vendor");
    public string ColProduct => T("产品", "Product");
    public string ColMatch => T("识别", "Match");
}
