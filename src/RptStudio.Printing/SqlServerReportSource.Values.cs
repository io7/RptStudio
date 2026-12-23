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
            command.CommandText = ValuesQuery(Catalog(connection), table, valueColumn, labelColumn);
            command.CommandTimeout = 20;
            using var reader = command.ExecuteReader(CommandBehavior.SequentialAccess);
            return ParameterListSources.Read(reader, labelColumn != null, type);
        });

    // Resolve the object and both columns against a fresh catalog on the same connection. The report supplies no SQL.
    internal static string ValuesQuery(SqlServerObject[] catalog, SqlServerObject? table, string? valueColumn, string? labelColumn)
    {
        if (table == null || valueColumn == null) throw new InvalidDataException("Choose a SQL Server table or view and a column for the values.");
        var source = catalog.SingleOrDefault(t => t.Id == table.Id && t.Schema == table.Schema && t.Name == table.Name && t.IsView == table.IsView);
        var value = source?.Columns.SingleOrDefault(c => c.Name == valueColumn);
        var label = labelColumn == null ? null : source?.Columns.SingleOrDefault(c => c.Name == labelColumn);
        if (source == null || value == null || labelColumn != null && label == null) throw Changed();
        static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";
        // Money keeps its four decimals as a decimal. A bit stays a bit, so a Boolean list reads true and false.
        static string Field(SqlServerColumn column, string alias) => column.SqlType is "money" or "smallmoney"
            ? $"CONVERT(decimal(19,4), t.{Quote(column.Name)}) AS [{alias}]" : $"t.{Quote(column.Name)} AS [{alias}]";
        string columns = Field(value, "v") + (label == null ? "" : ", " + Field(label, "l"));
        return $"""
            SELECT DISTINCT TOP ({ParameterValueLists.MaxValues + 1}) {columns}
            FROM {Quote(source.Schema)}.{Quote(source.Name)} AS t
            ORDER BY [v]{(label == null ? "" : ", [l]")}
            """;
    }
}
