using System.Data;
using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;

namespace RptStudio.Printing;

// Both public entry points validate the complete schema before writing any cell.
// A single table is a flat row array. Only a DataSet carries names for saved table links.
internal static class TablePrintInput
{
    internal const long MaxCells = PrintData.MaxCells;
    internal const int MaxJsonBytes = PrintData.MaxJsonBytes;

    private static readonly DateOnly TimeOnlyBaseDate = new(1899, 12, 30);

    internal static JsonDocument FromTable(DataTable rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        long remainingCells = MaxCells;
        string[] columns = ValidateTable(rows, ref remainingCells, nameof(rows));
        return Encode(nameof(rows), writer => WriteTable(writer, rows, columns, nameof(rows)));
    }

    internal static JsonDocument FromDataSet(DataSet data)
    {
        var prepared = PrepareDataSet(data);
        return prepared.EncodeFlatTables();
    }

    internal static PreparedDataSet PrepareDataSet(DataSet data, IReadOnlyDictionary<string, DataSet>? subreports = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        long remainingCells = MaxCells;
        var mainSchema = ValidateDataSetSchema(data, ref remainingCells, nameof(data));
        List<(string Key, DataSet Data, ValidatedDataSet Schema)>? childSchemas = null;
        if (subreports is { Count: > 0 })
        {
            childSchemas = new(subreports.Count);
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in subreports)
            {
                if (string.IsNullOrWhiteSpace(entry.Key))
                    throw new ArgumentException("Subreport data key cannot be empty.", nameof(subreports));
                if (!IsValidUtf16(entry.Key))
                    throw new ArgumentException($"Subreport key '{entry.Key}' has an invalid UTF-16 name.", nameof(subreports));
                if (!seenKeys.Add(entry.Key))
                    throw new ArgumentException($"Duplicate data for subreport '{entry.Key}'.", nameof(subreports));
                if (entry.Value is null)
                    throw new ArgumentException($"DataSet for subreport '{entry.Key}' cannot be null.", nameof(subreports));
                childSchemas.Add((entry.Key, entry.Value, ValidateDataSetSchema(entry.Value, ref remainingCells, nameof(subreports))));
            }
        }

        long remainingJsonBytes = MaxJsonBytes;
        ChargeJsonBytes(2, ref remainingJsonBytes, nameof(data)); // {}
        bool hasSubreports = childSchemas is { Count: > 0 };
        if (hasSubreports)
        {
            ChargeJsonBytes(14, ref remainingJsonBytes, nameof(subreports)); // "subreports":{}
            if (mainSchema.TableNames.Length > 0)
                ChargeJsonBytes(12, ref remainingJsonBytes, nameof(data)); // "tables":{},
        }
        else
        {
            ChargeJsonBytes(11, ref remainingJsonBytes, nameof(data)); // "tables":{}
        }

