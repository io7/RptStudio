using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

public enum TableColumnType { Text, Integer, Number, Decimal }

public sealed record TableColumn(string Name, TableColumnType Type);

public sealed partial class ReportDocument
{
    /// <summary>Create a report with the five blank sections and one offline ADO.NET table.
    /// The design stores the supplied column definitions. Supply the rows at preview or print time.</summary>
    public static byte[] CreateFromTable(string table, IReadOnlyList<TableColumn> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        CheckName(table);
        if (!SupportsTableName(table))
            throw new ArgumentException("A table name cannot begin with @, ? or #.");
        if (columns.Count is < 1 or > 256)
            throw new ArgumentException("Choose between 1 and 256 columns.");
        columns = columns.ToArray();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
        {
            ArgumentNullException.ThrowIfNull(column);
            CheckName(column.Name);
            if (!names.Add(column.Name))
                throw new ArgumentException("Choose columns with distinct names.");
        }
        var session = new NativeTableSession(table, columns);
        var blank = Open(CreateBlank());
        var part = blank.rootPart ?? throw new InvalidDataException("Cannot read the blank report.");
        var connector = part.Records.Single(r => r.Tag == 351);
        var pool = part.Records.Single(r => r.Tag == 111);
        int end = connector.StreamOffset + 8 + connector.Data.Length;
        if (connector.Data is not [0, 0, 0, 0, ..] || connector.Data.Length != 51 ||
            end > pool.StreamOffset || part.Records.Any(r => r.Tag == 115))
            throw new InvalidDataException("The template already has a data source.");

        // Populate the declarations in column order before lengthening the
        // connector. The offsets in the original field manager are still valid.
        var next = part.Records.First(r => r.Tag == 112);
        var declared = part.DatabaseFields.AppendDeclaration(part.Payload, columns.Count - 1,
            session.Declarations(), next.StreamOffset);
        var tables = Frame(351, [..UInt16(1), ..Int32(session.TableId), ..connector.Data.AsSpan(2)]);
        byte[] payload = [..declared.AsSpan(0, connector.StreamOffset), ..tables, ..declared.AsSpan(end)];
        var result = blank.WriteCopy(root =>
        {
            using var query = root.OpenStream("QESession");
            var header = new byte[38];
            query.ReadExactly(header);
            var schema = ContentsCodec.EncodeQuerySession(session.Encode(), header);
            query.SetLength(0);
            query.Position = 0;
            query.Write(schema);
            using var contents = root.OpenStream("Contents");
            contents.SetLength(0);
            contents.Write(ContentsCodec.Encode(payload, part.Envelope));
        });

        var actual = Open(result).Layout.DatabaseFields;
        if (actual.Count != columns.Count || !new HashSet<string>(actual, StringComparer.Ordinal)
            .SetEquals(session.Columns.Select(c => c.Source)))
            throw new InvalidDataException("The new report did not retain every selected field.");
        return result;
    }

    internal static bool SupportsTableName(string name) =>
        SupportsColumnName(name) && name[0] is not ('@' or '?' or '#');

    internal static bool SupportsColumnName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 128 && name.Trim() == name &&
        TextRecord.IsSupported(name) && name.IndexOfAny(['.', '{', '}']) < 0;

    private static void CheckName(string name)
    {
        if (!SupportsColumnName(name))
            throw new ArgumentException("Use a table or column name of 1 to 128 characters without periods, braces or surrounding spaces.");
    }
}
