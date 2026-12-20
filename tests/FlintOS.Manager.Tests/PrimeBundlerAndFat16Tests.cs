using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Devices.HpPrime;
using Xunit;

namespace FlintOS.Manager.Tests;

public sealed class PrimeBundlerAndFat16Tests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "flintos-prime-fat-" + Guid.NewGuid().ToString("N"));

    public PrimeBundlerAndFat16Tests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    private static byte[] CreateSyntheticPrimeAppDat()
    {
        // 8 KiB header + minimal valid FAT16 volume (> 4085 clusters: 4200 clusters * 1 sector = 4200 data sectors)
        const int bps = 512;
        const int spc = 1;
        const int reserved = 1;
        const int numFats = 2;
        const int rootEntries = 512; // 32 sectors
        const int rootSectors = rootEntries * 32 / bps;
        const int dataClusters = 4200;
        const int spf = 17; // 17 * 512 / 2 = 4352 entries >= 4202
        const int totalSectors = reserved + numFats * spf + rootSectors + dataClusters * spc;

        byte[] app = new byte[Fat16ImagePatcher.PrimeAppHeaderSize + totalSectors * bps];
        Span<byte> fat = app.AsSpan(Fat16ImagePatcher.PrimeAppHeaderSize);

        fat[0] = 0xEB; fat[1] = 0x3C; fat[2] = 0x90;
        Encoding.ASCII.GetBytes("MSDOS5.0").CopyTo(fat.Slice(3, 8));
        BinaryPrimitives.WriteUInt16LittleEndian(fat.Slice(11, 2), bps);
        fat[13] = spc;
        BinaryPrimitives.WriteUInt16LittleEndian(fat.Slice(14, 2), reserved);
        fat[16] = numFats;
        BinaryPrimitives.WriteUInt16LittleEndian(fat.Slice(17, 2), rootEntries);
        BinaryPrimitives.WriteUInt16LittleEndian(fat.Slice(19, 2), totalSectors);
        fat[21] = 0xF8;
        BinaryPrimitives.WriteUInt16LittleEndian(fat.Slice(22, 2), spf);
        Encoding.ASCII.GetBytes("FAT16   ").CopyTo(fat.Slice(54, 8));
        fat[510] = 0x55;
        fat[511] = 0xAA;

        // Reserved cluster entries 0 and 1 in both FAT copies
        for (int f = 0; f < numFats; f++)
        {
            int pos = (reserved + f * spf) * bps;
            BinaryPrimitives.WriteUInt16LittleEndian(fat.Slice(pos, 2), 0xFFF8);
            BinaryPrimitives.WriteUInt16LittleEndian(fat.Slice(pos + 2, 2), 0xFFFF);
        }

        return app;
    }

    [Fact]
    public void Fat16ImagePatcher_InjectsOverwritesMirrorsFatsAndPreservesLength()
    {
        byte[] app = CreateSyntheticPrimeAppDat();
        byte[] flint1 = Enumerable.Range(0, 1200).Select(i => (byte)(i & 0xFF)).ToArray();
        byte[] stock = Enumerable.Range(0, 900).Select(i => (byte)((i * 3) & 0xFF)).ToArray();

        byte[] patched1 = Fat16ImagePatcher.PatchPrimeAppDat(app, new Dictionary<string, byte[]>
        {
            ["FLINTOS.ROM"] = flint1,
            ["STOCK_OS.ROM"] = stock,
        });
        Assert.Equal(app.Length, patched1.Length);

        var fat1Slice = patched1.AsSpan(Fat16ImagePatcher.PrimeAppHeaderSize);
        var geom = Fat16ImagePatcher.ParseGeometry(fat1Slice);
        Assert.Equal(flint1, Fat16ImagePatcher.ReadRootFile(fat1Slice, geom, "FLINTOS.ROM"));
        Assert.Equal(stock, Fat16ImagePatcher.ReadRootFile(fat1Slice, geom, "STOCK_OS.ROM"));
        Assert.True(fat1Slice.Slice(geom.FatStartOffset, geom.FatSizeBytes)
            .SequenceEqual(fat1Slice.Slice(geom.FatStartOffset + geom.FatSizeBytes, geom.FatSizeBytes)));

        // Overwrite with smaller payload and ensure old clusters are freed.
        byte[] flint2 = [0xDE, 0xAD, 0xBE, 0xEF];
        byte[] patched2 = Fat16ImagePatcher.PatchPrimeAppDat(patched1, new Dictionary<string, byte[]>
        {
            ["FLINTOS.ROM"] = flint2,
        });
        var fat2Slice = patched2.AsSpan(Fat16ImagePatcher.PrimeAppHeaderSize);
        Assert.Equal(flint2, Fat16ImagePatcher.ReadRootFile(fat2Slice, geom, "FLINTOS.ROM"));
        Assert.Equal(stock, Fat16ImagePatcher.ReadRootFile(fat2Slice, geom, "STOCK_OS.ROM"));
        long free1 = Fat16ImagePatcher.ComputeFreeBytes(fat1Slice.Slice(geom.FatStartOffset, geom.FatSizeBytes), geom);
        long free2 = Fat16ImagePatcher.ComputeFreeBytes(fat2Slice.Slice(geom.FatStartOffset, geom.FatSizeBytes), geom);
        Assert.True(free2 > free1);
    }

    [Fact]
    public async Task PrimeFirmwareBundler_BuildsFromZipAndDir_WithCrlfMd5AndZip()
    {
        byte[] stockOs = PrimeProtocolTests.BuildRom(PrimePreamble.DramBase, 4096);
        byte[] stage2Loader = PrimeProtocolTests.BuildRom(PrimePreamble.Stage2Base, 8192);
        byte[] stage3Os = PrimeProtocolTests.BuildRom(PrimePreamble.DramBase, 10240);
        byte[] stockApp = CreateSyntheticPrimeAppDat();
        byte[] masterDat = [1, 2, 3, 4, 5, 6];

        string stockDir = Path.Combine(_tempDir, "stock-dir");
        Directory.CreateDirectory(stockDir);
        string md5Template =
            $"{ChecksumUtils.ComputeMd5Hex(stockOs)} *PRIME_OS.ROM\r\n" +
            $"{ChecksumUtils.ComputeMd5Hex(stockApp)} *PRIME_APP.DAT\r\n" +
            $"{ChecksumUtils.ComputeMd5Hex(masterDat)} *PRIME_MASTER.DAT\r\n";

        await File.WriteAllBytesAsync(Path.Combine(stockDir, "PRIME_OS.ROM"), stockOs);
        await File.WriteAllBytesAsync(Path.Combine(stockDir, "PRIME_APP.DAT"), stockApp);
        await File.WriteAllBytesAsync(Path.Combine(stockDir, "PRIME_MASTER.DAT"), masterDat);
        await File.WriteAllTextAsync(Path.Combine(stockDir, "Prime_FW.md5"), md5Template);

        string loaderPath = Path.Combine(_tempDir, "loader.rom");
        string osPath = Path.Combine(_tempDir, "flintos.rom");
        await File.WriteAllBytesAsync(loaderPath, stage2Loader);
        await File.WriteAllBytesAsync(osPath, stage3Os);

        string stockZip = Path.Combine(_tempDir, "stock.zip");
        using (var z = ZipFile.Open(stockZip, ZipArchiveMode.Create))
        {
            foreach (string f in Directory.EnumerateFiles(stockDir))
            {
                var e = z.CreateEntry(Path.GetFileName(f));
                using var es = e.Open();
                es.Write(File.ReadAllBytes(f));
            }
        }

        var bundler = new PrimeFirmwareBundler();
        string outDirZip = Path.Combine(_tempDir, "out-from-zip");
        string outZip = Path.Combine(_tempDir, "bundle.zip");
        var res = await bundler.BuildDualBootBundleAsync(stockZip, loaderPath, osPath, outDirZip, outZip);
        Assert.True(res.Success);
        Assert.True(File.Exists(outZip));
        Assert.Equal(PrimePreamble.Slot1MiB, new FileInfo(Path.Combine(outDirZip, "PRIME_OS.ROM")).Length);

        string outMd5 = await File.ReadAllTextAsync(Path.Combine(outDirZip, "Prime_FW.md5"));
        Assert.Contains("\r\n", outMd5);
        byte[] patchedApp = await File.ReadAllBytesAsync(Path.Combine(outDirZip, "PRIME_APP.DAT"));
        var geom = Fat16ImagePatcher.ParseGeometry(patchedApp.AsSpan(Fat16ImagePatcher.PrimeAppHeaderSize));
        Assert.Equal(stage3Os, Fat16ImagePatcher.ReadRootFile(patchedApp.AsSpan(Fat16ImagePatcher.PrimeAppHeaderSize), geom, "FLINTOS.ROM"));
        Assert.Equal(stockOs, Fat16ImagePatcher.ReadRootFile(patchedApp.AsSpan(Fat16ImagePatcher.PrimeAppHeaderSize), geom, "STOCK_OS.ROM"));

        // Verify zip contents
        using (var bz = ZipFile.OpenRead(outZip))
        {
            var names = bz.Entries.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("PRIME_OS.ROM", names);
            Assert.Contains("PRIME_APP.DAT", names);
            Assert.Contains("PRIME_MASTER.DAT", names);
            Assert.Contains("Prime_FW.md5", names);
        }

        // Tampered unchanged stock file must fail MD5 verification
        await File.WriteAllBytesAsync(Path.Combine(stockDir, "PRIME_MASTER.DAT"), [9, 9, 9, 9, 9, 9]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            bundler.BuildDualBootBundleAsync(stockDir, loaderPath, osPath, Path.Combine(_tempDir, "out-bad")));
    }

    [Fact]
    public async Task PrimeStage2FileSystem_ListsDownloadsAndEnforcesReadOnly()
    {
        byte[] stockApp = CreateSyntheticPrimeAppDat();
        byte[] flint = Enumerable.Range(0, 2048).Select(i => (byte)(i & 0xFF)).ToArray();
        byte[] stockOs = PrimeProtocolTests.BuildRom(PrimePreamble.DramBase, 1024);
        byte[] patched = Fat16ImagePatcher.PatchPrimeAppDat(stockApp, new Dictionary<string, byte[]>
        {
            ["FLINTOS.ROM"] = flint,
            ["STOCK_OS.ROM"] = stockOs,
        });

        byte[] virtualNand = new byte[PrimeFls2Client.FatVirtualBase + (patched.Length - Fat16ImagePatcher.PrimeAppHeaderSize)];
        patched.AsSpan(Fat16ImagePatcher.PrimeAppHeaderSize).CopyTo(virtualNand.AsSpan((int)PrimeFls2Client.FatVirtualBase));

        var fake = new PrimeProtocolTests.FakeFls2Stream(virtualNand);
        await using var fs = await PrimeStage2FileSystem.OpenAsync(fake);
        Assert.True(fs.IsReadOnly);
        Assert.True(fs.TotalBytes > 0);
        Assert.True(fs.FreeBytes > 0);

        var items = await fs.ListAsync("/");
        Assert.Contains(items, x => x.Name == "FLINTOS.ROM" && x.SizeBytes == flint.Length);
        Assert.Contains(items, x => x.Name == "STOCK_OS.ROM" && x.SizeBytes == stockOs.Length);

        string dst = Path.Combine(_tempDir, "dl-flintos.rom");
        await fs.DownloadAsync("FLINTOS.ROM", dst);
        Assert.Equal(flint, await File.ReadAllBytesAsync(dst));

        await Assert.ThrowsAsync<NotSupportedException>(() => fs.UploadAsync(dst, "/"));
        await Assert.ThrowsAsync<NotSupportedException>(() => fs.CreateDirectoryAsync("newdir"));
        await Assert.ThrowsAsync<NotSupportedException>(() => fs.DeleteAsync("FLINTOS.ROM", false));
        await Assert.ThrowsAsync<NotSupportedException>(() => fs.RenameAsync("FLINTOS.ROM", "X.ROM"));
        await Assert.ThrowsAsync<NotSupportedException>(() => fs.EjectAsync());
    }
}