        var main = EncodeValidatedDataSet(data, mainSchema, ref remainingJsonBytes, nameof(data));
        List<(string Key, EncodedTable[] Tables)>? childSets = null;
        if (hasSubreports)
        {
            childSets = new(childSchemas!.Count);
            for (int i = 0; i < childSchemas.Count; i++)
            {
                var (key, childData, schema) = childSchemas[i];
                long entryOverhead = (i > 0 ? 1 : 0) + JsonStringBytes(key) + 1 + 13; // ,"key":{"tables":{}}
                ChargeJsonBytes(entryOverhead, ref remainingJsonBytes, nameof(subreports));
                childSets.Add((key, EncodeValidatedDataSet(childData, schema, ref remainingJsonBytes, nameof(subreports))));
            }
        }
        return new PreparedDataSet(main, childSets);
    }

    private sealed record ValidatedDataSet(string[] TableNames, string[][] TableColumns, long[] TableCells);

    internal sealed record EncodedTable(string Name, byte[] Json, long ActiveCells);

    internal sealed class PreparedDataSet(EncodedTable[] mainTables, List<(string Key, EncodedTable[] Tables)>? subreportSets)
    {
        internal JsonDocument EncodeFlatTables() =>
            Encode("data", writer =>
            {
                writer.WriteStartObject();
                WriteEncodedTablesObject(writer, mainTables, "data");
                writer.WriteEndObject();
            });

        internal JsonDocument EncodeFor(ReportDefinition report)
        {
            var children = PrintData.ScopedSubreports(report).ToArray();
            var assigned = new HashSet<SubreportObject>();
            var explicitEntries = new List<(string Key, EncodedTable[] Tables)>();
            if (subreportSets is { Count: > 0 })
            {
                foreach (var (key, tables) in subreportSets)
                {
                    var matches = children.Where(c => PrintData.Matches(c.Placement, c.Scope, key)).ToArray();
                    if (matches.Length == 0)
                        throw new ArgumentException($"No subreport is named '{key}'.", "subreports");
                    var scopes = matches.Select(m => m.Scope).Distinct(StringComparer.Ordinal).ToArray();
                    if (scopes.Length > 1)
                        throw new ArgumentException($"Subreport key '{key}' matches multiple subreports. Use a structural scope such as '{scopes[0]}' or '{scopes[1]}'.", "subreports");
                    if (matches.Any(c => !assigned.Add(c.Placement)))
                        throw new ArgumentException($"Duplicate data for subreport '{key}'.", "subreports");
                    explicitEntries.Add((key, tables));
                }
            }

            var routedTargets = new List<(string Key, HashSet<string> Aliases)>();
            foreach (var scopeGroup in children.GroupBy(c => c.Scope, StringComparer.Ordinal))
            {
                var activeUnassigned = scopeGroup
                    .Where(c => !assigned.Contains(c.Placement) && !c.Placement.OnDemand &&
                        c.Placement.SuppressOverride != true && PrintData.TableAliases(c.Placement.Report!).Length > 0)
                    .ToArray();
                if (activeUnassigned.Length == 0) continue;

                var aliases = new HashSet<string>(PrintData.TableAliases(activeUnassigned[0].Placement.Report!), StringComparer.OrdinalIgnoreCase);
                if (!scopeGroup.Any(c => assigned.Contains(c.Placement)))
                {
                    foreach (var item in scopeGroup) assigned.Add(item.Placement);
                    routedTargets.Add((scopeGroup.Key, aliases));
                    continue;
                }

                // Another placement sharing this embedded scope has an explicit override.
                // Route remaining placements by their distinct placement names so PrintData.Read does not collide on the scope key.
                foreach (var item in activeUnassigned)
                {
                    if (assigned.Contains(item.Placement)) continue;
                    string candidate = item.Placement.SubreportName;
                    var candidateMatches = string.IsNullOrWhiteSpace(candidate) ? [] :
                        children.Where(c => PrintData.Matches(c.Placement, c.Scope, candidate)).ToArray();
                    if (candidateMatches.Length == 0 ||
                        !candidateMatches.Any(c => c.Placement == item.Placement) ||
                        candidateMatches.Any(c => c.Scope != scopeGroup.Key || assigned.Contains(c.Placement)))
                    {
                        throw new ArgumentException(
                            $"Subreport '{scopeGroup.Key}' has sibling placements that cannot be routed separately. Pass an explicit override for each placement or for '{scopeGroup.Key}'.",
                            "subreports");
                    }
                    foreach (var matched in candidateMatches) assigned.Add(matched.Placement);
                    routedTargets.Add((candidate, aliases));
                }
            }

            if (explicitEntries.Count == 0 && routedTargets.Count == 0)
                return EncodeFlatTables();

            var mainAliases = PrintData.TableAliases(report);
            var mainSet = new HashSet<string>(mainAliases, StringComparer.OrdinalIgnoreCase);
            var allChildAliases = children
                .Select(c => c.Placement.Report!)
                .Distinct()
                .SelectMany(PrintData.TableAliases)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var table in mainTables)
            {
                bool matched = mainSet.Contains(table.Name) || allChildAliases.Contains(table.Name);
                if (!matched)
                    throw new ArgumentException($"No saved table has the alias '{table.Name}'.", "data");
            }

            long remainingCells = MaxCells;
            var mainMatched = mainTables.Where(t => mainSet.Contains(t.Name)).ToArray();
            foreach (var t in mainMatched)
                ChargeCells(t.ActiveCells, ref remainingCells, "data");
            foreach (var (_, tables) in explicitEntries)
                foreach (var t in tables)
                    ChargeCells(t.ActiveCells, ref remainingCells, "subreports");
            var routedChildren = new List<(string Key, EncodedTable[] Tables)>(routedTargets.Count);
            foreach (var (key, aliases) in routedTargets)
            {
                var matched = mainTables.Where(t => aliases.Contains(t.Name)).ToArray();
                foreach (var t in matched)
                    ChargeCells(t.ActiveCells, ref remainingCells, "data");
                routedChildren.Add((key, matched));
            }

            return Encode("data", writer =>
            {
                writer.WriteStartObject();
                if (mainAliases.Length > 0 || mainMatched.Length > 0)
                    WriteEncodedTablesObject(writer, mainMatched, "data");

                writer.WriteStartObject("subreports");
                CheckJsonSize(writer, "data");
                foreach (var (key, tables) in explicitEntries)
                {
                    CheckJsonRoom(writer, key.Length, "subreports");
                    writer.WritePropertyName(key);
                    writer.WriteStartObject();
                    WriteEncodedTablesObject(writer, tables, "subreports");
                    writer.WriteEndObject();
                    CheckJsonSize(writer, "subreports");
                }
                foreach (var (key, tables) in routedChildren)
                {
                    CheckJsonRoom(writer, key.Length, "data");
                    writer.WritePropertyName(key);
                    writer.WriteStartObject();
                    WriteEncodedTablesObject(writer, tables, "data");
                    writer.WriteEndObject();
                    CheckJsonSize(writer, "data");
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
            });
        }
    }

    private static void ChargeCells(long cells, ref long remainingCells, string paramName)
    {
        if (cells > remainingCells)
            throw new ArgumentException("Choose fewer rows or columns. Print preview can contain up to two million cells.", paramName);
        remainingCells -= cells;
    }

    private static long JsonStringBytes(string value) =>
        JsonEncodedText.Encode(value).EncodedUtf8Bytes.Length + 2L;

    private static void ChargeJsonBytes(long bytes, ref long remainingJsonBytes, string paramName)
    {
        if (bytes > remainingJsonBytes)
            throw new ArgumentException("Choose fewer rows or smaller values. Print preview data is limited to 8 MiB.", paramName);
        remainingJsonBytes -= bytes;
    }

    private static void WriteEncodedTablesObject(Utf8JsonWriter writer, EncodedTable[] tables, string paramName)
    {
        writer.WriteStartObject("tables");
        CheckJsonSize(writer, paramName);
        foreach (var table in tables)
        {
            CheckJsonRoom(writer, table.Name.Length, paramName);
            writer.WritePropertyName(table.Name);
            CheckJsonRoom(writer, table.Json.Length, paramName);
            writer.WriteRawValue(table.Json, skipInputValidation: true);
            CheckJsonSize(writer, paramName);
        }
        writer.WriteEndObject();
        CheckJsonSize(writer, paramName);
    }

    private static ValidatedDataSet ValidateDataSetSchema(DataSet data, ref long remainingCells, string paramName)
    {
        int tableCount = data.Tables.Count;
        var tableNames = new string[tableCount];
        var tableColumns = new string[tableCount][];
        var tableCells = new long[tableCount];
        var seenTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < tableCount; i++)
        {
            DataTable table = data.Tables[i];
            string name = table.TableName;
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException($"Table at index {i} needs a non-empty name.", paramName);
            if (!IsValidUtf16(name))
                throw new ArgumentException($"Table at index {i} has an invalid UTF-16 name.", paramName);
            if (!seenTables.Add(name))
                throw new ArgumentException($"Duplicate table name '{name}'. Table names must be distinct without regard to letter case or namespace.", paramName);
            tableNames[i] = name;
            long before = remainingCells;
            tableColumns[i] = ValidateTable(table, ref remainingCells, paramName, name);
            tableCells[i] = before - remainingCells;
        }

        ValidateColumnNames(tableNames, tableColumns, paramName);
        return new ValidatedDataSet(tableNames, tableColumns, tableCells);
    }

    private static EncodedTable[] EncodeValidatedDataSet(DataSet data, ValidatedDataSet schema, ref long remainingJsonBytes, string paramName)
    {
        int tableCount = schema.TableNames.Length;
        var encoded = new EncodedTable[tableCount];
        for (int i = 0; i < tableCount; i++)
        {
            long propOverhead = (i > 0 ? 1 : 0) + JsonStringBytes(schema.TableNames[i]) + 1; // ,"Name":
            ChargeJsonBytes(propOverhead, ref remainingJsonBytes, paramName);
            using var buffer = new MemoryStream();
            using var writer = new Utf8JsonWriter(buffer);
            WriteTable(writer, data.Tables[i], schema.TableColumns[i], paramName, schema.TableNames[i]);
            writer.Flush();
            ChargeJsonBytes(buffer.Length, ref remainingJsonBytes, paramName);
            encoded[i] = new EncodedTable(schema.TableNames[i], buffer.ToArray(), schema.TableCells[i]);
        }
        return encoded;
    }

    // Wait for all aliases, including names of tables that follow the current one.
    private static void ValidateColumnNames(string[] tableNames, string[][] tableColumns, string paramName)
    {
        for (int i = 0; i < tableNames.Length; i++)
        {
            foreach (string columnName in tableColumns[i])
            {
                if (FindTableQualifiedPrefix(columnName, tableNames) is not { } matchedAlias) continue;

                string bare = columnName[(matchedAlias.Length + 1)..];
                string guidance = string.IsNullOrWhiteSpace(bare)
                    ? "Supply bare column names inside each DataTable without a table-alias prefix."
                    : $"Supply bare column names inside each DataTable (for example '{bare}') without a table-alias prefix.";
                throw new ArgumentException(
                    $"Column '{columnName}' in table '{tableNames[i]}' is qualified with table alias '{matchedAlias}'. {guidance}",
                    paramName);
            }
        }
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

    private static JsonDocument Encode(string paramName, Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using var writer = new Utf8JsonWriter(buffer);
        write(writer);
        writer.Flush();
        CheckJsonSize(writer, paramName);
        return JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
    }

    private static string[] ValidateTable(DataTable rows, ref long remainingCells, string paramName, string? tableName = null)
    {
        int columnCount = rows.Columns.Count;
        var columns = new string[columnCount];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int c = 0; c < columnCount; c++)
        {
            DataColumn column = rows.Columns[c];
            string name = column.ColumnName;
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException(tableName is null
                    ? $"Column at index {c} needs a non-empty name."
                    : $"Column at index {c} in table '{tableName}' needs a non-empty name.", paramName);
            if (!IsValidUtf16(name))
                throw new ArgumentException(tableName is null
                    ? $"Column at index {c} has an invalid UTF-16 name."
                    : $"Column at index {c} in table '{tableName}' has an invalid UTF-16 name.", paramName);
            if (!seen.Add(name))
                throw new ArgumentException(tableName is null
                    ? $"Duplicate column name '{name}'. Column names must be distinct without regard to letter case."
                    : $"Duplicate column name '{name}' in table '{tableName}'. Column names must be distinct without regard to letter case.", paramName);
            if (!IsSupportedColumnType(column.DataType))
                throw new ArgumentException(tableName is null
                    ? $"Unsupported column type '{column.DataType.FullName ?? column.DataType.Name}' for column '{name}'."
                    : $"Unsupported column type '{column.DataType.FullName ?? column.DataType.Name}' for column '{name}' in table '{tableName}'.", paramName);
            columns[c] = name;
        }

        long activeRowCount = 0;
        for (int r = 0; r < rows.Rows.Count; r++)
        {
            if (rows.Rows[r].RowState is not (DataRowState.Deleted or DataRowState.Detached))
                activeRowCount++;
        }
        long width = Math.Max(1, columnCount);
        if (activeRowCount > remainingCells / width)
            throw new ArgumentException("Choose fewer rows or columns. Print preview can contain up to two million cells.", paramName);
        remainingCells -= activeRowCount * width;
        return columns;
    }

    private static void WriteTable(Utf8JsonWriter writer, DataTable rows, string[] columns, string paramName, string? tableName = null)
    {
        int columnCount = columns.Length;
        long activeRows = 0;
        writer.WriteStartArray();
        CheckJsonSize(writer, paramName);
        for (int r = 0; r < rows.Rows.Count; r++)
        {
            DataRow row = rows.Rows[r];
            if (row.RowState is DataRowState.Deleted or DataRowState.Detached) continue;

            activeRows++;

            writer.WriteStartObject();
            for (int c = 0; c < columnCount; c++)
            {
                string name = columns[c];
                CheckJsonRoom(writer, name.Length, paramName);
                writer.WritePropertyName(name);
                CheckJsonSize(writer, paramName);
                object? value = row[c];
                if (value is null || value == DBNull.Value)
                    writer.WriteNullValue();
                else
                    WriteValue(writer, value, name, activeRows, paramName, tableName);

                CheckJsonSize(writer, paramName);
            }
            writer.WriteEndObject();
            CheckJsonSize(writer, paramName);
        }
        writer.WriteEndArray();
        CheckJsonSize(writer, paramName);
    }

    private static void CheckJsonSize(Utf8JsonWriter writer, string paramName) =>
        CheckJsonRoom(writer, 0, paramName);

    private static void CheckJsonRoom(Utf8JsonWriter writer, int incomingChars, string paramName)
    {
        if (incomingChars > MaxJsonBytes - (writer.BytesCommitted + writer.BytesPending))
            throw new ArgumentException("Choose fewer rows or smaller values. Print preview data is limited to 8 MiB.", paramName);
    }

    private static bool IsSupportedColumnType(Type type) =>
        type == typeof(string) ||
        type == typeof(bool) ||
        type == typeof(byte) ||
        type == typeof(sbyte) ||
        type == typeof(short) ||
        type == typeof(ushort) ||
        type == typeof(int) ||
        type == typeof(uint) ||
        type == typeof(long) ||
        type == typeof(ulong) ||
        type == typeof(decimal) ||
        type == typeof(double) ||
        type == typeof(float) ||
        type == typeof(DateTime) ||
        type == typeof(DateOnly) ||
        type == typeof(TimeOnly);

    private static void WriteValue(Utf8JsonWriter writer, object value, string columnName, long rowNumber, string paramName, string? tableName)
    {
        switch (value)
        {
            case string text:
                if (!IsValidUtf16(text))
                    throw new ArgumentException(FormatCellError(tableName, columnName, rowNumber, "contains an invalid UTF-16 surrogate character."), paramName);
                CheckJsonRoom(writer, text.Length, paramName);
                writer.WriteStringValue(text);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case byte n:
                writer.WriteNumberValue(n);
                break;
            case sbyte n:
                writer.WriteNumberValue(n);
                break;
            case short n:
                writer.WriteNumberValue(n);
                break;
            case ushort n:
                writer.WriteNumberValue(n);
                break;
            case int n:
                writer.WriteNumberValue(n);
                break;
            case uint n:
                writer.WriteNumberValue(n);
                break;
            case long n:
                writer.WriteNumberValue(n);
                break;
            case ulong n:
                writer.WriteNumberValue(n);
                break;
            case decimal n:
                writer.WriteNumberValue(n);
                break;
            case double n:
                writer.WriteNumberValue(ToExactDecimal(n, columnName, rowNumber, paramName, tableName));
                break;
            case float n:
                writer.WriteNumberValue(ToExactDecimal(n, columnName, rowNumber, paramName, tableName));
                break;
            case DateTime dt:
                writer.WriteStringValue(FormatDateTime(dt));
                break;
            case DateOnly date:
                writer.WriteStringValue(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                break;
            case TimeOnly time:
                writer.WriteStringValue(FormatDateTime(TimeOnlyBaseDate.ToDateTime(time)));
                break;
            default:
                throw new ArgumentException(tableName is null
                    ? $"Unsupported value type '{value.GetType().FullName ?? value.GetType().Name}' for column '{columnName}' on row {rowNumber}."
                    : $"Unsupported value type '{value.GetType().FullName ?? value.GetType().Name}' for column '{columnName}' in table '{tableName}' on row {rowNumber}.", paramName);
        }
    }

    private static string FormatCellError(string? tableName, string columnName, long rowNumber, string detail) =>
        tableName is null
            ? $"Column '{columnName}' on row {rowNumber} {detail}"
            : $"Column '{columnName}' in table '{tableName}' on row {rowNumber} {detail}";

    private static decimal ToExactDecimal(double value, string columnName, long rowNumber, string paramName, string? tableName)
    {
        if (!double.IsFinite(value))
            throw new ArgumentException(FormatCellError(tableName, columnName, rowNumber, "contains a non-finite number."), paramName);
        if (value == 0d) return 0m;
        string text = value.ToString(CultureInfo.InvariantCulture);
        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal exact) || (double)exact != value)
            throw new ArgumentException(FormatCellError(tableName, columnName, rowNumber, "contains a floating-point value outside the exact decimal range supported by print preview."), paramName);
        return exact;
    }

    private static decimal ToExactDecimal(float value, string columnName, long rowNumber, string paramName, string? tableName)
    {
        if (!float.IsFinite(value))
            throw new ArgumentException(FormatCellError(tableName, columnName, rowNumber, "contains a non-finite number."), paramName);
        if (value == 0f) return 0m;
        string text = value.ToString(CultureInfo.InvariantCulture);
        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal exact) || (float)exact != value)
            throw new ArgumentException(FormatCellError(tableName, columnName, rowNumber, "contains a floating-point value outside the exact decimal range supported by print preview."), paramName);
        return exact;
    }

    private static string FormatDateTime(DateTime dt) =>
        dt.Ticks % TimeSpan.TicksPerSecond == 0
            ? dt.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)
            : dt.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);

    private static bool IsValidUtf16(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (!char.IsSurrogate(ch)) continue;
            if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
                continue;
            }
            return false;
        }
        return true;
    }
}
