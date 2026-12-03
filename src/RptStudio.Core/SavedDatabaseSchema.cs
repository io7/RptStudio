using System.Buffers.Binary;
using System.Text;
using OpenMcdf;

namespace RptStudio.Core;

internal sealed record SchemaColumn(int Id, string Table, string Name, int Type, int Length)
{
    public string Source => Table + "." + Name;
}

// Read the counted table/column lists from the saved query session. Skip logon properties,
// commands and provider-specific data. No connection is opened to populate the field picker.
internal static class SavedDatabaseSchema
{
    public static List<SchemaColumn> Read(Storage storage, int maxInput, ref int budget)
    {
        if (budget <= 0 || !storage.TryOpenStream("QESession", out var stream)) return [];
        using (stream)
        {
            if (stream.Length > maxInput) return [];
            try
            {
                byte[] encoded = new byte[(int)stream.Length];
                stream.ReadExactly(encoded);
                return Parse(ContentsCodec.DecodeQuerySession(encoded, ref budget));
            }
            catch (InvalidDataException) { return []; }
            catch (DecoderFallbackException) { return []; }
        }
    }

    internal static List<SchemaColumn> Parse(byte[] data)
    {
        var root = new Cursor(data);
        var graph = root.Record(1);
        graph.Skip(4); // graph id
        var columns = new List<SchemaColumn>();
        int sources = graph.Count();
        for (int i = 0; i < sources; i++)
        {
            var source = graph.Record(2);
            source.Skip(4);
            source.SkipString(); // driver
            source.SkipString(); // type
            source.SkipString(); // server
            source.SkipProperties();
            source.SkipProperties();
            int tables = source.Count();
            for (int j = 0; j < tables; j++)
                ReadTable(source.Record(3), columns);
        }
        return columns;
    }

    private static void ReadTable(Cursor table, List<SchemaColumn> columns)
    {
        table.Skip(4);
        string name = table.Name();
        table.SkipString(); // description
        table.SkipString(); // qualified name
        int qualifiers = table.Count();
        for (int i = 0; i < qualifiers; i++) table.SkipString();
        table.Skip(4);
        string alias = table.Name();
        if (alias.Length == 0) alias = name;
        table.Skip(4); // two 16-bit flags
        int count = table.Count();
        if (count > 65535 - columns.Count) throw new InvalidDataException("Too many saved fields.");
        for (int i = 0; i < count; i++)
        {
            var field = table.Record(4);
            int id = field.Int32();
            string column = field.Name();
            field.SkipString(); // may contain a nonempty provider description
            columns.Add(new(id, alias, column, field.Int32(), field.Int32()));
        }
    }

    // Nested record bodies are XORed with their own tag. Decode only records we enter,
    // in-place in our private inflated buffer, without copying the whole graph per level.
    private ref struct Cursor(Span<byte> bytes)
    {
        private Span<byte> remaining = bytes;
        private static readonly UTF8Encoding Utf8 = new(false, true);

        private Span<byte> Take(int count)
        {
            if ((uint)count > (uint)remaining.Length) throw new InvalidDataException("Invalid saved schema length.");
            var value = remaining[..count];
            remaining = remaining[count..];
            return value;
        }

        public void Skip(int count) => Take(count);
        public int Int32() => BinaryPrimitives.ReadInt32BigEndian(Take(4));
        public int Count()
        {
            int count = Int32();
            if ((uint)count > remaining.Length / 4) throw new InvalidDataException("Invalid saved schema count.");
            return count;
        }

        public void SkipString() => Take(Int32());
        public string Name()
        {
            var data = Take(Int32());
            if (data.IsEmpty) return "";
            if (data[^1] != 0 || data.Length > 65536) throw new InvalidDataException("Invalid saved field name.");
            return Utf8.GetString(data[..^1]);
        }

        public void SkipProperties()
        {
            int count = Count();
            for (int i = 0; i < count; i++) RecordBody(9);
        }

        public Cursor Record(byte tag)
        {
            var data = RecordBody(tag);
            for (int i = 0; i < data.Length; i++) data[i] ^= tag;
            return new Cursor(data);
        }

        private Span<byte> RecordBody(byte tag)
        {
            var header = Take(2);
            if (header[1] != tag || header[0] is not (0xf8 or 0xd8))
                throw new InvalidDataException("Unexpected saved schema record.");
            if (header[0] == 0xf8 && Take(2)[0] != 9)
                throw new InvalidDataException("Unsupported saved schema version.");
            return Take(Int32());
        }
    }
}
