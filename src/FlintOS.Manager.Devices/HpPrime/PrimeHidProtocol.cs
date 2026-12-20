using System.Buffers.Binary;
using System.Diagnostics;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Devices.Transport;

namespace FlintOS.Manager.Devices.HpPrime;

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

        if (dataWithoutSeq.Length >= 6 && dataWithoutSeq[1] == 0x01)
        {
            uint bodyLen = BinaryPrimitives.ReadUInt32BigEndian(dataWithoutSeq.Slice(2, 4));
            expectedSize = bodyLen + 6;
            return true;
        }

        expectedSize = 0;
        return false;
    }

    public static byte[] ReceiveVirtualPacket(
        IHidStream stream,
        byte command,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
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
            int read = stream.Read(raw);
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

            byte expectedSeq = (byte)((readPackets + (readPackets / 0xFF)) & 0xFF);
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

    public async Task<(byte[] Data, bool CrcVerified, string Note)> ReceiveBackupAsync(
        HidDeviceDescriptor device,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            using IHidStream stream = _hid.Open(device);
            stream.SetTimeouts(15000, 2000);
            SendVirtualPacket(stream, [CmdRecvBackup]);
            byte[] payload = ReceiveVirtualPacket(stream, CmdRecvBackup, progress, ct);

            if (payload.Length > 8)
            {
                byte[] checkCopy = (byte[])payload.Clone();
                ushort embedded = BinaryPrimitives.ReadUInt16BigEndian(checkCopy.AsSpan(6, 2));
                checkCopy[6] = 0;
                checkCopy[7] = 0;
                ushort computed = ChecksumUtils.ComputeCrc16Ccitt(checkCopy.AsSpan(6));
                if (embedded == computed)
                {
                    return (payload, true, $"CRC16-CCITT verified (0x{computed:X4}).");
                }
                return (payload, false, $"Raw payload saved; embedded CRC=0x{embedded:X4}, computed CRC=0x{computed:X4} (may vary by HP Prime FW revision).");
            }

            return (payload, false, "Backup payload received without CRC trailer.");
        }, ct).ConfigureAwait(false);
    }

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
