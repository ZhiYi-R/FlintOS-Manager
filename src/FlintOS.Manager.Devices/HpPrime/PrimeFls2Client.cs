using System.Buffers.Binary;
using System.Diagnostics;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Devices.Transport;

namespace FlintOS.Manager.Devices.HpPrime;

public sealed record PrimeStage2Info(
    uint Version,
    uint DramBase,
    uint DramLimit,
    uint LoaderBase,
    uint ArmClkHz,
    uint HclkHz,
    uint PclkHz,
    uint NandVirtBytes,
    uint FatSectors,
    uint BatteryMv,
    uint Flags,
    uint FlintOsSize,
    uint StockOsSize,
    uint LastLoadAddr,
    uint LastLoadSize,
    uint LastLoadCrc32)
{
    public string VersionText => $"v{Version >> 16}.{Version & 0xFFFF}";
    public bool IsNandOk => (Flags & (1U << 0)) != 0;
    public bool IsHighSpeed => (Flags & (1U << 1)) != 0;
    public bool IsFatMounted => (Flags & (1U << 2)) != 0;
    public bool HasFlintOs => (Flags & (1U << 3)) != 0;
    public bool HasStockOs => (Flags & (1U << 4)) != 0;
    public uint ArmMhz => ArmClkHz / 1_000_000U;
    public uint HclkMhz => HclkHz / 1_000_000U;
    public uint PclkMhz => PclkHz / 1_000_000U;
}

public sealed class PrimeFls2Client
{
    public const ushort Stage2Vid = 0xCAFE;
    public const ushort Stage2Pid = 0x4003;
    public const byte Stage2Class = 0xFF;
    public const byte Stage2SubClass = 0xF1;
    public const byte Stage2Proto = 0x01;

    public const byte EpOut = 0x02;
    public const byte EpIn = 0x81;

    public const uint Magic = 0x32534C46U; // "FLS2"
    public const uint CmdPing = 0x01;
    public const uint CmdInfo = 0x02;
    public const uint CmdRamLoad = 0x10;
    public const uint CmdBoot = 0x11;
    public const uint CmdNandReadVirt = 0x20;
    public const uint CmdReboot = 0x30;
    public const uint CmdPowerOff = 0x31;

    public const int NandChunkMax = 131072; // 128 KiB
    public const uint FatVirtualBase = 0x00502000U;
    public const uint BlockSizeBytes = 131072U;

    private readonly IUsbBulkStream _usb;

    public PrimeFls2Client(IUsbBulkStream usb)
    {
        _usb = usb;
    }

