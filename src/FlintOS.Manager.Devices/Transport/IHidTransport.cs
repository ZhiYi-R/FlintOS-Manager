namespace FlintOS.Manager.Devices.Transport;

public sealed record HidDeviceDescriptor(
    ushort VendorId,
    ushort ProductId,
    string Manufacturer,
    string Product,
    string SerialNumber,
    string DevicePath,
    int MaxInputReportLength,
    int MaxOutputReportLength);

public interface IHidStream : IDisposable
{
    int MaxInputReportLength { get; }
    int MaxOutputReportLength { get; }
    void SetTimeouts(int readTimeoutMs, int writeTimeoutMs);
    void Write(ReadOnlySpan<byte> data);
    int Read(Span<byte> buffer);
}

public interface IHidTransport
{
    IReadOnlyList<HidDeviceDescriptor> Enumerate(ushort? vendorId = null, ushort? productId = null);
    IHidStream Open(HidDeviceDescriptor device);
}
