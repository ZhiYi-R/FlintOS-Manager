using CommunityToolkit.Mvvm.ComponentModel;
using FlintOS.Manager.Core.Models;

namespace FlintOS.Manager.App.ViewModels;

public sealed record NavItem(string Key, string Label, string IconData, string Group = "device");

public sealed record DisplayLogLine(string TimestampText, string LevelText, string Source, string Message, bool IsWarning, bool IsError);

public static class UiIcons
{
    // Crisp filled & geometric icons designed for PathIcon (24x24 viewBox).
    public const string Chip = "M7,5 A2,2 0 0 1 9,3 H15 A2,2 0 0 1 17,5 V7 H19 A2,2 0 0 1 21,9 V15 A2,2 0 0 1 19,17 H17 V19 A2,2 0 0 1 15,21 H9 A2,2 0 0 1 7,19 V17 H5 A2,2 0 0 1 3,15 V9 A2,2 0 0 1 5,7 H7 Z M9,9 V15 H15 V9 Z";
    public const string Calculator = "M6,2 H18 A2,2 0 0 1 20,4 V20 A2,2 0 0 1 18,22 H6 A2,2 0 0 1 4,20 V4 A2,2 0 0 1 6,2 Z M7,5 V10 H17 V5 Z M7,13 H10 V15 H7 Z M11.5,13 H14.5 V15 H11.5 Z M16,13 H17 V15 H16 Z M7,17 H10 V19 H7 Z M11.5,17 H14.5 V19 H11.5 Z M16,17 H17 V19 H16 Z";
    public const string Overview = "M3,3 H10 V10 H3 Z M14,3 H21 V10 H14 Z M3,14 H10 V21 H3 Z M14,14 H21 V21 H14 Z";
    public const string Calc = "M5,2 H19 A2,2 0 0 1 21,4 V20 A2,2 0 0 1 19,22 H5 A2,2 0 0 1 3,20 V4 A2,2 0 0 1 5,2 Z M6,5 V9 H18 V5 Z M6.5,12 H9.5 V14.5 H6.5 Z M10.5,12 H13.5 V14.5 H10.5 Z M14.5,12 H17.5 V14.5 H14.5 Z M6.5,16 H9.5 V18.5 H6.5 Z M10.5,16 H13.5 V18.5 H10.5 Z M14.5,16 H17.5 V18.5 H14.5 Z";
    public const string Backup = "M5,3 H17 L21,7 V19 A2,2 0 0 1 19,21 H5 A2,2 0 0 1 3,19 V5 A2,2 0 0 1 5,3 Z M7,5 V9 H15 V5 Z M7,13 V19 H17 V13 Z";
    public const string Flash = "M13,2 L4,14 H11 L10,22 L20,10 H13 Z";
    public const string Files = "M3,6 A2,2 0 0 1 5,4 H9.5 L11.5,6 H19 A2,2 0 0 1 21,8 V18 A2,2 0 0 1 19,20 H5 A2,2 0 0 1 3,18 Z";
    public const string FileDoc = "M6,2 H14 L19,7 V20 A2,2 0 0 1 17,22 H6 A2,2 0 0 1 4,20 V4 A2,2 0 0 1 6,2 Z M13,4 V8 H17 Z";
    public const string Diagnostics = "M3,6 H10 V8 H3 Z M14,6 H21 V8 H14 Z M10,4.5 H13 V9.5 H10 Z M3,11 H14 V13 H3 Z M18,11 H21 V13 H18 Z M14,9.5 H17 V14.5 H14 Z M3,16 H7 V18 H3 Z M11,16 H21 V18 H11 Z M7,14.5 H10 V19.5 H7 Z";
    public const string Refresh = "M17.65,6.35 A8,8 0 1 0 19.73,14 H17.65 A6,6 0 1 1 12,6 C13.66,6 15.14,6.69 16.22,7.78 L13,11 H20 V4 Z";
    public const string Console = "M3,4 H21 V20 H3 Z M5,6 V18 H19 V6 Z M7.5,9.5 L10.5,12 L7.5,14.5 L8.6,15.6 L12.8,12 L8.6,8.4 Z M12.5,14.5 H16.5 V16 H12.5 Z";
    public const string Moon = "M20.5,14.5 A8.5,8.5 0 1 1 9.5,3.5 A6.8,6.8 0 0 0 20.5,14.5 Z";
    public const string Sun = "M12,7 A5,5 0 1 0 12,17 A5,5 0 1 0 12,7 Z M11,2 H13 V5 H11 Z M11,19 H13 V22 H11 Z M2,11 H5 V13 H2 Z M19,11 H22 V13 H19 Z";
    public const string Monitor = "M3,4 H21 V16 H3 Z M5,6 V14 H19 V6 Z M9,18 H15 V20 H9 Z";
}

