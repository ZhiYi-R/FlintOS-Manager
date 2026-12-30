using FlintOS.Manager.Devices.Transport;

namespace FlintOS.Manager.Devices.Protocols;

public static class FlintHidWire
{
    public const int ReportSize = 64;
    public const int HeaderSize = 10;
    public const int PayloadSize = 54;
    public const int MessageMax = 2060;
    public const byte Version = 2;
    public const byte RequestWindow = 2;

    public enum Kind : byte
    {
        Request = 0,
        Response = 1,
        Ack = 2,
    }

    public enum Command : byte
    {
        Hello = 0x01,
        Info = 0x02,
        Power = 0x03,
        CalcStart = 0x10,
        CalcPoll = 0x11,
        CalcCancel = 0x12,
        DiskInfo = 0x20,
        DiskFormat = 0x21,
        DiskSelfTest = 0x22,
        FileList = 0x30,
        FileMutate = 0x31,
        StreamOpen = 0x40,
        StreamRead = 0x41,
        StreamWrite = 0x42,
        StreamClose = 0x43,
    }

    public enum Status : byte
    {
        Ok = 0,
        BadCmd = 1,
        BadArg = 2,
        Busy = 3,
        Timeout = 4,
        CrcErr = 5,
        IoErr = 6,
        Unsupported = 7,
        InvalidImage = 8,
        NotFound = 9,
        Denied = 10,
    }

    public readonly record struct Frame(
        Kind Kind,
        bool Last,
        Command Command,
        ushort Transaction,
        ushort Fragment,
        ReadOnlyMemory<byte> Payload);

    public static bool TryDecode(ReadOnlyMemory<byte> raw, out Frame frame)
    {
        frame = default;
        if (raw.Length != ReportSize ||
            raw.Span[0] != (byte)'F' || raw.Span[1] != (byte)'H' || raw.Span[2] != Version)
        {
            return false;
        }

        byte kindBits = (byte)(raw.Span[3] & 0x7f);
        byte payloadLength = raw.Span[5];
        if (kindBits > (byte)Kind.Ack || payloadLength > PayloadSize)
        {
            return false;
        }

        var candidate = new Frame(
            (Kind)kindBits,
            (raw.Span[3] & 0x80) != 0,
            (Command)raw.Span[4],
            (ushort)(raw.Span[6] | (raw.Span[7] << 8)),
            (ushort)(raw.Span[8] | (raw.Span[9] << 8)),
            raw.Slice(HeaderSize, payloadLength));
        if (!IsValid(candidate))
        {
            return false;
        }
        frame = candidate;
        return true;
    }

    public static void Encode(Span<byte> raw, Frame frame)
    {
        if (raw.Length != ReportSize)
        {
            throw new ArgumentException($"FHID report must be exactly {ReportSize} bytes.", nameof(raw));
        }
        Validate(frame);

        raw.Clear();
        raw[0] = (byte)'F';
        raw[1] = (byte)'H';
        raw[2] = Version;
        raw[3] = (byte)((byte)frame.Kind | (frame.Last ? 0x80 : 0));
        raw[4] = (byte)frame.Command;
        raw[5] = (byte)frame.Payload.Length;
        raw[6] = (byte)frame.Transaction;
        raw[7] = (byte)(frame.Transaction >> 8);
        raw[8] = (byte)frame.Fragment;
        raw[9] = (byte)(frame.Fragment >> 8);
        frame.Payload.Span.CopyTo(raw.Slice(HeaderSize, frame.Payload.Length));
    }

    internal static bool IsValid(Frame frame)
    {
        if (frame.Kind is not (Kind.Request or Kind.Response or Kind.Ack) ||
            (byte)frame.Command == 0 || frame.Transaction == 0 || frame.Payload.Length > PayloadSize)
        {
            return false;
        }
        if (frame.Kind == Kind.Ack)
        {
            return frame.Last && frame.Payload.Length == 0;
        }
        if (!frame.Last && frame.Payload.Length != PayloadSize)
        {
            return false;
        }
        if (frame.Payload.Length == 0)
        {
            return frame.Kind == Kind.Request && frame.Last && frame.Fragment == 0;
        }
        return true;
    }

    private static void Validate(Frame frame)
    {
        if (!IsValid(frame))
        {
            throw new ArgumentException("Invalid FHID frame fields.", nameof(frame));
        }
    }
}

public sealed class FlintHidSession : IDisposable
{
    private readonly IHidStream _stream;
    private readonly byte[] _input = new byte[FlintHidWire.ReportSize + 1];
    private readonly byte[] _output = new byte[FlintHidWire.ReportSize + 1];
    private readonly byte[] _fragmentPayload = new byte[FlintHidWire.PayloadSize];
    private const string ReconnectHint = " Reconnect the device and retry.";
    private readonly object _gate = new();
    private ushort _nextTransaction = 1;
    private bool _broken;
    private bool _disposed;

