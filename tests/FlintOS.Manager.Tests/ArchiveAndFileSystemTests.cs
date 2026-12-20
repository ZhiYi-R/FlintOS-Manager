using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Core.Services;
using FlintOS.Manager.Devices.Hp39gii;
using FlintOS.Manager.Devices.Transport;
using Xunit;

namespace FlintOS.Manager.Tests;

public sealed class ArchiveAndFileSystemTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "flintos-mgr-tests-" + Guid.NewGuid().ToString("N"));

    public ArchiveAndFileSystemTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task BackupArchive_RoundTripVerifyAndCompatibility()
    {
        var service = new BackupArchiveService();
        var geom = Hp39giiFlashLayout.CreateGeometry(16, 64, 2048);
        string imgPath = Path.Combine(_tempDir, "test.bin");
        byte[] content = Enumerable.Repeat((byte)0x5A, 2 * 64 * 2048).ToArray();
        await File.WriteAllBytesAsync(imgPath, content);
        string sha = await ChecksumUtils.ComputeFileSha256HexAsync(imgPath);

        var manifest = new FlashBackupManifest(
            FlashBackupManifest.CurrentSchemaVersion,
            CalculatorModel.Hp39gii,
            BackupKind.RawNand,
            DateTimeOffset.UtcNow,
            DeviceConnectionMode.EdbLoader,
            "test.bin",
            content.Length,
            sha,
            geom,
            StartBlock: 2,
            BlockCount: 2,
            BadEccPages: [],
            Notes: "unit test");

        await service.WriteManifestAsync(imgPath, manifest);
        var scanned = await service.ScanDirectoryAsync(_tempDir);
        Assert.Single(scanned);

        Assert.True((await service.VerifyArchiveAsync(scanned[0])).IsValid);
        Assert.True(service.CheckRestoreCompatibility(scanned[0], CalculatorModel.Hp39gii, geom).IsValid);
        Assert.False(service.CheckRestoreCompatibility(scanned[0], CalculatorModel.HpPrimeRevC, geom).IsValid);

        // Corrupt image and verify detection
        content[10] ^= 0xFF;
        await File.WriteAllBytesAsync(imgPath, content);
        Assert.False((await service.VerifyArchiveAsync(scanned[0])).IsValid);
    }

    [Fact]
    public async Task MountedDirectoryFileSystem_CrudAndTraversalGuard()
    {
        string root = Path.Combine(_tempDir, "msc");
        string localSrc = Path.Combine(_tempDir, "upload.txt");
        string localDst = Path.Combine(_tempDir, "download.txt");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(localSrc, "hello flintos");

        await using var fs = new MountedDirectoryFileSystem(root);
        await fs.CreateDirectoryAsync("docs");
        await fs.UploadAsync(localSrc, "docs");
        var list = await fs.ListAsync("docs");
        Assert.Single(list);
        Assert.Equal("upload.txt", list[0].Name);

        await fs.RenameAsync("docs/upload.txt", "renamed.txt");
        await fs.DownloadAsync("docs/renamed.txt", localDst);
        Assert.Equal("hello flintos", await File.ReadAllTextAsync(localDst));

        Assert.Throws<UnauthorizedAccessException>(() => fs.ResolveContainedPath("../escape.txt"));
        Assert.Throws<ArgumentException>(() => fs.RenameAsync("docs/renamed.txt", "../bad.txt").GetAwaiter().GetResult());

        await fs.DeleteAsync("docs", recursive: true);
        Assert.Empty(await fs.ListAsync("/"));
    }

    [Fact]
    public void BlockDeviceHelper_ClassifiesEdbAndUserDataMscBySize()
    {
        var edbDisk = new BlockDeviceInfo(true, "FlintOS ", "Mass Storage", "EOSRECDISK", 131_072, "/dev/sda", null);
        Assert.True(BlockDeviceHelper.IsEdbVirtualDisk(edbDisk));
        Assert.False(BlockDeviceHelper.IsUserDataMscDisk(edbDisk));

        var mscStaleLabel = new BlockDeviceInfo(true, "FlintOS ", "Mass Storage", "EOSRECDISK", 80_091_136, "/dev/sda", null);
        Assert.False(BlockDeviceHelper.IsEdbVirtualDisk(mscStaleLabel));
        Assert.True(BlockDeviceHelper.IsUserDataMscDisk(mscStaleLabel));

        var mscFlintData = new BlockDeviceInfo(true, "FlintOS ", "Mass Storage", "FLINTDATA", 80_091_136, "/dev/sda", null);
        Assert.False(BlockDeviceHelper.IsEdbVirtualDisk(mscFlintData));
        Assert.True(BlockDeviceHelper.IsUserDataMscDisk(mscFlintData));

        var internalDisk = new BlockDeviceInfo(false, "FlintOS ", "Mass Storage", "EOSRECDISK", 131_072, "/dev/nvme0n1", null);
        Assert.False(BlockDeviceHelper.IsEdbVirtualDisk(internalDisk));
        Assert.False(BlockDeviceHelper.IsUserDataMscDisk(internalDisk));

        var otherVendor = new BlockDeviceInfo(true, "SanDisk ", "Ultra", "DATA", 80_091_136, "/dev/sdb", null);
        Assert.False(BlockDeviceHelper.IsEdbVirtualDisk(otherVendor));
        Assert.False(BlockDeviceHelper.IsUserDataMscDisk(otherVendor));
    }

    [Fact]
    public void BlockDeviceHelper_ParseLsblkOutput_HandlesSuperfloppyAndPartitionedMsc()
    {
        const string superfloppy = """
            HOTPLUG="1" VENDOR="FlintOS " MODEL="Mass Storage" LABEL="EOSRECDISK" SIZE="131072" KNAME="/dev/sda" MOUNTPOINTS="" TYPE="disk" PKNAME=""
            """;
        var edbParsed = BlockDeviceHelper.ParseLsblkOutput(superfloppy);
        Assert.Single(edbParsed);
        Assert.Equal("/dev/sda", edbParsed[0].KernelName);
        Assert.True(BlockDeviceHelper.IsEdbVirtualDisk(edbParsed[0]));

        const string partitioned = """
            HOTPLUG="1" VENDOR="FlintOS " MODEL="Mass Storage" LABEL="" SIZE="80091136" KNAME="/dev/sda" MOUNTPOINTS="" TYPE="disk" PKNAME=""
            HOTPLUG="1" VENDOR="" MODEL="" LABEL="" SIZE="79962112" KNAME="/dev/sda1" MOUNTPOINTS="/run/media/user/DISK" TYPE="part" PKNAME="/dev/sda"
            HOTPLUG="0" VENDOR="" MODEL="NVMe" LABEL="" SIZE="1000000000000" KNAME="/dev/nvme0n1" MOUNTPOINTS="" TYPE="disk" PKNAME=""
            HOTPLUG="0" VENDOR="" MODEL="" LABEL="root" SIZE="999000000000" KNAME="/dev/nvme0n1p1" MOUNTPOINTS="/" TYPE="part" PKNAME="/dev/nvme0n1"
            """;
        var mscParsed = BlockDeviceHelper.ParseLsblkOutput(partitioned);
        Assert.Equal(2, mscParsed.Count);
        Assert.Equal("/dev/sda1", mscParsed[0].KernelName);
        Assert.Equal("FlintOS", mscParsed[0].Vendor);
        Assert.Equal("Mass Storage", mscParsed[0].Model);
        Assert.Equal("/run/media/user/DISK", mscParsed[0].MountPoint);
        Assert.True(BlockDeviceHelper.IsUserDataMscDisk(mscParsed[0]));
        Assert.False(BlockDeviceHelper.IsUserDataMscDisk(mscParsed[1]));
    }
}
