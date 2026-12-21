using System.Buffers.Binary;
using System.Text;
using FlintOS.Manager.Devices.HpPrime;
using FlintOS.Manager.Devices.Transport;
using Xunit;

namespace FlintOS.Manager.Tests;

public sealed class CrossPlatformTransportTests
{
    [Fact]
    public void WindowsScsiPassThroughStruct_MatchesWin64Abi()
    {
        if (IntPtr.Size != 8) return;
        Assert.Equal(56, WindowsScsiPassThroughTransport.StructSize);
        Assert.Equal(24, WindowsScsiPassThroughTransport.DataBufferOffset);
        Assert.Equal(36, WindowsScsiPassThroughTransport.CdbOffset);
    }

    [Fact]
    public void LibUsbStructs_Match64BitAbi()
    {
        if (IntPtr.Size != 8) return;
        Assert.Equal(18, LibUsbBulkTransport.DeviceDescriptorSize);
        Assert.Equal(40, LibUsbBulkTransport.ConfigDescriptorSize);
        Assert.Equal(16, LibUsbBulkTransport.InterfaceSize);
        Assert.Equal(40, LibUsbBulkTransport.InterfaceDescriptorSize);
    }

    [Fact]
    public void ParseMacOsDiskUtilPlists_HandlesEdbPartitionedAndSuperfloppyVolumes()
    {
        const string listXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>AllDisksAndPartitions</key>
              <array>
                <dict>
                  <key>DeviceIdentifier</key><string>disk4</string>
                  <key>Size</key><integer>524288</integer>
                </dict>
                <dict>
                  <key>DeviceIdentifier</key><string>disk5</string>
                  <key>Partitions</key>
                  <array>
                    <dict>
                      <key>DeviceIdentifier</key><string>disk5s1</string>
                    </dict>
                  </array>
                </dict>
              </array>
            </dict>
            </plist>
            """;

        var ids = BlockDeviceHelper.ParseMacOsDiskUtilListPlist(listXml);
        Assert.Equal(["disk4", "disk5s1"], ids);

        const string edbInfoXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
              <key>DeviceNode</key><string>/dev/disk4</string>
              <key>MediaName</key><string>FlintOS EDB</string>
              <key>VolumeName</key><string>EOSRECDISK</string>
              <key>TotalSize</key><integer>524288</integer>
              <key>Internal</key><false/>
              <key>RemovableMediaOrExternalDevice</key><true/>
            </dict>
            </plist>
            """;

        var edb = BlockDeviceHelper.ParseMacOsDiskUtilInfoPlist(edbInfoXml);
        Assert.NotNull(edb);
        Assert.True(edb!.IsHotplug);
        Assert.Equal("/dev/disk4", edb.KernelName);
        Assert.Null(edb.MountPoint);
        Assert.True(BlockDeviceHelper.IsEdbVirtualDisk(edb));
        Assert.False(BlockDeviceHelper.IsUserDataMscDisk(edb));

        const string mscInfoXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
              <key>DeviceNode</key><string>/dev/disk5s1</string>
              <key>MediaName</key><string>FlintOS Data</string>
              <key>VolumeName</key><string>FLINTDATA</string>
              <key>TotalSize</key><integer>67108864</integer>
              <key>MountPoint</key><string>/Volumes/FLINTDATA</string>
              <key>Internal</key><false/>
              <key>Ejectable</key><true/>
            </dict>
            </plist>
            """;

        var msc = BlockDeviceHelper.ParseMacOsDiskUtilInfoPlist(mscInfoXml);
        Assert.NotNull(msc);
        Assert.Equal("/Volumes/FLINTDATA", msc!.MountPoint);
        Assert.False(BlockDeviceHelper.IsEdbVirtualDisk(msc));
        Assert.True(BlockDeviceHelper.IsUserDataMscDisk(msc));

        const string otherInfoXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
              <key>DeviceNode</key><string>/dev/disk6s1</string>
              <key>MediaName</key><string>USB Flash Drive</string>
              <key>VolumeName</key><string>MYUSB</string>
              <key>TotalSize</key><integer>16000000000</integer>
              <key>Internal</key><false/>
            </dict>
            </plist>
            """;

        var other = BlockDeviceHelper.ParseMacOsDiskUtilInfoPlist(otherInfoXml);
        Assert.NotNull(other);
        Assert.False(BlockDeviceHelper.IsEdbVirtualDisk(other!));
        Assert.False(BlockDeviceHelper.IsUserDataMscDisk(other!));
    }

