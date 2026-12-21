using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FlintOS.Manager.Devices.Transport;

public sealed class WindowsDirectEdbTransport : IBlockEdbTransport
{
    public const int CmdBufferSize = 512;
    public const int DataBufferSize = 32768;

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
    private const uint FILE_FLAG_WRITE_THROUGH = 0x80000000;
    private const uint FILE_BEGIN = 0;

    private SafeFileHandle _cmdHandle;
    private SafeFileHandle _datHandle;
    private nint _cmdBuf;
    private nint _datBuf;
    private bool _disposed;

    public string DevicePath { get; }
    public string MountPoint { get; }

    private unsafe WindowsDirectEdbTransport(string mountPoint, SafeFileHandle cmdHandle, SafeFileHandle datHandle)
    {
        DevicePath = mountPoint;
        MountPoint = mountPoint;
        _cmdHandle = cmdHandle;
        _datHandle = datHandle;
        _cmdBuf = (nint)NativeMemory.AlignedAlloc(CmdBufferSize, 512);
        _datBuf = (nint)NativeMemory.AlignedAlloc(DataBufferSize, 512);
    }

    public static Task<WindowsDirectEdbTransport> OpenAsync(string mountPoint, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string cmdPath = Path.Combine(mountPoint, "cmd_port");
        string datPath = Path.Combine(mountPoint, "dat_port");
        const uint flags = FILE_FLAG_NO_BUFFERING | FILE_FLAG_WRITE_THROUGH;

        var cmdHandle = CreateFileW(cmdPath, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, flags, IntPtr.Zero);
        if (cmdHandle.IsInvalid)
        {
            throw new IOException($"Failed to open {cmdPath} (Win32 error={Marshal.GetLastWin32Error()}).");
        }

        var datHandle = CreateFileW(datPath, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, flags, IntPtr.Zero);
        if (datHandle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            cmdHandle.Dispose();
            throw new IOException($"Failed to open {datPath} (Win32 error={err}).");
        }

        return Task.FromResult(new WindowsDirectEdbTransport(mountPoint, cmdHandle, datHandle));
    }

    public Task WriteCommandAsync(string command, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        return Task.Run(() =>
        {
            unsafe
            {
                byte* cmdPtr = (byte*)_cmdBuf;
                var span = new Span<byte>(cmdPtr, CmdBufferSize);
                span.Clear();
                Encoding.ASCII.GetBytes(command, span[..(CmdBufferSize - 1)]);
                SeekStart(_cmdHandle);
                if (!WriteFile(_cmdHandle, cmdPtr, CmdBufferSize, out uint written, IntPtr.Zero) || written != CmdBufferSize)
                {
                    throw new IOException($"Win32 EDB command write failed (error={Marshal.GetLastWin32Error()}).");
                }
            }
        }, ct);
    }

    public Task<string> ReadCommandResponseAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        return Task.Run(() =>
        {
            unsafe
            {
                byte* cmdPtr = (byte*)_cmdBuf;
                var span = new Span<byte>(cmdPtr, CmdBufferSize);
                span.Clear();
                SeekStart(_cmdHandle);
                if (!ReadFile(_cmdHandle, cmdPtr, CmdBufferSize, out uint read, IntPtr.Zero) || read == 0)
                {
                    return string.Empty;
                }
                int nul = span[..(int)read].IndexOf((byte)0);
                int len = nul >= 0 ? nul : (int)read;
                return Encoding.ASCII.GetString(span[..len]);
            }
        }, ct);
    }

    public Task WriteDataAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (data.Length != DataBufferSize)
        {
            throw new ArgumentException($"EDB data writes must be exactly {DataBufferSize} bytes.", nameof(data));
        }

        return Task.Run(() =>
        {
            unsafe
            {
                byte* datPtr = (byte*)_datBuf;
                data.Span.CopyTo(new Span<byte>(datPtr, DataBufferSize));
                SeekStart(_datHandle);
                if (!WriteFile(_datHandle, datPtr, DataBufferSize, out uint written, IntPtr.Zero) || written != DataBufferSize)
                {
                    throw new IOException($"Win32 EDB data write failed (error={Marshal.GetLastWin32Error()}).");
                }
            }
        }, ct);
    }

    public Task<int> ReadDataAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.Length < DataBufferSize)
        {
            throw new ArgumentException($"Buffer must be at least {DataBufferSize} bytes.", nameof(buffer));
        }

        return Task.Run(() =>
        {
            unsafe
            {
                byte* datPtr = (byte*)_datBuf;
                SeekStart(_datHandle);
                if (!ReadFile(_datHandle, datPtr, DataBufferSize, out uint read, IntPtr.Zero))
                {
                    throw new IOException($"Win32 EDB data read failed (error={Marshal.GetLastWin32Error()}).");
                }
                if (read > 0)
                {
                    new ReadOnlySpan<byte>(datPtr, (int)read).CopyTo(buffer.Span);
                }
                return (int)read;
            }
        }, ct);
    }

    public unsafe ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            _cmdHandle.Dispose();
            _datHandle.Dispose();
            if (_cmdBuf != 0)
            {
                NativeMemory.AlignedFree((void*)_cmdBuf);
                _cmdBuf = 0;
            }
            if (_datBuf != 0)
            {
                NativeMemory.AlignedFree((void*)_datBuf);
                _datBuf = 0;
            }
        }
        return ValueTask.CompletedTask;
    }

    private static void SeekStart(SafeFileHandle handle)
    {
        if (!SetFilePointerEx(handle, 0, out _, FILE_BEGIN))
        {
            throw new IOException($"SetFilePointerEx(0) failed (error={Marshal.GetLastWin32Error()}).");
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFilePointerEx(
        SafeFileHandle hFile,
        long liDistanceToMove,
        out long lpNewFilePointer,
        uint dwMoveMethod);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool ReadFile(
        SafeFileHandle hFile,
        byte* lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool WriteFile(
        SafeFileHandle hFile,
        byte* lpBuffer,
        uint nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten,
        IntPtr lpOverlapped);
}

public sealed class PlatformBlockEdbTransportFactory : IBlockEdbTransportFactory
{
    public async Task<IBlockEdbTransport> OpenAsync(string devicePath, string? existingMountPoint, CancellationToken ct = default)
    {
        if (OperatingSystem.IsLinux())
        {
            return await LinuxDirectEdbTransport.OpenAsync(devicePath, existingMountPoint, ct).ConfigureAwait(false);
        }

        if (OperatingSystem.IsWindows())
        {
            return await WindowsDirectEdbTransport.OpenAsync(existingMountPoint ?? devicePath, ct).ConfigureAwait(false);
        }

        if (OperatingSystem.IsMacOS())
        {
            return await MacOsDirectEdbTransport.OpenAsync(devicePath, existingMountPoint, ct).ConfigureAwait(false);
        }

        throw new PlatformNotSupportedException("Direct EDB block transport supports Linux, Windows, and macOS.");
    }
}
