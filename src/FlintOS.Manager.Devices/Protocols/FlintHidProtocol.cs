using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Devices.Transport;

namespace FlintOS.Manager.Devices.Protocols;

public enum FhidCmd : byte
{
    Ping = 0x01,
    GetInfo = 0x02,
    CalcEval = 0x10,
    CalcStatus = 0x11,
    CalcAbort = 0x12,
    OtaBegin = 0x20,
    OtaData = 0x21,
    OtaCommit = 0x22,
    NandRead = 0x23,
    FormatFat = 0x24,
    NandSelfTest = 0x25,
    Reboot = 0x30,
    PowerOff = 0x31,
    RebootBootloader = 0x32,
}

public enum FhidStatus : byte
{
    Ok = 0,
    BadCmd = 1,
    BadArg = 2,
    Busy = 3,
    Timeout = 4,
    CrcErr = 5,
    IoErr = 6,
    Unsupported = 7,
    PreambleErr = 8,
}

public sealed record FhidPingResult(
    FhidStatus Status,
    FlintModelId ModelId,
    FlintStage Stage,
    ushort ProtocolVersion,
    uint Caps);

/// <summary>
/// Unified FlintOS HID wire protocol (FHID v1) client shared by HP Prime Rev.C
/// (pure HID 0xCAFE:0x4004/0x4005) and HP 39GII (composite HID 0xCAFE:0x4007).
/// </summary>
public sealed class FlintHidProtocol
{
    public const ushort VendorId = 0xCAFE;
    public const ushort PidPrimeOs = 0x4004;
    public const ushort PidPrimeBootloader = 0x4005;
    public const ushort PidHp39giiComposite = 0x4007;

    public const int ReportSize = 64;
    public const int HeaderSize = 8;
    public const int MaxPayload = ReportSize - HeaderSize; // 56 bytes
    public const int OtaDataMax = MaxPayload - 4;          // 52 bytes
    public const int OtaWindowPackets = 64;                // 3328 B / ACK

    public const byte Magic0 = (byte)'F';
    public const byte Magic1 = (byte)'H';
    public const byte Version = 1;
    public const byte RespBit = 0x80;

    public const byte FlagFirst = 0x01;
    public const byte FlagLast = 0x02;
    public const byte FlagError = 0x04;

    public const uint FormatFatMagic = 0x464D5431; // "FMT1"
    public const uint PrimeDramBase = 0x30000000;
    public const uint PrimeDramLimit = 0x31C00000;

    private readonly IHidTransport _hid;

    public FlintHidProtocol(IHidTransport hid)
    {
        _hid = hid;
    }

