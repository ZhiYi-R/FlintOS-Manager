using System.Runtime.InteropServices;
using System.Text;

namespace FlintOS.Manager.Devices.Transport;

public sealed class LinuxDirectEdbTransport : IBlockEdbTransport
{
    public const int CmdBufferSize = 512;
    public const int DataBufferSize = 32768;

    private const int O_RDWR = 2;
    private const int O_CREAT = 0x40;
    private const int O_SYNC = 0x101000;
    private const int SEEK_SET = 0;
    private const int EINTR = 4;
    private const int Mode0666 = 0x1B6;

    private static int OpenDirectFlag =>
        RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm
            ? 0x10000
            : 0x4000;

    private int _cmdFd = -1;
    private int _datFd = -1;
    private nint _cmdBuf;
    private nint _datBuf;
    private readonly bool _mountedByUs;
    private bool _disposed;

    public string DevicePath { get; }
    public string MountPoint { get; }

    private unsafe LinuxDirectEdbTransport(string devicePath, string mountPoint, bool mountedByUs, int cmdFd, int datFd)
    {
        DevicePath = devicePath;
        MountPoint = mountPoint;
        _mountedByUs = mountedByUs;
        _cmdFd = cmdFd;
        _datFd = datFd;
        _cmdBuf = (nint)NativeMemory.AlignedAlloc(CmdBufferSize, 512);
        _datBuf = (nint)NativeMemory.AlignedAlloc(DataBufferSize, 512);
    }

    public static async Task<LinuxDirectEdbTransport> OpenAsync(
        string devicePath,
        string? existingMountPoint,
        CancellationToken ct = default)
    {
        bool mountedByUs = string.IsNullOrEmpty(existingMountPoint);
        string mountPoint = mountedByUs
            ? await BlockDeviceHelper.MountLinuxDeviceAsync(devicePath, ct).ConfigureAwait(false)
            : existingMountPoint!;

        string cmdPath = Path.Combine(mountPoint, "cmd_port");
        string datPath = Path.Combine(mountPoint, "dat_port");
        int flags = O_RDWR | O_CREAT | OpenDirectFlag | O_SYNC;

        int cmdFd = OpenFile(cmdPath, flags, Mode0666);
        if (cmdFd < 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            if (mountedByUs)
            {
                await BlockDeviceHelper.UnmountLinuxDeviceAsync(devicePath, CancellationToken.None).ConfigureAwait(false);
            }
            throw new IOException($"Failed to open {cmdPath} with O_DIRECT (errno={errno}).");
        }

        int datFd = OpenFile(datPath, flags, Mode0666);
        if (datFd < 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            CloseFd(cmdFd);
            if (mountedByUs)
            {
                await BlockDeviceHelper.UnmountLinuxDeviceAsync(devicePath, CancellationToken.None).ConfigureAwait(false);
            }
            throw new IOException($"Failed to open {datPath} with O_DIRECT (errno={errno}).");
        }

        return new LinuxDirectEdbTransport(devicePath, mountPoint, mountedByUs, cmdFd, datFd);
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
                int written = Encoding.ASCII.GetBytes(command, span[..(CmdBufferSize - 1)]);
                _ = written;
                SeekStart(_cmdFd);
                WriteExact(_cmdFd, cmdPtr, CmdBufferSize);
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
                SeekStart(_cmdFd);
                int read = ReadAll(_cmdFd, cmdPtr, CmdBufferSize);
                if (read <= 0)
                {
                    return string.Empty;
                }
                int nul = span[..read].IndexOf((byte)0);
                int len = nul >= 0 ? nul : read;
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
                SeekStart(_datFd);
                WriteExact(_datFd, datPtr, DataBufferSize);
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
                SeekStart(_datFd);
                int read = ReadAll(_datFd, datPtr, DataBufferSize);
                if (read > 0)
                {
                    new ReadOnlySpan<byte>(datPtr, read).CopyTo(buffer.Span);
                }
                return read;
            }
        }, ct);
    }

    private unsafe void FreeBuffers()
    {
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

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        if (_cmdFd >= 0)
        {
            CloseFd(_cmdFd);
            _cmdFd = -1;
        }
        if (_datFd >= 0)
        {
            CloseFd(_datFd);
            _datFd = -1;
        }
        FreeBuffers();

        if (_mountedByUs)
        {
            try
            {
                await BlockDeviceHelper.UnmountLinuxDeviceAsync(DevicePath, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Ignore unmount errors during cleanup.
            }
        }
    }

    private static void SeekStart(int fd)
    {
        long rc = Lseek(fd, 0, SEEK_SET);
        if (rc < 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            throw new IOException($"lseek(0) failed (errno={errno}).");
        }
    }

    private static unsafe void WriteExact(int fd, byte* buf, int length)
    {
        int offset = 0;
        while (offset < length)
        {
            nint rc = Write(fd, buf + offset, (nuint)(length - offset));
            if (rc < 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                if (errno == EINTR)
                {
                    continue;
                }
                throw new IOException($"Direct EDB write failed (errno={errno}).");
            }
            if (rc == 0)
            {
                throw new IOException("Direct EDB write returned 0 bytes.");
            }
            offset += (int)rc;
        }
    }

    private static unsafe int ReadAll(int fd, byte* buf, int length)
    {
        int offset = 0;
        while (offset < length)
        {
            nint rc = Read(fd, buf + offset, (nuint)(length - offset));
            if (rc < 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                if (errno == EINTR)
                {
                    continue;
                }
                throw new IOException($"Direct EDB read failed (errno={errno}).");
            }
            if (rc == 0)
            {
                break;
            }
            offset += (int)rc;
        }
        return offset;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int OpenFile(string pathname, int flags, int mode);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int CloseFd(int fd);

    [DllImport("libc", EntryPoint = "lseek", SetLastError = true)]
    private static extern long Lseek(int fd, long offset, int whence);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern unsafe nint Read(int fd, byte* buf, nuint count);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern unsafe nint Write(int fd, byte* buf, nuint count);
}
