using FlintOS.Manager.Core.Models;

namespace FlintOS.Manager.Core.Services;

public interface IDeviceManagerService
{
    event EventHandler<IReadOnlyList<DeviceDescriptor>>? DevicesChanged;
    IReadOnlyList<DeviceDescriptor> CurrentDevices { get; }
    bool IsBusy { get; }

    Task<IReadOnlyList<DeviceDescriptor>> RefreshDevicesAsync(CancellationToken ct = default);
    ICalculatorBackend? GetBackend(CalculatorModel model);
    ICalculatorBackend? GetBackend(DeviceDescriptor device);
    Task<T> ExecuteExclusiveAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct = default);
}

public sealed class DeviceManagerService : IDeviceManagerService, IDisposable
{
    private readonly IReadOnlyList<ICalculatorBackend> _backends;
    private readonly IOperationLogService _log;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private volatile IReadOnlyList<DeviceDescriptor> _devices = Array.Empty<DeviceDescriptor>();
    private int _busyCount;

    public event EventHandler<IReadOnlyList<DeviceDescriptor>>? DevicesChanged;

    public DeviceManagerService(IEnumerable<ICalculatorBackend> backends, IOperationLogService log)
    {
        _backends = backends.ToArray();
        _log = log;
    }

    public IReadOnlyList<DeviceDescriptor> CurrentDevices => _devices;
    public bool IsBusy => Volatile.Read(ref _busyCount) > 0;

    public ICalculatorBackend? GetBackend(CalculatorModel model) =>
        _backends.FirstOrDefault(b => b.Model == model);

    public ICalculatorBackend? GetBackend(DeviceDescriptor device) =>
        _backends.FirstOrDefault(b => b.Supports(device));

    public async Task<IReadOnlyList<DeviceDescriptor>> RefreshDevicesAsync(CancellationToken ct = default)
    {
        var found = new List<DeviceDescriptor>();
        foreach (var backend in _backends)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var items = await backend.DiscoverAsync(ct).ConfigureAwait(false);
                found.AddRange(items);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warn("DeviceManager", $"{backend.DisplayName} discovery failed: {ex.Message}");
            }
        }

        _devices = found;
        DevicesChanged?.Invoke(this, _devices);
        return _devices;
    }

    public async Task<T> ExecuteExclusiveAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct = default)
    {
        await _operationGate.WaitAsync(ct).ConfigureAwait(false);
        Interlocked.Increment(ref _busyCount);
        try
        {
            return await operation(ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _busyCount);
            _operationGate.Release();
        }
    }

    public void Dispose()
    {
        _operationGate.Dispose();
    }
}
