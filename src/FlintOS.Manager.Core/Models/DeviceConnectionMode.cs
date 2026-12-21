namespace FlintOS.Manager.Core.Models;

public enum DeviceConnectionMode
{
    Unknown = 0,
    BootRomHid = 1,
    EdbLoader = 2,
    MassStorage = 3,
    PrimeNormalHid = 4,
    PrimeRecoveryHid = 5,
    PrimeRecoveryMsc = 6,
    PrimeStage2Loader = 7,
    PrimeStage3Os = 8,
    FlintHidOs = 9,
    FlintHidBootloader = 10,
}
