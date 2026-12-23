using System.Buffers.Binary;
using System.Text;
using OpenMcdf;

namespace RptStudio.Core;

/// <summary>What the report file's summary information says about the file itself.</summary>
internal sealed record SummaryInformation(string Author, DateTime? Created)
{
    private const string StreamName = "\u0005SummaryInformation";
    private const int MaxSize = 1024 * 1024;

    internal static SummaryInformation? Read(Storage root) => Bytes(root) is { } data ? new(Text(data, 4), CreationTime(data)) : null;

    internal static byte[]? Bytes(Storage root)
    {
        if (!root.TryOpenStream(StreamName, out var stream)) return null;
        using (stream)
        {
            if (stream.Length is < 48 or > MaxSize) return null;
            var data = new byte[(int)stream.Length];
            stream.ReadExactly(data);
            return data;
        }
    }

    /// <summary>The value of one property after its type, or empty when the set has no such property of that type.</summary>
    internal static ReadOnlySpan<byte> Property(ReadOnlySpan<byte> data, int id, int type, int length)
    {
        var summary = new Guid("f29f85e0-4ff9-1068-ab91-08002b27b3d9");
        if (BinaryPrimitives.ReadUInt16LittleEndian(data) != 0xfffe || Int32(data[24..]) != 1 ||
            new Guid(data.Slice(28, 16)) != summary) return [];
        int start = Int32(data[44..]);
        if (start < 48 || start > data.Length - 8) return [];
        var set = data[start..];
        int size = Int32(set), count = Int32(set[4..]);
        if (size < 8 || size > set.Length || count < 0 || count > (size - 8) / 8) return [];
        for (int i = 0; i < count; i++)
        {
            var property = set[(8 + i * 8)..];
            if (Int32(property) != id) continue;
            int at = Int32(property[4..]);
            return at < 8 + 8 * count || at > size - 4 - length || Int32(set[at..]) != type ? [] : set.Slice(at + 4, length);
        }
        return [];
    }

    // Text is stored in the code page of the set (property 1) or as UTF-16.
    private static string Text(ReadOnlySpan<byte> data, int id)
    {
        foreach (int type in new[] { 30, 31 }) // VT_LPSTR, VT_LPWSTR
        {
            if (Property(data, id, type, 4) is not { Length: 4 } head) continue;
            int length = Int32(head);
            if (length is <= 0 or > MaxSize) continue;
            if (type == 31) length *= 2;
            if (Property(data, id, type, 4 + length) is not { Length: > 4 } stored) continue;
            string text = (type == 31 ? Encoding.Unicode : AnsiEncoding(data)).GetString(stored[4..]);
            int end = text.IndexOf('\0');
            return end < 0 ? text : text[..end];
        }
        return "";
    }

    private static Encoding AnsiEncoding(ReadOnlySpan<byte> data)
    {
        int page = Property(data, 1, 2, 2) is { Length: 2 } stored ? BinaryPrimitives.ReadUInt16LittleEndian(stored) : 1252; // VT_I2
        if (page == 65001) return Encoding.UTF8;
        if (page == 1200) return Encoding.Unicode;
        return CodePagesEncodingProvider.Instance.GetEncoding(page) ?? CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
    }

    // Property 12 is the creation time in UTC. Zero means that nothing set it. Crystal shows the local date.
    private static DateTime? CreationTime(ReadOnlySpan<byte> data)
    {
        if (Property(data, 12, 64, 8) is not { Length: 8 } value) return null; // VT_FILETIME
        long ticks = BinaryPrimitives.ReadInt64LittleEndian(value);
        return ticks <= 0 || ticks > DateTime.MaxValue.ToFileTimeUtc() ? null : DateTime.FromFileTimeUtc(ticks).ToLocalTime();
    }

    private static int Int32(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadInt32LittleEndian(data);
}
