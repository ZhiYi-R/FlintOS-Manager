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
    public bool IsNandWritable => (Flags & (1U << 5)) != 0;
    public bool IsStage3Os => (Flags & (1U << 8)) != 0;
    public uint ArmMhz => ArmClkHz / 1_000_000U;
    public uint HclkMhz => HclkHz / 1_000_000U;
    public uint PclkMhz => PclkHz / 1_000_000U;
}

public sealed record PrimeNandSelfTestDiag(
    uint Status,
    uint Step,
    uint RespStep,
    uint LockMode,
    uint NfStat,
    uint NfSblk,
    uint NfEblk,
    uint NfCont,
    uint GplDat,
    uint NandStatus,
    uint EccErr0,
    uint NfConf,
    uint BootNfCont,
    uint BootNfConf)
{
    public bool Passed => Status == 0 && Step == 0;
}

public sealed class PrimeFls2Client
{
    public const ushort Stage2Vid = 0xCAFE;
    public const ushort Stage2Pid = 0x4003;
    public const byte Stage2Class = 0xFF;
    public const byte Stage2SubClass = 0xF1;
    public const byte Stage2Proto = 0x01;
    public const byte Stage3Class = 0xFF;
    public const byte Stage3SubClass = 0xF1;
    public const byte Stage3Proto = 0x02;

    public const byte EpOut = 0x02;
    public const byte EpIn = 0x81;

    public const uint Magic = 0x32534C46U; // "FLS2"
    public const uint CmdPing = 0x01;
    public const uint CmdInfo = 0x02;
    public const uint CmdRamLoad = 0x10;
    public const uint CmdBoot = 0x11;
    public const uint CmdNandReadVirt = 0x20;
    public const uint CmdFlashOs = 0x21;
    public const uint CmdFormatFat = 0x22;
    public const uint CmdNandSelfTest = 0x23;
    public const uint CmdReboot = 0x30;
    public const uint CmdPowerOff = 0x31;
    public const uint CmdRebootBootloader = 0x32;
    public const uint FormatFatMagic = 0x464D5431U; // "FMT1"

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

