namespace FlintOS.Manager.Core.Models;

public enum FlintModelId : byte
{
    Unknown = 0,
    Hp39gii = 1,
    HpPrimeRevC = 2,
}

public enum FlintStage : byte
{
    Bootloader = 1,
    Os = 2,
}

public sealed record FlintDeviceInfo(
    ushort ProtocolVersion,
    FlintModelId ModelId,
    FlintStage Stage,
    uint RawCaps,
    uint CpuHz,
    uint HclkHz,
    uint PclkHz,
    uint BatteryMv,
    uint HeapFreeBytes,
    uint HeapTotalBytes,
    uint StorageFreeKb,
    uint StorageTotalKb,
    uint NandVirtualBytes,
    uint FlintOsRomSize,
    uint StockRomSize,
    uint UptimeMs,
    uint DramBase,
    uint DramLimit,
    uint LoaderBase,
    string FirmwareVersion,
    string PlatformName)
{
    public bool IsUsbHighSpeed => (RawCaps & (1u << 14)) != 0;
    public bool IsNandWritable => (RawCaps & (1u << 10)) != 0;
    public bool IsFatMounted => (RawCaps & (1u << 11)) != 0;
    public bool CanOtaFlash => (RawCaps & (1u << 2)) != 0;
    public bool CanRamBoot => (RawCaps & (1u << 3)) != 0;
    public bool CanRemoteCalc => (RawCaps & (1u << 1)) != 0;
}

public sealed record RemoteCalcRequest(
    string Expression,
    bool Approximate = false,
    bool? OverrideDegrees = null,
    bool SyncHistory = true);

public sealed record RemoteCalcResult(
    bool Success,
    byte CalcStatus,
    bool IsApproximate,
    string Output,
    string Alternate,
    uint ElapsedMs,
    string? ErrorMessage = null);