public static class FormatHelpers
{
    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KiB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MiB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GiB";
    }

    public static string FormatSpeed(double bytesPerSec) =>
        bytesPerSec <= 0 ? "-" : $"{FormatBytes((long)bytesPerSec)}/s";

    public static string FormatModel(CalculatorModel model) => model switch
    {
        CalculatorModel.Hp39gii => "HP 39GII",
        CalculatorModel.HpPrimeRevC => "HP Prime Rev.C",
        CalculatorModel.HpPrimeG2 => "HP Prime G2",
        _ => "Unknown",
    };

    public static string FormatMode(DeviceConnectionMode mode) => mode switch
    {
        DeviceConnectionMode.BootRomHid => "BootROM HID",
        DeviceConnectionMode.EdbLoader => "EDB Loader",
        DeviceConnectionMode.MassStorage => "USB MSC",
        DeviceConnectionMode.PrimeNormalHid => "Prime HID",
        DeviceConnectionMode.PrimeRecoveryHid => "Recovery HID",
        DeviceConnectionMode.PrimeRecoveryMsc => "Recovery MSC",
        DeviceConnectionMode.PrimeStage2Loader => "Bootloader",
        DeviceConnectionMode.PrimeStage3Os => "FlintOS",
        DeviceConnectionMode.FlintHidOs => "FlintOS HID",
        DeviceConnectionMode.FlintHidBootloader => "Bootloader HID",
        _ => "Unknown",
    };

    public static string FormatBackupKind(BackupKind kind, bool isChinese) => kind switch
    {
        BackupKind.RawNand => isChinese ? "裸 NAND" : "Raw NAND",
        BackupKind.LogicalArchive => isChinese ? "逻辑备份" : "Logical",
        _ => "-",
    };

    public static string? TryFindDefaultFlintBuildFile(string fileName)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates =
        [
            Path.Combine(home, "Workspace", "OpenSource", "FlintOS", "build", "Prime", "RevC", fileName),
            Path.Combine(home, "Workspace", "OpenSource", "FlintOS", "build", "hp39gii", "Bootloader", fileName),
            Path.Combine(home, "Workspace", "OpenSource", "FlintOS", "build", "hp39gii", "System", fileName),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "FlintOS", "build", "Prime", "RevC", fileName)),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "FlintOS", "build", "hp39gii", "Bootloader", fileName)),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "FlintOS", "build", "hp39gii", "System", fileName)),
            Path.Combine(home, "Workspace", "OpenSource", "ExistOS-For-HP39GII", "build", "hp39gii", "Bootloader", fileName),
            Path.Combine(home, "Workspace", "OpenSource", "ExistOS-For-HP39GII", "build", "hp39gii", "System", fileName),
            Path.Combine(home, "Workspace", "OpenSource", "ExistOS-For-HP39GII", "build", "Prime", "RevC", fileName),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "ExistOS-For-HP39GII", "build", "hp39gii", "Bootloader", fileName)),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "ExistOS-For-HP39GII", "build", "hp39gii", "System", fileName)),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "ExistOS-For-HP39GII", "build", "Prime", "RevC", fileName)),
        ];

        return candidates.FirstOrDefault(File.Exists);
    }
}

public abstract class PageViewModelBase : ObservableObject
{
    public abstract string PageKey { get; }
}
