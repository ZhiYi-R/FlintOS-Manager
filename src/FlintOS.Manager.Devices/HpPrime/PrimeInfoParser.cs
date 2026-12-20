using System.Text;

namespace FlintOS.Manager.Devices.HpPrime;

public sealed record PrimeInfoSummary(
    int RawLength,
    IReadOnlyList<string> ExtractedStrings,
    string HexPreview);

public static class PrimeInfoParser
{
    public static PrimeInfoSummary Parse(ReadOnlySpan<byte> raw)
    {
        var strings = new List<string>();
        var current = new StringBuilder();

        foreach (byte b in raw)
        {
            if (b is >= 0x20 and <= 0x7E)
            {
                current.Append((char)b);
            }
            else
            {
                if (current.Length >= 4)
                {
                    strings.Add(current.ToString());
                }
                current.Clear();
            }
        }
        if (current.Length >= 4)
        {
            strings.Add(current.ToString());
        }

        return new PrimeInfoSummary(raw.Length, strings, FormatHexDump(raw, maxBytes: 128));
    }

    public static string FormatHexDump(ReadOnlySpan<byte> data, int maxBytes = 128)
    {
        int len = Math.Min(data.Length, maxBytes);
        var sb = new StringBuilder();
        for (int i = 0; i < len; i += 16)
        {
            sb.Append($"{i:X4}: ");
            for (int j = 0; j < 16; j++)
            {
                if (i + j < len)
                {
                    sb.Append($"{data[i + j]:X2} ");
                }
                else
                {
                    sb.Append("   ");
                }
            }
            sb.Append(' ');
            for (int j = 0; j < 16 && i + j < len; j++)
            {
                byte b = data[i + j];
                sb.Append(b is >= 0x20 and <= 0x7E ? (char)b : '.');
            }
            sb.AppendLine();
        }
        if (data.Length > maxBytes)
        {
            sb.AppendLine($"... ({data.Length - maxBytes} more bytes)");
        }
        return sb.ToString().TrimEnd();
    }
}
