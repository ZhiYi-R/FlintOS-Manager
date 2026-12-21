using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Core.Services;
using FlintOS.Manager.Devices.HpPrime;
using FlintOS.Manager.Devices.Transport;
using Xunit;

namespace FlintOS.Manager.Tests;

public sealed class PrimeProtocolTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "flintos-prime-proto-" + Guid.NewGuid().ToString("N"));

    public PrimeProtocolTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    internal static byte[] BuildRom(uint loadAddr, int totalSize, uint entryOffset = 0x20, uint arch = PrimePreamble.IdentArch, uint cpu = PrimePreamble.IdentCpu)
    {
        byte[] data = new byte[totalSize];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), loadAddr + entryOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), (uint)totalSize);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12, 4), loadAddr);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16, 4), (uint)totalSize);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20, 4), arch);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24, 4), cpu);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(28, 4), 0);
        for (int i = 32; i < data.Length; i++) data[i] = (byte)(i * 31 + 7);
        return data;
    }

    [Fact]
    public void PrimePreamble_ValidatesStage2AndStage3Rules()
    {
        byte[] stage2 = BuildRom(PrimePreamble.Stage2Base, 65536);
        var p2 = PrimePreamble.ParseAndValidate(stage2, allowStage2: true, requireStage3: false);
        Assert.Equal(PrimePreamble.Stage2Base + 0x20, p2.Entry);
        Assert.Throws<InvalidDataException>(() => PrimePreamble.ParseAndValidate(stage2, allowStage2: false));

        byte[] padded = PrimePreamble.PadTo1MiB(stage2);
        Assert.Equal(PrimePreamble.Slot1MiB, padded.Length);
        Assert.Equal(0xFF, padded[^1]);
        Assert.Throws<InvalidOperationException>(() => PrimePreamble.PadTo1MiB(new byte[PrimePreamble.Slot1MiB + 1]));

        byte[] stage3 = BuildRom(PrimePreamble.DramBase, 128 * 1024);
        var p3 = PrimePreamble.ParseAndValidate(stage3, allowStage2: false, requireStage3: true);
        Assert.Equal(PrimePreamble.DramBase, p3.LoadAddr);

        byte[] badArch = BuildRom(PrimePreamble.DramBase, 4096, arch: 0x12345678);
        Assert.Throws<InvalidDataException>(() => PrimePreamble.ParseAndValidate(badArch));

        byte[] overlap = BuildRom(PrimePreamble.DramBase, 4096);
        BinaryPrimitives.WriteUInt32LittleEndian(overlap.AsSpan(12, 4), PrimePreamble.Stage2Base - 2048);
        Assert.Throws<InvalidDataException>(() => PrimePreamble.ParseAndValidate(overlap, requireStage3: true));
    }

    [Fact]
    public void BxcBoot0Client_BlocksForbiddenOpcodesAndOutOfSlotWrites()
    {
        var fake = new FakeBotStream();
        var cli = new PrimeBxcBoot0Client(fake);

        Assert.Throws<InvalidOperationException>(() => cli.VendorSendRecv(PrimeBxcBoot0Client.ForbiddenOpcode1, 0));
        Assert.Throws<InvalidOperationException>(() => cli.VendorSendRecv(PrimeBxcBoot0Client.ForbiddenOpcode2, 0));
        Assert.Throws<InvalidOperationException>(() => cli.VendorSendOnly(PrimeBxcBoot0Client.ForbiddenOpcode1, 0));
        Assert.Throws<InvalidOperationException>(() => cli.VendorSendOnly(PrimeBxcBoot0Client.ForbiddenOpcode2, 0));

        // Exactly at 1 MiB boundary must be refused.
        Assert.Throws<InvalidOperationException>(() => cli.WriteSectors(PrimePreamble.Slot1MiB / 512, new byte[512]));
        Assert.Throws<InvalidOperationException>(() => cli.WriteSectors(PrimePreamble.Slot1MiB / 512 - 1, new byte[1024]));
        Assert.Throws<ArgumentException>(() => cli.WriteSectors(0, new byte[513]));
    }

    [Fact]
    public void BxcBoot0Client_ProbeAndFlash1MiBSlot()
    {
        var fake = new FakeBotStream();
        var cli = new PrimeBxcBoot0Client(fake);

        var probe = cli.Probe();
        Assert.Equal("HP", probe.Vendor);
        Assert.Equal("PrimeRec", probe.Product);
        Assert.Equal(256.0, probe.SizeMiB);
        Assert.Equal(0x8000BEC5U, probe.QueryChannelCmd);

        byte[] loader = BuildRom(PrimePreamble.Stage2Base, 64 * 1024);
        var reports = new List<int>();
        cli.Flash1MiBSlot(loader, reboot: true, progress: new SyncProgress<Core.Models.FlashOperationProgress>(p => reports.Add((int)p.Percentage)));

        Assert.Equal(PrimePreamble.Slot1MiB, fake.WrittenBytes.Length);
        Assert.Equal(loader.AsSpan(0, 64 * 1024).ToArray(), fake.WrittenBytes[..(64 * 1024)]);
        Assert.Equal(0xFF, fake.WrittenBytes[^1]);
        Assert.True(fake.SyncCount >= 1);
        Assert.True(fake.RebootSent);
        Assert.Contains(100, reports);
    }

    [Fact]
    public void LoadStockPrimeOsRom_VerifiesMd5AndRejectsTampering()
    {
        byte[] stockRom = BuildRom(PrimePreamble.DramBase, 4096);
        string md5 = ChecksumUtils.ComputeMd5Hex(stockRom);
        string zipPath = Path.Combine(_tempDir, "stock.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteEntry(zip, "PRIME_OS.ROM", stockRom);
            WriteEntry(zip, "Prime_FW.md5", Encoding.UTF8.GetBytes($"{md5} *PRIME_OS.ROM\r\n"));
        }

        var (loaded, _, note) = PrimeBxcBoot0Client.LoadStockPrimeOsRom(zipPath);
        Assert.Equal(stockRom, loaded);
        Assert.Contains("verified", note, StringComparison.OrdinalIgnoreCase);

        string badZip = Path.Combine(_tempDir, "bad.zip");
        using (var zip = ZipFile.Open(badZip, ZipArchiveMode.Create))
        {
            WriteEntry(zip, "PRIME_OS.ROM", stockRom);
            WriteEntry(zip, "Prime_FW.md5", Encoding.UTF8.GetBytes("00000000000000000000000000000000 *PRIME_OS.ROM\r\n"));
        }
        Assert.Throws<InvalidDataException>(() => PrimeBxcBoot0Client.LoadStockPrimeOsRom(badZip));
    }

    [Fact]
    public async Task Fls2Client_PingInfoRamBootDumpAndCrcMismatch()
    {
        byte[] stage3 = BuildRom(PrimePreamble.DramBase, 32 * 1024);
        byte[] nand = new byte[256 * 1024];
        for (int i = 0; i < nand.Length; i++) nand[i] = (byte)(i * 17 + 3);

        var fake = new FakeFls2Stream(nand);
        var cli = new PrimeFls2Client(fake);

        var (ver, flags) = cli.Ping();
        Assert.Equal(0x00010002U, ver);
        Assert.NotEqual(0U, flags);

        var info = cli.GetInfo();
        Assert.Equal(400U, info.ArmMhz);
        Assert.Equal(133U, info.HclkMhz);
        Assert.Equal(66U, info.PclkMhz);
        Assert.True(info.IsHighSpeed);
        Assert.True(info.IsNandOk);
        Assert.True(info.IsFatMounted);
        Assert.Equal((uint)nand.Length, info.NandVirtBytes);

        // RAM boot happy path
        cli.RamBootOs(stage3);
        Assert.True(fake.Booted);
        Assert.Equal(PrimePreamble.DramBase + 0x20, fake.BootEntry);
        Assert.Equal(stage3, fake.LoadedRam);

        // Multi-chunk dump happy path
        using var dumpMs = new MemoryStream();
        long dumped = await cli.DumpVirtualNandAsync(dumpMs, 0, nand.Length);
        Assert.Equal(nand.Length, dumped);
        Assert.Equal(nand, dumpMs.ToArray());

        // CRC mismatch detection
        fake.CorruptNextNandChunk = true;
        Assert.Throws<InvalidDataException>(() => cli.ReadVirtualNandChunk(0, 4096));

        cli.Reboot();
        Assert.True(fake.Rebooted);
        cli.PowerOff();
        Assert.True(fake.PoweredOff);
    }

    [Fact]
    public void Fls2Client_FlashOsFormatSelfTestAndRebootBl()
    {
        byte[] stage3 = BuildRom(PrimePreamble.DramBase, 32 * 1024);
        uint expectedCrc = ChecksumUtils.ComputeCrc32(stage3);
        byte[] nand = new byte[256 * 1024];

        var fake = new FakeFls2Stream(nand);
        var cli = new PrimeFls2Client(fake);

        // Flash OS happy path
        var pcts = new List<int>();
        uint rbCrc = cli.FlashOsToNand(stage3, bootAfterFlash: true,
            progress: new SyncProgress<FlashOperationProgress>(p => pcts.Add((int)p.Percentage)));
        Assert.Equal(expectedCrc, rbCrc);
        Assert.Equal(stage3, fake.FlashedBytes);
        Assert.True(fake.Booted);
        Assert.Contains(100, pcts);

        // Flash OS readback CRC mismatch
        fake.CorruptNextFlashOsCrc = true;
        Assert.Throws<InvalidDataException>(() => cli.FlashOsToNand(stage3, bootAfterFlash: false));

        // Format FAT16 checks FMT1 magic and returns sector count
        uint sectors = cli.FormatFat();
        Assert.Equal(513008U, sectors);
        Assert.True(fake.FormattedWithMagic);

        // NAND self-test PASS and FAIL
        var passDiag = cli.RunNandSelfTest();
        Assert.True(passDiag.Passed);
        Assert.Equal(2U, passDiag.LockMode);
        Assert.Equal(0x00FFFFE0U, passDiag.NfEblk);
        Assert.Equal(0xE0U, passDiag.NandStatus);

        fake.FailNextSelfTest = true;
        var failDiag = cli.RunNandSelfTest();
        Assert.False(failDiag.Passed);
        Assert.Equal(0x20U, failDiag.Step);

        // Reboot to BL normal + immediate disconnect tolerance
        cli.RebootToBootloader();
        Assert.True(fake.RebootedToBootloader);
        fake.DisconnectOnReset = true;
        cli.RebootToBootloader();
    }

    [Fact]
    public async Task HpPrimeRevCBackend_Stage3DiscoveryProbeAndTransition()
    {
        byte[] stage3 = BuildRom(PrimePreamble.DramBase, 32 * 1024);
        string romPath = Path.Combine(_tempDir, "FLINTOS.ROM");
        await File.WriteAllBytesAsync(romPath, stage3);

        var transport = new FakeStageTransitionTransport(stage3);
        var backend = new HpPrimeRevCBackend(new EmptyHidTransport(), transport, new NoOpArchiveService(), new OperationLogService());

        var found = await backend.DiscoverAsync();
        var osDev = Assert.Single(found, d => d.Mode == DeviceConnectionMode.PrimeStage3Os);
        Assert.True(osDev.HasCapability(DeviceCapabilities.RebootBootloader));
        Assert.True(osDev.HasCapability(DeviceCapabilities.FlashPrimeOs));
        Assert.True(osDev.HasCapability(DeviceCapabilities.FormatFat));
        Assert.True(osDev.HasCapability(DeviceCapabilities.NandSelfTest));

        var probe = await backend.ProbeDiagnosticsAsync(osDev);
        Assert.True(probe.Success);
        Assert.Contains("FlintOS", probe.Message);
        Assert.DoesNotContain("Stage-", probe.Message);
        Assert.DoesNotContain("Stage-", probe.Detail!);
        Assert.Contains("RW", probe.Detail);
        Assert.False(transport.InStage2);

        // RebootToBootloader transitions Stage-3 -> Stage-2
        var blRes = await backend.RebootToBootloaderAsync(osDev);
        Assert.True(blRes.Success);
        Assert.True(transport.InStage2);

        var s2Dev = Assert.Single(await backend.DiscoverAsync(), d => d.Mode == DeviceConnectionMode.PrimeStage2Loader);
        var flashSpec = new FirmwarePackageSpec(
            CalculatorModel.HpPrimeRevC,
            Array.Empty<FirmwareImageItem>(),
            BootLoaderToRamFirst: false,
            RebootAfterFlash: false,
            CustomPayloadPath: romPath,
            FlashOsToNand: true);

        // RO Stage-2 refuses FlashOs cleanly
        transport.Flags = 0x1FU;
        var roRes = await backend.FlashFirmwareAsync(s2Dev, flashSpec);
        Assert.False(roRes.Success);
        Assert.Contains("read-only", roRes.Message, StringComparison.OrdinalIgnoreCase);

        // RW Stage-2 flashes and verifies readback CRC32
        transport.Flags = 0x3FU;
        var rwRes = await backend.FlashFirmwareAsync(s2Dev, flashSpec);
        Assert.True(rwRes.Success);
        Assert.Contains("CRC32", rwRes.Message);
    }

    private static void WriteEntry(ZipArchive zip, string name, byte[] data)
    {
        var e = zip.CreateEntry(name);
        using var s = e.Open();
        s.Write(data);
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class FakeBotStream : IUsbBulkStream
    {
        private readonly Queue<byte> _inQueue = new();
        private uint _pendingVendorCmd;
        private uint _pendingVendorParam;
        private bool _expectVendorData;
        private int _expectWriteLba = -1;
        private int _expectWriteLen;
        private uint _currentTag;

        public byte[] WrittenBytes { get; } = new byte[PrimePreamble.Slot1MiB];
        public int SyncCount { get; private set; }
        public bool RebootSent { get; private set; }

        public int BulkWrite(byte endpoint, ReadOnlySpan<byte> data, int timeoutMs = 5000)
        {
            Assert.Equal(PrimeBxcBoot0Client.BotEpOut, endpoint);
            if (_expectVendorData)
            {
                _expectVendorData = false;
                _pendingVendorCmd = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
                _pendingVendorParam = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
                if (_pendingVendorCmd == PrimeBxcBoot0Client.CmdRebootRec) RebootSent = true;
                EnqueueCsw(_currentTag, 0);
                return data.Length;
            }
            if (_expectWriteLba >= 0)
            {
                data.CopyTo(WrittenBytes.AsSpan(_expectWriteLba * 512, _expectWriteLen));
                _expectWriteLba = -1;
                EnqueueCsw(_currentTag, 0);
                return data.Length;
            }

            Assert.Equal(31, data.Length);
            Assert.Equal("USBC"u8, data[..4]);
            _currentTag = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
            byte op = data[15];
            switch (op)
            {
                case 0x00:
                    EnqueueCsw(_currentTag, 0);
                    break;
                case 0x12:
                    byte[] inq = new byte[36];
                    Encoding.ASCII.GetBytes("HP      ").CopyTo(inq, 8);
                    Encoding.ASCII.GetBytes("PrimeRec        ").CopyTo(inq, 16);
                    Encoding.ASCII.GetBytes("1.00").CopyTo(inq, 32);
                    Enqueue(inq);
                    EnqueueCsw(_currentTag, 0);
                    break;
                case 0x25:
                    byte[] cap = new byte[8];
                    BinaryPrimitives.WriteUInt32BigEndian(cap.AsSpan(0, 4), (uint)(256 * 1024 * 1024 / 512 - 1));
                    BinaryPrimitives.WriteUInt32BigEndian(cap.AsSpan(4, 4), 512);
                    Enqueue(cap);
                    EnqueueCsw(_currentTag, 0);
                    break;
                case 0x88:
                    _expectVendorData = true;
                    break;
                case 0x89:
                    byte[] resp = new byte[264];
                    BinaryPrimitives.WriteUInt32LittleEndian(resp.AsSpan(0, 4), 0x80000000U | _pendingVendorCmd);
                    BinaryPrimitives.WriteUInt32LittleEndian(resp.AsSpan(4, 4), 0x80000000U | _pendingVendorParam);
                    Enqueue(resp);
                    EnqueueCsw(_currentTag, 0);
                    break;
                case 0x2A:
                    _expectWriteLba = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(17, 4));
                    _expectWriteLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(22, 2)) * 512;
                    break;
                case 0x35:
                    SyncCount++;
                    EnqueueCsw(_currentTag, 0);
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected SCSI op 0x{op:X2}");
            }
            return data.Length;
        }

        public int BulkRead(byte endpoint, Span<byte> buffer, int timeoutMs = 5000)
        {
            Assert.Equal(PrimeBxcBoot0Client.BotEpIn, endpoint);
            int n = Math.Min(buffer.Length, _inQueue.Count);
            for (int i = 0; i < n; i++) buffer[i] = _inQueue.Dequeue();
            return n;
        }

        public void BulkReadExact(byte endpoint, Span<byte> buffer, int timeoutMs = 5000)
        {
            int n = BulkRead(endpoint, buffer, timeoutMs);
            Assert.Equal(buffer.Length, n);
        }

        public void Dispose() { }

        private void Enqueue(ReadOnlySpan<byte> data)
        {
            foreach (byte b in data) _inQueue.Enqueue(b);
        }

        private void EnqueueCsw(uint tag, byte status)
        {
            Span<byte> csw = stackalloc byte[13];
            "USBS"u8.CopyTo(csw[..4]);
            BinaryPrimitives.WriteUInt32LittleEndian(csw.Slice(4, 4), tag);
            BinaryPrimitives.WriteUInt32LittleEndian(csw.Slice(8, 4), 0);
            csw[12] = status;
            Enqueue(csw);
        }
    }

    internal sealed class FakeFls2Stream(byte[] nand) : IUsbBulkStream
    {
        private readonly Queue<byte> _inQueue = new();
        private int _ramRemaining;
        private readonly MemoryStream _ramBuf = new();

        public uint Flags { get; set; } = 0x3FU;
        public bool Booted { get; private set; }
        public uint BootEntry { get; private set; }
        public byte[] LoadedRam => _ramBuf.ToArray();
        public byte[] FlashedBytes { get; private set; } = Array.Empty<byte>();
        public bool CorruptNextNandChunk { get; set; }
        public bool CorruptNextFlashOsCrc { get; set; }
        public bool FailNextSelfTest { get; set; }
        public bool DisconnectOnReset { get; set; }
        public bool FormattedWithMagic { get; private set; }
        public bool Rebooted { get; private set; }
        public bool PoweredOff { get; private set; }
        public bool RebootedToBootloader { get; private set; }
        public Action? OnRebootToBootloader { get; set; }

        public int BulkWrite(byte endpoint, ReadOnlySpan<byte> data, int timeoutMs = 5000)
        {
            Assert.Equal(PrimeFls2Client.EpOut, endpoint);
            if (_ramRemaining > 0)
            {
                _ramBuf.Write(data);
                _ramRemaining -= data.Length;
                if (_ramRemaining == 0)
                {
                    byte[] loaded = _ramBuf.ToArray();
                    EnqueueResp(0, ChecksumUtils.ComputeCrc32(loaded), (uint)loaded.Length);
                }
                return data.Length;
            }

            Assert.Equal(16, data.Length);
            Assert.Equal(PrimeFls2Client.Magic, BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4)));
            uint cmd = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
            uint arg0 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
            uint arg1 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));

            switch (cmd)
            {
                case PrimeFls2Client.CmdPing:
                    EnqueueResp(0, 0x00010002U, Flags);
                    break;
                case PrimeFls2Client.CmdInfo:
                    EnqueueResp(0, 64, 0);
                    byte[] info = new byte[64];
                    BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(0, 4), 0x00010002U);
                    BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(4, 4), PrimePreamble.DramBase);
                    BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(8, 4), PrimePreamble.Stage2Base);
                    BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(12, 4), PrimePreamble.Stage2Base);
                    BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(16, 4), 400_000_000U);
                    BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(20, 4), 133_000_000U);
                    BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(24, 4), 66_000_000U);
                    BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(28, 4), (uint)nand.Length);
                    BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(32, 4), (uint)(nand.Length / 512));
                    BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(36, 4), 4100U);
                    BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(40, 4), Flags);
                    Enqueue(info);
                    break;
                case PrimeFls2Client.CmdRamLoad:
                    _ramBuf.SetLength(0);
                    _ramRemaining = (int)arg1;
                    EnqueueResp(0, arg0, arg1);
                    break;
                case PrimeFls2Client.CmdBoot:
                    Booted = true;
                    BootEntry = arg0;
                    EnqueueResp(0, arg0, arg1);
                    break;
                case PrimeFls2Client.CmdNandReadVirt:
                    byte[] chunk = nand.AsSpan((int)arg0, (int)arg1).ToArray();
                    uint crc = ChecksumUtils.ComputeCrc32(chunk);
                    if (CorruptNextNandChunk)
                    {
                        CorruptNextNandChunk = false;
                        chunk[0] ^= 0xFF;
                    }
                    EnqueueResp(0, crc, (uint)chunk.Length);
                    Enqueue(chunk);
                    break;
                case PrimeFls2Client.CmdFlashOs:
                    FlashedBytes = _ramBuf.ToArray();
                    uint flashCrc = ChecksumUtils.ComputeCrc32(FlashedBytes);
                    if (CorruptNextFlashOsCrc)
                    {
                        CorruptNextFlashOsCrc = false;
                        flashCrc ^= 0x12345678U;
                    }
                    EnqueueResp(0, flashCrc, (uint)FlashedBytes.Length);
                    break;
                case PrimeFls2Client.CmdFormatFat:
                    if (arg0 != PrimeFls2Client.FormatFatMagic)
                    {
                        EnqueueResp(1, arg0, 0);
                        break;
                    }
                    FormattedWithMagic = true;
                    EnqueueResp(0, 0, 513008U);
                    break;
                case PrimeFls2Client.CmdNandSelfTest:
                {
                    uint step = FailNextSelfTest ? 0x20U : 0U;
                    FailNextSelfTest = false;
                    EnqueueResp(step == 0 ? 0U : 5U, 48U, step);
                    byte[] diag = new byte[48];
                    BinaryPrimitives.WriteUInt32LittleEndian(diag.AsSpan(0, 4), step);
                    BinaryPrimitives.WriteUInt32LittleEndian(diag.AsSpan(4, 4), 2U);
                    BinaryPrimitives.WriteUInt32LittleEndian(diag.AsSpan(8, 4), 0x0080001DU);
                    BinaryPrimitives.WriteUInt32LittleEndian(diag.AsSpan(12, 4), 0x80U);
                    BinaryPrimitives.WriteUInt32LittleEndian(diag.AsSpan(16, 4), 0x00FFFFE0U);
                    BinaryPrimitives.WriteUInt32LittleEndian(diag.AsSpan(20, 4), 0x00010047U);
                    BinaryPrimitives.WriteUInt32LittleEndian(diag.AsSpan(24, 4), 0x0U);
                    BinaryPrimitives.WriteUInt32LittleEndian(diag.AsSpan(28, 4), 0xE0U);
                    BinaryPrimitives.WriteUInt32LittleEndian(diag.AsSpan(32, 4), 0x0U);
                    BinaryPrimitives.WriteUInt32LittleEndian(diag.AsSpan(36, 4), 0x81007770U);
                    BinaryPrimitives.WriteUInt32LittleEndian(diag.AsSpan(40, 4), 0x00000047U);
                    BinaryPrimitives.WriteUInt32LittleEndian(diag.AsSpan(44, 4), 0x81007770U);
                    Enqueue(diag);
                    break;
                }
                case PrimeFls2Client.CmdReboot:
                    Rebooted = true;
                    if (!DisconnectOnReset) EnqueueResp(0, 0, 0);
                    break;
                case PrimeFls2Client.CmdPowerOff:
                    PoweredOff = true;
                    if (!DisconnectOnReset) EnqueueResp(0, 0, 0);
                    break;
                case PrimeFls2Client.CmdRebootBootloader:
                    RebootedToBootloader = true;
                    OnRebootToBootloader?.Invoke();
                    if (!DisconnectOnReset) EnqueueResp(0, 0, 0);
                    break;
                default:
                    EnqueueResp(1, cmd, 0);
                    break;
            }
            return data.Length;
        }

        public int BulkRead(byte endpoint, Span<byte> buffer, int timeoutMs = 5000)
        {
            Assert.Equal(PrimeFls2Client.EpIn, endpoint);
            int n = Math.Min(buffer.Length, _inQueue.Count);
            for (int i = 0; i < n; i++) buffer[i] = _inQueue.Dequeue();
            return n;
        }

        public void BulkReadExact(byte endpoint, Span<byte> buffer, int timeoutMs = 5000)
        {
            int n = BulkRead(endpoint, buffer, timeoutMs);
            if (n != buffer.Length) throw new IOException($"Short mock read: {n}/{buffer.Length}");
        }

        public void Dispose() { }

        private void Enqueue(ReadOnlySpan<byte> data)
        {
            foreach (byte b in data) _inQueue.Enqueue(b);
        }

        private void EnqueueResp(uint status, uint v0, uint v1)
        {
            Span<byte> resp = stackalloc byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(resp.Slice(0, 4), PrimeFls2Client.Magic);
            BinaryPrimitives.WriteUInt32LittleEndian(resp.Slice(4, 4), status);
            BinaryPrimitives.WriteUInt32LittleEndian(resp.Slice(8, 4), v0);
            BinaryPrimitives.WriteUInt32LittleEndian(resp.Slice(12, 4), v1);
            Enqueue(resp);
        }
    }

    private sealed class FakeStageTransitionTransport(byte[] nandData) : IUsbBulkTransport
    {
        public bool InStage2 { get; private set; }
        public uint Flags { get; set; } = 0x3FU;

        public IReadOnlyList<UsbBulkDeviceDescriptor> Enumerate(
            ushort? vendorId = null,
            ushort? productId = null,
            (byte Class, byte SubClass, byte Protocol)? interfaceFilter = null)
        {
            if (vendorId != PrimeFls2Client.Stage2Vid || productId != PrimeFls2Client.Stage2Pid) return [];
            var want = InStage2
                ? (PrimeFls2Client.Stage2Class, PrimeFls2Client.Stage2SubClass, PrimeFls2Client.Stage2Proto)
                : (PrimeFls2Client.Stage3Class, PrimeFls2Client.Stage3SubClass, PrimeFls2Client.Stage3Proto);
            if (interfaceFilter is { } f && f != want) return [];
            return
            [
                new UsbBulkDeviceDescriptor(
                    PrimeFls2Client.Stage2Vid,
                    PrimeFls2Client.Stage2Pid,
                    want.Item1,
                    want.Item2,
                    want.Item3,
                    0,
                    InStage2 ? "/dev/bus/usb/001/060" : "/dev/bus/usb/001/059",
                    "/sys/bus/usb/devices/1-1",
                    "FlintOS",
                    "HP Prime Rev.C",
                    "PRIME-TEST"),
            ];
        }

        public IUsbBulkStream Open(UsbBulkDeviceDescriptor device, bool detachKernelDriver = false)
        {
            uint flags = InStage2 ? (Flags & ~(1U << 8)) : (Flags | (1U << 8));
            return new FakeFls2Stream(nandData)
            {
                Flags = flags,
                OnRebootToBootloader = () => InStage2 = true,
            };
        }
    }

    private sealed class EmptyHidTransport : IHidTransport
    {
        public IReadOnlyList<HidDeviceDescriptor> Enumerate(ushort? vendorId = null, ushort? productId = null) => [];
        public IHidStream Open(HidDeviceDescriptor device) => throw new NotSupportedException();
    }

    private sealed class NoOpArchiveService : IBackupArchiveService
    {
        public Task<string> WriteManifestAsync(string imagePath, FlashBackupManifest manifest, CancellationToken ct = default) => Task.FromResult(imagePath + ".json");
        public Task<IReadOnlyList<FlashBackupArchiveEntry>> ScanDirectoryAsync(string directory, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<FlashBackupArchiveEntry>>([]);
        public Task<BackupVerificationResult> VerifyArchiveAsync(FlashBackupArchiveEntry entry, CancellationToken ct = default) => Task.FromResult(new BackupVerificationResult(true, "ok", "", ""));
        public BackupVerificationResult CheckRestoreCompatibility(FlashBackupArchiveEntry entry, CalculatorModel targetModel, FlashGeometry? targetGeometry) => new(true, "ok", null, null);
    }
}
