using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Devices.Transport;

namespace FlintOS.Manager.Devices.HpPrime;

public sealed record BxcBoot0ProbeResult(
    byte TurStatus,
    byte InquiryStatus,
    string Vendor,
    string Product,
    string Revision,
    uint LastLba,
    uint BlockSize,
    uint QueryChannelCmd,
    uint QueryChannelParam)
{
    public double SizeMiB => BlockSize > 0 ? ((double)(LastLba + 1UL) * BlockSize) / (1024.0 * 1024.0) : 0;
}

public sealed class PrimeBxcBoot0Client
{
    public const ushort RecoveryVid = 0x03F0;
    public const ushort RecoveryPid = 0x0441;
    public const byte MscClass = 0x08;
    public const byte MscSubClass = 0x06;
    public const byte MscProtocol = 0x50;

    public const byte BotEpOut = 0x02;
    public const byte BotEpIn = 0x81;

    public const uint CmdUnlock = 0x0000BECD;
    public const uint ParamUnlock = 0x0000BEAD;
    public const uint CmdQueryCh = 0x0000BEC5;
    public const uint CmdProgress = 0x0000BEDC;
    public const uint CmdRebootRec = 0x0000BEC1;

    // Unconditionally blocked BXCBOOT0 bootloader-update opcodes.
    public const uint ForbiddenOpcode1 = 0x0000BEC6;
    public const uint ForbiddenOpcode2 = 0x0000BEC7;

    private static readonly byte[] CbwSig = "USBC"u8.ToArray();
    private static readonly byte[] CswSig = "USBS"u8.ToArray();

    private readonly IUsbBulkStream _usb;
    private uint _tag = 1;

    public PrimeBxcBoot0Client(IUsbBulkStream usb)
    {
        _usb = usb;
    }

    public (byte Status, byte[] Payload) SendScsi(
        ReadOnlySpan<byte> cdb,
        ReadOnlySpan<byte> dataOut = default,
        int dataInLength = 0,
        int timeoutMs = 5000)
    {
        bool hasOut = !dataOut.IsEmpty;
        if (hasOut && dataInLength > 0)
        {
            throw new ArgumentException("BOT command cannot transfer both IN and OUT.");
        }
        if (cdb.Length is 0 or > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(cdb), "CDB length must be 1..16 bytes.");
        }

        uint tag = unchecked(_tag++);
        uint xferLen = hasOut ? (uint)dataOut.Length : (uint)dataInLength;
        byte flags = dataInLength > 0 ? (byte)0x80 : (byte)0x00;

