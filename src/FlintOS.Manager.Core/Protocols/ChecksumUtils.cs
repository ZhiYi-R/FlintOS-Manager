using System.Security.Cryptography;

namespace FlintOS.Manager.Core.Protocols;

public static class ChecksumUtils
{
    private static readonly ushort[] Crc16CcittTable = BuildCrc16CcittTable();
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static ushort[] BuildCrc16CcittTable()
    {
        var table = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            ushort crc = (ushort)(i << 8);
            for (int b = 0; b < 8; b++)
            {
                crc = (crc & 0x8000) != 0
                    ? (ushort)((crc << 1) ^ 0x1021)
                    : (ushort)(crc << 1);
            }
            table[i] = crc;
        }
        return table;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int b = 0; b < 8; b++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320U : crc >> 1;
            }
            table[i] = crc;
        }
        return table;
    }

    /// <summary>
    /// Additive 8-bit checksum initialized to 0x5A, matching FlintOS EDB bootloader and flint-edb.
    /// </summary>
    public static byte ComputeEdbChecksum(ReadOnlySpan<byte> data)
    {
        byte sum = 0x5A;
        foreach (byte b in data)
        {
            sum = unchecked((byte)(sum + b));
        }
        return sum;
    }

    /// <summary>
    /// CRC-16/CCITT (poly 0x1021, init 0x0000), matching HP Prime USB HID framing.
    /// </summary>
    public static ushort ComputeCrc16Ccitt(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (byte b in data)
        {
            crc = (ushort)(Crc16CcittTable[(crc >> 8) ^ b] ^ (crc << 8));
        }
        return crc;
    }

    /// <summary>
    /// Standard IEEE 802.3 CRC-32 (reflected poly 0xEDB88320), matching zlib.crc32 and Prime Stage-2 loader.
    /// </summary>
    public static uint ComputeCrc32(ReadOnlySpan<byte> data, uint initial = 0)
    {
        uint crc = initial ^ 0xFFFFFFFFU;
        foreach (byte b in data)
        {
            crc = (crc >> 8) ^ Crc32Table[(crc ^ b) & 0xFF];
        }
        return crc ^ 0xFFFFFFFFU;
    }

    public static string ComputeMd5Hex(ReadOnlySpan<byte> data)
    {
        byte[] hash = MD5.HashData(data);
        return Convert.ToHexStringLower(hash);
    }

    public static async Task<string> ComputeSha256HexAsync(Stream stream, CancellationToken ct = default)
    {
        byte[] hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    public static async Task<string> ComputeFileSha256HexAsync(string path, CancellationToken ct = default)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 65536,
            useAsync: true);
        return await ComputeSha256HexAsync(stream, ct).ConfigureAwait(false);
    }
}
