using System.Buffers.Binary;
using System.Diagnostics;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Devices.Transport;

namespace FlintOS.Manager.Devices.Hp39gii;

/// <summary>
/// Clean-room C# implementation of the STMP3770 BootROM HID download protocol (066F:3770, 48-byte chunks).
/// </summary>
public sealed class Stmp3770Sbloader
{
    public const int DefaultTransferSize = 48;
    public const byte ReportIdCmd = 0x01;
    public const byte ReportIdData = 0x02;
    public const byte ReportIdStatus = 0x04;
    public const uint SignatureBltc = 0x43544C42; // "BLTC"
    public const uint SignatureBlts = 0x53544C42; // "BLTS"
    public const byte CmdDownloadFw = 0x02;
    public const byte CswPassed = 0x00;
    public const uint DefaultTag = 0xCAFEBABE;

    private readonly IHidTransport _hid;

    public Stmp3770Sbloader(IHidTransport hid)
    {
        _hid = hid;
    }

    public static byte[] BuildCommandReport(int payloadLength, uint tag = DefaultTag)
    {
        // Packed 32-byte Report 1: [id(1), sig(4 LE), tag(4 LE), len(4 LE), flags(1), rsv(2), cmd(1), len(4 BE), rsv(11)]
        byte[] report = new byte[32];
        report[0] = ReportIdCmd;
        BinaryPrimitives.WriteUInt32LittleEndian(report.AsSpan(1, 4), SignatureBltc);
        BinaryPrimitives.WriteUInt32LittleEndian(report.AsSpan(5, 4), tag);
        BinaryPrimitives.WriteUInt32LittleEndian(report.AsSpan(9, 4), (uint)payloadLength);
        report[13] = 0x00; // CBW_DIR_OUT
        report[16] = CmdDownloadFw;
        BinaryPrimitives.WriteUInt32BigEndian(report.AsSpan(17, 4), (uint)payloadLength);
        return report;
    }

    public static byte[] BuildDataReport(ReadOnlySpan<byte> chunk, int transferSize = DefaultTransferSize)
    {
        byte[] report = new byte[1 + transferSize];
        report[0] = ReportIdData;
        report.AsSpan(1).Fill(0xFF);
        int copyLen = Math.Min(chunk.Length, transferSize);
        chunk[..copyLen].CopyTo(report.AsSpan(1, copyLen));
        return report;
    }

    public static (bool Ok, string Message) ParseStatusReport(ReadOnlySpan<byte> report, uint expectedTag = DefaultTag)
    {
        if (report.Length < 14)
        {
            return (false, $"Status report too short: {report.Length} bytes (expected 14).");
        }
        if (report[0] != ReportIdStatus)
        {
            return (false, $"Unexpected status report ID: 0x{report[0]:X2} (expected 0x04).");
        }
        uint sig = BinaryPrimitives.ReadUInt32LittleEndian(report.Slice(1, 4));
        if (sig != SignatureBlts)
        {
            return (false, $"Status signature mismatch: 0x{sig:X8} (expected BLTS).");
        }
        uint tag = BinaryPrimitives.ReadUInt32LittleEndian(report.Slice(5, 4));
        if (tag != expectedTag)
        {
            return (false, $"Status tag mismatch: 0x{tag:X8} (expected 0x{expectedTag:X8}).");
        }
        uint residue = BinaryPrimitives.ReadUInt32LittleEndian(report.Slice(9, 4));
        byte status = report[13];
        return status switch
        {
            CswPassed => residue == 0
                ? (true, "STMP3770 BootROM accepted image.")
                : (true, $"STMP3770 BootROM accepted image (residue={residue} bytes)."),
            0x01 => (false, "STMP3770 BootROM reported failure (CSW_FAILED)."),
            0x02 => (false, "STMP3770 BootROM reported phase error (CSW_PHASE_ERROR)."),
            _ => (false, $"STMP3770 BootROM returned unknown status: 0x{status:X2}."),
        };
    }

    public async Task<OperationResult> DownloadAsync(
        HidDeviceDescriptor device,
        byte[] imageData,
        int transferSize = DefaultTransferSize,
        uint tag = DefaultTag,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (imageData.Length == 0)
        {
            return OperationResult.Fail("OSLoader image is empty.");
        }

        return await Task.Run(() =>
        {
            using IHidStream stream = _hid.Open(device);
            stream.SetTimeouts(readTimeoutMs: 3000, writeTimeoutMs: 2000);

            byte[] cmd = BuildCommandReport(imageData.Length, tag);
            stream.Write(cmd);

            int totalChunks = (imageData.Length + transferSize - 1) / transferSize;
            byte[] dataReport = new byte[1 + transferSize];
            var sw = Stopwatch.StartNew();

            for (int i = 0; i < totalChunks; i++)
            {
                ct.ThrowIfCancellationRequested();
                int offset = i * transferSize;
                int chunkLen = Math.Min(transferSize, imageData.Length - offset);
                dataReport[0] = ReportIdData;
                dataReport.AsSpan(1).Fill(0xFF);
                imageData.AsSpan(offset, chunkLen).CopyTo(dataReport.AsSpan(1, chunkLen));
                stream.Write(dataReport);

                if ((i & 0x3F) == 0 || i == totalChunks - 1)
                {
                    long sent = Math.Min((long)(i + 1) * transferSize, imageData.Length);
                    double speed = sw.Elapsed.TotalSeconds > 0.02 ? sent / sw.Elapsed.TotalSeconds : 0;
                    progress?.Report(new FlashOperationProgress(
                        "BootROM HID",
                        sent,
                        imageData.Length,
                        0,
                        0,
                        speed,
                        speed > 0 ? TimeSpan.FromSeconds((imageData.Length - sent) / speed) : null,
                        $"Chunk {i + 1}/{totalChunks}"));
                }
            }

            byte[] statusBuf = new byte[Math.Max(16, stream.MaxInputReportLength)];
            int read = stream.Read(statusBuf);
            var (ok, message) = ParseStatusReport(statusBuf.AsSpan(0, read), tag);
            return ok ? OperationResult.Ok(message) : OperationResult.Fail(message);
        }, ct).ConfigureAwait(false);
    }
}
