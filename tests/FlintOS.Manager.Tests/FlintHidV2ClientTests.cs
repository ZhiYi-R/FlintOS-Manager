using System.Buffers.Binary;
using System.Text;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Devices.Hp39gii;
using FlintOS.Manager.Devices.Protocols;
using FlintOS.Manager.Devices.Transport;
using Xunit;

namespace FlintOS.Manager.Tests;

public sealed class FlintHidV2ClientTests
{
    private sealed class FakeV2Transport(string? devicePath = null) : IHidTransport
    {
        public HidDeviceDescriptor Descriptor { get; } = new(
            FlintHidClient.VendorId,
            FlintHidClient.Hp39Pid,
            "FlintOS",
            "FHID v2 test",
            "fixed-placeholder",
            devicePath ?? "/dev/hidraw-test",
            65,
            65);
        public FakeStream Stream { get; } = new();

        public bool FailSecondWriteWithCrcError { get; set; }
        public bool LieAboutSecondWriteOffset { get; set; }
        public bool FailHello { get; set; }
        public FlintStage HelloStage { get; set; } = FlintStage.Bootloader;
        public FlintHidCaps HelloCaps { get; set; } = FlintHidCaps.Info | FlintHidCaps.FileRead;

        public IReadOnlyList<HidDeviceDescriptor> Enumerate(ushort? vendorId = null, ushort? productId = null) =>
            (vendorId is null || vendorId == Descriptor.VendorId) && (productId is null || productId == Descriptor.ProductId)
                ? [Descriptor]
                : [];

        public IHidStream Open(HidDeviceDescriptor device)
        {
            Assert.Equal(Descriptor.DevicePath, device.DevicePath);
            Stream.Owner = this;
            return Stream;
        }

