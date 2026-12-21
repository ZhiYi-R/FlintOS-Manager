using System.Buffers.Binary;

namespace FlintOS.Manager.Devices.Transport;

public interface IBxcScsiTransport : IDisposable
{
    (byte Status, byte[] Payload) SendScsi(
        ReadOnlySpan<byte> cdb,
        ReadOnlySpan<byte> dataOut = default,
        int dataInLength = 0,
        int timeoutMs = 5000);
}

public sealed class BotUsbScsiTransport : IBxcScsiTransport
{
    public const byte BotEpOut = 0x02;
    public const byte BotEpIn = 0x81;

    private static readonly byte[] CbwSig = "USBC"u8.ToArray();
    private static readonly byte[] CswSig = "USBS"u8.ToArray();

    private readonly IUsbBulkStream _usb;
    private readonly bool _ownsStream;
    private uint _tag = 1;
    private bool _disposed;

    public BotUsbScsiTransport(IUsbBulkStream usb, bool ownsStream = true)
    {
        _usb = usb;
        _ownsStream = ownsStream;
    }

    public (byte Status, byte[] Payload) SendScsi(
        ReadOnlySpan<byte> cdb,
        ReadOnlySpan<byte> dataOut = default,
        int dataInLength = 0,
        int timeoutMs = 5000)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsStream)
        {
            _usb.Dispose();
        }
    }
}