        Span<byte> cbw = stackalloc byte[31];
        cbw.Clear();
        CbwSig.CopyTo(cbw[..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(cbw.Slice(4, 4), tag);
        BinaryPrimitives.WriteUInt32LittleEndian(cbw.Slice(8, 4), xferLen);
        cbw[12] = flags;
        cbw[13] = 0;
        cbw[14] = (byte)cdb.Length;
        cdb.CopyTo(cbw.Slice(15, cdb.Length));

        int cbwWritten = _usb.BulkWrite(BotEpOut, cbw, timeoutMs);
        if (cbwWritten != 31)
        {
            throw new IOException($"Short BOT CBW write: {cbwWritten}/31.");
        }

        byte[] payload = Array.Empty<byte>();
        if (hasOut)
        {
            int written = _usb.BulkWrite(BotEpOut, dataOut, timeoutMs);
            if (written != dataOut.Length)
            {
                throw new IOException($"Short BOT DATA OUT: {written}/{dataOut.Length}.");
            }
        }
        else if (dataInLength > 0)
        {
            byte[] buf = new byte[dataInLength];
            int read = _usb.BulkRead(BotEpIn, buf, timeoutMs);
            payload = read == dataInLength ? buf : buf[..read];
        }

        Span<byte> csw = stackalloc byte[13];
        _usb.BulkReadExact(BotEpIn, csw, timeoutMs);
        uint cswTag = BinaryPrimitives.ReadUInt32LittleEndian(csw.Slice(4, 4));
        if (!csw[..4].SequenceEqual(CswSig) || cswTag != tag)
        {
            throw new InvalidDataException($"Bad BOT CSW: tag={cswTag} expected={tag}.");
        }
        return (csw[12], payload);
    }

    public (uint ResponseCmd, uint ResponseParam, byte[] Extra) VendorSendRecv(
        uint cmd,
        uint param,
        ReadOnlySpan<byte> extra = default)
    {
        EnsureOpcodeAllowed(cmd);
        byte[] payload = new byte[264];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), cmd);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4, 4), param);
        if (!extra.IsEmpty)
        {
            extra[..Math.Min(extra.Length, 256)].CopyTo(payload.AsSpan(8, 256));
        }

        ReadOnlySpan<byte> cdbOut = [0x88, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var (stOut, _) = SendScsi(cdbOut, dataOut: payload);
        if (stOut != 0)
        {
            throw new IOException($"Vendor send 0x{cmd:X8} CSW status={stOut}.");
        }
        Thread.Sleep(20);

        ReadOnlySpan<byte> cdbIn = [0x89, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var (stIn, resp) = SendScsi(cdbIn, dataInLength: 264);
        if (stIn != 0 || resp.Length < 8)
        {
            throw new IOException($"Vendor recv 0x{cmd:X8} CSW status={stIn} len={resp.Length}.");
        }

        uint rcmd = BinaryPrimitives.ReadUInt32LittleEndian(resp.AsSpan(0, 4));
        uint rparam = BinaryPrimitives.ReadUInt32LittleEndian(resp.AsSpan(4, 4));
        return (rcmd, rparam, resp[8..]);
    }

    public byte VendorSendOnly(uint cmd, uint param)
    {
        EnsureOpcodeAllowed(cmd);
        byte[] payload = new byte[264];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), cmd);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4, 4), param);

        ReadOnlySpan<byte> cdbOut = [0x88, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var (st, _) = SendScsi(cdbOut, dataOut: payload);
        Thread.Sleep(20);
        return st;
    }

    public void Unlock(int retries = 5)
    {
        Exception? lastErr = null;
        for (int attempt = 1; attempt <= retries; attempt++)
        {
            try
            {
                var (rcmd, rparam, _) = VendorSendRecv(CmdUnlock, ParamUnlock);
                if (rcmd == (0x80000000U | CmdUnlock) && rparam == (0x80000000U | ParamUnlock))
                {
                    return;
                }
                lastErr = new InvalidDataException($"Unexpected unlock resp: 0x{rcmd:X8} / 0x{rparam:X8}.");
            }
            catch (Exception ex)
            {
                lastErr = ex;
            }
            if (attempt < retries) Thread.Sleep(100);
        }
        throw new IOException($"BXCBOOT0 unlock failed after {retries} attempts: {lastErr?.Message}", lastErr);
    }

    public void SetProgress(int percent)
    {
        uint clamped = (uint)Math.Clamp(percent, 0, 100);
        for (int i = 0; i < 3; i++)
        {
            try
            {
                var (rcmd, _, _) = VendorSendRecv(CmdProgress, clamped);
                if (rcmd == (0x80000000U | CmdProgress))
                {
                    return;
                }
            }
            catch
            {
                Thread.Sleep(20);
            }
        }
    }

    public void WriteSectors(int lba, ReadOnlySpan<byte> data, int retries = 3)
    {
        if (data.Length % 512 != 0)
        {
            throw new ArgumentException("WRITE(10) data must be a multiple of 512 bytes.", nameof(data));
        }
        if (lba < 0 || (long)lba * 512L + data.Length > PrimePreamble.Slot1MiB)
        {
            throw new InvalidOperationException(
                $"Refusing write outside 1 MiB PRIME_OS.ROM slot: 0x{(long)lba * 512L:X8}..0x{(long)lba * 512L + data.Length - 1:X8}.");
        }

        ushort nsec = (ushort)(data.Length / 512);
        Span<byte> cdb = stackalloc byte[10];
        cdb.Clear();
        cdb[0] = 0x2A; // WRITE(10)
        BinaryPrimitives.WriteUInt32BigEndian(cdb.Slice(2, 4), (uint)lba);
        BinaryPrimitives.WriteUInt16BigEndian(cdb.Slice(7, 2), nsec);

        Exception? lastErr = null;
        for (int attempt = 1; attempt <= retries; attempt++)
        {
            try
            {
                var (st, _) = SendScsi(cdb, dataOut: data, timeoutMs: 10000);
                if (st == 0) return;
                lastErr = new IOException($"WRITE(10) LBA={lba} CSW status={st}.");
            }
            catch (Exception ex)
            {
                lastErr = ex;
            }
            Thread.Sleep(50);
        }
        throw new IOException($"WRITE(10) LBA={lba} failed after {retries} tries: {lastErr?.Message}", lastErr);
    }

    public void SyncCache()
    {
        try
        {
            ReadOnlySpan<byte> cdb = [0x35, 0, 0, 0, 0, 0, 0, 0, 0, 0];
            _ = SendScsi(cdb, timeoutMs: 5000);
        }
        catch
        {
            // Some BXCBOOT0 revisions ignore SYNCHRONIZE CACHE.
        }
    }

    public void Reboot()
    {
        try
        {
            _ = VendorSendOnly(CmdRebootRec, 0);
        }
        catch
        {
            // Device may drop USB immediately after accepting reboot.
        }
    }

    public BxcBoot0ProbeResult Probe(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var (stTur, _) = SendScsi([0x00, 0, 0, 0, 0, 0]);
        var (stInq, inq) = SendScsi([0x12, 0, 0, 0, 36, 0], dataInLength: 36);
        string vendor = inq.Length >= 16 ? Encoding.ASCII.GetString(inq, 8, 8).Trim() : "?";
        string product = inq.Length >= 32 ? Encoding.ASCII.GetString(inq, 16, 16).Trim() : "?";
        string rev = inq.Length >= 36 ? Encoding.ASCII.GetString(inq, 32, 4).Trim() : "?";

        uint lastLba = 0;
        uint blkSz = 0;
        var (stCap, cap) = SendScsi([0x25, 0, 0, 0, 0, 0, 0, 0, 0, 0], dataInLength: 8);
        if (stCap == 0 && cap.Length == 8)
        {
            lastLba = BinaryPrimitives.ReadUInt32BigEndian(cap.AsSpan(0, 4));
            blkSz = BinaryPrimitives.ReadUInt32BigEndian(cap.AsSpan(4, 4));
        }

        ct.ThrowIfCancellationRequested();
        Unlock(retries: 3);
        var (qCmd, qParam, _) = VendorSendRecv(CmdQueryCh, 0);
        return new BxcBoot0ProbeResult(stTur, stInq, vendor, product, rev, lastLba, blkSz, qCmd, qParam);
    }

    public void Flash1MiBSlot(
        ReadOnlySpan<byte> romData,
        bool reboot,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        _ = PrimePreamble.ParseAndValidate(romData, allowStage2: true, requireStage3: false);
        byte[] padded = PrimePreamble.PadTo1MiB(romData);

        Unlock(retries: 5);
        Thread.Sleep(100);
        SetProgress(0);
        Thread.Sleep(100);

        const int chunkSize = 0x4000; // 16 KiB = 32 sectors
        int lastPct = 0;
        for (int off = 0; off < padded.Length; off += chunkSize)
        {
            ct.ThrowIfCancellationRequested();
            int len = Math.Min(chunkSize, padded.Length - off);
            WriteSectors(off / 512, padded.AsSpan(off, len), retries: 3);
            int pct = (int)(((long)(off + len) * 100L) / padded.Length);
            if (pct > lastPct && pct < 100)
            {
                lastPct = pct;
                SetProgress(pct);
            }
            progress?.Report(new FlashOperationProgress(
                "Flash PRIME_OS.ROM",
                off + len,
                padded.Length,
                (uint)((off + len) / 2048),
                0,
                0,
                null,
                $"{off + len}/{padded.Length} B ({pct}%)"));
        }

        SyncCache();
        Thread.Sleep(100);
        SetProgress(100);
        Thread.Sleep(100);
        if (reboot)
        {
            Reboot();
        }
    }

    public static (byte[] Data, string Label, string Md5Note) LoadStockPrimeOsRom(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new FileNotFoundException("Stock firmware source path is empty.");
        }

        if (File.Exists(sourcePath) && Path.GetExtension(sourcePath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(sourcePath);
            var romEntry = zip.Entries.FirstOrDefault(e =>
                !string.IsNullOrEmpty(e.Name) && e.Name.Equals("PRIME_OS.ROM", StringComparison.OrdinalIgnoreCase));
            if (romEntry is null)
            {
                throw new InvalidDataException($"No PRIME_OS.ROM found inside {sourcePath}.");
            }
            byte[] data = ReadZipEntryBytes(romEntry);
            string actualMd5 = ChecksumUtils.ComputeMd5Hex(data);

            var md5Entry = zip.Entries.FirstOrDefault(e =>
                !string.IsNullOrEmpty(e.Name) && e.Name.Equals("PRIME_FW.MD5", StringComparison.OrdinalIgnoreCase));
            string note = VerifyOptionalMd5(md5Entry is not null ? Encoding.UTF8.GetString(ReadZipEntryBytes(md5Entry)) : null, actualMd5, md5Entry?.FullName);
            return (data, $"{sourcePath}:{romEntry.FullName}", note);
        }

        if (Directory.Exists(sourcePath))
        {
            string? romFile = Directory.EnumerateFiles(sourcePath, "*", SearchOption.TopDirectoryOnly)
                .FirstOrDefault(p => Path.GetFileName(p).Equals("PRIME_OS.ROM", StringComparison.OrdinalIgnoreCase));
            if (romFile is null)
            {
                throw new FileNotFoundException($"No PRIME_OS.ROM found inside directory {sourcePath}.");
            }
            byte[] data = File.ReadAllBytes(romFile);
            string actualMd5 = ChecksumUtils.ComputeMd5Hex(data);
            string? md5File = Directory.EnumerateFiles(sourcePath, "*", SearchOption.TopDirectoryOnly)
                .FirstOrDefault(p => Path.GetFileName(p).Equals("PRIME_FW.MD5", StringComparison.OrdinalIgnoreCase));
            string note = VerifyOptionalMd5(md5File is not null ? File.ReadAllText(md5File) : null, actualMd5, md5File);
            return (data, romFile, note);
        }

        if (File.Exists(sourcePath))
        {
            byte[] data = File.ReadAllBytes(sourcePath);
            string actualMd5 = ChecksumUtils.ComputeMd5Hex(data);
            return (data, sourcePath, $"MD5 {actualMd5}");
        }

        throw new FileNotFoundException($"Stock firmware source not found: {sourcePath}");
    }

    private static string VerifyOptionalMd5(string? md5Manifest, string actualMd5, string? manifestLabel)
    {
        if (string.IsNullOrEmpty(md5Manifest))
        {
            return $"MD5 {actualMd5}";
        }
        foreach (string rawLine in md5Manifest.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = rawLine.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            string fname = Path.GetFileName(parts[1].TrimStart('*'));
            if (fname.Equals("PRIME_OS.ROM", StringComparison.OrdinalIgnoreCase))
            {
                string expected = parts[0].ToLowerInvariant();
                if (!string.Equals(actualMd5, expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"PRIME_OS.ROM MD5 mismatch: actual={actualMd5} expected={expected}.");
                }
                return $"MD5 verified ({actualMd5}) via {manifestLabel}";
            }
        }
        return $"MD5 {actualMd5}";
    }

    private static byte[] ReadZipEntryBytes(ZipArchiveEntry entry)
    {
        using var src = entry.Open();
        using var ms = new MemoryStream();
        src.CopyTo(ms);
        return ms.ToArray();
    }

    private static void EnsureOpcodeAllowed(uint cmd)
    {
        if (cmd is ForbiddenOpcode1 or ForbiddenOpcode2)
        {
            throw new InvalidOperationException($"Refusing forbidden BXCBOOT0 bootloader-update opcode 0x{cmd:X8}.");
        }
    }
}
