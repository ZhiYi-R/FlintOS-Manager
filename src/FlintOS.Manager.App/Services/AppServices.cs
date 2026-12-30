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
    public string NavGroupDevice => T("设备", "DEVICE");
    public string NavGroupTools => T("存储与调试", "STORAGE & DEBUG");
    public string ThemeLight => T("浅色", "Light");
    public string ThemeDark => T("深色", "Dark");
    public string ThemeAuto => T("自动", "Auto");
    public string NoDevicePlaceholder => T("未连接设备", "No device");
    public string NoDeviceTitle => T("未检测到支持的计算器设备", "No Supported Calculator Detected");
    public string NoDeviceSubtitle => T("请通过 USB 连接 HP 39GII 或 HP Prime G1 Rev.C 后刷新", "Connect an HP 39GII or HP Prime G1 Rev.C over USB and refresh.");
    public string Refresh => T("刷新", "Refresh");
    public string RefreshDevices => T("刷新设备", "Refresh devices");
    public string Cancel => T("取消", "Cancel");
    public string Confirm => T("确认", "Confirm");
    public string Ok => T("确定", "OK");
    public string Browse => T("浏览", "Browse");
    public string Select => T("选择", "Select");
    public string Logs => T("日志", "Logs");
    public string OperationLogs => T("操作日志", "Operation Logs");
    public string Copy => T("复制", "Copy");
    public string Export => T("导出", "Export");
    public string Clear => T("清空", "Clear");

    // Nav & Page Titles
    public string NavOverview => T("概览", "Overview");
    public string NavRemoteCalc => T("远程计算", "Remote Calc");
    public string NavBackup => T("Flash 备份", "Flash Backup");
    public string NavFlash => T("固件烧录", "Firmware Flash");
    public string NavFiles => T("文件管理", "File Manager");
    public string NavDiagnostics => T("设备诊断", "Diagnostics");

    // Overview
    public string EnterMsc => T("进入 MSC", "Enter MSC");
    public string EnterBootloader => T("进入 BL", "Enter BL");
    public string Reboot => T("重启", "Reboot");
    public string PowerOff => T("关机", "Power Off");
    public string Model => T("型号", "Model");
    public string Mode => T("连接模式", "Mode");
    public string PathLabel => T("传输路径", "Path");
    public string LiveInfoTitle => T("FlintOS 运行信息", "FlintOS Runtime");
    public string RefreshInfo => T("刷新信息", "Refresh Info");
    public string FirmwareLabel => T("固件版本", "Firmware");
    public string ClocksLabel => T("时钟", "Clocks");
    public string BatteryLabel => T("电池", "Battery");
    public string MemoryLabel => T("内存", "Memory");
    public string StorageLabel => T("存储", "Storage");
    public string UptimeLabel => T("运行时间", "Uptime");
    public string PartitionsTitle => T("NAND Flash 分区布局", "NAND Flash Partition Layout");
    public string ColPartition => T("分区", "Partition");
    public string ColBlocks => T("块范围", "Blocks");
    public string ColStartPage => T("起始页", "Start Page");
    public string ColSize => T("容量", "Size");
    public string ColAccess => T("属性", "Access");
    public string OfflineHints => "39GII: ON+C / ON+F5   ·   Prime: FlintOS / Bootloader / Symb+Reset";

    // Backup
    public string StartBackup => T("开始备份", "Start Backup");
    public string BackupConfigTitle => T("备份目标与范围", "Backup Configuration");
    public string BackupConfigDesc => T("导出原始 NAND 镜像并生成 SHA-256 校验清单", "Exports raw NAND dump with SHA-256 manifest");
    public string OutputDirectory => T("输出目录", "Output Folder");
    public string BlockRange => T("块范围", "Block Range");
    public string StartBlock => T("起始块", "Start");
    public string BlockCount => T("块数量", "Count");
    public string LocalBackups => T("本地备份归档", "Local Archives");
    public string Verify => T("校验", "Verify");
    public string Restore => T("还原", "Restore");
    public string ConfirmRestorePrompt => T("写入选中 NAND 备份？", "Write selected NAND backup to device?");
    public string ConfirmRestoreDangerPrompt => T("高危：将覆写含引导块 0..21 在内的完整 NAND！", "DANGER: Overwriting boot blocks 0..21!");
    public string IncludeBootBlocks => T("包含引导块 0..21", "Include boot blocks 0..21");
    public string ColTime => T("时间", "Time");
    public string ColModel => T("机型", "Model");
    public string ColKind => T("类型", "Type");
    public string ColRange => T("范围", "Range");
    public string ColBadPages => T("坏页", "Bad ECC");

    // Flash
    public string StartFlash => T("开始烧录", "Flash");
    public string Flash39giiTitle => T("HP 39GII 固件映像", "HP 39GII Firmware Images");
    public string PrimeDirectTitle => T("设备直刷与引导", "Direct Flash & Boot");
    public string PrimeBundlerTitle => T("离线双启动固件打包", "Dual-Boot Firmware Bundler");
    public string PrimeBundlerDesc => T("构建双启动包并自动校验 MD5 / SHA-256", "Offline dual-boot staging with MD5 / SHA-256");
    public string FillLocalBuild => T("填充本地构建", "Load Local Build");
    public string RamBootFirst => T("BootROM 先 RAM 引导", "RAM-boot loader first");
    public string RebootAfterFlash => T("烧录后重启", "Reboot after flash");
    public string BootRomMaintenanceHint => T("OSLoader 启动时按住 F3 进入维护模式，然后选择新的 HID 设备再烧录/备份", "Hold F3 while OSLoader starts to enter maintenance, then select the new HID device before flashing/backup");
    public string ConfirmFlashPrompt => T("确认写入选中镜像？", "Write selected images to Flash?");
    public string PrimeG2Warning => T("HP Prime G2 (i.MX6ULL) 不兼容 G1 固件", "HP Prime G2 (i.MX6ULL) is incompatible with G1 firmware");
    public string PrimeOtaTitle => T("HID OTA 刷写与 RAM 引导", "HID OTA & RAM Boot");
    public string PrimeBootAfterOta => T("刷写校验后自动启动新系统", "Auto-boot after verified flash");
    public string PrimeOtaFlash => T("HID OTA 刷写", "HID OTA Flash");
    public string PrimeRamBoot => T("RAM 引导", "RAM Boot");
    public string ConfirmPrimeOtaPrompt => T("确认通过 HID 将 FLINTOS.ROM 写入设备并校验？", "Flash and verify FLINTOS.ROM over HID?");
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
    public string ConfirmPrimeFlashPrompt => T("确认将 Bootloader 写入 1 MiB 引导槽位？", "Write Bootloader to the 1 MiB boot slot?");
    public string ConfirmPrimeRestorePrompt => T("确认从官方固件恢复原厂系统？", "Restore stock HP Prime OS from source?");
    public string ConfirmPrimeFlashOsPrompt => T("确认将 FLINTOS.ROM 写入 NAND FAT16？", "Write FLINTOS.ROM to NAND FAT16?");
    public string ConfirmPrimeFormatFatPrompt => T("确认格式化 FAT16 分区？（清空现有文件）", "Format FAT16 volume? (Erases existing files)");
    public string ReadOnlyBadge => T("只读", "RO");

    // Remote Calc
    public string RemoteCalcHint => T("在连接的 FlintOS 设备前台同步执行表达式求值", "Evaluate expressions synchronously on the calculator screen");
    public string RemoteCalcDisconnected => T("请连接运行 FlintOS 的设备", "Connect a calculator running FlintOS over USB");
    public string RemoteCalcExprPlaceholder => T("输入表达式，例如 expand((x+1)^3) 或 integrate(sin(x),x)", "Enter expression, e.g. expand((x+1)^3) or integrate(sin(x),x)");
    public string RunCalc => T("执行计算", "Evaluate");
    public string AbortCalc => T("中止", "Abort");
    public string ApproxMode => T("近似值", "Approx");
    public string AngleAuto => T("跟随设备", "Device");
    public string AngleDeg => T("角度 (DEG)", "DEG");
    public string AngleRad => T("弧度 (RAD)", "RAD");
    public string CalcHistoryTitle => T("计算历史", "History");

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
    public string NoFileSystemHint => T("连接已挂载文件系统的设备以浏览文件", "Connect a device with a mounted filesystem.");
    public string NoFileSystemEdbHint => T("当前设备处于 EDB Loader 模式，切换至 USB MSC 后即可管理用户文件", "Device is in EDB Loader mode. Switch to USB MSC to browse files.");
    public string ColName => T("名称", "Name");
    public string ColModified => T("修改时间", "Modified");

    // Diagnostics
    public string Scan => T("扫描", "Scan");
    public string ExportUdev => T("导出 udev 规则", "Export udev rules");
    public string ProtocolProbe => T("协议探测", "Probe");
    public string DiagScanTitle => T("USB / HID / 块设备接口扫描", "USB / HID / Block Interfaces");
    public string ShowAllDiagnosticDevices => T("显示全部设备", "Show all devices");
    public string NoCalculatorInterfaces => T("未发现已识别的计算器。可勾选「显示全部设备」查看其他接口。", "No recognized calculators found. Select Show all devices to see other interfaces.");
    public string DiagOutputTitle => T("探测与自检输出", "Probe & Self-Test Output");
    public string CopyOutput => T("复制输出", "Copy Output");
    public string ColTransport => T("传输", "Transport");
    public string ColVendor => T("厂商", "Vendor");
    public string ColProduct => T("产品", "Product");
    public string ColMatch => T("识别", "Match");
}
