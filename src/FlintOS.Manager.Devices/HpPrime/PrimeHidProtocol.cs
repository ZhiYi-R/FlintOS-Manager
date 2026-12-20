using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Devices.Transport;

namespace FlintOS.Manager.Devices.HpPrime;

public sealed record PrimeBackupFileEntry(
    byte FileType,
    string FileName,
    byte[] Content,
    byte[] RawPacket,
    ushort EmbeddedCrc16,
    ushort ComputedCrc16,
    bool CrcVerified);

public sealed record PrimeBackupResult(
    IReadOnlyList<PrimeBackupFileEntry> Files,
    bool AllCrcsVerified,
    bool ReceivedEndMarker,
    string Note);

/// <summary>
/// Clean-room MIT C# implementation of the HP Prime G1 USB HID wire protocol
/// (VID 0x03F0, PID 0x0441 for FW &lt; 8151 / Recovery, PID 0x1541 for FW &gt;= 8151).
/// Wire framing reference: debrouxl/hplp (libhpcalcs).
/// </summary>
public sealed class PrimeHidProtocol
{
    public const ushort VendorIdHp = 0x03F0;
    public const ushort PidPrimeG1Legacy = 0x0441;
    public const ushort PidPrimeG1Modern = 0x1541;
    public const ushort PidPrimeG2 = 0x2441;

    public const int RawHidDataSize = 64;
    public const int ChunkDataCapacity = RawHidDataSize - 1; // 63 bytes after sequence byte

    public const byte CmdCheckReady = 0xFF;
    public const byte CmdRecvScreen = 0xFC;
    public const byte CmdGetInfos = 0xFA;
    public const byte CmdRecvBackup = 0xF9;
    public const byte CmdReqFile = 0xF8;
    public const byte CmdRecvFile = 0xF7;

    private readonly IHidTransport _hid;

    public PrimeHidProtocol(IHidTransport hid)
    {
        _hid = hid;
    }

    public static IReadOnlyList<byte[]> FrameVirtualPacket(ReadOnlySpan<byte> payload, int reportLength = 65)
    {
        int pktLen = Math.Max(RawHidDataSize + 1, reportLength);
        var frames = new List<byte[]>();
        int offset = 0;
        byte pktId = 0;

        do
        {
            byte[] frame = new byte[pktLen];
            frame[0] = 0x00; // Report ID 0
            frame[1] = pktId;
            int chunk = Math.Min(ChunkDataCapacity, payload.Length - offset);
            if (chunk > 0)
            {
                payload.Slice(offset, chunk).CopyTo(frame.AsSpan(2, chunk));
                offset += chunk;
            }
            frames.Add(frame);

            pktId++;
            if (pktId == 0xFF)
            {
                pktId = 0; // Skip 0xFF reserved control lead byte
            }
        } while (offset < payload.Length);

        return frames;
    }

    public static bool TryGetExpectedSize(byte command, ReadOnlySpan<byte> dataWithoutSeq, out uint expectedSize)
    {
        if (command == CmdCheckReady)
        {
            expectedSize = 1;
            return true;
        }

        // Short 0xF9 end-of-backup marker (e.g. single-byte 0xF9) has no 0x01 + length header.
        if (dataWithoutSeq.Length >= 1 &&
            dataWithoutSeq[0] == CmdRecvBackup &&
            (dataWithoutSeq.Length < 2 || dataWithoutSeq[1] != 0x01))
        {
            expectedSize = 1;
            return true;
        }

        if (dataWithoutSeq.Length >= 6 && dataWithoutSeq[1] == 0x01)
        {
            uint bodyLen = BinaryPrimitives.ReadUInt32BigEndian(dataWithoutSeq.Slice(2, 4));
            expectedSize = bodyLen + 6;
            return true;
        }

        expectedSize = 0;
        return false;
    }

    /// <summary>
    /// Computes the HP Prime 0xF7 file packet CRC-16/CCITT (little-endian at bytes 8..9).
    /// Per HP Prime firmware quirk, the final 6 bytes of the virtual packet are excluded and bytes 8..9 are zeroed.
    /// </summary>
    public static ushort ComputeFilePacketCrc16(ReadOnlySpan<byte> packet)
    {
        int crcLen = Math.Max(0, packet.Length - 6);
        if (crcLen == 0)
        {
            return 0;
        }

        byte[] copy = packet[..crcLen].ToArray();
        if (crcLen > 8)
        {
            copy[8] = 0;
        }
        if (crcLen > 9)
        {
            copy[9] = 0;
        }
        return ChecksumUtils.ComputeCrc16Ccitt(copy);
    }

