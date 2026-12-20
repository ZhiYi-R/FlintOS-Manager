using System.Buffers.Binary;

namespace FlintOS.Manager.Devices.HpPrime;

public sealed record PrimePreambleInfo(
    uint Entry,
    uint CopySize,
    uint LoadAddr,
    uint LoadSize,
    uint CpuArch,
    uint CpuId);

public static class PrimePreamble
{
    public const int Slot1MiB = 0x00100000;
    public const uint DramBase = 0x30000000U;
    public const uint DramLimit = 0x31EE0000U;
    public const uint Stage2Base = 0x31C00000U;
    public const uint IdentArch = 0x004A3556U; // "V5J\0"
    public const uint IdentCpu = 0x36313432U;  // "2416"

    public static PrimePreambleInfo ParseAndValidate(
        ReadOnlySpan<byte> data,
        bool allowStage2 = true,
        bool requireStage3 = false)
    {
        if (data.Length < 32)
        {
            throw new InvalidDataException($"ROM too small ({data.Length} bytes).");
        }

        uint entry = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        uint res0 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        uint copySize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
        uint loadAddr = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));
        uint loadSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(16, 4));
        uint cpuArch = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(20, 4));
        uint cpuId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(24, 4));
        uint res1 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(28, 4));

        if (cpuArch != IdentArch || cpuId != IdentCpu)
        {
            throw new InvalidDataException(
                $"Bad preamble ident: arch=0x{cpuArch:X8} cpuid=0x{cpuId:X8} (expected 0x{IdentArch:X8}/0x{IdentCpu:X8}).");
        }
        if (res0 != 0 || res1 != 0)
        {
            throw new InvalidDataException($"Non-zero reserved preamble words: res0=0x{res0:X} res1=0x{res1:X}.");
        }
        if (copySize != loadSize || copySize < 32)
        {
            throw new InvalidDataException($"Invalid preamble sizes: copy=0x{copySize:X} load=0x{loadSize:X}.");
        }

        if (requireStage3)
        {
            if (loadAddr != DramBase)
            {
                throw new InvalidDataException($"Stage-3 load_addr=0x{loadAddr:X8}, expected 0x{DramBase:X8}.");
            }
            if ((ulong)loadAddr + (ulong)data.Length > Stage2Base)
            {
                throw new InvalidDataException(
                    $"Stage-3 image overlaps Stage-2 loader: end=0x{(ulong)loadAddr + (ulong)data.Length:X8} > 0x{Stage2Base:X8}.");
            }
            if (copySize != (uint)data.Length)
            {
                throw new InvalidDataException($"Stage-3 size mismatch: preamble=0x{copySize:X} file=0x{data.Length:X}.");
            }
        }
        else
        {
            if (loadAddr < DramBase || loadAddr >= 0x31E00000U)
            {
                throw new InvalidDataException($"Invalid load_addr=0x{loadAddr:X8}.");
            }
            if ((ulong)loadAddr + loadSize > DramLimit)
            {
                throw new InvalidDataException($"Image exceeds DRAM limit: end=0x{(ulong)loadAddr + loadSize:X8}.");
            }
            if (!allowStage2 && loadAddr >= Stage2Base)
            {
                throw new InvalidDataException($"Unexpected Stage-2 load_addr=0x{loadAddr:X8}.");
            }
        }

        if (entry < loadAddr + 32 || entry >= loadAddr + copySize)
        {
            throw new InvalidDataException(
                $"Entrypoint 0x{entry:X8} outside [0x{loadAddr + 32:X8}, 0x{loadAddr + copySize:X8}).");
        }

        return new PrimePreambleInfo(entry, copySize, loadAddr, loadSize, cpuArch, cpuId);
    }

    public static byte[] PadTo1MiB(ReadOnlySpan<byte> data)
    {
        if (data.Length > Slot1MiB)
        {
            throw new InvalidOperationException(
                $"Refusing image larger than 1 MiB PRIME_OS.ROM slot ({data.Length} > {Slot1MiB} bytes); would overwrite PRIME_MASTER.DAT.");
        }
        if (data.Length == Slot1MiB)
        {
            return data.ToArray();
        }
        byte[] padded = new byte[Slot1MiB];
        data.CopyTo(padded);
        padded.AsSpan(data.Length).Fill(0xFF);
        return padded;
    }
}
