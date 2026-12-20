using System.Buffers.Binary;
using System.Text;

namespace RptStudio.Core.Legacy85;

internal sealed record LegacySource(string Driver, string ServerType, string Server, string Database, string User);
internal sealed record LegacyColumn(string Name, int Type, int Width, int Position, int DisplayWidth, int Scale)
{
    // Legacy ANSI widths include a terminator. The newer Unicode query
    // session counts two bytes per character, including that terminator.
    internal int ByteLength => Type == 11 ? 2 * Width : Width;
}
internal sealed record LegacyTable(string Name, string Alias, string Qualified, LegacySource Source,
    int RowWidth, LegacyColumn[] Columns, int[] FieldIndexes)
{
    private readonly Dictionary<string, LegacyColumn> byName = Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);
    private readonly LegacyColumn[] ordered = Columns.OrderBy(c => c.Position).ToArray();
    internal LegacyColumn? Named(string name) => byName.GetValueOrDefault(name);
    internal LegacyColumn AtPosition(int ordinal)
    {
        if ((uint)ordinal >= (uint)ordered.Length) throw new InvalidDataException("Unknown column position.");
        var column = ordered[ordinal];
        if ((ordinal > 0 && ordered[ordinal - 1].Position == column.Position) ||
            (ordinal + 1 < ordered.Length && ordered[ordinal + 1].Position == column.Position))
            throw new InvalidDataException("Ambiguous column position.");
        return column;
    }
}
internal sealed record LegacyKey(string From, string To, bool Inferred);
internal sealed record LegacyLink(string From, string To, LegacyKey[] Keys, int LinkType, bool AcrossSources)
{
    // QuerySessionWriter chooses the native join type from how Crystal
    // displays these old ODBC links. Conversion never executes the join.
    internal bool AppearsLeftOuter => AcrossSources || LinkType == 4;
}
internal sealed record LegacyTag(int Number, int Offset, int Length);
internal sealed record LegacyDatabase(LegacyTable[] Tables, LegacyLink[] Links, IReadOnlyList<LegacyTag> Tags)
{
    internal int SourceCount => Tables.Select(t => t.Source).Distinct().Count();
}