    public static bool TryParseFilePacket(
        ReadOnlySpan<byte> packet,
        out PrimeBackupFileEntry? entry,
        int fallbackIndex = 0)
    {
        entry = null;
        if (packet.Length < 10 || packet[0] != CmdRecvFile || packet[1] != 0x01)
        {
            return false;
        }

        byte fileType = packet[6];
        byte nameLen = packet[7];
        if (10 + nameLen > packet.Length)
        {
            return false;
        }

        ushort embeddedCrc = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(8, 2));
        ushort computedCrc = ComputeFilePacketCrc16(packet);
        string name = nameLen > 0
            ? Encoding.Unicode.GetString(packet.Slice(10, nameLen)).TrimEnd('\0')
            : string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            name = $"file_{fallbackIndex:D3}.bin";
        }

        byte[] content = packet.Slice(10 + nameLen).ToArray();
        entry = new PrimeBackupFileEntry(
            fileType,
            name,
            content,
            packet.ToArray(),
            embeddedCrc,
            computedCrc,
            embeddedCrc == computedCrc);
        return true;
    }

    public static byte[] ReceiveVirtualPacket(
        IHidStream stream,
        byte command,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default,
        bool allowTimeoutBeforeFirstPacket = false)
    {
        int bufLen = Math.Max(RawHidDataSize + 1, stream.MaxInputReportLength);
        byte[] raw = new byte[bufLen];
        using var ms = new MemoryStream();
        uint readPackets = 0;
        uint expectedSize = 0;
        bool hasExpectedSize = false;
        var sw = Stopwatch.StartNew();

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read;
            try
            {
                read = stream.Read(raw);
            }
            catch (TimeoutException) when (readPackets == 0 && allowTimeoutBeforeFirstPacket)
            {
                return Array.Empty<byte>();
            }
            catch (IOException ex) when (readPackets == 0 && allowTimeoutBeforeFirstPacket && IsTimeoutException(ex))
            {
                return Array.Empty<byte>();
            }

            if (read <= 0)
            {
                throw new IOException($"HP Prime HID read returned {read} bytes.");
            }

            // Strip optional leading Report ID 0x00 when OS prepends it (65-byte report).
            ReadOnlySpan<byte> pkt = (read == RawHidDataSize + 1 && raw[0] == 0x00)
                ? raw.AsSpan(1, RawHidDataSize)
                : raw.AsSpan(0, read);

            if (pkt.Length == 0)
            {
                continue;
            }

            // Skip spurious out-of-band 0xFF packets.
            if (pkt[0] == 0xFF)
            {
                continue;
            }

            byte expectedSeq = (byte)(readPackets % 255);
            if (pkt[0] != expectedSeq)
            {
                throw new InvalidDataException($"HP Prime HID packet out of sequence: got 0x{pkt[0]:X2}, expected 0x{expectedSeq:X2}.");
            }

            readPackets++;
            ReadOnlySpan<byte> data = pkt[1..];

            if (readPackets == 1)
            {
                if (!TryGetExpectedSize(command, data, out expectedSize))
                {
                    throw new InvalidDataException($"HP Prime HID unexpected reply header for command 0x{command:X2}: {Convert.ToHexString(data[..Math.Min(8, data.Length)])}");
                }
                hasExpectedSize = true;
            }

            ms.Write(data);

            if (hasExpectedSize && (readPackets % 16 == 0 || ms.Length >= expectedSize))
            {
                double speed = sw.Elapsed.TotalSeconds > 0.05 ? ms.Length / sw.Elapsed.TotalSeconds : 0;
                progress?.Report(new FlashOperationProgress(
                    "HP Prime HID",
                    Math.Min(ms.Length, expectedSize),
                    expectedSize,
                    0,
                    0,
                    speed,
                    null,
                    $"Packet {readPackets}, {Math.Min(ms.Length, expectedSize)}/{expectedSize} B"));
            }

            if (pkt.Length < RawHidDataSize || (hasExpectedSize && ms.Length >= expectedSize))
            {
                break;
            }
        }

        byte[] assembled = ms.ToArray();
        if (hasExpectedSize && assembled.Length > expectedSize)
        {
            return assembled.AsSpan(0, (int)expectedSize).ToArray();
        }
        return assembled;
    }

    public async Task<byte[]> CheckReadyAsync(HidDeviceDescriptor device, CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            using IHidStream stream = _hid.Open(device);
            stream.SetTimeouts(4000, 2000);
            SendVirtualPacket(stream, [CmdCheckReady]);
            return ReceiveVirtualPacket(stream, CmdCheckReady, ct: ct);
        }, ct).ConfigureAwait(false);
    }

    public async Task<byte[]> GetInfosAsync(HidDeviceDescriptor device, CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            using IHidStream stream = _hid.Open(device);
            stream.SetTimeouts(5000, 2000);
            SendVirtualPacket(stream, [CmdGetInfos]);
            return ReceiveVirtualPacket(stream, CmdGetInfos, ct: ct);
        }, ct).ConfigureAwait(false);
    }

    public async Task<PrimeBackupResult> ReceiveBackupAsync(
        HidDeviceDescriptor device,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            using IHidStream stream = _hid.Open(device);
            stream.SetTimeouts(15000, 2000);
            SendVirtualPacket(stream, [CmdRecvBackup]);

            var files = new List<PrimeBackupFileEntry>();
            long totalBytes = 0;
            bool receivedEndMarker = false;
            var sw = Stopwatch.StartNew();

            for (int i = 0; i < 4096; i++)
            {
                ct.ThrowIfCancellationRequested();
                byte[] pkt = ReceiveVirtualPacket(
                    stream,
                    CmdRecvFile,
                    progress: null,
                    ct: ct,
                    allowTimeoutBeforeFirstPacket: files.Count > 0);

                if (pkt.Length == 0)
                {
                    break;
                }

                if (pkt[0] == CmdRecvBackup && pkt.Length < 11)
                {
                    receivedEndMarker = true;
                    break;
                }

                if (TryParseFilePacket(pkt, out var entry, files.Count) && entry is not null)
                {
                    files.Add(entry);
                    totalBytes += pkt.Length;
                    if (files.Count == 1)
                    {
                        stream.SetTimeouts(4000, 2000);
                    }
                    double speed = sw.Elapsed.TotalSeconds > 0.05 ? totalBytes / sw.Elapsed.TotalSeconds : 0;
                    progress?.Report(new FlashOperationProgress(
                        "HP Prime HID",
                        totalBytes,
                        totalBytes,
                        0,
                        0,
                        speed,
                        null,
                        $"{files.Count} file(s): {entry.FileName} ({entry.Content.Length} B)"));
                }
                else if (pkt[0] == CmdRecvFile && pkt.Length < 10)
                {
                    receivedEndMarker = true;
                    break;
                }
                else
                {
                    files.Add(new PrimeBackupFileEntry(
                        FileType: 0,
                        FileName: "backup.raw",
                        Content: pkt,
                        RawPacket: pkt,
                        EmbeddedCrc16: 0,
                        ComputedCrc16: 0,
                        CrcVerified: false));
                    break;
                }
            }

            if (files.Count == 0)
            {
                return new PrimeBackupResult(
                    files,
                    AllCrcsVerified: true,
                    ReceivedEndMarker: receivedEndMarker,
                    Note: "Calculator returned an empty backup (0 files).");
            }

            int verifiedCount = files.Count(f => f.CrcVerified);
            bool allOk = verifiedCount == files.Count;
            long totalContentBytes = files.Sum(f => (long)f.Content.Length);
            string endKind = receivedEndMarker ? "0xF9 EOF" : "stream end";
            string note = $"{files.Count} file(s), {totalContentBytes} B content, CRC16-CCITT verified {verifiedCount}/{files.Count} ({endKind}).";
            return new PrimeBackupResult(files, allOk, receivedEndMarker, note);
        }, ct).ConfigureAwait(false);
    }

    private static bool IsTimeoutException(IOException ex) =>
        ex.InnerException is TimeoutException ||
        ex.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase);

    public async Task<byte[]> ReceiveFileAsync(
        HidDeviceDescriptor device,
        byte[] requestPayload,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            using IHidStream stream = _hid.Open(device);
            stream.SetTimeouts(8000, 2000);
            SendVirtualPacket(stream, requestPayload);
            return ReceiveVirtualPacket(stream, CmdRecvFile, progress, ct);
        }, ct).ConfigureAwait(false);
    }

    private static void SendVirtualPacket(IHidStream stream, ReadOnlySpan<byte> payload)
    {
        foreach (byte[] frame in FrameVirtualPacket(payload, stream.MaxOutputReportLength))
        {
            stream.Write(frame);
        }
    }
}