    public (PrimePreambleInfo Preamble, uint Crc32) RamLoadOs(
        ReadOnlySpan<byte> romData,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default,
        string stageLabel = "RAM Load FLINTOS.ROM")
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
                stageLabel,
                sent,
                romData.Length,
                0,
                0,
                speed,
                null,
                $"{sent}/{romData.Length} B"));
        }

        var (finStatus, devCrc, devSize) = ReceiveResponse(timeoutMs: 30000);
        if (finStatus != 0)
        {
            throw new IOException($"FLS2 RAM_LOAD finish failed: status={finStatus}.");
        }
        if (devSize != (uint)romData.Length || devCrc != hostCrc)
        {
            throw new InvalidDataException(
                $"CRC/size mismatch: device size={devSize} crc=0x{devCrc:X8}, host size={romData.Length} crc=0x{hostCrc:X8}.");
        }

        return (pre, hostCrc);
    }

    public void RamBootOs(
        ReadOnlySpan<byte> romData,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        var (pre, hostCrc) = RamLoadOs(romData, progress, ct, stageLabel: "RAM Boot FLINTOS.ROM");
        var (bootStatus, _, _) = SendCommand(CmdBoot, pre.Entry, hostCrc);
        if (bootStatus != 0)
        {
            throw new IOException($"FLS2 BOOT rejected: status={bootStatus}.");
        }
    }

    public uint FlashOsToNand(
        ReadOnlySpan<byte> romData,
        bool bootAfterFlash = true,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        var scaledProgress = progress is null
            ? null
            : new SyncForwardProgress(p => progress.Report(new FlashOperationProgress(
                p.Stage,
                (long)Math.Round(p.Percentage * 0.70),
                100,
                p.CurrentPage,
                p.CurrentBlock,
                p.SpeedBytesPerSec,
                p.EstimatedRemaining,
                p.Message)));

        var (pre, hostCrc) = RamLoadOs(romData, scaledProgress, ct, stageLabel: "RAM Load FLINTOS.ROM");

        progress?.Report(new FlashOperationProgress(
            "Flash NAND",
            75,
            100,
            0,
            0,
            0,
            null,
            "Writing 0:/FLINTOS.ROM & verifying CRC32..."));

        var (st, rbCrc, rbSize) = SendCommand(CmdFlashOs, (uint)romData.Length, hostCrc, timeoutMs: 120000);
        if (st != 0)
        {
            throw new IOException($"FLS2 FLASH_OS failed: status={st} val0=0x{rbCrc:X8} val1=0x{rbSize:X8}.");
        }
        if (rbSize != (uint)romData.Length || rbCrc != hostCrc)
        {
            throw new InvalidDataException(
                $"NAND readback mismatch: size={rbSize}/{romData.Length} crc=0x{rbCrc:X8}/0x{hostCrc:X8}.");
        }

        progress?.Report(new FlashOperationProgress(
            "Flash NAND",
            95,
            100,
            0,
            0,
            0,
            null,
            $"Verified readback CRC32 0x{rbCrc:X8}"));

        if (bootAfterFlash)
        {
            var (bootStatus, _, _) = SendCommand(CmdBoot, pre.Entry, hostCrc);
            if (bootStatus != 0)
            {
                throw new IOException($"FLS2 BOOT rejected: status={bootStatus}.");
            }
        }

        progress?.Report(new FlashOperationProgress(
            "Flash NAND",
            100,
            100,
            0,
            0,
            0,
            null,
            $"Verified readback CRC32 0x{rbCrc:X8}"));
        return rbCrc;
    }

    public uint FormatFat(int timeoutMs = 60000)
    {
        var (status, fresult, sectors) = SendCommand(CmdFormatFat, FormatFatMagic, 0, timeoutMs);
        if (status != 0)
        {
            throw new IOException($"FLS2 FORMAT_FAT failed: status={status} fresult={fresult} sectors={sectors}.");
        }
        return sectors;
    }

    public PrimeNandSelfTestDiag RunNandSelfTest(int timeoutMs = 15000)
    {
        var (status, dlen, respStep) = SendCommand(CmdNandSelfTest, timeoutMs: timeoutMs);
        if (dlen != 48)
        {
            throw new IOException($"Unexpected NAND self-test diag length: {dlen} (status={status}).");
        }

        Span<byte> raw = stackalloc byte[48];
        _usb.BulkReadExact(EpIn, raw, 5000);
        return new PrimeNandSelfTestDiag(
            Status: status,
            Step: ReadU32(raw, 0),
            RespStep: respStep,
            LockMode: ReadU32(raw, 4),
            NfStat: ReadU32(raw, 8),
            NfSblk: ReadU32(raw, 12),
            NfEblk: ReadU32(raw, 16),
            NfCont: ReadU32(raw, 20),
            GplDat: ReadU32(raw, 24),
            NandStatus: ReadU32(raw, 28),
            EccErr0: ReadU32(raw, 32),
            NfConf: ReadU32(raw, 36),
            BootNfCont: ReadU32(raw, 40),
            BootNfConf: ReadU32(raw, 44));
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

    public void Reboot() => SendResetCommand(CmdReboot, "REBOOT");

    public void PowerOff() => SendResetCommand(CmdPowerOff, "POWEROFF");

    public void RebootToBootloader() => SendResetCommand(CmdRebootBootloader, "REBOOT_BL");

    private void SendResetCommand(uint cmd, string name)
    {
        Span<byte> pkt = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.Slice(0, 4), Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.Slice(4, 4), cmd);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.Slice(8, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.Slice(12, 4), 0);

        int written = _usb.BulkWrite(EpOut, pkt, timeoutMs: 3000);
        if (written != 16)
        {
            throw new IOException($"Short FLS2 {name} write: {written}/16.");
        }

        try
        {
            var (status, _, _) = ReceiveResponse(timeoutMs: 3000);
            if (status != 0)
            {
                throw new IOException($"FLS2 {name} failed: status={status}.");
            }
        }
        catch (IOException)
        {
            // Device may reset USB immediately after accepting the command.
        }
    }

    private sealed class SyncForwardProgress(Action<FlashOperationProgress> handler) : IProgress<FlashOperationProgress>
    {
        public void Report(FlashOperationProgress value) => handler(value);
    }

    private static uint ReadU32(ReadOnlySpan<byte> buf, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(offset, 4));
}
