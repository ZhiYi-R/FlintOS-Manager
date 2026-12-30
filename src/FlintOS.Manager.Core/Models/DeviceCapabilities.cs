namespace FlintOS.Manager.Core.Models;

[Flags]
public enum DeviceCapabilities
{
    None = 0,
    BootRamLoader = 1 << 0,
    BackupRawFlash = 1 << 1,
    RestoreRawFlash = 1 << 2,
    BackupLogical = 1 << 3,
    FlashFlintOs = 1 << 4,
    BundleFirmware = 1 << 5,
    ManageFiles = 1 << 6,
    SwitchToMsc = 1 << 7,
    Reboot = 1 << 8,
    DiagnosticProbe = 1 << 9,
    RebootBootloader = 1 << 10,
    FlashPrimeOs = 1 << 11,
    FormatFat = 1 << 12,
    NandSelfTest = 1 << 13,
    FlintInfo = 1 << 14,
    RemoteCalc = 1 << 15,
    OtaFlash = 1 << 16,
    PowerOff = 1 << 17,
    WriteFiles = 1 << 18,
}
