using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

// An offline ADO.NET table. The graph, source, properties, table and columns
// share an ID space. Both the connector and the field manager use these IDs.
internal sealed class NativeTableSession
{
    private const int Graph = 1, Source = 2, Connection = 3;
    internal int TableId => Connection + 1 + DriverProperties.Length;
    internal SchemaColumn[] Columns { get; }
    private readonly string table;

    internal NativeTableSession(string table, IReadOnlyList<TableColumn> fields)
    {
        this.table = table;
        Columns = new SchemaColumn[fields.Count];
        for (int i = 0; i < fields.Count; i++)
        {
            var (type, length) = fields[i].Type switch
            {
                TableColumnType.Text => (11, 131070),
                TableColumnType.Integer => (4, 4),
                TableColumnType.Number => (6, 8),
                TableColumnType.Decimal => (16, 16),
                _ => throw new ArgumentException("Choose a supported database field type.")
            };
            Columns[i] = new(TableId + 1 + i, table, fields[i].Name, type, length);
        }
    }

    internal byte[] Declarations()
    {
        using var records = new MemoryStream();
        foreach (var column in Columns)
        {
            NativeDatabaseFields.StorageType storage = column.Type switch
            {
                // Decimal in the query schema uses a Number field in the design.
                16 => new(6, 8, 8),
                11 => new(11, 255, column.Length),
                _ => new((byte)column.Type, (ushort)column.Length, column.Length)
            };
            records.Write(DatabaseDeclaration(new(column, storage, 6)));
        }
        return records.ToArray();
    }

    internal byte[] Encode()
    {
        using var fields = new MemoryStream();
        foreach (var column in Columns)
        {
            fields.Write(Record(4, 0x0905, [
                ..Int32(column.Id), ..String(column.Name), ..String(column.Name),
                ..Int32(column.Type), ..Int32(column.Length), ..Int32(column.Type == 11 ? 2 : 0),
                ..Int32(0), ..Int32(1), 0, 0, 1, ..Int32(0)
            ]));
        }
        // One unqualified table, the same name for the table and alias,
        // no commands, links, indexes or saved rows.
        var definition = Record(3, 0x0905, [
            ..Int32(TableId), ..String(table), ..String(""), ..String(table), ..Int32(0),
            ..Int32(1), ..String(table), ..Int32(0), ..Int32(Columns.Length), ..fields.ToArray(),
            ..new byte[8], ..Int32(1), 0, ..Int32(1), 0, ..Int32(1), 0, ..Int32(1), 0,
            ..Int32(0), ..Int32(1), 0, ..Int32(0)
        ]);
        using var properties = new MemoryStream();
        int id = Connection + 1;
        foreach (var (name, value) in DriverProperties) properties.Write(Property(id++, name, value));
        var login = Property(Connection, "Internal Connection ID", Guid.NewGuid().ToString("B").ToUpperInvariant());
        var source = Record(2, 0x0902, [
            ..Int32(Source), ..String("crdb_adoplus.dll"), ..String("ADO.NET (XML)"), ..String("NewDataSet"),
            ..Int32(1), ..login, ..Int32(DriverProperties.Length), ..properties.ToArray(),
            ..Int32(1), ..definition, ..new byte[12]
        ]);
        var graph = Record(1, 0x0902, [..Int32(Graph), ..Int32(1), ..source, ..new byte[12]]);
        return [..graph, ..Record(30, 0, Int32(0))];
    }

    // Query records without a schema have a two-byte tag and a four-byte
    // length. Each level has its own mask, including the variant value.
    private static byte[] Record(byte tag, int schema, byte[] body)
    {
        for (int i = 0; i < body.Length; i++) body[i] ^= tag;
        return schema == 0
            ? [0xd8, tag, ..Int32(body.Length), ..body]
            : [0xf8, tag, ..UInt16(schema), ..Int32(body.Length), ..body];
    }

    private static byte[] Property(int id, string name, object value)
    {
        (int type, int kind, byte[] bytes) = value switch
        {
            bool flag => (11, 8, UInt16(flag ? 65535 : 0)),
            string text => (8, 11, String(text)),
            int number => (19, 5, Int32(number)),
            _ => throw new InvalidOperationException("Unknown query property type.")
        };
        var cell = Record(12, 0, [..Int32(0), ..UInt16(type), ..bytes]);
        var variant = Record(11, 0, [..Int32(0), ..cell]);
        return Record(9, 0x0901, [..Int32(id), ..String(name), ..String(name), ..String(""),
            ..variant, ..Int32(kind), ..Int32(id == Connection ? 33 : 19), ..Int32(0)]);
    }

    // Capability names and values for an in-memory DataSet. No path,
    // credentials or database-specific connection information is needed.
    private static readonly (string Name, object Value)[] DriverProperties =
    [
        ("Quote Prefix", ""), ("Quote Suffix", ""),
        ("Quote Prefix2", ""), ("Quote Suffix2", ""),
        ("Quote Prefix3", ""), ("Quote Suffix3", ""),
        ("Can Connect Async", false),
        ("Can Open Data Files", true),
        ("Can Attach To Rowsets", true),
        ("Can Use Connection Strings", false),
        ("Can Show Sql Query", false),
        ("Links Are Read Only", false),
        ("Tables Are Table Joined", false),
        ("External Indexes Are Supported", false),
        ("Can Support Customized Query Builder", false),
        ("Add link PushDown to filter", true),
        ("Use joined table cache", false),
        ("Batch lookup size for cache join", 0),
        ("Can Push Down Sorting", true),
        ("Can Push Down Grouping", false),
        ("Can Push Down Selection", true),
        ("Can Push Down Select Is Null", false),
        ("Can Push Down Or Selections", false),
        ("Can Push Down Aggregation", false),
        ("Expressions Supported", false),
        ("Can Do Select Distinct", false),
        ("Can Execute Asynchronously", false),
        ("Can Scroll Rowsets", true),
        ("Can Use Bookmarks", true),
        ("Supported Join Types", 0),
        ("Supported Link Types", 0),
        ("Fetch Values Sequentially", false),
        ("Can Execute Command", false),
        ("Apply Inner Joins First", false),
        ("Sort Links By Join Type", false),
        ("Sort Links By Level", false),
        ("Avoid Cyclic Smart Links", false),
        ("Avoid Many To One Smart Links", false),
        ("Can Verify Lightly", false),
        ("Can Handle Parameterized Command", false),
        ("Can Support External Joins", false),
        ("Push Down on Stored Procedures", true)
    ];
}