    public (uint Status, uint Val0, uint Val1) SendCommand(uint cmd, uint arg0 = 0, uint arg1 = 0, int timeoutMs = 5000)
    {
        Span<byte> pkt = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.Slice(0, 4), Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.Slice(4, 4), cmd);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.Slice(8, 4), arg0);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.Slice(12, 4), arg1);

        int written = _usb.BulkWrite(EpOut, pkt, timeoutMs);
        if (written != 16)
        {
            throw new IOException($"Short FLS2 request write: {written}/16.");
        }
        return ReceiveResponse(timeoutMs);
    }

    public (uint Status, uint Val0, uint Val1) ReceiveResponse(int timeoutMs = 5000)
    {
        Span<byte> raw = stackalloc byte[16];
        _usb.BulkReadExact(EpIn, raw, timeoutMs);
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(0, 4));
        if (magic != Magic)
        {
            throw new InvalidDataException($"Bad FLS2 response magic: 0x{magic:X8}.");
        }
        uint status = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(4, 4));
        uint val0 = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(8, 4));
        uint val1 = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(12, 4));
        return (status, val0, val1);
    }

    public (uint Version, uint Flags) Ping(int timeoutMs = 5000)
    {
        var (status, ver, flags) = SendCommand(CmdPing, timeoutMs: timeoutMs);
        if (status != 0)
        {
            throw new IOException($"FLS2 PING failed: status={status}.");
        }
        return (ver, flags);
    }

    public PrimeStage2Info GetInfo(int timeoutMs = 5000)
    {
        var (status, len, _) = SendCommand(CmdInfo, timeoutMs: timeoutMs);
        if (status != 0 || len != 64)
        {
            throw new IOException($"FLS2 INFO failed: status={status} len={len}.");
        }
        Span<byte> raw = stackalloc byte[64];
        _usb.BulkReadExact(EpIn, raw, timeoutMs);

        return new PrimeStage2Info(
            Version: ReadU32(raw, 0),
            DramBase: ReadU32(raw, 4),
            DramLimit: ReadU32(raw, 8),
            LoaderBase: ReadU32(raw, 12),
            ArmClkHz: ReadU32(raw, 16),
            HclkHz: ReadU32(raw, 20),
            PclkHz: ReadU32(raw, 24),
            NandVirtBytes: ReadU32(raw, 28),
            FatSectors: ReadU32(raw, 32),
            BatteryMv: ReadU32(raw, 36),
            Flags: ReadU32(raw, 40),
            FlintOsSize: ReadU32(raw, 44),
            StockOsSize: ReadU32(raw, 48),
            LastLoadAddr: ReadU32(raw, 52),
            LastLoadSize: ReadU32(raw, 56),
            LastLoadCrc32: ReadU32(raw, 60));
    }

    public void RamBootOs(
        ReadOnlySpan<byte> romData,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        var pre = PrimePreamble.ParseAndValidate(romData, allowStage2: false, requireStage3: true);
        uint hostCrc = ChecksumUtils.ComputeCrc32(romData);

        var (startStatus, _, _) = SendCommand(CmdRamLoad, pre.LoadAddr, (uint)romData.Length);
        if (startStatus != 0)
        {
            throw new IOException($"FLS2 RAM_LOAD rejected: status={startStatus}.");
        }

        const int chunkSize = 16384;
        var sw = Stopwatch.StartNew();
        for (int sent = 0; sent < romData.Length;)
        {
            ct.ThrowIfCancellationRequested();
            int len = Math.Min(chunkSize, romData.Length - sent);
            int n = _usb.BulkWrite(EpOut, romData.Slice(sent, len), timeoutMs: 10000);
            if (n != len)
            {
                throw new IOException($"Short bulk write during FLS2 RAM_LOAD: {n}/{len}.");
            }
            sent += n;
            double speed = sw.Elapsed.TotalSeconds > 0.05 ? sent / sw.Elapsed.TotalSeconds : 0;
            progress?.Report(new FlashOperationProgress(
                "RAM Boot FLINTOS.ROM",
                sent,
                romData.Length,
                0,
                0,
                speed,
                null,
                $"{sent}/{romData.Length} B"));
        }

        var (finStatus, devCrc, devSize) = ReceiveResponse(timeoutMs: 10000);
        if (finStatus != 0)
        {
            throw new IOException($"FLS2 RAM_LOAD finish failed: status={finStatus}.");
        }
        if (devSize != (uint)romData.Length || devCrc != hostCrc)
        {
            throw new InvalidDataException(
                $"CRC/size mismatch: device size={devSize} crc=0x{devCrc:X8}, host size={romData.Length} crc=0x{hostCrc:X8}.");
        }

        var (bootStatus, _, _) = SendCommand(CmdBoot, pre.Entry, hostCrc);
        if (bootStatus != 0)
        {
            throw new IOException($"FLS2 BOOT rejected: status={bootStatus}.");
        }
    }

    public byte[] ReadVirtualNandChunk(uint offset, int length, int timeoutMs = 15000)
    {
        if (length <= 0 || length > NandChunkMax)
        {
            throw new ArgumentOutOfRangeException(nameof(length), $"Chunk length must be 1..{NandChunkMax}.");
        }

        var (status, devCrc, rlen) = SendCommand(CmdNandReadVirt, offset, (uint)length, timeoutMs);
        if (status != 0 || rlen != (uint)length)
        {
            throw new IOException($"FLS2 NAND_READ_VIRT failed at 0x{offset:X8}: status={status} len={rlen}.");
        }

        byte[] data = new byte[length];
        _usb.BulkReadExact(EpIn, data, timeoutMs);
        uint hostCrc = ChecksumUtils.ComputeCrc32(data);
        if (hostCrc != devCrc)
        {
            throw new InvalidDataException(
                $"NAND chunk CRC32 mismatch at 0x{offset:X8}: host=0x{hostCrc:X8} dev=0x{devCrc:X8}.");
        }
        return data;
    }

    public async Task<long> DumpVirtualNandAsync(
        Stream destination,
        uint startOffset,
        long totalBytes,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (totalBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalBytes), "Dump size must be positive.");
        }

        var sw = Stopwatch.StartNew();
        long done = 0;
        while (done < totalBytes)
        {
            ct.ThrowIfCancellationRequested();
            int chunkLen = (int)Math.Min(totalBytes - done, NandChunkMax);
            uint curOffset = checked((uint)(startOffset + done));
            byte[] chunk = ReadVirtualNandChunk(curOffset, chunkLen);
            await destination.WriteAsync(chunk, ct).ConfigureAwait(false);
            done += chunkLen;

            double speed = sw.Elapsed.TotalSeconds > 0.05 ? done / sw.Elapsed.TotalSeconds : 0;
            TimeSpan? eta = speed > 0 ? TimeSpan.FromSeconds((totalBytes - done) / speed) : null;
            progress?.Report(new FlashOperationProgress(
                "Backup Prime NAND",
                done,
                totalBytes,
                (uint)(curOffset / 2048U),
                0,
                speed,
                eta,
                $"0x{curOffset:X8} ({done / (1024 * 1024.0):F2}/{totalBytes / (1024 * 1024.0):F2} MiB)"));
        }

        return done;
    }

    public void Reboot()
    {
        var (status, _, _) = SendCommand(CmdReboot);
        if (status != 0)
        {
            throw new IOException($"FLS2 REBOOT failed: status={status}.");
        }
    }

    public void PowerOff()
    {
        var (status, _, _) = SendCommand(CmdPowerOff);
        if (status != 0)
        {
            throw new IOException($"FLS2 POWEROFF failed: status={status}.");
        }
    }

    private static uint ReadU32(ReadOnlySpan<byte> buf, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(offset, 4));
}
