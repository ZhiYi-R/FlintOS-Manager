using System.Buffers.Binary;
using FlintOS.Manager.Devices.Hp39gii;
using FlintOS.Manager.Devices.Transport;
using Xunit;

namespace FlintOS.Manager.Tests;

public sealed class Stmp3770SbloaderTests
{
    private sealed class FakeHidTransport : IHidTransport
    {
        public List<byte[]> Writes { get; } = new();
        public byte[] StatusReply { get; set; } = BuildStatus(Stmp3770Sbloader.DefaultTag, 0, 0);

        public IReadOnlyList<HidDeviceDescriptor> Enumerate(ushort? vendorId = null, ushort? productId = null) =>
            [new HidDeviceDescriptor(0x066F, 0x3770, "Freescale", "STMP3770", "", "/dev/hidraw-fake", 16, 49)];

        public IHidStream Open(HidDeviceDescriptor device) => new FakeStream(this);

        public static byte[] BuildStatus(uint tag, uint residue, byte status)
        {
            byte[] buf = new byte[14];
            buf[0] = Stmp3770Sbloader.ReportIdStatus;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(1, 4), Stmp3770Sbloader.SignatureBlts);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(5, 4), tag);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(9, 4), residue);
            buf[13] = status;
            return buf;
        }

        private sealed class FakeStream(FakeHidTransport owner) : IHidStream
        {
            public int MaxInputReportLength => 16;
            public int MaxOutputReportLength => 49;
            public void SetTimeouts(int readTimeoutMs, int writeTimeoutMs) { }
            public void Write(ReadOnlySpan<byte> data) => owner.Writes.Add(data.ToArray());
            public int Read(Span<byte> buffer)
            {
                owner.StatusReply.CopyTo(buffer);
                return owner.StatusReply.Length;
            }
            public void Dispose() { }
        }
    }

    [Fact]
    public void BuildCommandReport_MatchesPackedBltcLayout()
    {
        byte[] report = Stmp3770Sbloader.BuildCommandReport(0x00012345, 0xCAFEBABE);
        Assert.Equal(32, report.Length);
        Assert.Equal(0x01, report[0]);
        Assert.Equal(0x43544C42u, BinaryPrimitives.ReadUInt32LittleEndian(report.AsSpan(1, 4)));
        Assert.Equal(0xCAFEBABEu, BinaryPrimitives.ReadUInt32LittleEndian(report.AsSpan(5, 4)));
        Assert.Equal(0x00012345u, BinaryPrimitives.ReadUInt32LittleEndian(report.AsSpan(9, 4)));
        Assert.Equal(0x00, report[13]);
        Assert.Equal(0x02, report[16]);
        Assert.Equal(0x00012345u, BinaryPrimitives.ReadUInt32BigEndian(report.AsSpan(17, 4)));
    }

    [Fact]
    public async Task DownloadAsync_PadsFinalChunkWith0xFF_AndValidatesStatus()
    {
        var hid = new FakeHidTransport();
        var loader = new Stmp3770Sbloader(hid);
        byte[] payload = Enumerable.Range(0, 60).Select(i => (byte)i).ToArray();
        var dev = hid.Enumerate()[0];

        var res = await loader.DownloadAsync(dev, payload);
        Assert.True(res.Success);
        Assert.Equal(3, hid.Writes.Count); // 1 cmd + 2 data chunks (48 + 12 padded to 48)
        Assert.Equal(49, hid.Writes[1].Length);
        Assert.Equal(0x02, hid.Writes[2][0]);
        Assert.All(hid.Writes[2].Skip(1 + 12), b => Assert.Equal(0xFF, b));
    }

    [Fact]
    public void ParseStatusReport_RejectsTagMismatchAndFailure()
    {
        byte[] wrongTag = FakeHidTransport.BuildStatus(0x11223344, 0, 0);
        Assert.False(Stmp3770Sbloader.ParseStatusReport(wrongTag).Ok);

        byte[] failed = FakeHidTransport.BuildStatus(Stmp3770Sbloader.DefaultTag, 0, 1);
        Assert.False(Stmp3770Sbloader.ParseStatusReport(failed).Ok);
    }
}