    [Fact]
    public void VolumeClassifier_HandlesWindowsAndMacStyleDescriptors()
    {
        var winEdb = new BlockDeviceInfo(true, "FlintOS", "EDB Disk", "EOSRECDISK", 512 * 1024, "E:\\", "E:\\");
        var winMscByLabel = new BlockDeviceInfo(true, "", "Mass Storage", "FLINTDATA", 64L * 1024 * 1024, "F:\\", "F:\\");
        var winMscByModel = new BlockDeviceInfo(true, "", "ExistOS MSC", "DATA", 64L * 1024 * 1024, "G:\\", "G:\\");
        var unrelated = new BlockDeviceInfo(true, "SanDisk", "Cruzer", "BACKUP", 64L * 1024 * 1024, "H:\\", "H:\\");

        Assert.True(BlockDeviceHelper.IsEdbVirtualDisk(winEdb));
        Assert.True(BlockDeviceHelper.IsUserDataMscDisk(winMscByLabel));
        Assert.True(BlockDeviceHelper.IsUserDataMscDisk(winMscByModel));
        Assert.False(BlockDeviceHelper.IsEdbVirtualDisk(unrelated));
        Assert.False(BlockDeviceHelper.IsUserDataMscDisk(unrelated));
    }

    [Fact]
    public void PrimeBxcBoot0Client_WorksOverMockScsiTransportAndGuardsSafetyInvariants()
    {
        var scsi = new FakeBxcScsiTransport();
        var client = new PrimeBxcBoot0Client(scsi);

        var probe = client.Probe();
        Assert.Equal("HP", probe.Vendor);
        Assert.Equal("PRIME", probe.Product);
        Assert.Equal("0100", probe.Revision);
        Assert.Equal(512u, probe.BlockSize);
        Assert.Equal(0x80000000u | PrimeBxcBoot0Client.CmdQueryCh, probe.QueryChannelCmd);

        Assert.Throws<InvalidOperationException>(() =>
            client.VendorSendOnly(PrimeBxcBoot0Client.ForbiddenOpcode1, 0));
        Assert.Throws<InvalidOperationException>(() =>
            client.VendorSendOnly(PrimeBxcBoot0Client.ForbiddenOpcode2, 0));

        byte[] sector = new byte[512];
        Assert.Throws<InvalidOperationException>(() =>
            client.WriteSectors(2048, sector)); // 0x00100000 is outside 1 MiB slot
    }

    [Fact]
    public void LibUsbBulkTransport_EnumerateDoesNotThrow()
    {
        var devices = new LibUsbBulkTransport().Enumerate();
        Assert.All(devices, d =>
        {
            Assert.True(d.VendorId != 0 || d.ProductId != 0);
            Assert.StartsWith("libusb:", d.DeviceNodePath, StringComparison.Ordinal);
        });
    }

    private sealed class FakeBxcScsiTransport : IBxcScsiTransport
    {
        private uint _lastCmd;
        private uint _lastParam;

        public (byte Status, byte[] Payload) SendScsi(
            ReadOnlySpan<byte> cdb,
            ReadOnlySpan<byte> dataOut = default,
            int dataInLength = 0,
            int timeoutMs = 5000)
        {
            return cdb[0] switch
            {
                0x00 => (0, Array.Empty<byte>()), // TUR
                0x12 => (0, BuildInquiry()),      // INQUIRY
                0x25 => (0, BuildCapacity()),     // READ CAPACITY(10)
                0x88 => HandleVendorOut(dataOut),
                0x89 => (0, BuildVendorIn()),
                _ => throw new InvalidOperationException($"Unexpected CDB 0x{cdb[0]:X2}"),
            };
        }

        private (byte, byte[]) HandleVendorOut(ReadOnlySpan<byte> data)
        {
            _lastCmd = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
            _lastParam = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
            return (0, Array.Empty<byte>());
        }

        private byte[] BuildVendorIn()
        {
            byte[] resp = new byte[264];
            BinaryPrimitives.WriteUInt32LittleEndian(resp.AsSpan(0, 4), 0x80000000U | _lastCmd);
            BinaryPrimitives.WriteUInt32LittleEndian(resp.AsSpan(4, 4), 0x80000000U | _lastParam);
            return resp;
        }

        private static byte[] BuildInquiry()
        {
            byte[] buf = new byte[36];
            Encoding.ASCII.GetBytes("HP      ").CopyTo(buf, 8);
            Encoding.ASCII.GetBytes("PRIME           ").CopyTo(buf, 16);
            Encoding.ASCII.GetBytes("0100").CopyTo(buf, 32);
            return buf;
        }

        private static byte[] BuildCapacity()
        {
            byte[] buf = new byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 524287);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), 512);
            return buf;
        }

        public void Dispose() { }
    }
}
