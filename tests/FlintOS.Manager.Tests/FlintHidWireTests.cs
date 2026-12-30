using FlintOS.Manager.Devices.Protocols;
using FlintOS.Manager.Devices.Transport;
using Xunit;

namespace FlintOS.Manager.Tests;

public sealed class FlintHidWireTests
{
    private sealed class FakeHidStream(int maxInput = 65, int maxOutput = 65) : IHidStream
    {
        private readonly Queue<byte[]> _pending = new();
        public List<byte[]> Writes { get; } = [];
        public List<byte[]> Reads { get; } = [];
        public Action<byte[]>? WriteHook { get; set; }
        public Action<byte[]>? AfterRead { get; set; }
        public int MaxInputReportLength => maxInput;
        public int MaxOutputReportLength => maxOutput;
        public bool Disposed { get; private set; }

        public void SetTimeouts(int readTimeoutMs, int writeTimeoutMs) { }

        public void Enqueue(byte[] report) => _pending.Enqueue(report);

        public void Write(ReadOnlySpan<byte> data)
        {
            byte[] copy = data.ToArray();
            Writes.Add(copy);
            WriteHook?.Invoke(copy);
        }

        public int Read(Span<byte> buffer)
        {
            if (_pending.Count == 0)
            {
                throw new IOException("No scripted FHID input report.");
            }
            byte[] report = _pending.Dequeue();
            report.CopyTo(buffer);
            Reads.Add(report);
            AfterRead?.Invoke(report);
            return report.Length;
        }

        public void Dispose() => Disposed = true;
    }

    private static byte[] EncodeFrame(
        FlintHidWire.Kind kind,
        bool last,
        FlintHidWire.Command command,
        ushort transaction,
        ushort fragment,
        ReadOnlyMemory<byte> payload,
        bool prefixReportId = false)
    {
        byte[] normalized = new byte[FlintHidWire.ReportSize];
        FlintHidWire.Encode(normalized, new FlintHidWire.Frame(kind, last, command, transaction, fragment, payload));
        if (!prefixReportId)
        {
            return normalized;
        }
        return new byte[] { (byte)0 }.Concat(normalized).ToArray();
    }

    private static FlintHidWire.Frame DecodeNormalized(byte[] report)
    {
        byte[] normalized = report.Length switch
        {
            FlintHidWire.ReportSize => report,
            FlintHidWire.ReportSize + 1 when report[0] == 0 => report[1..],
            _ => throw new InvalidDataException($"Bad test report length {report.Length}"),
        };
        Assert.True(FlintHidWire.TryDecode(normalized, out var frame));
        return frame;
    }

    private static IEnumerable<byte[]> ResponseReports(
        FlintHidWire.Command command,
        ushort transaction,
        FlintHidWire.Status status,
        byte[] body,
        bool prefixReportId)
    {
        byte[] logical = new byte[1 + body.Length];
        logical[0] = (byte)status;
        body.CopyTo(logical, 1);
        for (int offset = 0, fragment = 0; offset < logical.Length; fragment++)
        {
            int take = Math.Min(FlintHidWire.PayloadSize, logical.Length - offset);
            bool last = offset + take == logical.Length;
            yield return EncodeFrame(
                FlintHidWire.Kind.Response,
                last,
                command,
                transaction,
                (ushort)fragment,
                logical.AsMemory(offset, take),
                prefixReportId);
            offset += take;
        }
    }

