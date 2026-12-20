using System.Buffers.Binary;
using System.Diagnostics;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Services;
using FlintOS.Manager.Devices.Transport;

namespace FlintOS.Manager.Devices.HpPrime;

public sealed class PrimeStage2FileSystem : ICalculatorFileSystem
{
    private const int MaxCachedBlocks = 16;
    private readonly IUsbBulkStream _usb;
    private readonly PrimeFls2Client _client;
    private readonly uint _nandVirtBytes;
    private readonly Fat16Geometry _geom;
    private readonly Dictionary<uint, byte[]> _blockCache = new();
    private readonly Queue<uint> _cacheOrder = new();
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private bool _disposed;

    public string RootLabel => "HP Prime FAT16 (RO)";
    public string MountPath => $"fls2://0x{PrimeFls2Client.FatVirtualBase:X8}";
    public long TotalBytes => (long)_geom.ClusterCount * _geom.ClusterBytes;
    public long FreeBytes { get; private set; }
    public bool IsReadOnly => true;

    private PrimeStage2FileSystem(IUsbBulkStream usb, PrimeFls2Client client, uint nandVirtBytes, Fat16Geometry geom, long freeBytes)
    {
        _usb = usb;
        _client = client;
        _nandVirtBytes = nandVirtBytes;
        _geom = geom;
        FreeBytes = freeBytes;
    }

    public static async Task<PrimeStage2FileSystem> OpenAsync(
        IUsbBulkStream usb,
        CancellationToken ct = default)
    {
        var client = new PrimeFls2Client(usb);
        var info = await Task.Run(() => client.GetInfo(), ct).ConfigureAwait(false);
        if (!info.IsNandOk || !info.IsFatMounted || info.NandVirtBytes <= PrimeFls2Client.FatVirtualBase + 512)
        {
            throw new IOException("HP Prime Stage-2 NAND/FAT16 volume is not mounted or unavailable.");
        }

        var tmpCache = new Dictionary<uint, byte[]>();
        byte[] boot = await Task.Run(() =>
        {
            byte[] buf = new byte[512];
            ReadVirtStatic(client, info.NandVirtBytes, tmpCache, PrimeFls2Client.FatVirtualBase, buf);
            return buf;
        }, ct).ConfigureAwait(false);

        var geom = Fat16ImagePatcher.ParseGeometry(boot);
        long freeBytes = await Task.Run(() =>
        {
            byte[] fat1 = new byte[geom.FatSizeBytes];
            ReadVirtStatic(client, info.NandVirtBytes, tmpCache, PrimeFls2Client.FatVirtualBase + (uint)geom.FatStartOffset, fat1);
            return Fat16ImagePatcher.ComputeFreeBytes(fat1, geom);
        }, ct).ConfigureAwait(false);

        var fs = new PrimeStage2FileSystem(usb, client, info.NandVirtBytes, geom, freeBytes);
        foreach (var (k, v) in tmpCache)
        {
            if (fs._blockCache.Count >= MaxCachedBlocks) break;
            fs._blockCache[k] = v;
            fs._cacheOrder.Enqueue(k);
        }
        return fs;
    }

