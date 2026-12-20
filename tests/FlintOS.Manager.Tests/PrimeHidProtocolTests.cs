using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Services;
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
        public Exception? ExceptionOnEmptyQueue { get; set; }
        public IReadOnlyList<HidDeviceDescriptor> Devices { get; set; } =
            [new HidDeviceDescriptor(0x03F0, 0x1541, "HP", "HP Prime", "SN123", "/dev/hidraw-prime", 65, 65)];

        public IReadOnlyList<HidDeviceDescriptor> Enumerate(ushort? vendorId = null, ushort? productId = null) =>
            Devices
                .Where(d => (vendorId is null || d.VendorId == vendorId) && (productId is null || d.ProductId == productId))
                .ToArray();

        public IHidStream Open(HidDeviceDescriptor device) => new FakeStream(this);

        private sealed class FakeStream(FakePrimeHidTransport owner) : IHidStream
        {
            public int MaxInputReportLength => 65;
            public int MaxOutputReportLength => 65;
            public void SetTimeouts(int readTimeoutMs, int writeTimeoutMs) { }
            public void Write(ReadOnlySpan<byte> data) => owner.OutputPackets.Add(data.ToArray());
            public int Read(Span<byte> buffer)
            {
                if (owner.InputPackets.Count == 0)
                {
                    if (owner.ExceptionOnEmptyQueue is not null)
                    {
                        throw owner.ExceptionOnEmptyQueue;
                    }
                    throw new InvalidOperationException("FakePrimeHidTransport queue is empty.");
                }
                byte[] pkt = owner.InputPackets.Dequeue();
                pkt.CopyTo(buffer);
                return pkt.Length;
            }
            public void Dispose() { }
        }
    }

    private sealed class EmptyBulkTransport : IUsbBulkTransport
    {
        public IReadOnlyList<UsbBulkDeviceDescriptor> Enumerate(ushort? vendorId = null, ushort? productId = null,
            (byte Class, byte SubClass, byte Protocol)? interfaceFilter = null) => [];

        public IUsbBulkStream Open(UsbBulkDeviceDescriptor device, bool detachKernelDriver = false) =>
            throw new NotSupportedException();
    }

    private static byte[] BuildFilePacket(byte fileType, string fileName, byte[] content, bool corruptCrc = false)
    {
        byte[] nameBytes = Encoding.Unicode.GetBytes(fileName);
        int bodyLen = 4 + nameBytes.Length + content.Length;
        byte[] packet = new byte[6 + bodyLen];
        packet[0] = PrimeHidProtocol.CmdRecvFile;
        packet[1] = 0x01;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(2, 4), (uint)bodyLen);
        packet[6] = fileType;
        packet[7] = (byte)nameBytes.Length;
        nameBytes.CopyTo(packet.AsSpan(10));
        content.CopyTo(packet.AsSpan(10 + nameBytes.Length));

        ushort crc = PrimeHidProtocol.ComputeFilePacketCrc16(packet);
        if (corruptCrc)
        {
            crc ^= 0x00FF;
        }
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(8, 2), crc);
        return packet;
    }

    private static void EnqueueFramed(FakePrimeHidTransport hid, ReadOnlySpan<byte> payload)
    {
        foreach (byte[] f in PrimeHidProtocol.FrameVirtualPacket(payload))
        {
            hid.InputPackets.Enqueue(f);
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
        byte[] body = new byte[108];
        Encoding.Unicode.GetBytes("ZhiYiR").CopyTo(body, 0);
        Encoding.ASCII.GetBytes("V0.050.640").CopyTo(body, 0x4C);
        Encoding.ASCII.GetBytes("9CJ3470024").CopyTo(body, 0x5C);

        byte[] full = new byte[6 + body.Length];
        full[0] = PrimeHidProtocol.CmdGetInfos;
        full[1] = 0x01;
        BinaryPrimitives.WriteUInt32BigEndian(full.AsSpan(2, 4), (uint)body.Length);
        body.CopyTo(full.AsSpan(6));

        // Insert a spurious 0xFF packet first
        byte[] spurious = new byte[65];
        spurious[1] = 0xFF;
        hid.InputPackets.Enqueue(spurious);

        EnqueueFramed(hid, full);

        var protocol = new PrimeHidProtocol(hid);
        byte[] reply = await protocol.GetInfosAsync(hid.Enumerate()[0]);
        Assert.Equal(full, reply);

        var summary = PrimeInfoParser.Parse(reply);
        Assert.Equal("ZhiYiR", summary.CalculatorName);
        Assert.Contains("ZhiYiR", summary.ExtractedStrings);
        Assert.Contains("V0.050.640", summary.ExtractedStrings);
        Assert.Contains("9CJ3470024", summary.ExtractedStrings);
    }

    [Fact]
    public async Task ReceiveBackupAsync_ParsesMultiFile0xF7_VerifiesLeCrc16ExcludingLast6Bytes_AndStopsOnF9Eof()
    {
        var hid = new FakePrimeHidTransport();
        byte[] f1 = BuildFilePacket(0x00, "calc.hpsettings", Enumerable.Range(0, 128).Select(i => (byte)i).ToArray());
        byte[] f2 = BuildFilePacket(0x03, "Demo.hpprgm", Encoding.Unicode.GetBytes("EXPORT Demo() BEGIN END;"));
        byte[] eof = [PrimeHidProtocol.CmdRecvBackup, 0x01, 0x00, 0x00, 0x00, 0x00];

        EnqueueFramed(hid, f1);
        EnqueueFramed(hid, f2);
        EnqueueFramed(hid, eof);

        var protocol = new PrimeHidProtocol(hid);
        PrimeBackupResult result = await protocol.ReceiveBackupAsync(hid.Enumerate()[0]);

        Assert.True(result.AllCrcsVerified);
        Assert.True(result.ReceivedEndMarker);
        Assert.Equal(2, result.Files.Count);
        Assert.Equal("calc.hpsettings", result.Files[0].FileName);
        Assert.Equal(0x00, result.Files[0].FileType);
        Assert.True(result.Files[0].CrcVerified);
        Assert.Equal(f1, result.Files[0].RawPacket);
        Assert.Equal("Demo.hpprgm", result.Files[1].FileName);
        Assert.Equal(0x03, result.Files[1].FileType);
        Assert.True(result.Files[1].CrcVerified);
    }

    [Fact]
    public async Task ReceiveBackupAsync_StopsOnSingleByte0xF9Marker()
    {
        var hid = new FakePrimeHidTransport();
        byte[] f1 = BuildFilePacket(0x00, "calc.hpsettings", Enumerable.Repeat((byte)0x42, 32).ToArray());
        EnqueueFramed(hid, f1);
        EnqueueFramed(hid, [PrimeHidProtocol.CmdRecvBackup]);

        var protocol = new PrimeHidProtocol(hid);
        PrimeBackupResult result = await protocol.ReceiveBackupAsync(hid.Enumerate()[0]);

        Assert.True(result.AllCrcsVerified);
        Assert.True(result.ReceivedEndMarker);
        Assert.Single(result.Files);
    }

    [Fact]
    public async Task ReceiveBackupAsync_DetectsCorruptedCrc16()
    {
        var hid = new FakePrimeHidTransport();
        byte[] bad = BuildFilePacket(0x00, "calc.hpsettings", Enumerable.Repeat((byte)0x7A, 40).ToArray(), corruptCrc: true);
        EnqueueFramed(hid, bad);
        EnqueueFramed(hid, [PrimeHidProtocol.CmdRecvBackup]);

        var protocol = new PrimeHidProtocol(hid);
        PrimeBackupResult result = await protocol.ReceiveBackupAsync(hid.Enumerate()[0]);

        Assert.False(result.AllCrcsVerified);
        Assert.Single(result.Files);
        Assert.False(result.Files[0].CrcVerified);
        Assert.NotEqual(result.Files[0].EmbeddedCrc16, result.Files[0].ComputedCrc16);
    }

    [Fact]
    public async Task ReceiveBackupAsync_CleanTimeoutAfterFirstFile_CompletesBackup()
    {
        var hid = new FakePrimeHidTransport
        {
            ExceptionOnEmptyQueue = new TimeoutException("Read timed out."),
        };
        byte[] f1 = BuildFilePacket(0x00, "calc.hpsettings", Enumerable.Repeat((byte)0x11, 48).ToArray());
        EnqueueFramed(hid, f1);

        var protocol = new PrimeHidProtocol(hid);
        PrimeBackupResult result = await protocol.ReceiveBackupAsync(hid.Enumerate()[0]);

        Assert.True(result.AllCrcsVerified);
        Assert.False(result.ReceivedEndMarker);
        Assert.Single(result.Files);
        Assert.Contains("stream end", result.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReceiveBackupAsync_MidFileTimeout_Throws()
    {
        var hid = new FakePrimeHidTransport
        {
            ExceptionOnEmptyQueue = new TimeoutException("Read timed out mid-packet."),
        };
        byte[] large = BuildFilePacket(0x00, "calc.hpsettings", Enumerable.Repeat((byte)0x33, 200).ToArray());
        var frames = PrimeHidProtocol.FrameVirtualPacket(large);
        hid.InputPackets.Enqueue(frames[0]); // Only enqueue first chunk of a multi-chunk packet

        var protocol = new PrimeHidProtocol(hid);
        await Assert.ThrowsAsync<TimeoutException>(() => protocol.ReceiveBackupAsync(hid.Enumerate()[0]));
    }

    [Fact]
    public async Task Backend_BackupLogicalAsync_WritesZipArchiveAndVerifiedManifest()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"flintos-prime-test-{Guid.NewGuid():N}");
        try
        {
            var hid = new FakePrimeHidTransport();
            byte[] f1Content = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
            byte[] f2Content = Encoding.Unicode.GetBytes("EXPORT Foo() BEGIN END;");
            EnqueueFramed(hid, BuildFilePacket(0x00, "calc.hpsettings", f1Content));
            EnqueueFramed(hid, BuildFilePacket(0x03, "../evil/Foo.hpprgm", f2Content));
            EnqueueFramed(hid, [PrimeHidProtocol.CmdRecvBackup, 0x01, 0x00, 0x00, 0x00, 0x00]);

            var archives = new BackupArchiveService();
            var log = new OperationLogService();
            var backend = new HpPrimeRevCBackend(hid, new EmptyBulkTransport(), archives, log, _ => Task.FromResult<IReadOnlyList<BlockDeviceInfo>>(Array.Empty<BlockDeviceInfo>()));

            var discovered = await backend.DiscoverAsync();
            Assert.Single(discovered);

            var backup = await backend.BackupLogicalAsync(discovered[0], tempDir);
            Assert.True(backup.Success);
            Assert.EndsWith(".hpbackup.zip", backup.ImagePath, StringComparison.Ordinal);
            Assert.True(File.Exists(backup.ImagePath));
            Assert.True(File.Exists(backup.ManifestPath));

            using (var zip = ZipFile.OpenRead(backup.ImagePath))
            {
                var idxEntry = zip.GetEntry("backup-index.json");
                Assert.NotNull(idxEntry);
                using var doc = JsonDocument.Parse(idxEntry!.Open());
                Assert.Equal(2, doc.RootElement.GetProperty("fileCount").GetInt32());
                Assert.True(doc.RootElement.GetProperty("allCrcsVerified").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("receivedEndMarker").GetBoolean());

                Assert.NotNull(zip.GetEntry("files/calc.hpsettings"));
                Assert.NotNull(zip.GetEntry("raw/000_calc.hpsettings.pkt"));
                Assert.Contains(zip.Entries, e => e.FullName.StartsWith("files/", StringComparison.Ordinal) && e.FullName.EndsWith("Foo.hpprgm", StringComparison.Ordinal) && !e.FullName.Contains("..", StringComparison.Ordinal));
            }

            var scanned = await archives.ScanDirectoryAsync(tempDir);
            Assert.Single(scanned);
            var verify = await archives.VerifyArchiveAsync(scanned[0]);
            Assert.True(verify.IsValid);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Backend_RecoveryMsc_IsDetectedDiagnosedAndRejectsLogicalBackup()
    {
        var recDisk = new BlockDeviceInfo(
            IsHotplug: true,
            Vendor: "HP",
            Model: "Prime update",
            Label: string.Empty,
            SizeBytes: 268_042_240,
            KernelName: "/dev/sdb",
            MountPoint: null);
        Assert.True(BlockDeviceHelper.IsPrimeRecoveryDisk(recDisk));
        Assert.False(BlockDeviceHelper.IsEdbVirtualDisk(recDisk));
        Assert.False(BlockDeviceHelper.IsUserDataMscDisk(recDisk));

        var hid = new FakePrimeHidTransport { Devices = Array.Empty<HidDeviceDescriptor>() };
        var backend = new HpPrimeRevCBackend(
            hid,
            new EmptyBulkTransport(),
            new BackupArchiveService(),
            new OperationLogService(),
            _ => Task.FromResult<IReadOnlyList<BlockDeviceInfo>>([recDisk]));

        var devices = await backend.DiscoverAsync();
        var dev = Assert.Single(devices);
        Assert.Equal(CalculatorModel.HpPrimeRevC, dev.Model);
        Assert.Equal(DeviceConnectionMode.PrimeRecoveryMsc, dev.Mode);
        Assert.Equal("03F0:0441", dev.VidPid);
        Assert.False(dev.HasCapability(DeviceCapabilities.BackupLogical));
        Assert.True(dev.HasCapability(DeviceCapabilities.DiagnosticProbe));

        var probe = await backend.ProbeDiagnosticsAsync(dev);
        Assert.True(probe.Success);
        Assert.Contains("03F0:0441", probe.Message, StringComparison.Ordinal);
        Assert.Contains("HP CALC DEV", probe.Detail, StringComparison.Ordinal);

        var backup = await backend.BackupLogicalAsync(dev, Path.GetTempPath());
        Assert.False(backup.Success);
        Assert.Contains("Reset", backup.Message, StringComparison.OrdinalIgnoreCase);
    }
}
