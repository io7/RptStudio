using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Serialization;
using OpenMcdf;
using RptStudio.Core.Legacy85;

namespace RptStudio.Core;

public sealed record LegacyLayoutSection(
    string Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label,
    int Objects,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? HeightTwips = null);

public sealed record LegacyLayout(int Areas, int Sections, int Objects, string? Problem = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LegacyLayoutSection>? SectionList { get; init; }
}

public sealed record LegacyArchive(IReadOnlyList<string> DeclaredControls)
{
    public LegacyFieldDefinitions? Fields { get; init; }
    public LegacyLayout? Layout { get; init; }

    // Pre-Unicode MFC archive header, including the serialized root class declaration.
    private static readonly byte[] Header = [1,5,5,0,0,0,0,0,0,255,255,0,0,18,0, .. "RDReportDefinition"u8];

    /// <summary>Check the editor's print-preview restriction without loading the design.</summary>
    public static bool IsArchive(byte[] file)
    {
        using var input = new MemoryStream(file, writable: false);
        using var root = RootStorage.Open(input);
        if (!root.TryOpenStream("Contents", out var contents)) return false;
        using (contents) return ReadHeader(contents);
    }

    private static bool ReadHeader(Stream contents)
    {
        if (contents.Length < Header.Length || contents.Length > ReportDocument.MaxFileSize) return false;
        Span<byte> prefix = stackalloc byte[Header.Length];
        contents.ReadExactly(prefix);
        return prefix.SequenceEqual(Header);
    }

    internal static LegacyArchive? Read(Storage root)
    {
        if (!root.TryOpenStream("Contents", out var contents)) return null;
        using (contents)
        {
            if (!ReadHeader(contents)) return null;
            var bytes = new byte[(int)contents.Length];
            Header.CopyTo(bytes, 0);
            contents.ReadExactly(bytes.AsSpan(Header.Length));
            var names = new SortedSet<string>(StringComparer.Ordinal);
            ReadOnlySpan<byte> tail = bytes.AsSpan(Header.Length);
            while (tail.Length >= 6)
            {
                int at = tail.IndexOf((byte)255);
                if (at < 0 || tail.Length - at < 6) break;
                var record = tail[at..];
                tail = record[1..];
                if (record[1] != 255) continue;
                int size = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
                if (size is < 8 or > 64 || size > record.Length - 6) continue;
                var name = record.Slice(6, size);
                if (!name.StartsWith("RD"u8) || !(name.EndsWith("Object"u8) || name.EndsWith("ObjectInCrossTab"u8))) continue;
                string className = Encoding.ASCII.GetString(name);
                if (className.All(char.IsAsciiLetter)) names.Add(className);
                tail = record[(6 + size)..];
            }
            var encoding = ArchiveEncoding(root);
            return new(names.ToArray())
            {
                Fields = LegacyFieldReader.Read(bytes.AsSpan(Header.Length), encoding),
                Layout = LegacyLayoutReader.Inspect(root, bytes, encoding)
            };
        }
    }

    // PID_CODEPAGE in the Summary Information property set identifies the ANSI encoding.
    // With missing or untested metadata, ASCII identifiers and formulas are still unambiguous.
    internal static Encoding ArchiveEncoding(Storage root)
    {
        if (root.TryOpenStream("\u0005SummaryInformation", out var stream))
        {
            using (stream)
            {
                if (stream.Length is >= 48 and <= 1024 * 1024)
                {
                    var data = new byte[(int)stream.Length];
                    stream.ReadExactly(data);
                    if (SummaryCodePage(data) == 1252)
                        return CodePagesEncodingProvider.Instance.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;
                }
            }
        }
        return Encoding.GetEncoding(20127, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private static int? SummaryCodePage(ReadOnlySpan<byte> data)
    {
        var summary = new Guid("f29f85e0-4ff9-1068-ab91-08002b27b3d9");
        if (BinaryPrimitives.ReadUInt16LittleEndian(data) != 0xfffe || Int32(data[24..]) != 1 ||
            new Guid(data.Slice(28, 16)) != summary) return null;
        int start = Int32(data[44..]);
        if (start < 48 || start > data.Length - 8) return null;
        var set = data[start..];
        int size = Int32(set), count = Int32(set[4..]);
        if (size < 8 || size > set.Length || count < 0 || count > (size - 8) / 8) return null;
        for (int i = 0; i < count; i++)
        {
            var property = set[(8 + i * 8)..];
            if (Int32(property) != 1) continue;
            int at = Int32(property[4..]);
            if (at < 8 + 8 * count || at > size - 6 || Int32(set[at..]) != 2) return null; // VT_I2
            return BinaryPrimitives.ReadUInt16LittleEndian(set[(at + 4)..]);
        }
        return null;
    }

    private static int Int32(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadInt32LittleEndian(data);
}
