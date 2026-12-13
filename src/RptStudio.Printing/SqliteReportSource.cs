using RptStudio.Core;

namespace RptStudio.Printing;

public sealed record SqliteReportColumn(string Name, string Type);
public sealed record SqliteReportTable(string Name, SqliteReportColumn[] Columns, int Skipped);
public sealed record SqliteReportSchema(SqliteReportTable[] Tables, int Skipped);

/// <summary>Read the schema of a local test database without reading its rows.</summary>
public static class SqliteReportSource
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    public static SqliteReportSchema Inspect(string path)
    {
        using var connection = SqlitePreviewData.LocalDatabase(path);
        SqlitePreviewData.OpenReadOnly(connection);
        using var transaction = connection.BeginTransaction(deferred: true);
        using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            SELECT name FROM pragma_table_list()
            WHERE schema='main' AND type='table' AND name NOT GLOB 'sqlite_*'
            ORDER BY name COLLATE NOCASE LIMIT 513
            """;
        var tables = new List<string>();
        using (var reader = query.ExecuteReader())
            while (reader.Read()) tables.Add(reader.GetString(0));
        if (tables.Count > 512) throw new InvalidDataException("Choose a database with at most 512 tables.");

        // SQLite's built-in NOCASE comparison is ASCII-only. The editor
        // compares field sources with OrdinalIgnoreCase, including Unicode.
        var duplicates = Duplicates(tables);
        var result = new List<SqliteReportTable>();
        int remaining = 8192;
        query.CommandText = "SELECT name, type, hidden FROM pragma_table_xinfo($table, 'main') ORDER BY cid";
        var parameter = query.Parameters.Add("$table", Microsoft.Data.Sqlite.SqliteType.Text);
        foreach (string table in tables)
        {
            if (!ReportDocument.SupportsTableName(table) || duplicates.Contains(table)) continue;
            parameter.Value = table;
            var columns = new List<SqliteReportColumn>();
            var all = new List<string>();
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                if (--remaining < 0) throw new InvalidDataException("Choose a database with at most 8,192 columns.");
                string name = reader.GetString(0);
                all.Add(name);
                if (reader.GetInt32(2) != 0 || !ReportDocument.SupportsColumnName(name)) continue;
                if (TypeOf(reader.GetString(1)) is { } type) columns.Add(new(name, type.ToString()));
            }
            // Refresh indexes the entire table by case-insensitive column
            // name before reading any values. A collision blocks it even if
            // the user only selects another, unambiguous field.
            if (Duplicates(all).Count != 0) continue;
            if (columns.Count > 0) result.Add(new(table, columns.ToArray(), all.Count - columns.Count));
        }
        if (result.Count == 0)
            throw new InvalidDataException("No tables have supported fields. Choose a SQLite file with a table containing text or numeric columns.");
        return new(result.ToArray(), tables.Count - result.Count);
    }

    /// <summary>Create an offline report from a selection. Recheck the selected schema on disk first.</summary>
    public static byte[] Create(string path, string table, IReadOnlyList<SqliteReportColumn> columns)
    {
        if (columns is null || columns.Count is < 1 or > 256)
            throw new ArgumentException("Select between 1 and 256 columns.");
        columns = columns.ToArray();
        var source = Inspect(path).Tables.SingleOrDefault(t => t.Name == table);
        if (source == null || columns.Any(c => c == null || !source.Columns.Contains(c)))
            throw new InvalidDataException("The table or its columns have changed. Choose the table again.");
        return ReportDocument.CreateFromTable(table, columns.Select(c =>
            new TableColumn(c.Name, Enum.Parse<TableColumnType>(c.Type))).ToArray());
    }

    private static HashSet<string> Duplicates(IEnumerable<string> names) =>
        names.GroupBy(x => x, Names).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(Names);

    private static TableColumnType? TypeOf(string declaration)
    {
        // Declared type only. Do not infer a type from the first non-null
        // value, which would give different reports for an empty table.
        int size = declaration.IndexOf('(');
        string name = (size < 0 ? declaration : declaration[..size]).Trim().ToUpperInvariant();
        return name switch
        {
            "CHAR" or "CHARACTER" or "NCHAR" or "VARCHAR" or "NVARCHAR" or "VARYING CHARACTER"
                or "NATIVE CHARACTER" or "TEXT" or "CLOB" => TableColumnType.Text,
            "INT" or "INTEGER" or "SMALLINT" or "TINYINT" or "INT2" or "MEDIUMINT" => TableColumnType.Integer,
            "REAL" or "DOUBLE" or "DOUBLE PRECISION" or "FLOAT" => TableColumnType.Number,
            "NUMERIC" or "DECIMAL" => TableColumnType.Decimal,
            _ => null
        };
    }
}
