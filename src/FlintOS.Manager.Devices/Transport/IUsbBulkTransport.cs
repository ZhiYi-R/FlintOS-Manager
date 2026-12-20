namespace FlintOS.Manager.Devices.Transport;

public sealed record UsbBulkDeviceDescriptor(
    ushort VendorId,
    ushort ProductId,
    byte InterfaceClass,
    byte InterfaceSubClass,
    byte InterfaceProtocol,
    int InterfaceNumber,
    string DeviceNodePath,
    string SysfsPath,
    string Manufacturer,
    string Product,
    string SerialNumber);

public interface IUsbBulkStream : IDisposable
{
    int BulkWrite(byte endpoint, ReadOnlySpan<byte> data, int timeoutMs = 5000);
    int BulkRead(byte endpoint, Span<byte> buffer, int timeoutMs = 5000);
    void BulkReadExact(byte endpoint, Span<byte> buffer, int timeoutMs = 5000);
}

public interface IUsbBulkTransport
{
    IReadOnlyList<UsbBulkDeviceDescriptor> Enumerate(
        ushort? vendorId = null,
        ushort? productId = null,
        (byte Class, byte SubClass, byte Protocol)? interfaceFilter = null);

    IUsbBulkStream Open(UsbBulkDeviceDescriptor device, bool detachKernelDriver = false);
}
