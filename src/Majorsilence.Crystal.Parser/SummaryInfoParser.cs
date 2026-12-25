// In place of the reader of the pinned Majorsilence.Crystal parser, which reads every code page as Latin-1, takes damaged
// text into the report, and stops at an offset outside the stream.
using System.Buffers.Binary;
using System.Text;
using System.Xml;
using OpenMcdf;

namespace Majorsilence.Crystal.Parser.Sections;

/// <summary>Reads the file's title, author and comments from its summary information, a standard property set.</summary>
public static class SummaryInfoParser
{
    public const string StreamName = "\u0005SummaryInformation";
    public const int Title = 2, Author = 4, Comments = 6;

    // A report of more than 16 MiB is refused before this. A stream that claims to be longer is damaged.
    private const int MaxSize = 16 * 1024 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    /// <summary>The stored bytes: empty when the file has no properties, and null when they cannot be read.</summary>
    public static byte[]? Read(Storage root)
    {
        try
        {
            if (!root.TryOpenStream(StreamName, out var stream)) return root.ContainsEntry(StreamName) ? null : [];
            using (stream)
            {
                if (stream.Length is < 0 or > MaxSize) return null;
                var data = new byte[(int)stream.Length];
                stream.ReadExactly(data);
                return data;
            }
        }
        catch (Exception ex) when (ex is IOException or FormatException or ArgumentException or InvalidOperationException) { return null; }
    }

    public static (string Title, string Author, string Comments) Parse(byte[] data) =>
        (Text(data, Title) ?? "", Text(data, Author) ?? "", Text(data, Comments) ?? "");

    /// <summary>The text of one property: empty when the set does not have it, and null when it cannot be read.</summary>
    public static string? Text(ReadOnlySpan<byte> data, int id)
    {
        if (data.IsEmpty) return "";
        if (!Find(data, id, out int type, out var value)) return null;
        if (type is not (30 or 31)) return type is 0 or 1 ? "" : null; // VT_LPSTR, VT_LPWSTR, VT_EMPTY, VT_NULL
        if (value.Length < 4) return null;
        long length = BinaryPrimitives.ReadUInt32LittleEndian(value) * (type == 31 ? 2L : 1);
        if (length > value.Length - 4) return null;
        value = value.Slice(4, (int)length);
        string text;
        try { text = (type == 31 ? Encoding.Unicode : AnsiEncoding(data)).GetString(value); }
        catch (DecoderFallbackException) { text = Ansi(1252)!.GetString(value); } // Written in another code page than the set names.
        int end = text.IndexOf('\0');
        if (end >= 0) text = text[..end];
        // The printed document is XML, and other control characters have no place in a title.
        return text.All(c => XmlConvert.IsXmlChar(c) || char.IsSurrogate(c)) ? text : null;
    }

    /// <summary>The bytes of one property after its type, or empty when the set has no such property of that type and length.</summary>
    public static ReadOnlySpan<byte> Property(ReadOnlySpan<byte> data, int id, int type, int length) =>
        Find(data, id, out int stored, out var value) && stored == type && value.Length >= length ? value[..length] : [];

    // False when the set or the place of the property is damaged. A property that the set does not have is VT_EMPTY.
    private static bool Find(ReadOnlySpan<byte> data, int id, out int type, out ReadOnlySpan<byte> value)
    {
        type = 0;
        value = [];
        if (data.Length < 48 || BinaryPrimitives.ReadUInt16LittleEndian(data) != 0xfffe || Int32(data[24..]) < 1 ||
            new Guid(data.Slice(28, 16)) != new Guid("f29f85e0-4ff9-1068-ab91-08002b27b3d9")) return false;
        int start = Int32(data[44..]);
        if (start < 48 || start > data.Length - 8) return false;
        var set = data[start..];
        // What stands after the set is not in it. A set that is cut short still has its first properties.
        int size = Int32(set);
        if (size < 8) return false;
        if (size < set.Length) set = set[..size];
        int count = Int32(set[4..]);
        if (count < 0 || count > (set.Length - 8) / 8) return false;
        for (int i = 0; i < count; i++)
        {
            var entry = set[(8 + i * 8)..];
            if (Int32(entry) != id) continue;
            int at = Int32(entry[4..]);
            if (at < 8 + 8 * count || at > set.Length - 4) return false;
            type = Int32(set[at..]) & 0xffff;
            value = set[(at + 4)..];
            return true;
        }
        return true;
    }

    private static Encoding AnsiEncoding(ReadOnlySpan<byte> data) =>
        (Property(data, 1, 2, 2) is { Length: 2 } stored ? BinaryPrimitives.ReadUInt16LittleEndian(stored) : 1252) switch // VT_I2
        {
            65001 => Utf8,
            1200 => Encoding.Unicode,
            var page => Ansi(page) ?? Ansi(1252)!
        };

    private static Encoding? Ansi(int page) => CodePagesEncodingProvider.Instance.GetEncoding(page);

    private static int Int32(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadInt32LittleEndian(data);
}
