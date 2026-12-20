namespace FlintOS.Manager.Devices.Transport;

public interface IBlockEdbTransport : IAsyncDisposable
{
    string DevicePath { get; }
    string MountPoint { get; }

    Task WriteCommandAsync(string command, CancellationToken ct = default);
    Task<string> ReadCommandResponseAsync(CancellationToken ct = default);
    Task WriteDataAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default);
    Task<int> ReadDataAsync(Memory<byte> buffer, CancellationToken ct = default);
}

public interface IBlockEdbTransportFactory
{
    Task<IBlockEdbTransport> OpenAsync(string devicePath, string? existingMountPoint, CancellationToken ct = default);
}
