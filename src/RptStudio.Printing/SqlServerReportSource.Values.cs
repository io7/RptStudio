using System.Data;
using RptStudio.Core;

namespace RptStudio.Printing;

public static partial class SqlServerReportSource
{
    /// <summary>The distinct values of one column, with an optional label column, for a parameter's list of values.</summary>
    internal static IReadOnlyList<ParameterListRow> ValueRows(SqlServerDatabase database, SqlServerObject? table, string? valueColumn,
        string? labelColumn, string type) =>
        WithConnection(database, connection =>
        {
            using var command = connection.CreateCommand();
            var catalog = Catalog(connection);
            bool text = type == "String";
            command.CommandText = ValuesQuery(catalog, table, valueColumn, labelColumn, text);
            command.CommandTimeout = 20;
            var (_, value, label) = ResolveValues(catalog, table, valueColumn, labelColumn);
            string?[] kinds = [value.SqlType, label?.SqlType];
            using var reader = command.ExecuteReader(CommandBehavior.SequentialAccess);
            return ParameterListSources.Read(reader, labelColumn != null, type,
                (column, cell) => text && column == 0 ? cell : ValueCell(kinds[column], cell));
        });

    // ODBC has no type for time, so the query reads it as text, and this turns it back into a time of day.
    internal static object? ValueCell(string? sqlType, object? cell)
    {
        if (sqlType != "time" || cell is not string text) return cell;
        return TimeSpan.ParseExact(text, [@"hh\:mm\:ss", @"hh\:mm\:ss\.FFFFFFF"], System.Globalization.CultureInfo.InvariantCulture);
    }

    // Resolve the object and both columns against a fresh catalog on the same connection. The report supplies no SQL.
    private static (SqlServerObject Source, SqlServerColumn Value, SqlServerColumn? Label) ResolveValues(SqlServerObject[] catalog,
        SqlServerObject? table, string? valueColumn, string? labelColumn)
    {
        if (table == null || valueColumn == null) throw new InvalidDataException("Choose a SQL Server table or view and a column for the values.");
        var source = catalog.SingleOrDefault(t => t.Id == table.Id && t.Schema == table.Schema && t.Name == table.Name && t.IsView == table.IsView);
        var value = source?.Columns.SingleOrDefault(c => c.Name == valueColumn);
        var label = labelColumn == null ? null : source?.Columns.SingleOrDefault(c => c.Name == labelColumn);
        if (source == null || value == null || labelColumn != null && label == null) throw Changed();
        return (source, value, label);
    }

    internal static string ValuesQuery(SqlServerObject[] catalog, SqlServerObject? table, string? valueColumn, string? labelColumn,
        bool text = false)
    {
        var (source, value, label) = ResolveValues(catalog, table, valueColumn, labelColumn);
        static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";
        // Text groups by its exact characters, so a collation that ignores case or trailing spaces cannot merge two keys
        // or hide a second label; every row of a group has the same text, so MIN reads it. Money keeps its four decimals
        // as a decimal. A bit stays a bit, so a Boolean list reads true and false. ODBC cannot read time and
        // datetimeoffset, so they are read as text, with the offset.
        static (string Select, string Group) Field(SqlServerColumn column)
        {
            string name = "t." + Quote(column.Name);
            return column.SqlType switch
            {
                "nvarchar" or "varchar" or "nchar" or "char" => ($"MIN({name})", $"HASHBYTES('SHA2_256', CONVERT(nvarchar(max), {name}))"),
                "money" or "smallmoney" => ($"CONVERT(decimal(19,4), {name})", name),
                "time" => ($"CONVERT(nvarchar(16), {name})", name),
                "datetimeoffset" => ($"CONVERT(nvarchar(34), {name})", $"CONVERT(nvarchar(34), {name})"),
                _ => (name, name)
            };
        }
        // The report reads a date or time as the text that FOR JSON writes (RowsQuery). A text parameter must offer the same
        // text, or a selection with it finds no row. FOR JSON itself writes it here, so the two cannot differ.
        static (string Select, string Group) ReportText(SqlServerColumn column)
        {
            string name = "t." + Quote(column.Name);
            string written = $"JSON_VALUE((SELECT {name} AS [v] FOR JSON PATH, WITHOUT_ARRAY_WRAPPER), '$.v')";
            // Two offsets can name one moment, so the text decides the group too.
            return (written, column.SqlType == "datetimeoffset" ? $"{name}, CONVERT(nvarchar(34), {name})" : name);
        }
        bool moment = value.SqlType is "date" or "smalldatetime" or "datetime" or "datetime2" or "time" or "datetimeoffset";
        var (valueSelect, valueGroup) = text && moment ? ReportText(value) : Field(value);
        (string Select, string Group) labelField = default;
        if (label != null) labelField = Field(label);
        string columns = $"{valueSelect} AS [v]" + (label == null ? "" : $", {labelField.Select} AS [l]");
        // One column can give both the values and the labels. SQL Server refuses it twice in ORDER BY (error 169).
        bool labelled = label != null && label.Name != value.Name;
        string groups = valueGroup + (labelled ? ", " + labelField.Group : "");
        // Rows without a value come last, so the limit counts only values (ParameterListSources.ValuesQuery).
        return $"""
            SELECT TOP ({ParameterListSources.ReadLimit}) {columns}
            FROM {Quote(source.Schema)}.{Quote(source.Name)} AS t
            GROUP BY {groups}
            ORDER BY CASE WHEN {valueSelect} IS NULL THEN 1 ELSE 0 END, [v]{(labelled ? ", [l]" : "")}
            """;
    }
}
