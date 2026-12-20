using System.Buffers.Binary;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Devices.HpPrime;
using FlintOS.Manager.Devices.Transport;
using Xunit;

namespace FlintOS.Manager.Tests;

public sealed class PrimeHidProtocolTests
{
    private sealed class FakePrimeHidTransport : IHidTransport
    {
        public Queue<byte[]> InputPackets { get; } = new();
        public List<byte[]> OutputPackets { get; } = new();

        public IReadOnlyList<HidDeviceDescriptor> Enumerate(ushort? vendorId = null, ushort? productId = null) =>
            [new HidDeviceDescriptor(0x03F0, 0x1541, "HP", "HP Prime", "SN123", "/dev/hidraw-prime", 65, 65)];

        public IHidStream Open(HidDeviceDescriptor device) => new FakeStream(this);

        private sealed class FakeStream(FakePrimeHidTransport owner) : IHidStream
        {
            public int MaxInputReportLength => 65;
            public int MaxOutputReportLength => 65;
            public void SetTimeouts(int readTimeoutMs, int writeTimeoutMs) { }
            public void Write(ReadOnlySpan<byte> data) => owner.OutputPackets.Add(data.ToArray());
            public int Read(Span<byte> buffer)
            {
                byte[] pkt = owner.InputPackets.Dequeue();
                pkt.CopyTo(buffer);
                return pkt.Length;
            }
            public void Dispose() { }
        }
    }

    [Fact]
    public void FrameVirtualPacket_Skips0xFF_AndChunksAt63Bytes()
    {
        byte[] payload = Enumerable.Repeat((byte)0x55, 63 * 256).ToArray();
        var frames = PrimeHidProtocol.FrameVirtualPacket(payload);

        Assert.Equal(256, frames.Count);
        Assert.Equal(0xFE, frames[254][1]);
        Assert.Equal(0x00, frames[255][1]); // skipped 0xFF
        Assert.All(frames, f => Assert.Equal(65, f.Length));
    }

    [Fact]
    public async Task GetInfosAsync_SkipsSpurious0xFF_AndReassemblesMultiPacket()
    {
        var hid = new FakePrimeHidTransport();
        byte[] body = System.Text.Encoding.ASCII.GetBytes(new string('A', 40) + "HP_PRIME_REV_C" + new string('B', 40));
        byte[] full = new byte[6 + body.Length];
        full[0] = PrimeHidProtocol.CmdGetInfos;
        full[1] = 0x01;
        BinaryPrimitives.WriteUInt32BigEndian(full.AsSpan(2, 4), (uint)body.Length);
        body.CopyTo(full.AsSpan(6));

        // Insert a spurious 0xFF packet first
        byte[] spurious = new byte[65];
        spurious[1] = 0xFF;
        hid.InputPackets.Enqueue(spurious);

        // Enqueue valid framed packets
        foreach (byte[] f in PrimeHidProtocol.FrameVirtualPacket(full))
        {
            hid.InputPackets.Enqueue(f);
        }

        var protocol = new PrimeHidProtocol(hid);
        byte[] reply = await protocol.GetInfosAsync(hid.Enumerate()[0]);
        Assert.Equal(full, reply);

        var summary = PrimeInfoParser.Parse(reply);
        Assert.Contains(summary.ExtractedStrings, s => s.Contains("HP_PRIME_REV_C", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReceiveBackupAsync_VerifiesCrc16Ccitt()
    {
        var hid = new FakePrimeHidTransport();
        byte[] payload = new byte[6 + 16];
        payload[0] = PrimeHidProtocol.CmdRecvBackup;
        payload[1] = 0x01;
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(2, 4), 16);
        for (int i = 8; i < payload.Length; i++) payload[i] = (byte)i;
        ushort crc = ChecksumUtils.ComputeCrc16Ccitt(payload.AsSpan(6));
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(6, 2), crc);

        foreach (byte[] f in PrimeHidProtocol.FrameVirtualPacket(payload))
        {
            hid.InputPackets.Enqueue(f);
        }

        var protocol = new PrimeHidProtocol(hid);
        var (data, verified, _) = await protocol.ReceiveBackupAsync(hid.Enumerate()[0]);
        Assert.True(verified);
        Assert.Equal(payload, data);
    }
}
