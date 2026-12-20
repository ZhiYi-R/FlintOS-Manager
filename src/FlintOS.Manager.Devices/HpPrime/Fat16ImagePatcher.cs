using System.Buffers.Binary;
using System.Text;
using FlintOS.Manager.Core.Protocols;

namespace FlintOS.Manager.Devices.HpPrime;

public sealed record Fat16Geometry(
    int BytesPerSector,
    int SectorsPerCluster,
    int ReservedSectors,
    int NumFats,
    int RootEntryCount,
    int SectorsPerFat,
    uint TotalSectors)
{
    public int ClusterBytes => BytesPerSector * SectorsPerCluster;
    public int FatStartOffset => ReservedSectors * BytesPerSector;
    public int FatSizeBytes => SectorsPerFat * BytesPerSector;
    public int RootDirOffset => FatStartOffset + NumFats * FatSizeBytes;
    public int RootDirSectors => (RootEntryCount * 32 + BytesPerSector - 1) / BytesPerSector;
    public int RootDirSizeBytes => RootDirSectors * BytesPerSector;
    public int DataStartOffset => RootDirOffset + RootDirSizeBytes;
    public uint DataSectors => TotalSectors - (uint)(ReservedSectors + NumFats * SectorsPerFat + RootDirSectors);
    public uint ClusterCount => DataSectors / (uint)SectorsPerCluster;

    public long ClusterOffset(ushort cluster)
    {
        if (cluster < 2) throw new ArgumentOutOfRangeException(nameof(cluster));
        return DataStartOffset + (long)(cluster - 2) * ClusterBytes;
    }
}

public sealed record Fat16DirEntry(
    string Name,
    bool IsDirectory,
    ushort FirstCluster,
    uint FileSize,
    DateTimeOffset? LastModified,
    int RawEntryOffset);

public static class Fat16ImagePatcher
{
    public const int PrimeAppHeaderSize = 0x2000;
    private const byte AttrVolumeId = 0x08;
    private const byte AttrDirectory = 0x10;
    private const byte AttrArchive = 0x20;
    private const byte AttrLfn = 0x0F;

