using System.Text;

namespace FlintOS.Manager.Devices.HpPrime;

public sealed record PrimeInfoSummary(
    int RawLength,
    IReadOnlyList<string> ExtractedStrings,
    string HexPreview,
    string? CalculatorName = null);

public static class PrimeInfoParser
{
    public static PrimeInfoSummary Parse(ReadOnlySpan<byte> raw)
    {
        string? calculatorName = TryExtractCalculatorName(raw);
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

        if (!string.IsNullOrEmpty(calculatorName) &&
            !strings.Contains(calculatorName, StringComparer.Ordinal))
        {
            strings.Insert(0, calculatorName);
        }

        return new PrimeInfoSummary(raw.Length, strings, FormatHexDump(raw, maxBytes: 128), calculatorName);
    }

    private static string? TryExtractCalculatorName(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < 8 || raw[0] != 0xFA || raw[1] != 0x01)
        {
            return null;
        }

        int end = Math.Min(raw.Length - 1, 70);
        var sb = new StringBuilder();
        for (int i = 6; i < end; i += 2)
        {
            ushort ch = (ushort)(raw[i] | (raw[i + 1] << 8));
            if (ch == 0)
            {
                break;
            }
            char c = (char)ch;
            if (char.IsControl(c))
            {
                return null;
            }
            sb.Append(c);
        }

        string name = sb.ToString();
        return string.IsNullOrWhiteSpace(name) ? null : name;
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
