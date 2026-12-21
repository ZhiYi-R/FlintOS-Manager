using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FlintOS.Manager.Devices.Transport;

public sealed class WindowsScsiPassThroughTransport : IBxcScsiTransport
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const int ERROR_ACCESS_DENIED = 5;

    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    private const uint IOCTL_SCSI_PASS_THROUGH_DIRECT = 0x0004D014;
    private const byte SCSI_IOCTL_DATA_OUT = 0;
    private const byte SCSI_IOCTL_DATA_IN = 1;
    private const byte SCSI_IOCTL_DATA_UNSPECIFIED = 2;
    private const int SenseBufferLength = 32;
    private const uint CR_SUCCESS = 0;

    private static readonly Guid DiskInterfaceGuid = new("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
    private static readonly nint InvalidHandleValue = new(-1);

    private SafeFileHandle? _handle;

    // Exposed for ABI verification tests (natural Win64 alignment: 56 / 24 / 36).
    internal static int StructSize => Marshal.SizeOf<ScsiPassThroughDirect>();
    internal static int DataBufferOffset => Marshal.OffsetOf<ScsiPassThroughDirect>(nameof(ScsiPassThroughDirect.DataBuffer)).ToInt32();
    internal static int CdbOffset => Marshal.OffsetOf<ScsiPassThroughDirect>(nameof(ScsiPassThroughDirect.Cdb)).ToInt32();

    public WindowsScsiPassThroughTransport(string diskInterfacePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows SCSI pass-through transport is supported on Windows only.");
        }

        var handle = CreateFileW(
            diskInterfacePath,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            if (err == ERROR_ACCESS_DENIED)
            {
                throw new UnauthorizedAccessException(
                    "Administrator privileges are required for Windows USBSTOR recovery access (or bind WinUSB via Zadig).");
            }
            throw new IOException($"Failed to open disk {diskInterfacePath} for SCSI pass-through (Win32 error={err}).");
        }

        _handle = handle;
    }

    public static IReadOnlyList<(string DevicePath, string InstanceId)> EnumeratePrimeRecoveryDisks()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Array.Empty<(string, string)>();
        }

        var results = new List<(string, string)>();
        Guid guid = DiskInterfaceGuid;
        nint devInfoSet = SetupDiGetClassDevsW(ref guid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfoSet == IntPtr.Zero || devInfoSet == InvalidHandleValue)
        {
            return results;
        }

        try
        {
            var ifaceData = new SpDeviceInterfaceData { CbSize = (uint)Marshal.SizeOf<SpDeviceInterfaceData>() };
            for (uint index = 0; SetupDiEnumDeviceInterfaces(devInfoSet, IntPtr.Zero, ref guid, index, ref ifaceData); index++)
            {
                uint required = 0;
                _ = SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref ifaceData, IntPtr.Zero, 0, out required, IntPtr.Zero);
                if (required < 8) continue;

                var devInfo = new SpDevInfoData { CbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
                nint detailBuf = Marshal.AllocHGlobal((int)required);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref ifaceData, detailBuf, required, out _, ref devInfo))
                    {
                        continue;
                    }

                    string? path = Marshal.PtrToStringUni(nint.Add(detailBuf, 4));
                    if (string.IsNullOrWhiteSpace(path)) continue;

                    string? matchedId = FindMatchingAncestorId(devInfo.DevInst, "VID_03F0&PID_0441", maxHops: 3);
                    if (matchedId is not null)
                    {
                        results.Add((path, matchedId));
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            _ = SetupDiDestroyDeviceInfoList(devInfoSet);
        }

        return results;
    }

    public unsafe (byte Status, byte[] Payload) SendScsi(
        ReadOnlySpan<byte> cdb,
        ReadOnlySpan<byte> dataOut = default,
        int dataInLength = 0,
        int timeoutMs = 5000)
    {
        ObjectDisposedException.ThrowIf(_handle is null || _handle.IsInvalid, this);
        bool hasOut = !dataOut.IsEmpty;
        if (hasOut && dataInLength > 0)
        {
            throw new ArgumentException("SCSI pass-through command cannot transfer both IN and OUT.");
        }
        if (cdb.Length is 0 or > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(cdb), "CDB length must be 1..16 bytes.");
        }

        int xferLen = hasOut ? dataOut.Length : dataInLength;
        byte dataIn = hasOut ? SCSI_IOCTL_DATA_OUT : (dataInLength > 0 ? SCSI_IOCTL_DATA_IN : SCSI_IOCTL_DATA_UNSPECIFIED);

        int headerSize = Marshal.SizeOf<ScsiPassThroughDirect>();
        int totalSize = headerSize + SenseBufferLength;
        nint sptdPtr = (nint)NativeMemory.AllocZeroed((nuint)totalSize);
        nint dataPtr = xferLen > 0 ? (nint)NativeMemory.AlignedAlloc((nuint)xferLen, 512) : IntPtr.Zero;

        try
        {
            if (hasOut)
            {
                dataOut.CopyTo(new Span<byte>((void*)dataPtr, xferLen));
            }
            else if (dataInLength > 0)
            {
                new Span<byte>((void*)dataPtr, xferLen).Clear();
            }

            ref var sptd = ref *(ScsiPassThroughDirect*)sptdPtr;
            sptd.Length = (ushort)headerSize;
            sptd.CdbLength = (byte)cdb.Length;
            sptd.SenseInfoLength = SenseBufferLength;
            sptd.DataIn = dataIn;
            sptd.DataTransferLength = (uint)xferLen;
            sptd.TimeOutValue = (uint)Math.Max(1, (timeoutMs + 999) / 1000);
            sptd.DataBuffer = dataPtr;
            sptd.SenseInfoOffset = (uint)headerSize;
            fixed (byte* cdbPtr = sptd.Cdb)
            {
                cdb.CopyTo(new Span<byte>(cdbPtr, 16));
            }

            if (!DeviceIoControl(
                _handle,
                IOCTL_SCSI_PASS_THROUGH_DIRECT,
                sptdPtr,
                (uint)totalSize,
                sptdPtr,
                (uint)totalSize,
                out _,
                IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                throw new IOException($"IOCTL_SCSI_PASS_THROUGH_DIRECT failed (Win32 error={err}).");
            }

            byte status = sptd.ScsiStatus;
            byte[] payload = Array.Empty<byte>();
            if (dataInLength > 0)
            {
                int retLen = (int)Math.Min(sptd.DataTransferLength, (uint)dataInLength);
                payload = new byte[retLen];
                if (retLen > 0)
                {
                    new ReadOnlySpan<byte>((void*)dataPtr, retLen).CopyTo(payload);
                }
            }
            return (status, payload);
        }
        finally
        {
            if (dataPtr != IntPtr.Zero)
            {
                NativeMemory.AlignedFree((void*)dataPtr);
            }
            NativeMemory.Free((void*)sptdPtr);
        }
    }

    public void Dispose()
    {
        _handle?.Dispose();
        _handle = null;
    }

    private static string? FindMatchingAncestorId(uint startDevInst, string token, int maxHops)
    {
        uint cur = startDevInst;
        char[] idBuf = new char[512];
        for (int hop = 0; hop <= maxHops; hop++)
        {
            if (CM_Get_Device_IDW(cur, idBuf, idBuf.Length, 0) == CR_SUCCESS)
            {
                int nul = Array.IndexOf(idBuf, '\0');
                string id = new(idBuf, 0, nul >= 0 ? nul : idBuf.Length);
                if (id.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    return id;
                }
            }
            if (CM_Get_Parent(out uint parent, cur, 0) != CR_SUCCESS)
            {
                break;
            }
            cur = parent;
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ScsiPassThroughDirect
    {
        public ushort Length;
        public byte ScsiStatus;
        public byte PathId;
        public byte TargetId;
        public byte Lun;
        public byte CdbLength;
        public byte SenseInfoLength;
        public byte DataIn;
        public uint DataTransferLength;
        public uint TimeOutValue;
        public nint DataBuffer;
        public uint SenseInfoOffset;
        public fixed byte Cdb[16];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public uint CbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public nint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public uint CbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public nint Reserved;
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

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        nint lpInBuffer,
        uint nInBufferSize,
        nint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint SetupDiGetClassDevsW(
        ref Guid classGuid,
        IntPtr enumerator,
        IntPtr hwndParent,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        nint deviceInfoSet,
        IntPtr deviceInfoData,
        ref Guid interfaceClassGuid,
        uint memberIndex,
        ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        nint deviceInfoSet,
        ref SpDeviceInterfaceData deviceInterfaceData,
        nint deviceInterfaceDetailData,
        uint deviceInterfaceDetailDataSize,
        out uint requiredSize,
        IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        nint deviceInfoSet,
        ref SpDeviceInterfaceData deviceInterfaceData,
        nint deviceInterfaceDetailData,
        uint deviceInterfaceDetailDataSize,
        out uint requiredSize,
        ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(nint deviceInfoSet);

    [DllImport("cfgmgr32.dll", SetLastError = false)]
    private static extern uint CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll", SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_IDW(uint dnDevInst, char[] buffer, int bufferLen, uint ulFlags);
}