    [Fact]
    public void GoldenFrame_IsFrozenByteForByte()
    {
        byte[] payload = [0x00, 0x7f, 0xa5];
        byte[] encoded = new byte[FlintHidWire.ReportSize];
        FlintHidWire.Encode(encoded, new FlintHidWire.Frame(
            FlintHidWire.Kind.Request,
            true,
            FlintHidWire.Command.Info,
            0x1234,
            0,
            payload));

        byte[] golden = new byte[FlintHidWire.ReportSize];
        byte[] prefix =
        [
            0x46, 0x48, 0x02, 0x80, 0x02, 0x03, 0x34, 0x12, 0x00, 0x00, 0x00, 0x7f, 0xa5,
        ];
        prefix.CopyTo(golden, 0);
        Assert.Equal(golden, encoded);

        Assert.True(FlintHidWire.TryDecode(encoded, out var decoded));
        Assert.Equal(FlintHidWire.Kind.Request, decoded.Kind);
        Assert.True(decoded.Last);
        Assert.Equal(FlintHidWire.Command.Info, decoded.Command);
        Assert.Equal((ushort)0x1234, decoded.Transaction);
        Assert.Equal((ushort)0, decoded.Fragment);
        Assert.Equal(payload, decoded.Payload.ToArray());

        Assert.False(FlintHidWire.TryDecode(encoded.AsMemory(0, FlintHidWire.ReportSize - 1), out _));
        Assert.Throws<ArgumentException>(() => FlintHidWire.Encode(encoded, decoded with { Transaction = 0 }));
        Assert.Throws<ArgumentException>(() => FlintHidWire.Encode(encoded, decoded with { Last = false }));
    }

    [Fact]
    public void Call_109ByteRequest_WaitsForMatchingAck_AndReadsFragmentedEcho()
    {
        using var stream = new FakeHidStream(65, 65);
        var received = new List<byte>();
        bool ackQueued = false;
        stream.WriteHook = write =>
        {
            var frame = DecodeNormalized(write);
            Assert.Equal(FlintHidWire.Kind.Request, frame.Kind);
            Assert.Equal(FlintHidWire.Command.StreamWrite, frame.Command);
            Assert.Equal((ushort)1, frame.Transaction);
            received.AddRange(frame.Payload.ToArray());

            if (!frame.Last && frame.Fragment == 1)
            {
                ackQueued = true;
                stream.Enqueue(EncodeFrame(
                    FlintHidWire.Kind.Ack,
                    true,
                    frame.Command,
                    frame.Transaction,
                    frame.Fragment,
                    ReadOnlyMemory<byte>.Empty,
                    prefixReportId: true));
            }
            if (frame.Last)
            {
                foreach (byte[] response in ResponseReports(
                    frame.Command,
                    frame.Transaction,
                    FlintHidWire.Status.Ok,
                    received.ToArray(),
                    prefixReportId: true))
                {
                    stream.Enqueue(response);
                }
            }
        };

        byte[] request = Enumerable.Range(0, 109).Select(i => (byte)((i * 17 + 3) & 0xff)).ToArray();
        using var session = new FlintHidSession(stream);
        var result = session.Call(FlintHidWire.Command.StreamWrite, request);

        Assert.Equal(FlintHidWire.Status.Ok, result.Status);
        Assert.Equal(request, result.Body);
        Assert.True(ackQueued);
        Assert.Equal(3, stream.Writes.Count);
        Assert.All(stream.Writes, write =>
        {
            Assert.Equal(65, write.Length);
            Assert.Equal(0, write[0]);
        });
        var writeFrames = stream.Writes.Select(DecodeNormalized).ToArray();
        Assert.Equal([0, 1, 2], writeFrames.Select(f => (int)f.Fragment).ToArray());
        Assert.Equal([54, 54, 1], writeFrames.Select(f => f.Payload.Length).ToArray());
        Assert.Equal([false, false, true], writeFrames.Select(f => f.Last).ToArray());
        Assert.Equal(request, received.ToArray());

        var readFrames = stream.Reads.Select(DecodeNormalized).ToArray();
        Assert.Equal(4, readFrames.Length);
        Assert.Equal(FlintHidWire.Kind.Ack, readFrames[0].Kind);
        Assert.True(readFrames[0].Last);
        Assert.Equal(0, readFrames[0].Payload.Length);
        Assert.Equal((ushort)1, readFrames[0].Fragment);
        Assert.Equal([54, 54, 2], readFrames.Skip(1).Select(f => f.Payload.Length).ToArray());
        Assert.Equal([false, false, true], readFrames.Skip(1).Select(f => f.Last).ToArray());
    }