    public async Task<IReadOnlyList<RemoteFileEntry>> ListAsync(string relativePath, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _ioLock.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            return await Task.Run(() =>
            {
                string norm = NormalizePath(relativePath);
                byte[] dirBytes = string.IsNullOrEmpty(norm)
                    ? ReadFatSpan(_geom.RootDirOffset, _geom.RootDirSizeBytes)
                    : ReadDirectoryBytes(ResolveEntry(norm, expectDir: true));

                string prefix = string.IsNullOrEmpty(norm) ? string.Empty : norm + "/";
                return Fat16ImagePatcher.ParseDirectoryEntries(dirBytes)
                    .Select(e => new RemoteFileEntry(
                        Name: e.Name,
                        RelativePath: prefix + e.Name,
                        IsDirectory: e.IsDirectory,
                        SizeBytes: e.IsDirectory ? 0 : e.FileSize,
                        LastModified: e.LastModified))
                    .OrderByDescending(e => e.IsDirectory)
                    .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DownloadAsync(
        string relativePath,
        string localDestinationPath,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string? dir = Path.GetDirectoryName(localDestinationPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Fat16DirEntry entry = await Task.Run(() => ResolveEntry(NormalizePath(relativePath), expectDir: false), ct).ConfigureAwait(false);
            var sw = Stopwatch.StartNew();
            await using var dst = new FileStream(localDestinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

            if (entry.FileSize > 0 && entry.FirstCluster >= 2)
            {
                byte[] fat1 = await Task.Run(() => ReadFatSpan(_geom.FatStartOffset, _geom.FatSizeBytes), ct).ConfigureAwait(false);
                var chain = Fat16ImagePatcher.GetClusterChain(fat1, entry.FirstCluster, _geom.ClusterCount);
                long remaining = entry.FileSize;
                long written = 0;
                foreach (ushort cluster in chain)
                {
                    ct.ThrowIfCancellationRequested();
                    if (remaining <= 0) break;
                    int take = (int)Math.Min(_geom.ClusterBytes, remaining);
                    byte[] data = await Task.Run(() => ReadFatSpan(_geom.ClusterOffset(cluster), take), ct).ConfigureAwait(false);
                    await dst.WriteAsync(data, ct).ConfigureAwait(false);
                    written += take;
                    remaining -= take;

                    double speed = sw.Elapsed.TotalSeconds > 0.05 ? written / sw.Elapsed.TotalSeconds : 0;
                    progress?.Report(new FlashOperationProgress(
                        "Download",
                        written,
                        entry.FileSize,
                        0,
                        0,
                        speed,
                        null,
                        entry.Name));
                }
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public Task UploadAsync(string localSourcePath, string targetDirectoryRelativePath, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default) =>
        throw new NotSupportedException("HP Prime Stage-2 FAT16 volume is read-only.");

    public Task CreateDirectoryAsync(string relativePath, CancellationToken ct = default) =>
        throw new NotSupportedException("HP Prime Stage-2 FAT16 volume is read-only.");

    public Task DeleteAsync(string relativePath, bool recursive, CancellationToken ct = default) =>
        throw new NotSupportedException("HP Prime Stage-2 FAT16 volume is read-only.");

    public Task RenameAsync(string relativePath, string newName, CancellationToken ct = default) =>
        throw new NotSupportedException("HP Prime Stage-2 FAT16 volume is read-only.");

    public Task EjectAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("HP Prime Stage-2 FAT16 volume is read-only.");

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        _usb.Dispose();
        _ioLock.Dispose();
        return ValueTask.CompletedTask;
    }

    private Fat16DirEntry ResolveEntry(string normalizedPath, bool expectDir)
    {
        if (string.IsNullOrEmpty(normalizedPath))
        {
            throw new ArgumentException("Path cannot be empty.", nameof(normalizedPath));
        }

        string[] parts = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        byte[] dirBytes = ReadFatSpan(_geom.RootDirOffset, _geom.RootDirSizeBytes);
        Fat16DirEntry? current = null;

        for (int i = 0; i < parts.Length; i++)
        {
            string segment = parts[i];
            var entries = Fat16ImagePatcher.ParseDirectoryEntries(dirBytes);
            current = entries.FirstOrDefault(e => e.Name.Equals(segment, StringComparison.OrdinalIgnoreCase))
                ?? throw new FileNotFoundException($"FAT16 path not found: {normalizedPath}");

            if (i + 1 < parts.Length)
            {
                if (!current.IsDirectory)
                {
                    throw new IOException($"Path component is not a directory: {segment}");
                }
                dirBytes = ReadDirectoryBytes(current);
            }
        }

        if (current is null)
        {
            throw new FileNotFoundException($"FAT16 path not found: {normalizedPath}");
        }
        if (expectDir && !current.IsDirectory)
        {
            throw new IOException($"Path is not a directory: {normalizedPath}");
        }
        if (!expectDir && current.IsDirectory)
        {
            throw new IOException($"Path is a directory, not a file: {normalizedPath}");
        }
        return current;
    }

    private byte[] ReadDirectoryBytes(Fat16DirEntry dirEntry)
    {
        if (dirEntry.FirstCluster < 2)
        {
            return Array.Empty<byte>();
        }
        byte[] fat1 = ReadFatSpan(_geom.FatStartOffset, _geom.FatSizeBytes);
        var chain = Fat16ImagePatcher.GetClusterChain(fat1, dirEntry.FirstCluster, _geom.ClusterCount);
        using var ms = new MemoryStream(chain.Count * _geom.ClusterBytes);
        foreach (ushort cluster in chain)
        {
            byte[] clusterBytes = ReadFatSpan(_geom.ClusterOffset(cluster), _geom.ClusterBytes);
            ms.Write(clusterBytes);
        }
        return ms.ToArray();
    }

    private byte[] ReadFatSpan(long fatOffset, int length)
    {
        byte[] dst = new byte[length];
        ReadVirt(checked((uint)(PrimeFls2Client.FatVirtualBase + fatOffset)), dst);
        return dst;
    }

    private void ReadVirt(uint vaddr, Span<byte> dst)
    {
        int outOff = 0;
        while (outOff < dst.Length)
        {
            uint curAddr = vaddr + (uint)outOff;
            uint blockBase = (curAddr / PrimeFls2Client.BlockSizeBytes) * PrimeFls2Client.BlockSizeBytes;
            int blockOff = (int)(curAddr - blockBase);
            if (!_blockCache.TryGetValue(blockBase, out byte[]? block))
            {
                if (blockBase >= _nandVirtBytes)
                {
                    throw new IOException($"Virtual NAND read past end at 0x{curAddr:X8}.");
                }
                int len = (int)Math.Min(PrimeFls2Client.BlockSizeBytes, _nandVirtBytes - blockBase);
                block = _client.ReadVirtualNandChunk(blockBase, len);
                if (_blockCache.Count >= MaxCachedBlocks && _cacheOrder.TryDequeue(out uint oldest))
                {
                    _blockCache.Remove(oldest);
                }
                _blockCache[blockBase] = block;
                _cacheOrder.Enqueue(blockBase);
            }

            int take = Math.Min(block.Length - blockOff, dst.Length - outOff);
            if (take <= 0)
            {
                throw new IOException($"Virtual NAND short block read at 0x{curAddr:X8}.");
            }
            block.AsSpan(blockOff, take).CopyTo(dst.Slice(outOff, take));
            outOff += take;
        }
    }

    private static void ReadVirtStatic(PrimeFls2Client client, uint nandVirtBytes, Dictionary<uint, byte[]> cache, uint vaddr, Span<byte> dst)
    {
        int outOff = 0;
        while (outOff < dst.Length)
        {
            uint curAddr = vaddr + (uint)outOff;
            uint blockBase = (curAddr / PrimeFls2Client.BlockSizeBytes) * PrimeFls2Client.BlockSizeBytes;
            int blockOff = (int)(curAddr - blockBase);
            if (!cache.TryGetValue(blockBase, out byte[]? block))
            {
                int len = (int)Math.Min(PrimeFls2Client.BlockSizeBytes, nandVirtBytes - blockBase);
                block = client.ReadVirtualNandChunk(blockBase, len);
                cache[blockBase] = block;
            }
            int take = Math.Min(block.Length - blockOff, dst.Length - outOff);
            block.AsSpan(blockOff, take).CopyTo(dst.Slice(outOff, take));
            outOff += take;
        }
    }

    private static string NormalizePath(string path) =>
        path.Replace('\\', '/').Trim().Trim('/');
}
