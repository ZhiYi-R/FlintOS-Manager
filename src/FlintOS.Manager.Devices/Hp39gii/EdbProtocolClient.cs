using System.Diagnostics;
using System.Globalization;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Devices.Transport;

namespace FlintOS.Manager.Devices.Hp39gii;

public sealed record EdbBackupSummary(
    long BytesRead,
    IReadOnlyList<uint> BadEccPages,
    bool UsedFallbackGeometry);

public sealed class EdbProtocolClient
{
    public const int ChunkBytes = Hp39giiFlashLayout.ChunkBytes;
    public const int ChunkPages = (int)Hp39giiFlashLayout.ChunkPages;
    public const int MaxChunkRetries = 3;

    private readonly IBlockEdbTransport _transport;

    public EdbProtocolClient(IBlockEdbTransport transport)
    {
        _transport = transport;
    }

    public async Task<bool> PingAsync(int maxAttempts = 5, CancellationToken ct = default)
    {
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await _transport.WriteCommandAsync("PING\n", ct).ConfigureAwait(false);
                string reply = await _transport.ReadCommandResponseAsync(ct).ConfigureAwait(false);
                if (string.Equals(reply, "PONG\n", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Retry on transient USB block I/O hiccups.
            }

            if (attempt + 1 < maxAttempts)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }

        return false;
    }