    public static byte[] BuildPacket(byte cmd, byte seq, byte flags, ReadOnlySpan<byte> payload, int reportLength = 65)
    {
        if (payload.Length > MaxPayload)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), $"FHID payload {payload.Length} > {MaxPayload}");
        }

        bool prependReportId = reportLength >= ReportSize + 1;
        int outLen = prependReportId ? Math.Max(ReportSize + 1, reportLength) : ReportSize;
        byte[] buf = new byte[outLen];
        int o = prependReportId ? 1 : 0;
        buf[o + 0] = Magic0;
        buf[o + 1] = Magic1;
        buf[o + 2] = Version;
        buf[o + 3] = cmd;
        buf[o + 4] = seq;
        buf[o + 5] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(o + 6, 2), (ushort)payload.Length);
        if (payload.Length > 0)
        {
            payload.CopyTo(buf.AsSpan(o + HeaderSize, payload.Length));
        }
        return buf;
    }

    public static bool TryParsePacket(ReadOnlySpan<byte> raw, out byte cmd, out byte seq, out byte flags, out byte[] payload)
    {
        cmd = 0;
        seq = 0;
        flags = 0;
        payload = Array.Empty<byte>();

        ReadOnlySpan<byte> pkt = (raw.Length == ReportSize + 1 && raw[0] == 0x00)
            ? raw.Slice(1, ReportSize)
            : raw;
        if (pkt.Length < HeaderSize)
        {
            return false;
        }
        if (pkt[0] != Magic0 || pkt[1] != Magic1 || pkt[2] != Version)
        {
            return false;
        }
        ushort len = BinaryPrimitives.ReadUInt16LittleEndian(pkt.Slice(6, 2));
        if (len > MaxPayload || HeaderSize + len > pkt.Length)
        {
            return false;
        }
        cmd = pkt[3];
        seq = pkt[4];
        flags = pkt[5];
        payload = pkt.Slice(HeaderSize, len).ToArray();
        return true;
    }

    public static void SendMessage(IHidStream stream, FhidCmd cmd, ReadOnlySpan<byte> data)
    {
        int outLen = Math.Max(ReportSize + 1, stream.MaxOutputReportLength);
        if (data.Length == 0)
        {
            stream.Write(BuildPacket((byte)cmd, 0, FlagFirst | FlagLast, ReadOnlySpan<byte>.Empty, outLen));
            return;
        }

        int off = 0;
        byte seq = 0;
        while (off < data.Length)
        {
            int take = Math.Min(MaxPayload, data.Length - off);
            byte flags = 0;
            if (off == 0) flags |= FlagFirst;
            if (off + take >= data.Length) flags |= FlagLast;
            stream.Write(BuildPacket((byte)cmd, seq++, flags, data.Slice(off, take), outLen));
            off += take;
        }
    }

    public static (FhidStatus Status, byte[] Body) ReceiveMessage(
        IHidStream stream,
        FhidCmd expectedCmd,
        CancellationToken ct = default)
    {
        byte wantCmd = (byte)((byte)expectedCmd | RespBit);
        byte[] raw = new byte[Math.Max(ReportSize + 1, stream.MaxInputReportLength)];
        using var ms = new MemoryStream();
        bool started = false;
        byte expectedSeq = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = stream.Read(raw);
            if (read <= 0)
            {
                throw new IOException($"FHID read returned {read} bytes.");
            }
            if (!TryParsePacket(raw.AsSpan(0, read), out byte cmd, out byte seq, out byte flags, out byte[] payload))
            {
                continue;
            }
            if (cmd != wantCmd)
            {
                continue;
            }
            if ((flags & FlagFirst) != 0)
            {
                ms.SetLength(0);
                started = true;
                expectedSeq = (byte)(seq + 1);
            }
            else if (!started || seq != expectedSeq)
            {
                started = false;
                ms.SetLength(0);
                continue;
            }
            else
            {
                expectedSeq = (byte)(seq + 1);
            }

            if (payload.Length > 0)
            {
                ms.Write(payload, 0, payload.Length);
            }
            if ((flags & FlagLast) != 0)
            {
                byte[] all = ms.ToArray();
                if (all.Length == 0)
                {
                    throw new InvalidDataException($"Empty FHID response for {expectedCmd}.");
                }
                return ((FhidStatus)all[0], all[1..]);
            }
        }
    }

    public static FhidPingResult Ping(IHidStream stream, CancellationToken ct = default)
    {
        SendMessage(stream, FhidCmd.Ping, ReadOnlySpan<byte>.Empty);
        var (status, body) = ReceiveMessage(stream, FhidCmd.Ping, ct);
        if (body.Length < 11)
        {
            throw new InvalidDataException($"Short FHID PING body ({body.Length} B).");
        }
        return new FhidPingResult(
            status,
            (FlintModelId)body[0],
            (FlintStage)body[1],
            BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(3, 2)),
            BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(7, 4)));
    }

    public static FlintDeviceInfo ParseDeviceInfo(ReadOnlySpan<byte> body)
    {
        if (body.Length < 128)
        {
            throw new InvalidDataException($"Short FHID device info ({body.Length}/128 B).");
        }

        static string ReadCString(ReadOnlySpan<byte> span)
        {
            int nul = span.IndexOf((byte)0);
            return Encoding.UTF8.GetString(nul >= 0 ? span[..nul] : span);
        }

        return new FlintDeviceInfo(
            ProtocolVersion: BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(0, 2)),
            ModelId: (FlintModelId)body[2],
            Stage: (FlintStage)body[3],
            RawCaps: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(4, 4)),
            CpuHz: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(8, 4)),
            HclkHz: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(12, 4)),
            PclkHz: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(16, 4)),
            BatteryMv: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(20, 4)),
            HeapFreeBytes: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(24, 4)),
            HeapTotalBytes: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(28, 4)),
            StorageFreeKb: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(32, 4)),
            StorageTotalKb: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(36, 4)),
            NandVirtualBytes: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(40, 4)),
            FlintOsRomSize: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(44, 4)),
            StockRomSize: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(48, 4)),
            UptimeMs: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(52, 4)),
            DramBase: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(56, 4)),
            DramLimit: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(60, 4)),
            LoaderBase: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(64, 4)),
            FirmwareVersion: ReadCString(body.Slice(72, 32)),
            PlatformName: ReadCString(body.Slice(104, 24)));
    }

    public static bool ValidatePrimePreamble(ReadOnlySpan<byte> image, out uint loadAddr, out uint entry)
    {
        loadAddr = 0;
        entry = 0;
        if (image.Length < 32) return false;
        uint e = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(0, 4));
        uint r0 = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(4, 4));
        uint copySz = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(8, 4));
        uint la = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(12, 4));
        uint loadSz = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(16, 4));
        uint arch = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(20, 4));
        uint cpuid = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(24, 4));
        uint r1 = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(28, 4));
        if (arch != 0x004A3556 || cpuid != 0x36313432 || r0 != 0 || r1 != 0) return false;
        if (la < PrimeDramBase || la >= PrimeDramLimit) return false;
        if (loadSz < 32 || loadSz > PrimeDramLimit - la) return false;
        if (copySz < 32 || copySz > loadSz || copySz > image.Length) return false;
        if (e < la + 32 || e >= la + copySz) return false;
        loadAddr = la;
        entry = e;
        return true;
    }

    public async Task<FhidPingResult> PingAsync(HidDeviceDescriptor dev, CancellationToken ct = default) =>
        await Task.Run(() =>
        {
            using IHidStream stream = _hid.Open(dev);
            stream.SetTimeouts(3000, 2000);
            return Ping(stream, ct);
        }, ct).ConfigureAwait(false);

    public async Task<FlintDeviceInfo> GetInfoAsync(HidDeviceDescriptor dev, CancellationToken ct = default) =>
        await Task.Run(() =>
        {
            using IHidStream stream = _hid.Open(dev);
            stream.SetTimeouts(4000, 2000);
            SendMessage(stream, FhidCmd.GetInfo, ReadOnlySpan<byte>.Empty);
            var (status, body) = ReceiveMessage(stream, FhidCmd.GetInfo, ct);
            if (status != FhidStatus.Ok)
            {
                throw new IOException($"FHID GET_INFO failed: {status}");
            }
            return ParseDeviceInfo(body);
        }, ct).ConfigureAwait(false);

    public async Task<RemoteCalcResult> EvaluateCalcAsync(
        HidDeviceDescriptor dev,
        RemoteCalcRequest request,
        CancellationToken ct = default) =>
        await Task.Run(() =>
        {
            byte[] exprBytes = Encoding.UTF8.GetBytes(request.Expression);
            if (exprBytes.Length == 0 || exprBytes.Length >= 192)
            {
                return new RemoteCalcResult(false, 255, false, string.Empty, string.Empty, 0,
                    "Expression length must be 1..191 UTF-8 bytes.");
            }

            byte flags = 0;
            if (request.Approximate) flags |= 1 << 0;
            if (request.OverrideDegrees is bool deg)
            {
                flags |= 1 << 1;
                if (deg) flags |= 1 << 2;
            }
            if (request.SyncHistory) flags |= 1 << 3;

            byte[] req = new byte[4 + exprBytes.Length];
            req[0] = flags;
            BinaryPrimitives.WriteUInt16LittleEndian(req.AsSpan(2, 2), (ushort)exprBytes.Length);
            exprBytes.CopyTo(req.AsSpan(4));

            using IHidStream stream = _hid.Open(dev);
            stream.SetTimeouts(65000, 2000);
            SendMessage(stream, FhidCmd.CalcEval, req);
            var (status, body) = ReceiveMessage(stream, FhidCmd.CalcEval, ct);
            if (status != FhidStatus.Ok)
            {
                return new RemoteCalcResult(false, 255, false, string.Empty, string.Empty, 0,
                    $"Remote calc failed: {status}");
            }
            if (body.Length < 12)
            {
                throw new InvalidDataException($"Short FHID CALC_EVAL body ({body.Length} B).");
            }
            byte calcStatus = body[0];
            bool isApprox = body[1] != 0;
            ushort outLen = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(2, 2));
            ushort altLen = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(4, 2));
            uint elapsedMs = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(8, 4));
            if (12 + outLen + altLen > body.Length)
            {
                throw new InvalidDataException("FHID CALC_EVAL response length overflow.");
            }
            string output = Encoding.UTF8.GetString(body, 12, outLen);
            string alt = Encoding.UTF8.GetString(body, 12 + outLen, altLen);
            return new RemoteCalcResult(true, calcStatus, isApprox, output, alt, elapsedMs);
        }, ct).ConfigureAwait(false);

    public async Task<OperationResult> AbortCalcAsync(HidDeviceDescriptor dev, CancellationToken ct = default) =>
        await Task.Run(() =>
        {
            using IHidStream stream = _hid.Open(dev);
            stream.SetTimeouts(3000, 2000);
            SendMessage(stream, FhidCmd.CalcAbort, ReadOnlySpan<byte>.Empty);
            var (status, _) = ReceiveMessage(stream, FhidCmd.CalcAbort, ct);
            return status == FhidStatus.Ok
                ? OperationResult.Ok("Remote calculation abort requested.")
                : OperationResult.Fail($"CALC_ABORT failed: {status}");
        }, ct).ConfigureAwait(false);

    public async Task<OperationResult> SendPowerCommandAsync(
        HidDeviceDescriptor dev,
        FhidCmd cmd,
        string okMessage,
        CancellationToken ct = default) =>
        await Task.Run(() =>
        {
            using IHidStream stream = _hid.Open(dev);
            stream.SetTimeouts(3000, 2000);
            SendMessage(stream, cmd, ReadOnlySpan<byte>.Empty);
            try
            {
                var (status, _) = ReceiveMessage(stream, cmd, ct);
                return status == FhidStatus.Ok
                    ? OperationResult.Ok(okMessage)
                    : OperationResult.Fail($"{cmd} failed: {status}");
            }
            catch (IOException)
            {
                // Device may reset USB immediately after sending ACK.
                return OperationResult.Ok(okMessage);
            }
        }, ct).ConfigureAwait(false);

    public async Task<OperationResult> StreamOtaAsync(
        HidDeviceDescriptor dev,
        byte[] image,
        bool flashToNand,
        bool bootAfterFlash,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default) =>
        await Task.Run(() =>
        {
            if (!ValidatePrimePreamble(image, out uint loadAddr, out uint entry))
            {
                return OperationResult.Fail("Invalid HP Prime Rev.C OS preamble (expected Stage-3 V5J/2416 at 0x30000000).");
            }

            uint hostCrc = ChecksumUtils.ComputeCrc32(image);
            byte target = flashToNand ? (byte)1 : (byte)0;
            byte action = flashToNand ? (bootAfterFlash ? (byte)2 : (byte)1) : (byte)0;
            string stageName = flashToNand ? "HID OTA" : "HID RAM Boot";

            using IHidStream stream = _hid.Open(dev);
            stream.SetTimeouts(15000, 5000);

            byte[] beginReq = new byte[16];
            beginReq[0] = target;
            BinaryPrimitives.WriteUInt32LittleEndian(beginReq.AsSpan(4, 4), loadAddr);
            BinaryPrimitives.WriteUInt32LittleEndian(beginReq.AsSpan(8, 4), (uint)image.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(beginReq.AsSpan(12, 4), hostCrc);
            SendMessage(stream, FhidCmd.OtaBegin, beginReq);
            var (beginSt, _) = ReceiveMessage(stream, FhidCmd.OtaBegin, ct);
            if (beginSt != FhidStatus.Ok)
            {
                return OperationResult.Fail($"OTA_BEGIN rejected: {beginSt}");
            }

            int outLen = Math.Max(ReportSize + 1, stream.MaxOutputReportLength);
            int sent = 0;
            byte seq = 0;
            int pktInWin = 0;
            var sw = Stopwatch.StartNew();

            while (sent < image.Length)
            {
                ct.ThrowIfCancellationRequested();
                int take = Math.Min(OtaDataMax, image.Length - sent);
                bool isLast = (sent + take >= image.Length) || (pktInWin + 1 >= OtaWindowPackets);
                byte flags = 0;
                if (pktInWin == 0) flags |= FlagFirst;
                if (isLast) flags |= FlagLast;

                byte[] payload = new byte[4 + take];
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), (uint)sent);
                image.AsSpan(sent, take).CopyTo(payload.AsSpan(4));
                stream.Write(BuildPacket((byte)FhidCmd.OtaData, seq++, flags, payload, outLen));

                sent += take;
                pktInWin++;

                if (isLast)
                {
                    pktInWin = 0;
                    var (ackSt, ackBody) = ReceiveMessage(stream, FhidCmd.OtaData, ct);
                    if (ackBody.Length < 11)
                    {
                        return OperationResult.Fail($"Malformed OTA_DATA ACK ({ackBody.Length} B).");
                    }
                    uint nextOff = BinaryPrimitives.ReadUInt32LittleEndian(ackBody.AsSpan(3, 4));
                    uint runCrc = BinaryPrimitives.ReadUInt32LittleEndian(ackBody.AsSpan(7, 4));
                    if (ackSt != FhidStatus.Ok || nextOff != (uint)sent)
                    {
                        return OperationResult.Fail($"OTA_DATA failed: {ackSt} (next={nextOff}, sent={sent})");
                    }
                    if (sent == image.Length && runCrc != hostCrc)
                    {
                        return OperationResult.Fail($"OTA CRC mismatch: device=0x{runCrc:X8} host=0x{hostCrc:X8}");
                    }

                    double speed = sw.Elapsed.TotalSeconds > 0.05 ? sent / sw.Elapsed.TotalSeconds : 0;
                    progress?.Report(new FlashOperationProgress(
                        stageName, sent, image.Length, 0, 0, speed, null,
                        $"{sent}/{image.Length} B"));
                }
            }

            if (flashToNand)
            {
                progress?.Report(new FlashOperationProgress(
                    stageName, image.Length, image.Length, 0, 0, 0, null,
                    "Writing 0:/FLINTOS.ROM & verifying CRC32..."));
                stream.SetTimeouts(120000, 5000);
            }

            byte[] commitReq = new byte[12];
            commitReq[0] = action;
            BinaryPrimitives.WriteUInt32LittleEndian(commitReq.AsSpan(4, 4), entry);
            BinaryPrimitives.WriteUInt32LittleEndian(commitReq.AsSpan(8, 4), hostCrc);
            SendMessage(stream, FhidCmd.OtaCommit, commitReq);
            var (commitSt, commitBody) = ReceiveMessage(stream, FhidCmd.OtaCommit, ct);
            if (commitSt != FhidStatus.Ok)
            {
                return OperationResult.Fail($"OTA_COMMIT failed: {commitSt}");
            }
            uint v0 = commitBody.Length >= 7 ? BinaryPrimitives.ReadUInt32LittleEndian(commitBody.AsSpan(3, 4)) : 0;
            return OperationResult.Ok(
                flashToNand
                    ? $"Flashed & verified FLINTOS.ROM ({image.Length} B, CRC32 0x{v0:X8})."
                    : $"RAM-booting FLINTOS.ROM at 0x{v0:X8} (CRC32 0x{hostCrc:X8}).");
        }, ct).ConfigureAwait(false);
}
