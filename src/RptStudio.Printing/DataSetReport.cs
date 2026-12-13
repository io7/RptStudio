using System.Data;
using System.Text.Json;

namespace RptStudio.Printing;

/// <summary>
/// Prints an existing native report from the named tables in an in-memory <see cref="DataSet"/>
/// using the report's saved table links and the <c>"tables"</c> JSON path of
/// <see cref="PrintedReport.RenderAsync"/>.
/// </summary>
public static class DataSetReport
{
    /// <summary>
    /// Renders <paramref name="template"/> from the named <see cref="DataTable"/> instances in
    /// <paramref name="data"/>, joined by the report's saved table links rather than
    /// <see cref="DataSet.Relations"/>. Active rows (<see cref="DataRowState.Unchanged"/>,
    /// <see cref="DataRowState.Added"/> and <see cref="DataRowState.Modified"/>) are printed in
    /// table order using their current (or pending proposed) values;
    /// <see cref="DataRowState.Deleted"/> rows are skipped. Neither <paramref name="template"/>
    /// nor <paramref name="data"/> is mutated.
    /// </summary>
    public static async Task<PrintedReport> RenderAsync(byte[] template, DataSet data)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(data);
        using var payload = ToJson(data);
        return await PrintedReport.RenderAsync(template, payload.RootElement);
    }

    internal static JsonDocument ToJson(DataSet data)
    {
        ArgumentNullException.ThrowIfNull(data);

        int tableCount = data.Tables.Count;
        var tableNames = new string[tableCount];
        var tableColumns = new string[tableCount][];
        var seenTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long remainingCells = DataTableReport.MaxCells;
        for (int i = 0; i < tableCount; i++)
        {
            DataTable table = data.Tables[i];
            string name = table.TableName;
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException($"Table at index {i} needs a non-empty name.", nameof(data));
            if (!DataTableReport.IsValidUtf16(name))
                throw new ArgumentException($"Table at index {i} has an invalid UTF-16 name.", nameof(data));
            if (!seenTables.Add(name))
                throw new ArgumentException($"Duplicate table name '{name}'. Table names must be distinct without regard to letter case or namespace.", nameof(data));
            tableNames[i] = name;
            tableColumns[i] = DataTableReport.ValidateTable(table, ref remainingCells, nameof(data), name);
        }

        for (int i = 0; i < tableCount; i++)
        {
            string tableName = tableNames[i];
            foreach (string columnName in tableColumns[i])
            {
                if (FindTableQualifiedPrefix(columnName, tableNames) is { } matchedAlias)
                {
                    string bare = columnName[(matchedAlias.Length + 1)..];
                    string guidance = string.IsNullOrWhiteSpace(bare)
                        ? "Supply bare column names inside each DataTable without a table-alias prefix."
                        : $"Supply bare column names inside each DataTable (for example '{bare}') without a table-alias prefix.";
                    throw new ArgumentException(
                        $"Column '{columnName}' in table '{tableName}' is qualified with table alias '{matchedAlias}'. {guidance}",
                        nameof(data));
                }
            }
        }

        using var buffer = new MemoryStream();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteStartObject("tables");
        DataTableReport.CheckJsonSize(writer, nameof(data));

        for (int i = 0; i < tableCount; i++)
        {
            string name = tableNames[i];
            DataTableReport.CheckJsonRoom(writer, name.Length, nameof(data));
            writer.WritePropertyName(name);
            DataTableReport.CheckJsonSize(writer, nameof(data));
            DataTableReport.WriteTable(writer, data.Tables[i], tableColumns[i], nameof(data), name);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        if (buffer.Length > DataTableReport.MaxJsonBytes)
            throw new ArgumentException("Choose fewer rows or smaller values. Print preview data is limited to 8 MiB.", nameof(data));

        return JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
    }

    private static string? FindTableQualifiedPrefix(string columnName, string[] tableNames)
    {
        string? best = null;
        foreach (string alias in tableNames)
        {
            if (columnName.Length > alias.Length + 1 &&
                columnName[alias.Length] == '.' &&
                columnName.StartsWith(alias, StringComparison.OrdinalIgnoreCase) &&
                (best is null || alias.Length > best.Length))
            {
                best = alias;
            }
        }
        return best;
    }
}
