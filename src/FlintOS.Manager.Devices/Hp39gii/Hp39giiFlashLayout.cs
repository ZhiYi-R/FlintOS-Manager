using FlintOS.Manager.Core.Models;

namespace FlintOS.Manager.Devices.Hp39gii;

public static class Hp39giiFlashLayout
{
    public const ushort BootRomVid = 0x066F;
    public const ushort BootRomPid = 0x3770;
    public const ushort FlintUsbVid = 0xCAFE;
    public const ushort FlintUsbPid = 0x4003;
    public const ushort FlintCompositeHidPid = 0x4007;

    public const uint PageSizeBytes = 2048;
    public const uint PagesPerBlock = 64;
    public const uint BlockSizeBytes = PageSizeBytes * PagesPerBlock; // 131072
    public const uint DefaultBlocks = 1024;                          // 128 MiB
    public const int ChunkBytes = 32768;                             // 16 pages
    public const uint ChunkPages = ChunkBytes / PageSizeBytes;       // 16

    public const uint OsLoaderBlock = 22;
    public const uint OsLoaderPage = OsLoaderBlock * PagesPerBlock; // 1408

    public const uint ConfigBlock = 23;
    public const uint SystemBlock = 31;
    public const uint SystemPage = SystemBlock * PagesPerBlock;     // 1984

    public const uint DataBlock = 160;

    public static readonly FlashGeometry DefaultGeometry = CreateGeometry(DefaultBlocks, PagesPerBlock, PageSizeBytes);

    public static FlashGeometry CreateGeometry(uint blocks, uint pagesPerBlock, uint pageSizeBytes)
    {
        var partitions = new List<FlashPartitionInfo>
        {
            new("NCB / Boot Table", 0, Math.Min(22, blocks), pagesPerBlock, pageSizeBytes, IsProtected: true, "STMP3770 ROM boot control blocks & factory tables"),
            new("OSLoader", 22, blocks > 22 ? 1u : 0u, pagesPerBlock, pageSizeBytes, IsProtected: false, "FlintOS-hp39gii-OSLoader.sb (page 1408)"),
            new("Boot Config", 23, blocks > 23 ? Math.Min(8, blocks - 23) : 0u, pagesPerBlock, pageSizeBytes, IsProtected: false, "Bootloader config & reserved blocks"),
            new("FlintOS System", 31, blocks > 31 ? Math.Min(129, blocks - 31) : 0u, pagesPerBlock, pageSizeBytes, IsProtected: false, "FlintOS-hp39gii.sys (page 1984)"),
            new("FTL User Data", 160, blocks > 160 ? blocks - 160 : 0u, pagesPerBlock, pageSizeBytes, IsProtected: false, "Dhara FTL / FatFs user volume (MSC)"),
        };

        return new FlashGeometry(blocks, pagesPerBlock, pageSizeBytes, partitions);
    }
}