    public FlintHidSession(IHidStream stream, ushort initialTransaction = 1)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _nextTransaction = initialTransaction == 0 ? (ushort)1 : initialTransaction;
    }

    public (FlintHidWire.Status Status, byte[] Body) Call(
        FlintHidWire.Command command,
        ReadOnlySpan<byte> request,
        CancellationToken ct = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_broken)
            {
                throw new InvalidOperationException("FHID session closed after a previous I/O or framing error." + ReconnectHint);
            }
            if ((byte)command == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(command), "FHID opcode must be nonzero.");
            }
            if (request.Length > FlintHidWire.MessageMax)
            {
                throw new ArgumentOutOfRangeException(nameof(request), $"FHID request exceeds {FlintHidWire.MessageMax} bytes.");
            }

            ushort transaction = _nextTransaction;
            AdvanceTransaction();
            bool started = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                SendRequest(command, transaction, request, ct, ref started);
                return ReceiveResponse(command, transaction, ct);
            }
            catch
            {
                if (started)
                {
                    _broken = true;
                }
                throw;
            }
        }
    }

    public void SetTimeouts(int readTimeoutMs, int writeTimeoutMs)
    {
        _stream.SetTimeouts(readTimeoutMs, writeTimeoutMs);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                _stream.Dispose();
            }
        }
    }

    private void AdvanceTransaction()
    {
        unchecked
        {
            _nextTransaction++;
            if (_nextTransaction == 0)
            {
                _nextTransaction = 1;
            }
        }
    }

    private void SendRequest(
        FlintHidWire.Command command,
        ushort transaction,
        ReadOnlySpan<byte> request,
        CancellationToken ct,
        ref bool started)
    {
        if (request.Length == 0)
        {
            ct.ThrowIfCancellationRequested();
            started = true;
            WriteFrame(new FlintHidWire.Frame(
                FlintHidWire.Kind.Request,
                true,
                command,
                transaction,
                0,
                ReadOnlyMemory<byte>.Empty));
            return;
        }

        int offset = 0;
        ushort fragment = 0;
        while (offset < request.Length)
        {
            ct.ThrowIfCancellationRequested();
            int take = Math.Min(FlintHidWire.PayloadSize, request.Length - offset);
            bool last = offset + take == request.Length;
            request.Slice(offset, take).CopyTo(_fragmentPayload);
            started = true;
            WriteFrame(new FlintHidWire.Frame(
                FlintHidWire.Kind.Request,
                last,
                command,
                transaction,
                fragment,
                _fragmentPayload.AsMemory(0, take)));

            if (!last && (fragment % 2) == 1)
            {
                ReadAck(command, transaction, fragment, ct);
            }
            fragment++;
            offset += take;
        }
    }

    private void ReadAck(FlintHidWire.Command command, ushort transaction, ushort fragment, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var frame = ReadFrame();
        if (frame.Kind != FlintHidWire.Kind.Ack || !frame.Last || frame.Payload.Length != 0 ||
            frame.Command != command || frame.Transaction != transaction || frame.Fragment != fragment)
        {
            throw new InvalidDataException(
                $"Mismatched FHID ACK (kind={frame.Kind}, command={frame.Command}, xid={frame.Transaction}, fragment={frame.Fragment}).");
        }
    }

    private (FlintHidWire.Status Status, byte[] Body) ReceiveResponse(
        FlintHidWire.Command command,
        ushort transaction,
        CancellationToken ct)
    {
        using var message = new MemoryStream();
        ushort expectedFragment = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var frame = ReadFrame();
            if (frame.Kind != FlintHidWire.Kind.Response || frame.Command != command ||
                frame.Transaction != transaction || frame.Fragment != expectedFragment)
            {
                throw new InvalidDataException(
                    $"Mismatched FHID response (kind={frame.Kind}, command={frame.Command}, xid={frame.Transaction}, fragment={frame.Fragment}).");
            }

            message.Write(frame.Payload.Span);
            if (message.Length > FlintHidWire.MessageMax)
            {
                throw new InvalidDataException($"FHID response exceeds {FlintHidWire.MessageMax} bytes.");
            }
            expectedFragment++;
            if (frame.Last)
            {
                break;
            }
        }

        byte[] all = message.ToArray();
        if (all.Length == 0)
        {
            throw new InvalidDataException("FHID response has no status byte.");
        }
        if (all[0] > (byte)FlintHidWire.Status.Denied)
        {
            throw new InvalidDataException($"Unknown FHID response status {all[0]}.");
        }
        return ((FlintHidWire.Status)all[0], all[1..]);
    }

    private FlintHidWire.Frame ReadFrame()
    {
        int count;
        try
        {
            count = _stream.Read(_input);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            throw new IOException($"FHID input failed: {ex.Message}.{ReconnectHint}", ex);
        }
        ReadOnlyMemory<byte> normalized = count switch
        {
            FlintHidWire.ReportSize => _input.AsMemory(0, FlintHidWire.ReportSize),
            FlintHidWire.ReportSize + 1 when _input[0] == 0 => _input.AsMemory(1, FlintHidWire.ReportSize),
            <= 0 => throw new IOException($"FHID read returned {count} bytes."),
            _ => throw new InvalidDataException($"FHID input report was {count} bytes, not normalized 64/65-byte form."),
        };
        if (!FlintHidWire.TryDecode(normalized, out var frame))
        {
            throw new InvalidDataException("Malformed FHID input frame." + ReconnectHint);
        }
        return frame;
    }

    private void WriteFrame(FlintHidWire.Frame frame)
    {
        bool useReportIdByte = _stream.MaxOutputReportLength >= FlintHidWire.ReportSize + 1;
        if (!useReportIdByte && _stream.MaxOutputReportLength < FlintHidWire.ReportSize)
        {
            throw new InvalidOperationException($"HID output report length {_stream.MaxOutputReportLength} cannot carry FHID.");
        }

        Array.Clear(_output);
        int offset = useReportIdByte ? 1 : 0;
        _output[0] = 0;
        FlintHidWire.Encode(_output.AsSpan(offset, FlintHidWire.ReportSize), frame);
        try
        {
            _stream.Write(_output.AsSpan(0, offset + FlintHidWire.ReportSize));
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            throw new IOException($"FHID output failed: {ex.Message}.{ReconnectHint}", ex);
        }
    }
}
