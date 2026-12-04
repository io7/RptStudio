using System.Buffers;
using System.Text;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

// Crystal stores UTF-16 code units in modified UTF-8. A supplementary character therefore
// occupies six bytes in Contents, even though it occupies four in the editor protocol.
internal static class FormulaString
{
    internal static bool Supported(string value)
    {
        int size = 0;
        var remaining = value.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out var rune, out int consumed) != OperationStatus.Done || rune.Value == 0) return false;
            size += consumed == 2 ? 6 : rune.Utf8SequenceLength;
            if (size > NativeFormula.MaxTextBytes) return false;
            remaining = remaining[consumed..];
        }
        return true;
    }

    internal static byte[] Encode(string value)
    {
        if (!value.Any(char.IsSurrogate) && !value.Contains('\0')) return Encoding.UTF8.GetBytes(value);
        using var output = new MemoryStream();
        foreach (char c in value)
        {
            if (c is > '\0' and <= '\u007f') output.WriteByte((byte)c);
            else if (c <= '\u07ff')
            {
                output.WriteByte((byte)(0xc0 | (c >> 6)));
                output.WriteByte((byte)(0x80 | (c & 0x3f)));
            }
            else
            {
                output.WriteByte((byte)(0xe0 | (c >> 12)));
                output.WriteByte((byte)(0x80 | ((c >> 6) & 0x3f)));
                output.WriteByte((byte)(0x80 | (c & 0x3f)));
            }
        }
        return output.ToArray();
    }

    internal static byte[] Native(string value)
    {
        var bytes = Encode(value);
        return [..Int32(bytes.Length + 1), ..bytes, 0];
    }
}
