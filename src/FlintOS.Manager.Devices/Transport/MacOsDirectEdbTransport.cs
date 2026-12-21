using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FlintOS.Manager.Devices.Transport;

public sealed class MacOsDirectEdbTransport : IBlockEdbTransport
{
    public const int CmdBufferSize = 512;
    public const int DataBufferSize = 32768;

    private const int F_NOCACHE = 48;

    private SafeFileHandle? _cmdHandle;
    private SafeFileHandle? _datHandle;
    private readonly bool _mountedByUs;
    private bool _disposed;

    public string DevicePath { get; }
    public string MountPoint { get; }

    private MacOsDirectEdbTransport(
        string devicePath,
        string mountPoint,
        bool mountedByUs,
        SafeFileHandle cmdHandle,
        SafeFileHandle datHandle)
    {
        DevicePath = devicePath;
        MountPoint = mountPoint;
        _mountedByUs = mountedByUs;
        _cmdHandle = cmdHandle;
        _datHandle = datHandle;
    }

    public static async Task<MacOsDirectEdbTransport> OpenAsync(
        string devicePath,
        string? existingMountPoint,
        CancellationToken ct = default)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("macOS direct EDB transport is supported on macOS only.");
        }

        bool mountedByUs = string.IsNullOrEmpty(existingMountPoint);
        string mountPoint = mountedByUs
            ? await BlockDeviceHelper.MountMacOsDeviceAsync(devicePath, ct).ConfigureAwait(false)
            : existingMountPoint!;

        string cmdPath = Path.Combine(mountPoint, "cmd_port");
        string datPath = Path.Combine(mountPoint, "dat_port");

        SafeFileHandle? cmdHandle = null;
        SafeFileHandle? datHandle = null;
        try
        {
            cmdHandle = File.OpenHandle(cmdPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.WriteThrough);
            EnableNoCache(cmdHandle, cmdPath);

            datHandle = File.OpenHandle(datPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.WriteThrough);
            EnableNoCache(datHandle, datPath);

            return new MacOsDirectEdbTransport(devicePath, mountPoint, mountedByUs, cmdHandle, datHandle);
        }
        catch
        {
            datHandle?.Dispose();
            cmdHandle?.Dispose();
            if (mountedByUs)
            {
                try
                {
                    await BlockDeviceHelper.UnmountMacOsDeviceAsync(devicePath, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore unmount failure during error recovery.
                }
            }
            throw;
        }
    }

    public Task WriteCommandAsync(string command, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed || _cmdHandle is null, this);
        var handle = _cmdHandle;

        return Task.Run(() =>
        {
            byte[] buf = new byte[CmdBufferSize];
            Encoding.ASCII.GetBytes(command, buf.AsSpan(0, CmdBufferSize - 1));
            RandomAccess.Write(handle, buf, 0);
            SyncHandle(handle);
        }, ct);
    }

    public Task<string> ReadCommandResponseAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed || _cmdHandle is null, this);
        var handle = _cmdHandle;

        return Task.Run(() =>
        {
            byte[] buf = new byte[CmdBufferSize];
            int read = RandomAccess.Read(handle, buf, 0);
            if (read <= 0)
            {
                return string.Empty;
            }
            int nul = Array.IndexOf(buf, (byte)0, 0, read);
            int len = nul >= 0 ? nul : read;
            return Encoding.ASCII.GetString(buf, 0, len);
        }, ct);
    }

    public Task WriteDataAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed || _datHandle is null, this);
        if (data.Length != DataBufferSize)
        {
            throw new ArgumentException($"EDB data writes must be exactly {DataBufferSize} bytes.", nameof(data));
        }
        var handle = _datHandle;

        return Task.Run(() =>
        {
            RandomAccess.Write(handle, data.Span, 0);
            SyncHandle(handle);
        }, ct);
    }

    public Task<int> ReadDataAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed || _datHandle is null, this);
        if (buffer.Length < DataBufferSize)
        {
            throw new ArgumentException($"Buffer must be at least {DataBufferSize} bytes.", nameof(buffer));
        }
        var handle = _datHandle;

        return Task.Run(() => RandomAccess.Read(handle, buffer.Span[..DataBufferSize], 0), ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        _cmdHandle?.Dispose();
        _cmdHandle = null;
        _datHandle?.Dispose();
        _datHandle = null;

        if (_mountedByUs)
        {
            try
            {
                await BlockDeviceHelper.UnmountMacOsDeviceAsync(DevicePath, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Ignore unmount errors during cleanup.
            }
        }
    }

    private static void EnableNoCache(SafeFileHandle handle, string path)
    {
        bool addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            int fd = checked((int)handle.DangerousGetHandle());
            if (FcntlRaw(fd, F_NOCACHE, 1) < 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                throw new IOException($"fcntl(F_NOCACHE) failed for {path} (errno={errno}).");
            }
        }
        finally
        {
            if (addedRef) handle.DangerousRelease();
        }
    }

    private static void SyncHandle(SafeFileHandle handle)
    {
        bool addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            int fd = checked((int)handle.DangerousGetHandle());
            _ = FsyncRaw(fd);
        }
        finally
        {
            if (addedRef) handle.DangerousRelease();
        }
    }

    // Non-variadic Darwin syscall wrapper: safe on Apple Silicon (arm64) unlike variadic fcntl().
    [DllImport("libSystem.B.dylib", EntryPoint = "__fcntl", SetLastError = true)]
    private static extern int FcntlRaw(int fd, int cmd, nint arg);

    [DllImport("libSystem.B.dylib", EntryPoint = "fsync", SetLastError = true)]
    private static extern int FsyncRaw(int fd);
}
