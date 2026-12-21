using System.Buffers.Binary;
using System.Text;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Core.Services;
using FlintOS.Manager.Devices.Hp39gii;
using FlintOS.Manager.Devices.HpPrime;
using FlintOS.Manager.Devices.Protocols;
using FlintOS.Manager.Devices.Transport;
using Xunit;

namespace FlintOS.Manager.Tests;

public sealed class FlintHidProtocolTests
{
    private sealed class MockFhidTransport : IHidTransport
    {
        private readonly Func<HidDeviceDescriptor, byte, byte, byte, byte[], IEnumerable<byte[]>> _responder;
        public List<HidDeviceDescriptor> Devices { get; set; } = new();
        public List<(ushort Pid, byte Cmd, byte Seq, byte Flags, byte[] Payload)> SentPackets { get; } = new();

        public MockFhidTransport(Func<HidDeviceDescriptor, byte, byte, byte, byte[], IEnumerable<byte[]>> responder)
        {
            _responder = responder;
        }

        public IReadOnlyList<HidDeviceDescriptor> Enumerate(ushort? vendorId = null, ushort? productId = null) =>
            Devices
                .Where(d => (vendorId is null || d.VendorId == vendorId) && (productId is null || d.ProductId == productId))
                .ToArray();

        public IHidStream Open(HidDeviceDescriptor device) => new MockStream(this, device);

        private sealed class MockStream(MockFhidTransport owner, HidDeviceDescriptor device) : IHidStream
        {
            private readonly Queue<byte[]> _rx = new();
            public int MaxInputReportLength => 65;
            public int MaxOutputReportLength => 65;
            public void SetTimeouts(int readTimeoutMs, int writeTimeoutMs) { }

            public void Write(ReadOnlySpan<byte> data)
            {
                Assert.True(FlintHidProtocol.TryParsePacket(data, out byte cmd, out byte seq, out byte flags, out byte[] payload));
                owner.SentPackets.Add((device.ProductId, cmd, seq, flags, payload));
                foreach (var reply in owner._responder(device, cmd, seq, flags, payload))
                {
                    _rx.Enqueue(reply);
                }
            }