    public static Fat16Geometry ParseGeometry(ReadOnlySpan<byte> bootSector)
    {
        if (bootSector.Length < 512)
        {
            throw new InvalidDataException("FAT16 boot sector too small.");
        }
        if (!bootSector.Slice(54, 8).SequenceEqual("FAT16   "u8) ||
            bootSector[510] != 0x55 || bootSector[511] != 0xAA)
        {
            throw new InvalidDataException("Invalid FAT16 boot sector signature.");
        }

        int bps = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.Slice(11, 2));
        int spc = bootSector[13];
        int reserved = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.Slice(14, 2));
        int numFats = bootSector[16];
        int rootEntries = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.Slice(17, 2));
        uint total16 = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.Slice(19, 2));
        int spf = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.Slice(22, 2));
        uint total32 = BinaryPrimitives.ReadUInt32LittleEndian(bootSector.Slice(32, 4));
        uint totalSectors = total16 != 0 ? total16 : total32;

        if (bps != 512 || spc == 0 || reserved == 0 || numFats == 0 || rootEntries == 0 || spf == 0)
        {
            throw new InvalidDataException($"Unsupported FAT16 BPB values: bps={bps} spc={spc} fats={numFats} root={rootEntries} spf={spf}.");
        }

        var geom = new Fat16Geometry(bps, spc, reserved, numFats, rootEntries, spf, totalSectors);
        if (geom.ClusterCount is < 4085 or > 65524)
        {
            throw new InvalidDataException($"Invalid FAT16 cluster count: {geom.ClusterCount}.");
        }
        return geom;
    }

    public static byte[] PatchPrimeAppDat(byte[] stockAppBytes, IReadOnlyDictionary<string, byte[]> filesToInject)
    {
        if (stockAppBytes.Length <= PrimeAppHeaderSize + 512)
        {
            throw new InvalidDataException($"PRIME_APP.DAT too small ({stockAppBytes.Length} bytes).");
        }

        byte[] patched = (byte[])stockAppBytes.Clone();
        Span<byte> fatSlice = patched.AsSpan(PrimeAppHeaderSize);
        var geom = ParseGeometry(fatSlice);

        foreach (var (dosName, payload) in filesToInject)
        {
            byte[] rawName = Encode83Name(dosName);
            InjectRootFile(fatSlice, geom, rawName, payload);
        }

        // Immediately verify every injected file via independent readback + SHA-256.
        foreach (var (dosName, payload) in filesToInject)
        {
            byte[] readback = ReadRootFile(fatSlice, geom, dosName);
            string srcSha = ChecksumUtilsExtensions.ComputeSha256HexSync(payload);
            string rbSha = ChecksumUtilsExtensions.ComputeSha256HexSync(readback);
            if (!string.Equals(srcSha, rbSha, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Readback SHA-256 mismatch for ::{dosName}: src={srcSha} rb={rbSha}.");
            }
        }

        if (patched.Length != stockAppBytes.Length)
        {
            throw new InvalidDataException($"Patched PRIME_APP.DAT size mismatch: got {patched.Length}, expected {stockAppBytes.Length}.");
        }

        return patched;
    }

    public static byte[] ReadRootFile(ReadOnlySpan<byte> fatSlice, Fat16Geometry geom, string dosName)
    {
        var entries = ParseDirectoryEntries(fatSlice.Slice(geom.RootDirOffset, geom.RootDirSizeBytes));
        var entry = entries.FirstOrDefault(e => !e.IsDirectory && e.Name.Equals(dosName, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            throw new FileNotFoundException($"FAT16 root file not found: {dosName}.");
        }
        return ReadFileClusters(fatSlice, geom, entry.FirstCluster, entry.FileSize);
    }

    public static IReadOnlyList<Fat16DirEntry> ParseDirectoryEntries(ReadOnlySpan<byte> dirBytes)
    {
        var list = new List<Fat16DirEntry>();
        for (int off = 0; off + 32 <= dirBytes.Length; off += 32)
        {
            ReadOnlySpan<byte> raw = dirBytes.Slice(off, 32);
            byte first = raw[0];
            if (first == 0x00) break;
            if (first == 0xE5) continue;

            byte attr = raw[11];
            if (attr == AttrLfn || (attr & AttrVolumeId) != 0) continue;

            string name = Decode83Name(raw[..11]);
            if (name is "." or "..") continue;

            bool isDir = (attr & AttrDirectory) != 0;
            ushort firstCluster = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(26, 2));
            uint fileSize = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(28, 4));
            ushort wTime = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(22, 2));
            ushort wDate = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(24, 2));

            list.Add(new Fat16DirEntry(name, isDir, firstCluster, fileSize, DecodeDosTimestamp(wDate, wTime), off));
        }
        return list;
    }

    public static byte[] ReadFileClusters(ReadOnlySpan<byte> fatSlice, Fat16Geometry geom, ushort firstCluster, uint fileSize)
    {
        if (fileSize == 0 || firstCluster < 2)
        {
            return Array.Empty<byte>();
        }

        byte[] output = new byte[fileSize];
        int written = 0;
        ushort cluster = firstCluster;
        int guard = 0;
        while (written < fileSize && cluster is >= 2 and < 0xFFF8)
        {
            if (++guard > geom.ClusterCount + 1)
            {
                throw new InvalidDataException("Detected cycle in FAT16 cluster chain.");
            }
            long offset = geom.ClusterOffset(cluster);
            int take = (int)Math.Min(geom.ClusterBytes, fileSize - written);
            fatSlice.Slice((int)offset, take).CopyTo(output.AsSpan(written, take));
            written += take;
            cluster = ReadFatEntry(fatSlice, geom, cluster);
        }

        if (written != fileSize)
        {
            throw new InvalidDataException($"FAT16 cluster chain ended early: {written}/{fileSize} bytes.");
        }
        return output;
    }

    public static List<ushort> GetClusterChain(ReadOnlySpan<byte> fatTableBytes, ushort firstCluster, uint maxClusters)
    {
        var chain = new List<ushort>();
        if (firstCluster < 2) return chain;
        ushort cluster = firstCluster;
        while (cluster >= 2 && cluster < 0xFFF8)
        {
            if (cluster - 2 >= maxClusters || chain.Count > maxClusters)
            {
                throw new InvalidDataException($"Invalid FAT16 cluster chain entry {cluster}.");
            }
            chain.Add(cluster);
            cluster = BinaryPrimitives.ReadUInt16LittleEndian(fatTableBytes.Slice(cluster * 2, 2));
        }
        return chain;
    }

    public static long ComputeFreeBytes(ReadOnlySpan<byte> fatTableBytes, Fat16Geometry geom)
    {
        uint free = 0;
        int maxIdx = (int)Math.Min(geom.ClusterCount + 2, fatTableBytes.Length / 2);
        for (int c = 2; c < maxIdx; c++)
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(fatTableBytes.Slice(c * 2, 2)) == 0x0000)
            {
                free++;
            }
        }
        return (long)free * geom.ClusterBytes;
    }

    public static byte[] Encode83Name(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("FAT16 8.3 filename cannot be empty.", nameof(name));
        }

        string upper = name.Trim().ToUpperInvariant();
        int dot = upper.IndexOf('.');
        string stem;
        string ext;
        if (dot < 0)
        {
            stem = upper;
            ext = string.Empty;
        }
        else
        {
            if (upper.IndexOf('.', dot + 1) >= 0)
            {
                throw new ArgumentException($"Invalid FAT16 8.3 filename: {name}");
            }
            stem = upper[..dot];
            ext = upper[(dot + 1)..];
        }

        if (stem.Length is 0 or > 8 || ext.Length > 3)
        {
            throw new ArgumentException($"Filename exceeds FAT16 8.3 limits: {name}");
        }

        byte[] raw = new byte[11];
        raw.AsSpan().Fill((byte)' ');
        for (int i = 0; i < stem.Length; i++) raw[i] = Validate83Char(stem[i]);
        for (int i = 0; i < ext.Length; i++) raw[8 + i] = Validate83Char(ext[i]);
        return raw;
    }

    public static string Decode83Name(ReadOnlySpan<byte> raw11)
    {
        string stem = Encoding.ASCII.GetString(raw11[..8]).TrimEnd(' ');
        string ext = Encoding.ASCII.GetString(raw11.Slice(8, 3)).TrimEnd(' ');
        return ext.Length > 0 ? $"{stem}.{ext}" : stem;
    }

    private static byte Validate83Char(char ch)
    {
        if (ch is < '!' or > '~' || ch is '"' or '*' or '+' or ',' or '.' or '/' or ':' or ';' or '<' or '=' or '>' or '?' or '[' or '\\' or ']' or '|')
        {
            throw new ArgumentException($"Unsupported FAT16 8.3 character: '{ch}'.");
        }
        return (byte)ch;
    }

    private static void InjectRootFile(Span<byte> fatSlice, Fat16Geometry geom, ReadOnlySpan<byte> rawName, ReadOnlySpan<byte> payload)
    {
        Span<byte> rootDir = fatSlice.Slice(geom.RootDirOffset, geom.RootDirSizeBytes);
        int existingSlot = -1;
        int freeSlot = -1;

        for (int off = 0; off + 32 <= rootDir.Length; off += 32)
        {
            byte first = rootDir[off];
            if (first == 0x00)
            {
                if (freeSlot < 0) freeSlot = off;
                break;
            }
            if (first == 0xE5)
            {
                if (freeSlot < 0) freeSlot = off;
                continue;
            }
            byte attr = rootDir[off + 11];
            if (attr == AttrLfn || (attr & AttrVolumeId) != 0) continue;

            if (rootDir.Slice(off, 11).SequenceEqual(rawName))
            {
                existingSlot = off;
                break;
            }
        }

        if (existingSlot >= 0)
        {
            ushort oldFirst = BinaryPrimitives.ReadUInt16LittleEndian(rootDir.Slice(existingSlot + 26, 2));
            FreeClusterChain(fatSlice, geom, oldFirst);
        }

        int targetSlot = existingSlot >= 0 ? existingSlot : freeSlot;
        if (targetSlot < 0)
        {
            throw new IOException("FAT16 root directory is full.");
        }

        int neededClusters = payload.Length == 0 ? 0 : (payload.Length + geom.ClusterBytes - 1) / geom.ClusterBytes;
        var allocated = new List<ushort>(neededClusters);
        ushort maxCluster = (ushort)(geom.ClusterCount + 1);
        for (ushort c = 2; c <= maxCluster && allocated.Count < neededClusters; c++)
        {
            if (ReadFatEntry(fatSlice, geom, c) == 0x0000)
            {
                allocated.Add(c);
            }
        }
        if (allocated.Count != neededClusters)
        {
            throw new IOException($"Not enough free FAT16 space (need {neededClusters} clusters, found {allocated.Count}).");
        }

        int written = 0;
        for (int i = 0; i < allocated.Count; i++)
        {
            ushort c = allocated[i];
            ushort next = i + 1 < allocated.Count ? allocated[i + 1] : (ushort)0xFFFF;
            WriteFatEntryAllCopies(fatSlice, geom, c, next);

            long off = geom.ClusterOffset(c);
            Span<byte> dstCluster = fatSlice.Slice((int)off, geom.ClusterBytes);
            dstCluster.Clear();
            int take = Math.Min(geom.ClusterBytes, payload.Length - written);
            if (take > 0)
            {
                payload.Slice(written, take).CopyTo(dstCluster);
                written += take;
            }
        }

        Span<byte> entry = rootDir.Slice(targetSlot, 32);
        entry.Clear();
        rawName.CopyTo(entry[..11]);
        entry[11] = AttrArchive;
        ushort firstCluster = allocated.Count > 0 ? allocated[0] : (ushort)0;
        var (dosDate, dosTime) = EncodeDosTimestamp(DateTimeOffset.UtcNow);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(14, 2), dosTime);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(16, 2), dosDate);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(18, 2), dosDate);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(22, 2), dosTime);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(24, 2), dosDate);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(26, 2), firstCluster);
        BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(28, 4), (uint)payload.Length);
    }

    private static void FreeClusterChain(Span<byte> fatSlice, Fat16Geometry geom, ushort firstCluster)
    {
        ushort cluster = firstCluster;
        int guard = 0;
        while (cluster is >= 2 and < 0xFFF8)
        {
            if (++guard > geom.ClusterCount + 1) break;
            ushort next = ReadFatEntry(fatSlice, geom, cluster);
            WriteFatEntryAllCopies(fatSlice, geom, cluster, 0x0000);
            cluster = next;
        }
    }

    private static ushort ReadFatEntry(ReadOnlySpan<byte> fatSlice, Fat16Geometry geom, ushort cluster) =>
        BinaryPrimitives.ReadUInt16LittleEndian(fatSlice.Slice(geom.FatStartOffset + cluster * 2, 2));

    private static void WriteFatEntryAllCopies(Span<byte> fatSlice, Fat16Geometry geom, ushort cluster, ushort value)
    {
        for (int f = 0; f < geom.NumFats; f++)
        {
            int pos = geom.FatStartOffset + f * geom.FatSizeBytes + cluster * 2;
            BinaryPrimitives.WriteUInt16LittleEndian(fatSlice.Slice(pos, 2), value);
        }
    }

    private static DateTimeOffset? DecodeDosTimestamp(ushort dosDate, ushort dosTime)
    {
        int year = ((dosDate >> 9) & 0x7F) + 1980;
        int month = (dosDate >> 5) & 0x0F;
        int day = dosDate & 0x1F;
        int hour = (dosTime >> 11) & 0x1F;
        int minute = (dosTime >> 5) & 0x3F;
        int second = (dosTime & 0x1F) * 2;
        if (month is < 1 or > 12 || day is < 1 or > 31 || hour > 23 || minute > 59 || second > 59)
        {
            return null;
        }
        try
        {
            return new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.Zero);
        }
        catch
        {
            return null;
        }
    }

    private static (ushort Date, ushort Time) EncodeDosTimestamp(DateTimeOffset dt)
    {
        int year = Math.Clamp(dt.Year, 1980, 2107);
        ushort date = (ushort)(((year - 1980) << 9) | (dt.Month << 5) | dt.Day);
        ushort time = (ushort)((dt.Hour << 11) | (dt.Minute << 5) | (dt.Second / 2));
        return (date, time);
    }
}

internal static class ChecksumUtilsExtensions
{
    public static string ComputeSha256HexSync(this ReadOnlySpan<byte> data) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));

    public static string ComputeSha256HexSync(byte[] data) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));
}
