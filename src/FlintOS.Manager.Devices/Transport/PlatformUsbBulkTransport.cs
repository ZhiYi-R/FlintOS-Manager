namespace FlintOS.Manager.Devices.Transport;

public sealed class PlatformUsbBulkTransport : IUsbBulkTransport
{
    private readonly IUsbBulkTransport? _inner;

    public PlatformUsbBulkTransport()
    {
        if (OperatingSystem.IsLinux())
        {
            _inner = new LinuxUsbDevFsTransport();
        }
        else if (OperatingSystem.IsWindows())
        {
            _inner = new WindowsWinUsbTransport();
        }
        else if (OperatingSystem.IsMacOS())
        {
            _inner = new LibUsbBulkTransport();
        }
    }

    public IReadOnlyList<UsbBulkDeviceDescriptor> Enumerate(
        ushort? vendorId = null,
        ushort? productId = null,
        (byte Class, byte SubClass, byte Protocol)? interfaceFilter = null) =>
        _inner is null
            ? Array.Empty<UsbBulkDeviceDescriptor>()
            : _inner.Enumerate(vendorId, productId, interfaceFilter);

    public IUsbBulkStream Open(UsbBulkDeviceDescriptor device, bool detachKernelDriver = false) =>
        _inner is null
            ? throw new PlatformNotSupportedException("USB bulk transport is not supported on this operating system.")
            : _inner.Open(device, detachKernelDriver);
}
