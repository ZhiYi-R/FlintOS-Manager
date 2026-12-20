using HidSharp;

namespace FlintOS.Manager.Devices.Transport;

public sealed class HidSharpTransport : IHidTransport
{
    public IReadOnlyList<HidDeviceDescriptor> Enumerate(ushort? vendorId = null, ushort? productId = null)
    {
        IEnumerable<HidDevice> devices = DeviceList.Local.GetHidDevices(
            vendorID: vendorId,
            productID: productId);

        var result = new List<HidDeviceDescriptor>();
        foreach (var d in devices)
        {
            string manufacturer = SafeString(() => d.GetManufacturer());
            string product = SafeString(() => d.GetProductName());
            string serial = SafeString(() => d.GetSerialNumber());
            int maxIn = SafeInt(() => d.GetMaxInputReportLength(), 65);
            int maxOut = SafeInt(() => d.GetMaxOutputReportLength(), 65);

            result.Add(new HidDeviceDescriptor(
                VendorId: (ushort)d.VendorID,
                ProductId: (ushort)d.ProductID,
                Manufacturer: manufacturer,
                Product: product,
                SerialNumber: serial,
                DevicePath: d.DevicePath,
                MaxInputReportLength: maxIn,
                MaxOutputReportLength: maxOut));
        }

        return result;
    }

    public IHidStream Open(HidDeviceDescriptor device)
    {
        var hid = DeviceList.Local.GetHidDevices(device.VendorId, device.ProductId)
            .FirstOrDefault(d => string.Equals(d.DevicePath, device.DevicePath, StringComparison.Ordinal))
            ?? throw new IOException($"HID device disappeared: {device.VendorId:X4}:{device.ProductId:X4} ({device.DevicePath})");

        if (!hid.TryOpen(out HidStream stream))
        {
            throw new UnauthorizedAccessException(
                $"Cannot open HID device {device.VendorId:X4}:{device.ProductId:X4}. Check Linux udev rules (docs/99-flintos-calculators.rules).");
        }

        return new HidSharpStreamWrapper(stream, hid);
    }

    private static string SafeString(Func<string> getter)
    {
        try
        {
            return getter() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static int SafeInt(Func<int> getter, int fallback)
    {
        try
        {
            int val = getter();
            return val > 0 ? val : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private sealed class HidSharpStreamWrapper : IHidStream
    {
        private readonly HidStream _stream;
        private readonly byte[] _scratch;

        public HidSharpStreamWrapper(HidStream stream, HidDevice device)
        {
            _stream = stream;
            MaxInputReportLength = SafeInt(() => device.GetMaxInputReportLength(), 65);
            MaxOutputReportLength = SafeInt(() => device.GetMaxOutputReportLength(), 65);
            _scratch = new byte[Math.Max(MaxInputReportLength, MaxOutputReportLength)];
        }

        public int MaxInputReportLength { get; }
        public int MaxOutputReportLength { get; }

        public void SetTimeouts(int readTimeoutMs, int writeTimeoutMs)
        {
            _stream.ReadTimeout = readTimeoutMs;
            _stream.WriteTimeout = writeTimeoutMs;
        }

        public void Write(ReadOnlySpan<byte> data)
        {
            byte[] buf = data.Length <= _scratch.Length ? _scratch : new byte[data.Length];
            data.CopyTo(buf);
            _stream.Write(buf, 0, data.Length);
        }

        public int Read(Span<byte> buffer)
        {
            int cap = Math.Min(buffer.Length, _scratch.Length);
            int read = _stream.Read(_scratch, 0, cap);
            if (read > 0)
            {
                _scratch.AsSpan(0, read).CopyTo(buffer);
            }
            return read;
        }

        public void Dispose() => _stream.Dispose();
    }
}