            public int Read(Span<byte> buffer)
            {
                if (_rx.Count == 0)
                {
                    throw new IOException("No mocked FHID response queued.");
                }
                byte[] pkt = _rx.Dequeue();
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

    private sealed class DummyBlockEdbFactory : IBlockEdbTransportFactory
    {
        public Task<IBlockEdbTransport> OpenAsync(string devicePath, string? mountPoint, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class DummyArchiveService : IBackupArchiveService
    {
        public Task<string> WriteManifestAsync(string imagePath, FlashBackupManifest manifest, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<FlashBackupArchiveEntry>> ScanDirectoryAsync(string directory, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<FlashBackupArchiveEntry>>([]);
        public Task<BackupVerificationResult> VerifyArchiveAsync(FlashBackupArchiveEntry entry, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public BackupVerificationResult CheckRestoreCompatibility(FlashBackupArchiveEntry entry, CalculatorModel targetModel, FlashGeometry? targetGeometry) =>
            throw new NotSupportedException();
    }

    private static IEnumerable<byte[]> BuildMessageReplies(FhidCmd cmd, FhidStatus status, ReadOnlySpan<byte> body)
    {
        byte[] all = new byte[1 + body.Length];
        all[0] = (byte)status;
        body.CopyTo(all.AsSpan(1));

        var packets = new List<byte[]>();
        int off = 0;
        byte seq = 0;
        while (off < all.Length)
        {
            int take = Math.Min(FlintHidProtocol.MaxPayload, all.Length - off);
            byte flags = 0;
            if (off == 0) flags |= FlintHidProtocol.FlagFirst;
            if (off + take >= all.Length) flags |= FlintHidProtocol.FlagLast;
            packets.Add(FlintHidProtocol.BuildPacket(
                (byte)((byte)cmd | FlintHidProtocol.RespBit), seq++, flags, all.AsSpan(off, take), 65));
            off += take;
        }
        return packets;
    }

    private static byte[] BuildPingReply(byte seq, FlintModelId model, FlintStage stage, uint caps = 0x400E)
    {
        byte[] resp = new byte[12];
        resp[0] = (byte)FhidStatus.Ok;
        resp[1] = (byte)model;
        resp[2] = (byte)stage;
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(4, 2), 0x0100);
        BinaryPrimitives.WriteUInt32LittleEndian(resp.AsSpan(8, 4), caps);
        return FlintHidProtocol.BuildPacket(
            (byte)((byte)FhidCmd.Ping | FlintHidProtocol.RespBit),
            seq,
            FlintHidProtocol.FlagFirst | FlintHidProtocol.FlagLast,
            resp,
            65);
    }

    private static byte[] BuildSyntheticInfoBody(FlintModelId model, FlintStage stage, string version, string platform)
    {
        byte[] body = new byte[128];
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(0, 2), 0x0100);
        body[2] = (byte)model;
        body[3] = (byte)stage;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4, 4), (1u << 14) | (1u << 11) | (1u << 10) | (1u << 2) | (1u << 1));
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8, 4), 400_000_000);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12, 4), 133_000_000);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(16, 4), 66_000_000);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(20, 4), 4050);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(24, 4), 24 * 1024 * 1024);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(28, 4), 32 * 1024 * 1024);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(32, 4), 12000);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(36, 4), 16384);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(40, 4), 256 * 1024 * 1024);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(44, 4), 3_200_000);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(48, 4), 4_000_000);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(52, 4), 95_000);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(56, 4), 0x30000000);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(60, 4), 0x31C00000);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(64, 4), 0x31C00000);
        Encoding.UTF8.GetBytes(version).CopyTo(body, 72);
        Encoding.UTF8.GetBytes(platform).CopyTo(body, 104);
        return body;
    }

    private static byte[] BuildSyntheticPrimeRom(int totalBytes)
    {
        byte[] img = new byte[totalBytes];
        for (int i = 32; i < totalBytes; i++)
        {
            img[i] = (byte)(i * 31 + 7);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(0, 4), 0x30000020);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(4, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(8, 4), (uint)totalBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(12, 4), 0x30000000);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(16, 4), (uint)totalBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(20, 4), 0x004A3556);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(24, 4), 0x36313432);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(28, 4), 0);
        return img;
    }

    [Fact]
    public void BuildAndParsePacket_RoundTrip_WithAndWithoutReportId()
    {
        byte[] payload = Encoding.UTF8.GetBytes("hello-fhid");
        byte[] withId = FlintHidProtocol.BuildPacket((byte)FhidCmd.Ping, 3, FlintHidProtocol.FlagFirst | FlintHidProtocol.FlagLast, payload, 65);
        byte[] withoutId = FlintHidProtocol.BuildPacket((byte)FhidCmd.Ping, 3, FlintHidProtocol.FlagFirst | FlintHidProtocol.FlagLast, payload, 64);

        Assert.Equal(65, withId.Length);
        Assert.Equal(0x00, withId[0]);
        Assert.Equal(64, withoutId.Length);

        Assert.True(FlintHidProtocol.TryParsePacket(withId, out byte c1, out byte s1, out byte f1, out byte[] p1));
        Assert.True(FlintHidProtocol.TryParsePacket(withoutId, out byte c2, out byte s2, out byte f2, out byte[] p2));
        Assert.Equal(c1, c2);
        Assert.Equal(s1, s2);
        Assert.Equal(f1, f2);
        Assert.Equal(payload, p1);
        Assert.Equal(payload, p2);
    }

    [Fact]
    public async Task GetInfoAsync_ReassemblesThreePackets_AndParsesAll128Bytes()
    {
        byte[] infoBody = BuildSyntheticInfoBody(FlintModelId.HpPrimeRevC, FlintStage.Os, "2026.12.21-fhid", "HP Prime Rev.C");
        var transport = new MockFhidTransport((_, cmd, _, _, _) =>
        {
            Assert.Equal((byte)FhidCmd.GetInfo, cmd);
            var replies = BuildMessageReplies(FhidCmd.GetInfo, FhidStatus.Ok, infoBody).ToList();
            Assert.Equal(3, replies.Count);
            return replies;
        });
        var dev = new HidDeviceDescriptor(0xCAFE, 0x4004, "FlintOS", "Prime", "SN", "/dev/hidraw0", 65, 65);
        var client = new FlintHidProtocol(transport);

        var info = await client.GetInfoAsync(dev);

        Assert.Equal(0x0100, info.ProtocolVersion);
        Assert.Equal(FlintModelId.HpPrimeRevC, info.ModelId);
        Assert.Equal(FlintStage.Os, info.Stage);
        Assert.Equal(400_000_000u, info.CpuHz);
        Assert.Equal(4050u, info.BatteryMv);
        Assert.Equal("2026.12.21-fhid", info.FirmwareVersion);
        Assert.Equal("HP Prime Rev.C", info.PlatformName);
        Assert.True(info.IsUsbHighSpeed);
        Assert.True(info.IsNandWritable);
        Assert.True(info.IsFatMounted);
    }

    [Fact]
    public async Task EvaluateCalcAsync_EncodesFlagsAndDecodesResultAndAlternate()
    {
        byte[]? capturedReq = null;
        var transport = new MockFhidTransport((_, cmd, _, _, payload) =>
        {
            Assert.Equal((byte)FhidCmd.CalcEval, cmd);
            capturedReq = payload;
            byte[] outBytes = Encoding.UTF8.GetBytes("3.14159");
            byte[] altBytes = Encoding.UTF8.GetBytes("pi");
            byte[] body = new byte[12 + outBytes.Length + altBytes.Length];
            body[0] = 0; // calc_status
            body[1] = 1; // is_approx
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(2, 2), (ushort)outBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4, 2), (ushort)altBytes.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8, 4), 42);
            outBytes.CopyTo(body, 12);
            altBytes.CopyTo(body, 12 + outBytes.Length);
            return BuildMessageReplies(FhidCmd.CalcEval, FhidStatus.Ok, body);
        });
        var dev = new HidDeviceDescriptor(0xCAFE, 0x4004, "FlintOS", "Prime", "SN", "/dev/hidraw0", 65, 65);
        var client = new FlintHidProtocol(transport);

        var res = await client.EvaluateCalcAsync(dev, new RemoteCalcRequest("pi", Approximate: true, OverrideDegrees: true, SyncHistory: true));

        Assert.NotNull(capturedReq);
        Assert.Equal((byte)0x0F, capturedReq![0]); // approx | override | deg | sync
        Assert.True(res.Success);
        Assert.True(res.IsApproximate);
        Assert.Equal("3.14159", res.Output);
        Assert.Equal("pi", res.Alternate);
        Assert.Equal(42u, res.ElapsedMs);
    }

    [Fact]
    public async Task StreamOtaAsync_WindowsAndCommits_VerifiesCrc32()
    {
        byte[] image = BuildSyntheticPrimeRom(FlintHidProtocol.OtaDataMax * FlintHidProtocol.OtaWindowPackets + 300);
        uint expectedCrc = ChecksumUtils.ComputeCrc32(image);
        using var rxBuf = new MemoryStream();
        int ackCount = 0;

        var transport = new MockFhidTransport((_, cmd, seq, flags, payload) =>
        {
            switch ((FhidCmd)cmd)
            {
                case FhidCmd.OtaBegin:
                    return BuildMessageReplies(FhidCmd.OtaBegin, FhidStatus.Ok, new byte[8]);
                case FhidCmd.OtaData:
                    uint offset = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(0, 4));
                    Assert.Equal((uint)rxBuf.Length, offset);
                    rxBuf.Write(payload, 4, payload.Length - 4);
                    if ((flags & FlintHidProtocol.FlagLast) != 0)
                    {
                        ackCount++;
                        byte[] ack = new byte[11];
                        BinaryPrimitives.WriteUInt32LittleEndian(ack.AsSpan(3, 4), (uint)rxBuf.Length);
                        BinaryPrimitives.WriteUInt32LittleEndian(ack.AsSpan(7, 4), ChecksumUtils.ComputeCrc32(rxBuf.ToArray()));
                        return BuildMessageReplies(FhidCmd.OtaData, FhidStatus.Ok, ack);
                    }
                    return [];
                case FhidCmd.OtaCommit:
                    byte[] commitBody = new byte[11]; // reserved[3] + value0(4) + value1(4)
                    BinaryPrimitives.WriteUInt32LittleEndian(commitBody.AsSpan(3, 4), expectedCrc);
                    BinaryPrimitives.WriteUInt32LittleEndian(commitBody.AsSpan(7, 4), (uint)image.Length);
                    return BuildMessageReplies(FhidCmd.OtaCommit, FhidStatus.Ok, commitBody);
                default:
                    throw new InvalidOperationException($"Unexpected cmd {cmd}");
            }
        });

        var dev = new HidDeviceDescriptor(0xCAFE, 0x4005, "FlintOS", "Prime BL", "SN", "/dev/hidraw0", 65, 65);
        var client = new FlintHidProtocol(transport);
        var res = await client.StreamOtaAsync(dev, image, flashToNand: true, bootAfterFlash: true);

        Assert.True(res.Success, res.Message);
        Assert.Equal(2, ackCount);
        Assert.Equal(image, rxBuf.ToArray());
        Assert.Contains($"{expectedCrc:X8}", res.Message);
    }

    [Fact]
    public async Task HpPrimeRevCBackend_OtaFlashAsync_AutoRebootsFromStage3ToStage2()
    {
        byte[] image = BuildSyntheticPrimeRom(1024);
        uint expectedCrc = ChecksumUtils.ComputeCrc32(image);
        string tmpFile = Path.Combine(Path.GetTempPath(), $"flintos-ota-test-{Guid.NewGuid():N}.rom");
        await File.WriteAllBytesAsync(tmpFile, image);
        try
        {
            var osHid = new HidDeviceDescriptor(0xCAFE, 0x4004, "FlintOS", "Prime OS", "SN", "/dev/hidraw-os", 65, 65);
            var blHid = new HidDeviceDescriptor(0xCAFE, 0x4005, "FlintOS", "Prime BL", "SN", "/dev/hidraw-bl", 65, 65);
            bool sawRebootBl = false;
            using var rxBuf = new MemoryStream();

            MockFhidTransport? transport = null;
            transport = new MockFhidTransport((dev, cmd, seq, flags, payload) =>
            {
                if (dev.ProductId == 0x4004 && cmd == (byte)FhidCmd.RebootBootloader)
                {
                    sawRebootBl = true;
                    transport!.Devices = [blHid];
                    return BuildMessageReplies(FhidCmd.RebootBootloader, FhidStatus.Ok, new byte[8]);
                }
                if (dev.ProductId == 0x4005)
                {
                    switch ((FhidCmd)cmd)
                    {
                        case FhidCmd.Ping:
                            return [BuildPingReply(seq, FlintModelId.HpPrimeRevC, FlintStage.Bootloader)];
                        case FhidCmd.OtaBegin:
                            return BuildMessageReplies(FhidCmd.OtaBegin, FhidStatus.Ok, new byte[8]);
                        case FhidCmd.OtaData:
                            rxBuf.Write(payload, 4, payload.Length - 4);
                            if ((flags & FlintHidProtocol.FlagLast) != 0)
                            {
                                byte[] ack = new byte[11];
                                BinaryPrimitives.WriteUInt32LittleEndian(ack.AsSpan(3, 4), (uint)rxBuf.Length);
                                BinaryPrimitives.WriteUInt32LittleEndian(ack.AsSpan(7, 4), ChecksumUtils.ComputeCrc32(rxBuf.ToArray()));
                                return BuildMessageReplies(FhidCmd.OtaData, FhidStatus.Ok, ack);
                            }
                            return [];
                        case FhidCmd.OtaCommit:
                            byte[] cb = new byte[11];
                            BinaryPrimitives.WriteUInt32LittleEndian(cb.AsSpan(3, 4), expectedCrc);
                            BinaryPrimitives.WriteUInt32LittleEndian(cb.AsSpan(7, 4), (uint)image.Length);
                            return BuildMessageReplies(FhidCmd.OtaCommit, FhidStatus.Ok, cb);
                    }
                }
                throw new InvalidOperationException($"Unexpected PID=0x{dev.ProductId:X4} cmd=0x{cmd:X2}");
            });
            transport.Devices = [osHid];

            var backend = new HpPrimeRevCBackend(transport, new EmptyBulkTransport(), new DummyArchiveService(), new OperationLogService(), _ => Task.FromResult<IReadOnlyList<BlockDeviceInfo>>([]));
            var discovered = await backend.DiscoverAsync();
            var osDevice = Assert.Single(discovered);
            Assert.Equal(DeviceConnectionMode.FlintHidOs, osDevice.Mode);

            var res = await backend.OtaFlashAsync(osDevice, tmpFile, bootAfterFlash: true);
            Assert.True(sawRebootBl);
            Assert.True(res.Success, res.Message);
            Assert.Equal(image, rxBuf.ToArray());
        }
        finally
        {
            File.Delete(tmpFile);
        }
    }

    [Fact]
    public async Task Hp39giiBackend_DiscoversCompositeHid_AndSupportsInfoAndRemoteCalc()
    {
        var hid39 = new HidDeviceDescriptor(0xCAFE, 0x4007, "FlintOS", "HP 39GII", "SN39", "/dev/hidraw-39", 65, 65);
        byte[] infoBody = BuildSyntheticInfoBody(FlintModelId.Hp39gii, FlintStage.Os, "2026.12.21-39gii", "HP 39GII");
        var transport = new MockFhidTransport((_, cmd, seq, _, _) => (FhidCmd)cmd switch
        {
            FhidCmd.Ping => [BuildPingReply(seq, FlintModelId.Hp39gii, FlintStage.Os)],
            FhidCmd.GetInfo => BuildMessageReplies(FhidCmd.GetInfo, FhidStatus.Ok, infoBody),
            FhidCmd.CalcEval => BuildMessageReplies(FhidCmd.CalcEval, FhidStatus.Ok, BuildCalcResp("2", "", 0, false, 12)),
            _ => throw new InvalidOperationException($"Unexpected cmd {cmd}"),
        })
        {
            Devices = [hid39],
        };

        var backend = new Hp39giiBackend(transport, new DummyBlockEdbFactory(), new DummyArchiveService(), new OperationLogService());
        var found = await backend.DiscoverAsync();
        var dev = Assert.Single(found, d => d.Mode == DeviceConnectionMode.FlintHidOs);
        Assert.True(dev.HasCapability(DeviceCapabilities.FlintInfo | DeviceCapabilities.RemoteCalc));

        var info = await backend.QueryFlintInfoAsync(dev);
        Assert.NotNull(info);
        Assert.Equal("HP 39GII", info!.PlatformName);

        var calc = await backend.EvaluateRemoteCalcAsync(dev, new RemoteCalcRequest("1+1"));
        Assert.True(calc.Success);
        Assert.Equal("2", calc.Output);
        Assert.Equal(12u, calc.ElapsedMs);
    }

    private static byte[] BuildCalcResp(string output, string alt, byte status, bool approx, uint elapsedMs)
    {
        byte[] o = Encoding.UTF8.GetBytes(output);
        byte[] a = Encoding.UTF8.GetBytes(alt);
        byte[] body = new byte[12 + o.Length + a.Length];
        body[0] = status;
        body[1] = approx ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(2, 2), (ushort)o.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4, 2), (ushort)a.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8, 4), elapsedMs);
        o.CopyTo(body, 12);
        a.CopyTo(body, 12 + o.Length);
        return body;
    }
}