    public async Task<(FlashGeometry Geometry, bool SupportsReadCommands)> GetFlashInfoAsync(CancellationToken ct = default)
    {
        await _transport.WriteCommandAsync("FLASHINFO\n", ct).ConfigureAwait(false);
        string reply = (await _transport.ReadCommandResponseAsync(ct).ConfigureAwait(false)).Trim();
        if (reply.StartsWith("FI:", StringComparison.Ordinal))
        {
            string[] parts = reply[3..].Split(',');
            if (parts.Length == 3 &&
                uint.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint blocks) &&
                uint.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint ppb) &&
                uint.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint pageSize) &&
                blocks > 0 && ppb > 0 && pageSize > 0)
            {
                return (Hp39giiFlashLayout.CreateGeometry(blocks, ppb, pageSize), true);
            }
        }

        return (Hp39giiFlashLayout.DefaultGeometry, false);
    }

    public async Task<bool> ResetDataBufferAsync(CancellationToken ct = default)
    {
        await _transport.WriteCommandAsync("RESETDBUF\n", ct).ConfigureAwait(false);
        return await WaitForExactAsync("READY\n", 2, ct).ConfigureAwait(false);
    }

    public async Task<bool> EraseBlockAsync(uint block, CancellationToken ct = default)
    {
        await _transport.WriteCommandAsync($"ERASEB:{block}\n", ct).ConfigureAwait(false);
        return await WaitForExactAsync("EROK\n", 2, ct).ConfigureAwait(false);
    }

    public async Task<ushort> ReadPagesChunkAsync(uint startPage, Memory<byte> dst32K, CancellationToken ct = default)
    {
        if (dst32K.Length < ChunkBytes)
        {
            throw new ArgumentException($"Destination buffer must be at least {ChunkBytes} bytes.", nameof(dst32K));
        }

        for (int attempt = 1; attempt <= MaxChunkRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await _transport.WriteCommandAsync($"READP:{startPage}\n", ct).ConfigureAwait(false);
            string reply = (await _transport.ReadCommandResponseAsync(ct).ConfigureAwait(false)).Trim();

            if (!reply.StartsWith("RDOK:", StringComparison.Ordinal))
            {
                if (attempt == MaxChunkRetries)
                {
                    throw new IOException($"READP:{startPage} failed or unsupported by running OSLoader (reply='{reply}'). Upgrade OSLoader.sb to enable Flash backup.");
                }
                continue;
            }

            string[] parts = reply[5..].Split(',');
            if (parts.Length != 2 ||
                !byte.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte expectedChk) ||
                !ushort.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort eccMask))
            {
                if (attempt == MaxChunkRetries)
                {
                    throw new IOException($"Malformed RDOK response for page {startPage}: '{reply}'.");
                }
                continue;
            }

            int read = await _transport.ReadDataAsync(dst32K[..ChunkBytes], ct).ConfigureAwait(false);
            if (read != ChunkBytes)
            {
                if (attempt == MaxChunkRetries)
                {
                    throw new IOException($"Short DAT_PORT read for page {startPage}: {read}/{ChunkBytes} bytes.");
                }
                continue;
            }

            byte actualChk = ChecksumUtils.ComputeEdbChecksum(dst32K.Span[..ChunkBytes]);
            if (actualChk == expectedChk)
            {
                return eccMask;
            }
        }

        throw new IOException($"READP:{startPage} checksum verification failed after {MaxChunkRetries} attempts.");
    }

    public async Task<EdbBackupSummary> BackupFlashRangeAsync(
        Stream destination,
        FlashGeometry geometry,
        uint startBlock,
        uint blockCount,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (geometry.PageSizeBytes != Hp39giiFlashLayout.PageSizeBytes)
        {
            throw new NotSupportedException($"Unsupported NAND page size: {geometry.PageSizeBytes} (expected 2048).");
        }
        if (blockCount == 0 || startBlock + blockCount > geometry.Blocks)
        {
            throw new ArgumentOutOfRangeException(nameof(blockCount), "Requested block range exceeds NAND geometry.");
        }

        uint startPage = startBlock * geometry.PagesPerBlock;
        uint totalPages = blockCount * geometry.PagesPerBlock;
        long totalBytes = (long)totalPages * geometry.PageSizeBytes;
        long bytesDone = 0;

        byte[] chunk = new byte[ChunkBytes];
        var badEccPages = new List<uint>();
        var sw = Stopwatch.StartNew();

        for (uint relPage = 0; relPage < totalPages; relPage += (uint)ChunkPages)
        {
            ct.ThrowIfCancellationRequested();
            uint curPage = startPage + relPage;
            ushort eccMask = await ReadPagesChunkAsync(curPage, chunk, ct).ConfigureAwait(false);

            for (int bit = 0; bit < ChunkPages; bit++)
            {
                if ((eccMask & (1 << bit)) != 0)
                {
                    badEccPages.Add(curPage + (uint)bit);
                }
            }

            int validPages = (int)Math.Min((uint)ChunkPages, totalPages - relPage);
            int writeLen = validPages * (int)geometry.PageSizeBytes;
            await destination.WriteAsync(chunk.AsMemory(0, writeLen), ct).ConfigureAwait(false);
            bytesDone += writeLen;

            double speed = sw.Elapsed.TotalSeconds > 0.05 ? bytesDone / sw.Elapsed.TotalSeconds : 0;
            TimeSpan? eta = speed > 0 ? TimeSpan.FromSeconds((totalBytes - bytesDone) / speed) : null;
            progress?.Report(new FlashOperationProgress(
                "Backup NAND",
                bytesDone,
                totalBytes,
                curPage,
                curPage / geometry.PagesPerBlock,
                speed,
                eta,
                $"Page {curPage}/{startPage + totalPages - 1} (ECC bad: {badEccPages.Count})"));
        }

        await destination.FlushAsync(ct).ConfigureAwait(false);
        return new EdbBackupSummary(bytesDone, badEccPages, false);
    }

    public async Task FlashImageAsync(
        Stream imageStream,
        uint startPage,
        bool isBootImage,
        uint pagesPerBlock = Hp39giiFlashLayout.PagesPerBlock,
        string? label = null,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!await PingAsync(5, ct).ConfigureAwait(false))
        {
            throw new IOException("Device did not respond to PING.");
        }
        if (!await ResetDataBufferAsync(ct).ConfigureAwait(false))
        {
            throw new IOException("Device did not acknowledge RESETDBUF.");
        }

        long totalBytes = imageStream.CanSeek ? imageStream.Length : 0;
        long bytesDone = 0;
        uint curPage = startPage;
        uint? lastErasedBlock = null;
        byte[] chunk = new byte[ChunkBytes];
        var sw = Stopwatch.StartNew();

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            chunk.AsSpan().Fill(0xFF);
            int read = await ReadUpToAsync(imageStream, chunk, ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            byte expectedChk = ChecksumUtils.ComputeEdbChecksum(chunk);
            await UploadChunkWithRetryAsync(chunk, expectedChk, curPage, ct).ConfigureAwait(false);

            uint curBlock = curPage / pagesPerBlock;
            if (lastErasedBlock != curBlock)
            {
                if (!await EraseBlockAsync(curBlock, ct).ConfigureAwait(false))
                {
                    throw new IOException($"ERASEB:{curBlock} timed out.");
                }
                lastErasedBlock = curBlock;
            }

            string progCmd = isBootImage ? $"PROGP:{curPage},1\n" : $"PROGP:{curPage},0\n";
            await _transport.WriteCommandAsync(progCmd, ct).ConfigureAwait(false);
            if (!await WaitForExactAsync("PGOK\n", 2, ct).ConfigureAwait(false))
            {
                throw new IOException($"PROGP:{curPage} timed out.");
            }

            bytesDone += read;
            double speed = sw.Elapsed.TotalSeconds > 0.05 ? bytesDone / sw.Elapsed.TotalSeconds : 0;
            TimeSpan? eta = speed > 0 && totalBytes > 0
                ? TimeSpan.FromSeconds(Math.Max(0, totalBytes - bytesDone) / speed)
                : null;

            progress?.Report(new FlashOperationProgress(
                label ?? "Flash NAND",
                bytesDone,
                totalBytes,
                curPage,
                curBlock,
                speed,
                eta,
                $"Page {curPage} / Block {curBlock} (chk 0x{expectedChk:X2})"));

            curPage += (uint)ChunkPages;
        }

        if (isBootImage)
        {
            uint startBlock = startPage / pagesPerBlock;
            uint imgPages = (uint)((bytesDone + Hp39giiFlashLayout.PageSizeBytes - 1) / Hp39giiFlashLayout.PageSizeBytes);
            await _transport.WriteCommandAsync($"MKNCB: {startBlock}, {imgPages}\n", ct).ConfigureAwait(false);
            if (!await WaitForExactAsync("MKOK\n", 2, ct).ConfigureAwait(false))
            {
                throw new IOException($"MKNCB failed for block {startBlock}, pages {imgPages}.");
            }
        }
    }

    public async Task SwitchToMscDataAsync(CancellationToken ct = default)
    {
        try
        {
            await _transport.WriteCommandAsync("MSCDATA\n", ct).ConfigureAwait(false);
        }
        catch (IOException ex) when (IsExpectedDisconnectIoException(ex))
        {
            // Legacy OSLoaders disconnect USB immediately inside WRITE10 before CSW.
        }
    }

    public async Task RebootAsync(CancellationToken ct = default)
    {
        try
        {
            await _transport.WriteCommandAsync("REBOOT\n", ct).ConfigureAwait(false);
        }
        catch (IOException ex) when (IsExpectedDisconnectIoException(ex))
        {
            // Legacy OSLoaders reset USB immediately inside WRITE10 before CSW.
        }
    }

    internal static bool IsExpectedDisconnectIoException(IOException ex)
    {
        string msg = ex.Message;
        return msg.Contains("errno=5)", StringComparison.Ordinal) ||
               msg.Contains("errno=19)", StringComparison.Ordinal) ||
               msg.Contains("errno=108)", StringComparison.Ordinal) ||
               msg.Contains("error=1167)", StringComparison.Ordinal) ||
               msg.Contains("error=21)", StringComparison.Ordinal) ||
               msg.Contains("error=31)", StringComparison.Ordinal) ||
               msg.Contains("error=433)", StringComparison.Ordinal) ||
               msg.Contains("err=1167", StringComparison.Ordinal) ||
               msg.Contains("err=21", StringComparison.Ordinal) ||
               msg.Contains("err=31", StringComparison.Ordinal) ||
               msg.Contains("err=433", StringComparison.Ordinal);
    }

    private async Task UploadChunkWithRetryAsync(byte[] chunk, byte expectedChk, uint page, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= MaxChunkRetries; attempt++)
        {
            await _transport.WriteDataAsync(chunk, ct).ConfigureAwait(false);
            await _transport.WriteCommandAsync("BUFCHK\n", ct).ConfigureAwait(false);
            string reply = (await _transport.ReadCommandResponseAsync(ct).ConfigureAwait(false)).Trim();

            if (reply.StartsWith("CHKSUM:", StringComparison.OrdinalIgnoreCase) &&
                byte.TryParse(reply[7..].Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte got) &&
                got == expectedChk)
            {
                return;
            }

            if (attempt == MaxChunkRetries)
            {
                throw new IOException($"BUFCHK mismatch at page {page} after {MaxChunkRetries} retries (expected 0x{expectedChk:X2}, got '{reply}').");
            }

            if (!await ResetDataBufferAsync(ct).ConfigureAwait(false))
            {
                throw new IOException($"Device stopped responding during chunk retry at page {page}.");
            }
        }
    }

    private async Task<bool> WaitForExactAsync(string expected, int retries, CancellationToken ct)
    {
        for (int i = 0; i < retries; i++)
        {
            ct.ThrowIfCancellationRequested();
            string reply = await _transport.ReadCommandResponseAsync(ct).ConfigureAwait(false);
            if (string.Equals(reply, expected, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task<int> ReadUpToAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }
            total += n;
        }
        return total;
    }
}
