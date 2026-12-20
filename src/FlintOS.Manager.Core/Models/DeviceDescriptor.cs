namespace FlintOS.Manager.Core.Models;

public sealed record DeviceDescriptor(
    string Id,
    CalculatorModel Model,
    DeviceConnectionMode Mode,
    string DisplayName,
    ushort VendorId,
    ushort ProductId,
    string TransportPath,
    string? MountPoint,
    string? SerialNumber,
    DeviceCapabilities Capabilities,
    string Notes)
{
    public string VidPid => $"{VendorId:X4}:{ProductId:X4}";

    public bool HasCapability(DeviceCapabilities capability) =>
        (Capabilities & capability) == capability;
}