// Database (TLV) stores little-endian WORD tag, WORD byte count and value.
// Enter records in order. Finding an expected tag in a string proves nothing.
internal ref struct LegacyDatabaseReader
{
    private readonly ReadOnlySpan<byte> bytes;
    private readonly Encoding encoding;
    private readonly List<LegacyTag> tags;
    private int offset;
    private int columns;

    private LegacyDatabaseReader(ReadOnlySpan<byte> bytes, Encoding encoding)
    {
        Check(bytes.Length <= ReportDocument.MaxFileSize);
        this.bytes = bytes;
        this.encoding = encoding;
        tags = [];
    }

    internal static LegacyDatabase Read(ReadOnlySpan<byte> bytes, Encoding encoding)
    {
        var reader = new LegacyDatabaseReader(bytes, encoding);
        return reader.Database();
    }

    private LegacyDatabase Database()
    {
        Check(Tag(0x2044, 5).SequenceEqual<byte>([5, 0, 0, 0, (byte)'b']));
        Check(Tag(0x2000, 7).SequenceEqual<byte>([0, 0, 1, 0, 0, 0, (byte)'T']));
        Zero(0x2023, 12);
        int count = BinaryPrimitives.ReadInt32LittleEndian(Tag(0x2003, 4));
        Check(count is > 0 and <= 256);
        var byAlias = new Dictionary<string, LegacyTable>(StringComparer.OrdinalIgnoreCase);
        var tables = new LegacyTable[count];
        for (int i = 0; i < count; i++)
        {
            var table = Table();
            Check(byAlias.TryAdd(table.Alias, table));
            tables[i] = table;
        }
        int links = Word(0x200d);
        Check(links <= 4096);
        var result = new LegacyLink[links];
        for (int i = 0; i < result.Length; i++) result[i] = Link(byAlias);
        Tag(0x2036, 90); // Provider options include opaque driver data.
        Check(offset == bytes.Length);
        return new(tables, result, tags);
    }

    private LegacyTable Table()
    {
        string driver = Name(0x2006);
        string qualified = Name(0x2004);
        Zero(0x2005, 1);
        string alias = Name(0x2011);
        var info = Tag(0x2012, 12);
        int width = BinaryPrimitives.ReadInt32LittleEndian(info[2..]);
        Check(width >= 0 && At(info, 0) == 1 && At(info, 6) == 1 && At(info, 8) == 0 && At(info, 10) == 1);
        Zero(0x2039, 2);
        var source = new LegacySource(driver, Name(0x2019), Name(0x201a), Name(0x201b), Name(0x201c));
        Zero(0x2021, 1);
        string name = Name(0x2022);
        int count = Word(0x2007);
        columns += count;
        Check(count is > 0 and <= 4096 && columns <= 65535);
        var fields = new LegacyColumn[count];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            string column = Name(0x2008);
            Check(names.Add(column));
            var format = Tag(0x2009, 18);
            Check(At(format, 4) == 1 && At(format, 6) == 0 && At(format, 8) == 1);
            fields[i] = new(column, At(format, 0), At(format, 2), At(format, 12), At(format, 14), At(format, 16));
            var flags = Tag(0x203c, 18);
            Check(flags[..16].IndexOfAnyExcept((byte)0) < 0 && At(flags, 16) == 1);
        }
        Zero(0x202a, 2);
        int used = Word(0x200a);
        Check(used <= count);
        var indexes = new int[used];
        var distinct = new HashSet<int>();
        for (int i = 0; i < used; i++)
        {
            var flags = Tag(0x200b, 14);
            Check(At(flags, 0) == 0 && At(flags, 2) == 1 && At(flags, 4) == 1 && At(flags, 6) == 1 &&
                At(flags, 8) == 0 && At(flags, 10) == 1 && At(flags, 12) == 1);
            int index = Word(0x200c);
            Check(index < count && distinct.Add(index));
            indexes[i] = index;
        }
        Zero(0x202f, 2);
        return new(name, alias, qualified, source, width, fields, indexes);
    }

    private LegacyLink Link(Dictionary<string, LegacyTable> tables)
    {
        string from = Name(0x200e);
        int count = Word(0x2013);
        Check(count is > 0 and <= 64);
        var fields = new string[count];
        for (int i = 0; i < count; i++) fields[i] = Name(0x200f);
        string to = Name(0x200e);
        if (!tables.TryGetValue(from, out var source) || !tables.TryGetValue(to, out var target)) throw Invalid();
        var spec = Tag(0x2010, 32);
        int first = At(spec, 2), mode = At(spec, 28);
        Check(At(spec, 0) == 1 && At(spec, 4) == 0 && At(spec, 6) == first && At(spec, 26) == count &&
            mode is 3 or 4 && At(spec, 30) == 0);
        var keys = new LegacyKey[count];
        for (int i = 0; i < count; i++)
        {
            string name = fields[i];
            var left = source.Named(name) ?? throw Invalid();
            var right = target.Named(name);
            // The source alone names the field. Where the names differ the
            // target is a candidate by storage position, never a proven join.
            bool inferred = right == null;
            if (right == null)
            {
                Check(first + i < target.Columns.Length);
                right = target.AtPosition(first + i);
                Check(left.Type == right.Type && left.Width == right.Width);
            }
            keys[i] = new(name, right.Name, inferred);
        }
        return new(from, to, keys, mode, source.Source != target.Source);
    }

    private static int At(ReadOnlySpan<byte> data, int index) => BinaryPrimitives.ReadUInt16LittleEndian(data[index..]);
    private int Word(int tag) => At(Tag(tag, 2), 0);
    private void Zero(int tag, int length) => Check(Tag(tag, length).IndexOfAnyExcept((byte)0) < 0);

    private string Name(int tag)
    {
        var data = Tag(tag);
        Check(data.Length is >= 2 and <= 1024 && data[^1] == 0 && !data[..^1].Contains((byte)0));
        try { return encoding.GetString(data[..^1]); }
        catch (DecoderFallbackException) { throw Invalid(); }
    }

    private ReadOnlySpan<byte> Tag(int tag, int expected = -1)
    {
        Check(bytes.Length - offset >= 4 && At(bytes, offset) == tag);
        int length = At(bytes, offset + 2);
        offset += 4;
        Check((expected < 0 || length == expected) && length <= bytes.Length - offset && tags.Count < 400000);
        int at = offset;
        tags.Add(new(tag, at, length));
        offset += length;
        return bytes.Slice(at, length);
    }

    private static InvalidDataException Invalid() => new("Unrecognized Crystal 8.5 database records.");
    private static void Check(bool value)
    {
        if (!value) throw Invalid();
    }
}