    [Fact]
    public void Call_Normalizes64ByteReportsWithoutReportId()
    {
        using var stream = new FakeHidStream(64, 64);
        stream.WriteHook = write =>
        {
            var frame = DecodeNormalized(write);
            foreach (byte[] response in ResponseReports(
                frame.Command,
                frame.Transaction,
                FlintHidWire.Status.Unsupported,
                [0xAA],
                prefixReportId: false))
            {
                stream.Enqueue(response);
            }
        };

        using var session = new FlintHidSession(stream);
        var result = session.Call((FlintHidWire.Command)0x7f, ReadOnlySpan<byte>.Empty);

        Assert.Equal(FlintHidWire.Status.Unsupported, result.Status);
        Assert.Equal([0xAA], result.Body);
        Assert.Single(stream.Writes);
        Assert.Equal(64, stream.Writes[0].Length);
        Assert.Single(stream.Reads);
        Assert.Equal(64, stream.Reads[0].Length);
    }

    [Fact]
    public void Call_MismatchedAck_RejectsAndInvalidatesSession()
    {
        using var stream = new FakeHidStream();
        stream.WriteHook = write =>
        {
            var frame = DecodeNormalized(write);
            if (!frame.Last && frame.Fragment == 1)
            {
                stream.Enqueue(EncodeFrame(
                    FlintHidWire.Kind.Ack,
                    true,
                    frame.Command,
                    frame.Transaction,
                    (ushort)(frame.Fragment + 1),
                    ReadOnlyMemory<byte>.Empty,
                    prefixReportId: true));
            }
        };

        using var session = new FlintHidSession(stream);
        byte[] request = new byte[109];
        Assert.Throws<InvalidDataException>(() => session.Call(FlintHidWire.Command.StreamWrite, request));
        Assert.Throws<InvalidOperationException>(() => session.Call(FlintHidWire.Command.Info, ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void Call_CancellationDuringResponse_InvalidatesSession()
    {
        using var cts = new CancellationTokenSource();
        using var stream = new FakeHidStream();
        byte[] firstPayload = new byte[FlintHidWire.PayloadSize];
        firstPayload[0] = (byte)FlintHidWire.Status.Ok;
        stream.Enqueue(EncodeFrame(
            FlintHidWire.Kind.Response,
            false,
            FlintHidWire.Command.Info,
            1,
            0,
            firstPayload,
            prefixReportId: true));
        stream.AfterRead = _ => cts.Cancel();

        using var session = new FlintHidSession(stream);
        Assert.Throws<OperationCanceledException>(() => session.Call(FlintHidWire.Command.Info, ReadOnlySpan<byte>.Empty, cts.Token));
        Assert.Throws<InvalidOperationException>(() => session.Call(FlintHidWire.Command.Info, ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void Call_OversizedResponse_IsRejectedRatherThanAssembled()
    {
        using var stream = new FakeHidStream();
        byte[] fullPayload = new byte[FlintHidWire.PayloadSize];
        for (ushort fragment = 0; fragment < 39; fragment++)
        {
            stream.Enqueue(EncodeFrame(
                FlintHidWire.Kind.Response,
                false,
                FlintHidWire.Command.Info,
                1,
                fragment,
                fullPayload,
                prefixReportId: true));
        }

        using var session = new FlintHidSession(stream);
        Assert.Throws<InvalidDataException>(() => session.Call(FlintHidWire.Command.Info, ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void Call_RequestCapFailureBeforeStart_DoesNotInvalidateSession()
    {
        using var stream = new FakeHidStream();
        stream.WriteHook = write =>
        {
            var frame = DecodeNormalized(write);
            foreach (byte[] response in ResponseReports(
                frame.Command,
                frame.Transaction,
                FlintHidWire.Status.Ok,
                [],
                prefixReportId: true))
            {
                stream.Enqueue(response);
            }
        };

        using var session = new FlintHidSession(stream);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            session.Call(FlintHidWire.Command.StreamWrite, new byte[FlintHidWire.MessageMax + 1]));
        var result = session.Call(FlintHidWire.Command.Info, ReadOnlySpan<byte>.Empty);
        Assert.Equal(FlintHidWire.Status.Ok, result.Status);
        Assert.Empty(result.Body);
    }
}