        internal void Dispatch(FakeStream stream, FlintHidWire.Command command, ushort transaction, byte[] body)
        {
            stream.SeenTransactions.Add(transaction);
            FlintHidWire.Status status = FlintHidWire.Status.Ok;
            byte[] response = [];
            switch (command)
            {
                case FlintHidWire.Command.Hello:
                {
                    if (FailHello)
                    {
                        status = FlintHidWire.Status.IoErr;
                        break;
                    }
                    response = new byte[8];
                    response[0] = (byte)FlintModelId.Hp39gii;
                    response[1] = (byte)HelloStage;
                    BinaryPrimitives.WriteUInt16LittleEndian(response.AsSpan(2, 2), FlintHidClient.ProtocolVersion);
                    BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(4, 4), (uint)HelloCaps);
                    break;
                }
                case FlintHidWire.Command.StreamOpen:
                {
                    Assert.True(body.Length >= 16);
                    stream.OpenAccess = body[1];
                    stream.OpenBase = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(4, 4));
                    stream.OpenSize = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(8, 4));
                    stream.OpenCrc = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(12, 4));
                    stream.NextOffset = 0;
                    stream.RunningCrc = 0;
                    stream.BytesWritten = 0;
                    stream.BytesRead = 0;
                    stream.RunningReadCrc = 0;
                    response = new byte[10];
                    BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(0, 4), 1);
                    BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(4, 4), stream.OpenSize);
                    BinaryPrimitives.WriteUInt16LittleEndian(response.AsSpan(8, 2), 2048);
                    break;
                }
                case FlintHidWire.Command.StreamWrite:
                {
                    stream.StreamWriteCalls++;
                    uint id = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(0, 4));
                    uint offset = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(4, 4));
                    uint crc = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(8, 4));
                    byte[] data = body[12..];
                    if (id != 1 || offset != stream.NextOffset)
                    {
                        status = FlintHidWire.Status.BadArg;
                        break;
                    }
                    uint expectedCrc = ChecksumUtils.ComputeCrc32(data, stream.RunningCrc);
                    if (crc != expectedCrc || (FailSecondWriteWithCrcError && stream.StreamWriteCalls == 2))
                    {
                        status = FlintHidWire.Status.CrcErr;
                        break;
                    }
                    stream.RunningCrc = expectedCrc;
                    stream.NextOffset = checked(offset + (uint)data.Length);
                    stream.BytesWritten += (uint)data.Length;
                    response = new byte[4];
                    uint next = stream.NextOffset;
                    if (LieAboutSecondWriteOffset && stream.StreamWriteCalls == 2) next--;
                    BinaryPrimitives.WriteUInt32LittleEndian(response, next);
                    break;
                }
                case FlintHidWire.Command.StreamRead:
                {
                    uint id = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(0, 4));
                    uint offset = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(4, 4));
                    ushort count = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(8, 2));
                    if (id != 1 || offset != stream.BytesRead || count == 0 || count > 2048 ||
                        offset + count > stream.OpenSize)
                    {
                        status = FlintHidWire.Status.BadArg;
                        break;
                    }
                    byte[] data = stream.ReadData.AsSpan((int)offset, count).ToArray();
                    stream.RunningReadCrc = ChecksumUtils.ComputeCrc32(data, stream.RunningReadCrc);
                    stream.BytesRead += count;
                    response = new byte[8 + count];
                    BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(0, 4), stream.RunningReadCrc);
                    uint flags = offset == 0 ? 1u : 0u;
                    BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(4, 4), flags);
                    data.CopyTo(response, 8);
                    break;
                }
                case FlintHidWire.Command.StreamClose:
                {
                    stream.CloseCalls.Add(body[4]);
                    if (body[4] == 0) break;
                    if (stream.OpenAccess == 0)
                    {
                        if (stream.BytesRead != stream.OpenSize)
                        {
                            status = FlintHidWire.Status.CrcErr;
                            break;
                        }
                        response = new byte[4];
                        BinaryPrimitives.WriteUInt32LittleEndian(response, stream.RunningReadCrc);
                        break;
                    }
                    if (stream.BytesWritten != stream.OpenSize || stream.RunningCrc != stream.OpenCrc)
                    {
                        status = FlintHidWire.Status.CrcErr;
                        break;
                    }
                    response = new byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(response, stream.RunningCrc);
                    break;
                }
                case FlintHidWire.Command.FileList:
                {
                    uint cursor = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(0, 4));
                    if (cursor == 0)
                    {
                        response = new byte[9 + 3];
                        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(0, 4), 1);
                        response[4] = 1;
                        Encoding.ASCII.GetBytes("dir").CopyTo(response, 9);
                    }
                    else if (cursor == 1)
                    {
                        response = new byte[9 + 5];
                        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(0, 4), 2);
                        response[4] = 0;
                        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(5, 4), 3);
                        Encoding.ASCII.GetBytes("a.txt").CopyTo(response, 9);
                    }
                    else if (cursor == 2)
                    {
                        response = new byte[4];
                        BinaryPrimitives.WriteUInt32LittleEndian(response, 0xFFFFFFFFU);
                    }
                    else
                    {
                        status = FlintHidWire.Status.BadArg;
                    }
                    break;
                }
                default:
                    status = FlintHidWire.Status.Unsupported;
                    break;
            }
            foreach (byte[] report in ResponseReports(command, transaction, status, response))
            {
                stream.Enqueue(report);
            }
        }
    }

    private sealed class FakeStream : IHidStream
    {
        private readonly Queue<byte[]> _rx = new();
        private readonly List<byte> _request = new();
        private ushort _nextFragment;
        private bool _assembling;
        public FakeV2Transport? Owner { get; set; }
        public int StreamWriteCalls { get; set; }
        public List<byte> CloseCalls { get; } = [];
        public List<ushort> SeenTransactions { get; } = [];
        public byte OpenAccess { get; set; }
        public uint OpenBase { get; set; }
        public uint OpenSize { get; set; }
        public uint OpenCrc { get; set; }
        public uint NextOffset { get; set; }
        public uint RunningCrc { get; set; }
        public uint BytesWritten { get; set; }
        public uint RunningReadCrc { get; set; }
        public uint BytesRead { get; set; }
        public byte[] ReadData { get; set; } = [];
        public int MaxInputReportLength => 65;
        public int MaxOutputReportLength => 65;
        public void SetTimeouts(int readTimeoutMs, int writeTimeoutMs) { }
        public void Enqueue(byte[] report) => _rx.Enqueue(report);

        public void Write(ReadOnlySpan<byte> data)
        {
            Assert.Equal(65, data.Length);
            Assert.Equal(0, data[0]);
            byte[] normalized = data[1..].ToArray();
            Assert.True(FlintHidWire.TryDecode(normalized, out var frame));
            if (!_assembling)
            {
                Assert.Equal((ushort)0, frame.Fragment);
                _request.Clear();
                _assembling = true;
                _nextFragment = 0;
            }
            Assert.Equal(_nextFragment, frame.Fragment);
            _request.AddRange(frame.Payload.ToArray());
            _nextFragment++;
            if (!frame.Last)
            {
                if ((frame.Fragment & 1) == 1)
                {
                    Enqueue(FrameReport(FlintHidWire.Kind.Ack, true, frame.Command, frame.Transaction, frame.Fragment, ReadOnlyMemory<byte>.Empty));
                }
                return;
            }
            _assembling = false;
            Assert.NotNull(Owner);
            Owner.Dispatch(this, frame.Command, frame.Transaction, _request.ToArray());
        }

        public int Read(Span<byte> buffer)
        {
            if (_rx.Count == 0) throw new IOException("No scripted FHID v2 response.");
            byte[] report = _rx.Dequeue();
            report.CopyTo(buffer);
            return report.Length;
        }

        public void Dispose() { }
    }

    private static byte[] FrameReport(
        FlintHidWire.Kind kind,
        bool last,
        FlintHidWire.Command command,
        ushort transaction,
        ushort fragment,
        ReadOnlyMemory<byte> payload)
    {
        byte[] normalized = new byte[FlintHidWire.ReportSize];
        FlintHidWire.Encode(normalized, new FlintHidWire.Frame(kind, last, command, transaction, fragment, payload));
        return new byte[] { 0 }.Concat(normalized).ToArray();
    }

    private static IEnumerable<byte[]> ResponseReports(
        FlintHidWire.Command command,
        ushort transaction,
        FlintHidWire.Status status,
        byte[] body)
    {
        byte[] logical = new byte[1 + body.Length];
        logical[0] = (byte)status;
        body.CopyTo(logical, 1);
        for (int offset = 0, fragment = 0; offset < logical.Length; fragment++)
        {
            int take = Math.Min(FlintHidWire.PayloadSize, logical.Length - offset);
            yield return FrameReport(
                FlintHidWire.Kind.Response,
                offset + take == logical.Length,
                command,
                transaction,
                (ushort)fragment,
                logical.AsMemory(offset, take));
            offset += take;
        }
    }

    [Fact]
    public async Task Upload_UsesRunningCrcAcrossChunks_AndVerifiesClose()
    {
        var transport = new FakeV2Transport();
        var client = new FlintHidClient(transport);
        byte[] data = Enumerable.Range(0, 3000).Select(i => (byte)(i * 31 + 7)).ToArray();
        using var source = new MemoryStream(data, writable: false);
        uint written = await client.UseAsync(transport.Descriptor, s =>
            FlintHidClient.Upload(s, FlintHidResource.SystemImage, 0, ReadOnlySpan<byte>.Empty,
                source, (uint)data.Length, boot: false, null, CancellationToken.None),
            CancellationToken.None);

        Assert.Equal((uint)data.Length, written);
        Assert.Equal(2, transport.Stream.StreamWriteCalls);
        Assert.Equal([1], transport.Stream.CloseCalls);
        uint expected = ChecksumUtils.ComputeCrc32(data.AsSpan(0, 2048));
        expected = ChecksumUtils.ComputeCrc32(data.AsSpan(2048), expected);
        Assert.Equal(expected, transport.Stream.RunningCrc);
        Assert.Equal(ChecksumUtils.ComputeCrc32(data), transport.Stream.RunningCrc);
    }

    [Fact]
    public async Task Upload_EmptyFile_OpensAndClosesWithoutStreamWrite()
    {
        var transport = new FakeV2Transport();
        var client = new FlintHidClient(transport);
        using var source = new MemoryStream(Array.Empty<byte>(), writable: false);

        uint written = await client.UseAsync(transport.Descriptor, s =>
            FlintHidClient.Upload(s, FlintHidResource.File, 0, ReadOnlySpan<byte>.Empty,
                source, 0, boot: false, null, CancellationToken.None),
            CancellationToken.None);

        Assert.Equal(0u, written);
        Assert.Equal(0u, transport.Stream.OpenSize);
        Assert.Equal(0u, transport.Stream.OpenCrc);
        Assert.Equal(0, transport.Stream.StreamWriteCalls);
        Assert.Equal([1], transport.Stream.CloseCalls);
    }

    [Fact]
    public async Task Upload_DeviceCrcFailureOnSecondChunk_StopsDataWritesAndAborts()
    {
        var transport = new FakeV2Transport { FailSecondWriteWithCrcError = true };
        var client = new FlintHidClient(transport);
        byte[] data = new byte[3000];
        using var source = new MemoryStream(data, writable: false);

        await Assert.ThrowsAsync<IOException>(() => client.UseAsync(transport.Descriptor, s =>
            FlintHidClient.Upload(s, FlintHidResource.SystemImage, 0, ReadOnlySpan<byte>.Empty,
                source, (uint)data.Length, false, null, CancellationToken.None),
            CancellationToken.None));

        Assert.Equal(2, transport.Stream.StreamWriteCalls);
        Assert.Equal([0], transport.Stream.CloseCalls);
    }

    [Fact]
    public async Task Upload_BadOffsetAck_StopsDataWritesAndAborts()
    {
        var transport = new FakeV2Transport { LieAboutSecondWriteOffset = true };
        var client = new FlintHidClient(transport);
        byte[] data = new byte[5000];
        using var source = new MemoryStream(data, writable: false);

        await Assert.ThrowsAsync<InvalidDataException>(() => client.UseAsync(transport.Descriptor, s =>
            FlintHidClient.Upload(s, FlintHidResource.SystemImage, 0, ReadOnlySpan<byte>.Empty,
                source, (uint)data.Length, false, null, CancellationToken.None),
            CancellationToken.None));

        Assert.Equal(2, transport.Stream.StreamWriteCalls);
        Assert.Equal([0], transport.Stream.CloseCalls);
    }

    [Fact]
    public async Task FileList_FollowsPositiveMonotonicCursor()
    {
        var transport = new FakeV2Transport();
        var client = new FlintHidClient(transport);
        var fs = new FlintHidFileSystem(client, transport.Descriptor, "test", 0, 0, isReadOnly: true);

        var entries = await fs.ListAsync("/", CancellationToken.None);

        Assert.Equal(2, entries.Count);
        Assert.Equal("dir", entries[0].Name);
        Assert.True(entries[0].IsDirectory);
        Assert.Equal("a.txt", entries[1].Name);
        Assert.False(entries[1].IsDirectory);
        Assert.Equal(3, entries[1].SizeBytes);
    }

    [Fact]
    public async Task Download_VerifiesRunningCrcAndReportsEccFlagsBeforePublishingBytes()
    {
        var transport = new FakeV2Transport();
        transport.Stream.ReadData = Enumerable.Range(0, 3000).Select(i => (byte)(i * 13 + 5)).ToArray();
        var client = new FlintHidClient(transport);
        using var output = new MemoryStream();
        var ecc = new List<(uint Offset, uint Count)>();

        uint written = await client.UseAsync(transport.Descriptor, s =>
            FlintHidClient.Download(s, FlintHidResource.Nand, 0, 3000, ReadOnlySpan<byte>.Empty,
                output, (offset, count) => ecc.Add((offset, count)), null, CancellationToken.None),
            CancellationToken.None);

        Assert.Equal(3000u, written);
        Assert.Equal(transport.Stream.ReadData, output.ToArray());
        Assert.Equal(ChecksumUtils.ComputeCrc32(transport.Stream.ReadData), transport.Stream.RunningReadCrc);
        Assert.Equal([(0u, 2048u)], ecc);
        Assert.Equal([1], transport.Stream.CloseCalls);
    }

    [Fact]
    public async Task Upload_PreCancelledToken_DoesNotWriteOrOpenDeviceStream()
    {
        var transport = new FakeV2Transport();
        var client = new FlintHidClient(transport);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var source = new MemoryStream(new byte[32], writable: false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.UseAsync(transport.Descriptor, s =>
            FlintHidClient.Upload(s, FlintHidResource.SystemImage, 0, ReadOnlySpan<byte>.Empty,
                source, 32, false, null, cts.Token),
            cts.Token));
        Assert.Equal(0, transport.Stream.StreamWriteCalls);
        Assert.Empty(transport.Stream.CloseCalls);
    }

    [Fact]
    public void Hp39RestoreRange_RejectsProtectedOrFtlOverlapAndBadEcc()
    {
        var geometry = Hp39giiFlashLayout.DefaultGeometry;
        var valid = new FlashBackupManifest(
            1, CalculatorModel.Hp39gii, BackupKind.RawNand, DateTimeOffset.UnixEpoch,
            DeviceConnectionMode.FlintHidBootloader, "x.bin",
            (long)geometry.BlockSizeBytes * 2, new string('0', 64), geometry,
            31, 2, [], "");
        Hp39giiBackend.ValidateHp39RestoreRange(valid, geometry);

        Assert.Throws<InvalidDataException>(() => Hp39giiBackend.ValidateHp39RestoreRange(valid with { StartBlock = 30 }, geometry));
        Assert.Throws<InvalidDataException>(() => Hp39giiBackend.ValidateHp39RestoreRange(valid with { StartBlock = 159 }, geometry));
        Assert.Throws<InvalidDataException>(() => Hp39giiBackend.ValidateHp39RestoreRange(valid with { BadEccPages = [123] }, geometry));
        Assert.Throws<InvalidDataException>(() => Hp39giiBackend.ValidateHp39RestoreRange(valid with { ImageSizeBytes = valid.ImageSizeBytes - 1 }, geometry));
    }

    [Fact]
    public async Task Upload_WithNonZeroBaseOffset_StreamsFromRelativeOffsetZero()
    {
        var transport = new FakeV2Transport("/dev/hidraw-base-offset");
        var client = new FlintHidClient(transport);
        byte[] data = Enumerable.Range(0, 4096).Select(i => (byte)(i & 0xFF)).ToArray();
        uint baseOffset = 31u * 131072u;
        using var source = new MemoryStream(data, writable: false);

        uint written = await client.UseAsync(transport.Descriptor, s =>
            FlintHidClient.Upload(s, FlintHidResource.Nand, baseOffset, ReadOnlySpan<byte>.Empty,
                source, (uint)data.Length, boot: false, null, CancellationToken.None),
            CancellationToken.None);

        Assert.Equal((uint)data.Length, written);
        Assert.Equal(baseOffset, transport.Stream.OpenBase);
        Assert.Equal((uint)data.Length, transport.Stream.NextOffset);
        Assert.Equal([1], transport.Stream.CloseCalls);
    }

    [Fact]
    public async Task UseAsync_AdvancesTransactionIdAcrossSessions()
    {
        var transport = new FakeV2Transport("/dev/hidraw-xid-monotonic");
        var client = new FlintHidClient(transport);

        _ = await client.UseAsync(transport.Descriptor, s => FlintHidClient.ReadHello(s, CancellationToken.None), CancellationToken.None);
        _ = await client.UseAsync(transport.Descriptor, s => FlintHidClient.ReadHello(s, CancellationToken.None), CancellationToken.None);

        Assert.Equal(2, transport.Stream.SeenTransactions.Count);
        Assert.NotEqual(transport.Stream.SeenTransactions[0], transport.Stream.SeenTransactions[1]);
        Assert.All(transport.Stream.SeenTransactions, xid => Assert.NotEqual((ushort)0, xid));
    }

    [Fact]
    public async Task TryHelloAsync_EvictsCacheOnFailure_AndReusesCacheOnlyWhenBusy()
    {
        string path = "/dev/hidraw-hello-cache-" + Guid.NewGuid().ToString("N");
        var transport = new FakeV2Transport(path) { HelloStage = FlintStage.Os };
        var client = new FlintHidClient(transport);

        var first = await client.TryHelloAsync(transport.Descriptor, CancellationToken.None);
        Assert.NotNull(first);
        Assert.Equal(FlintStage.Os, first.Value.Stage);

        // Hold the path lock to simulate an in-flight transfer: TryHelloAsync should return cached Hello without touching the stream.
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var holder = client.UseAsync(transport.Descriptor, _ =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            return true;
        }, CancellationToken.None);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

        var whileBusy = await client.TryHelloAsync(transport.Descriptor, CancellationToken.None);
        Assert.NotNull(whileBusy);
        Assert.Equal(FlintStage.Os, whileBusy.Value.Stage);

        release.Set();
        await holder;

        // Once idle, a real Hello failure must return null and evict the stale cache entry.
        transport.FailHello = true;
        var afterFail = await client.TryHelloAsync(transport.Descriptor, CancellationToken.None);
        Assert.Null(afterFail);
        Assert.Null(FlintHidClient.CachedHello(path));
    }

    [Fact]
    public async Task FileSystem_RejectsCombinedPathOver255Bytes_OnUploadAndRename()
    {
        var transport = new FakeV2Transport("/dev/hidraw-path-limit");
        var client = new FlintHidClient(transport);
        var fs = new FlintHidFileSystem(client, transport.Descriptor, "test", 0, 0, isReadOnly: false);

        string longDir = "/" + new string('a', 200);
        string longName = new string('b', 80) + ".txt";
        await Assert.ThrowsAsync<ArgumentException>(() => fs.RenameAsync(longDir + "/x", longName));

        string tempDir = Path.Combine(Path.GetTempPath(), "fhid-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string localFile = Path.Combine(tempDir, longName);
        try
        {
            await File.WriteAllBytesAsync(localFile, [1, 2, 3]);
            await Assert.ThrowsAsync<ArgumentException>(() => fs.UploadAsync(localFile, longDir));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void MapCaps_DistinguishesReadOnlyAndReadWriteFileCapabilities()
    {
        var ro = FlintHidClient.MapCaps(new FlintHidHello(FlintModelId.Hp39gii, FlintStage.Bootloader, FlintHidCaps.FileRead));
        Assert.True(ro.HasFlag(DeviceCapabilities.ManageFiles));
        Assert.False(ro.HasFlag(DeviceCapabilities.WriteFiles));

        var rw = FlintHidClient.MapCaps(new FlintHidHello(FlintModelId.Hp39gii, FlintStage.Os, FlintHidCaps.FileRead | FlintHidCaps.FileWrite));
        Assert.True(rw.HasFlag(DeviceCapabilities.ManageFiles));
        Assert.True(rw.HasFlag(DeviceCapabilities.WriteFiles));
    }
}
