namespace FlintOS.Manager.Core.Models;

public sealed record FlashPartitionInfo(
    string Name,
    uint StartBlock,
    uint BlockCount,
    uint PagesPerBlock,
    uint PageSizeBytes,
    bool IsProtected,
    string Description)
{
    public uint EndBlockInclusive => BlockCount == 0 ? StartBlock : StartBlock + BlockCount - 1;
    public uint StartPage => StartBlock * PagesPerBlock;
    public long SizeBytes => (long)BlockCount * PagesPerBlock * PageSizeBytes;
}

public sealed record FlashGeometry(
    uint Blocks,
    uint PagesPerBlock,
    uint PageSizeBytes,
    IReadOnlyList<FlashPartitionInfo> Partitions)
{
    public uint TotalPages => Blocks * PagesPerBlock;
    public long BlockSizeBytes => (long)PagesPerBlock * PageSizeBytes;
    public long TotalSizeBytes => (long)Blocks * PagesPerBlock * PageSizeBytes;
}
