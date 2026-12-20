using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core.Legacy85;

// Builds the QESession stream, tag 351 connector, and field-ID table from a
// decoded Crystal 8.5 Database (TLV) stream using one pre-order ID allocator.
internal sealed class QuerySessionWriter
{
    internal byte[] Payload { get; }
    internal IReadOnlyList<int> TableIds { get; }
    internal IReadOnlyList<int> LinkIds { get; }
    internal IReadOnlyDictionary<(string Alias, string Column), (int FieldId, LegacyColumn Column)> Fields { get; }

    private QuerySessionWriter(byte[] payload, List<int> tableIds, List<int> linkIds,
        Dictionary<(string Alias, string Column), (int FieldId, LegacyColumn Column)> fields)
    {
        Payload = payload;
        TableIds = tableIds;
        LinkIds = linkIds;
        Fields = fields;
    }

    internal static QuerySessionWriter Build(LegacyDatabase database)
    {
        int nextId = 1;
        int graphId = nextId++;

        // Group tables into distinct ODBC sources in first-seen order.
        var sources = new List<(LegacySource Key, List<LegacyTable> Tables)>();
        var sourceIndex = new Dictionary<LegacySource, int>();
        foreach (var table in database.Tables)
        {
            if (!table.Source.Driver.Equals("pdsodbc.dll", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Unsupported Crystal 8.5 database driver '{table.Source.Driver}'.");
            if (!sourceIndex.TryGetValue(table.Source, out int idx))
            {
                idx = sources.Count;
                sourceIndex.Add(table.Source, idx);
                sources.Add((table.Source, []));
            }
            sources[idx].Tables.Add(table);
        }

        var tableIds = new List<int>(database.Tables.Length);
        var fields = new Dictionary<(string Alias, string Column), (int FieldId, LegacyColumn Column)>(
            new PairComparer());
        using var sourcesStream = new MemoryStream();
        foreach (var (source, tables) in sources)
        {
            int sourceId = nextId++;
            using var logons = new MemoryStream();
            logons.Write(Property(nextId++, "PreQEServerType", "Server Type", source.ServerType, flags: 0));
            logons.Write(Property(nextId++, "PreQEServerName", "Server Name", source.Server, flags: 0));
            logons.Write(Property(nextId++, "PreQEDatabaseName", "Database", source.Database, flags: 0));
            logons.Write(Property(nextId++, "UserId", "User ID", source.User, flags: 0));
            logons.Write(Property(nextId++, "UseDSNProperties", "Use DSN Default Properties", true, flags: 0));

            using var driverProps = new MemoryStream();
            foreach (var (name, value) in OdbcDriverProperties)
                driverProps.Write(Property(nextId++, name, name, value, flags: 19));

            using var tablesStream = new MemoryStream();
            foreach (var table in tables)
            {
                int tableId = nextId++;
                tableIds.Add(tableId);
                using var columnsStream = new MemoryStream();
                foreach (var column in table.Columns.OrderBy(c => c.Position))
                {
                    int fieldId = nextId++;
                    fields[(table.Alias, column.Name)] = (fieldId, column);
                    int qeType = column.Type;
                    int qeLength = column.ByteLength;
                    columnsStream.Write(Record(4, 0x0905, [
                        .. Int32(fieldId), .. String(column.Name), .. String(""),
                        .. Int32(qeType), .. Int32(qeLength), .. Int32(0),
                        .. Int32(0), .. Int32(1), 0, 0, 1, .. Int32(0)
                    ]));
                }
                // Standard 41-byte schema-9 table tail for ODBC tables.
                tablesStream.Write(Record(3, 0x0905, [
                    .. Int32(tableId), .. String(table.Name), .. String(""), .. String(table.Qualified),
                    .. Int32(0), .. Int32(1), .. String(table.Alias), .. Int32(1),
                    .. Int32(table.Columns.Length), .. columnsStream.ToArray(),
                    .. new byte[8], .. Int32(1), 0, .. Int32(1), 0, .. Int32(1), 0, .. Int32(1), 0,
                    .. Int32(0), .. Int32(1), 0, .. Int32(0)
                ]));
            }

            sourcesStream.Write(Record(2, 0x0902, [
                .. Int32(sourceId), .. String("crdb_odbc.dll"), .. String("ODBC (RDO)"), .. String(source.Server),
                .. Int32(5), .. logons.ToArray(),
                .. Int32(OdbcDriverProperties.Length), .. driverProps.ToArray(),
                .. Int32(tables.Count), .. tablesStream.ToArray(),
                .. new byte[12]
            ]));
        }

        // Write links in ascending ID order after all sources, tables and columns.
        var linkIds = new List<int>();
        using var linksStream = new MemoryStream();
        foreach (var link in database.Links)
        {
            int joinType = link.AppearsLeftOuter ? 2 : 1;
            foreach (var key in link.Keys)
            {
                if (!fields.TryGetValue((link.From, key.From), out var from) ||
                    !fields.TryGetValue((link.To, key.To), out var to))
                    throw new InvalidDataException($"Unresolved Crystal 8.5 link {link.From}.{key.From} -> {link.To}.{key.To}.");
                int linkId = nextId++;
                linkIds.Add(linkId);
                linksStream.Write(Record(10, 0x0901, [
                    .. Int32(linkId), .. Int32(from.FieldId), .. Int32(to.FieldId),
                    .. Int32(4), .. Int32(joinType), .. Int32(1)
                ]));
            }
        }

        var graph = Record(1, 0x0902, [
            .. Int32(graphId), .. Int32(sources.Count), .. sourcesStream.ToArray(),
            .. Int32(0), .. Int32(linkIds.Count), .. linksStream.ToArray(), .. Int32(0)
        ]);
        byte[] payload = [.. graph, .. Record(30, 0, Int32(0))];
        return new(payload, tableIds, linkIds, fields);
    }

    internal byte[] BuildConnector351(ReadOnlySpan<byte> blankTail47)
    {
        if (blankTail47.Length != 47)
            throw new InvalidDataException("Unexpected BlankReport tag-351 tail length.");
        using var data = new MemoryStream(4 + 4 * (TableIds.Count + LinkIds.Count) + 47);
        data.Write(UInt16(TableIds.Count));
        foreach (int id in TableIds) data.Write(Int32(id));
        data.Write(UInt16(LinkIds.Count));
        foreach (int id in LinkIds) data.Write(Int32(id));
        data.Write(blankTail47);
        return Frame(351, data.ToArray());
    }

    private static byte[] Record(byte tag, int schema, byte[] body)
    {
        for (int i = 0; i < body.Length; i++) body[i] ^= tag;
        return schema == 0
            ? [0xd8, tag, .. Int32(body.Length), .. body]
            : [0xf8, tag, .. UInt16(schema), .. Int32(body.Length), .. body];
    }

    private static byte[] Property(int id, string name, string displayName, object value, int flags)
    {
        (int type, int kind, byte[] bytes) = value switch
        {
            bool flag => (11, 8, UInt16(flag ? 65535 : 0)),
            string text => (8, 11, String(text)),
            uint number => (19, 5, Int32(unchecked((int)number))),
            int number => (19, 5, Int32(number)),
            _ => throw new InvalidOperationException("Unknown query property type.")
        };
        var cell = Record(12, 0, [.. Int32(0), .. UInt16(type), .. bytes]);
        var variant = Record(11, 0, [.. Int32(0), .. cell]);
        return Record(9, 0x0901, [
            .. Int32(id), .. String(name), .. String(displayName), .. String(""),
            .. variant, .. Int32(kind), .. Int32(flags), .. Int32(0)
        ]);
    }

    private sealed class PairComparer : IEqualityComparer<(string Alias, string Column)>
    {
        public bool Equals((string Alias, string Column) x, (string Alias, string Column) y) =>
            string.Equals(x.Alias, y.Alias, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Column, y.Column, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Alias, string Column) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Alias),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Column));
    }

    // Standard ODBC (RDO) capability flags matching crdb_odbc.dll in Crystal Reports.
    private static readonly (string Name, object Value)[] OdbcDriverProperties =
    [
        ("Can Connect Async", false),
        ("Can Open Data Files", true),
        ("Can Attach To Rowsets", true),
        ("Can Use Connection Strings", true),
        ("Can Show Sql Query", true),
        ("Links Are Read Only", false),
        ("Tables Are Table Joined", false),
        ("External Indexes Are Supported", false),
        ("Can Support Customized Query Builder", false),
        ("Add link PushDown to filter", true),
        ("Use joined table cache", false),
        ("Batch lookup size for cache join", 0u),
        ("Can Push Down Sorting", true),
        ("Can Push Down Grouping", true),
        ("Can Push Down Selection", true),
        ("Can Push Down Select Is Null", true),
        ("Can Push Down Or Selections", true),
        ("Can Push Down Aggregation", true),
        ("Expressions Supported", true),
        ("Can Do Select Distinct", true),
        ("Can Execute Asynchronously", true),
        ("Can Scroll Rowsets", false),
        ("Can Use Bookmarks", false),
        ("Supported Join Types", uint.MaxValue),
        ("Supported Link Types", uint.MaxValue),
        ("Fetch Values Sequentially", true),
        ("Can Execute Command", true),
        ("Apply Inner Joins First", false),
        ("Sort Links By Join Type", false),
        ("Sort Links By Level", false),
        ("Avoid Cyclic Smart Links", false),
        ("Avoid Many To One Smart Links", false),
        ("Can Verify Lightly", false),
        ("Can Handle Parameterized Command", false),
        ("Can Support External Joins", false),
        ("Push Down on Stored Procedures", false)
    ];
}
