using System.Data;
using System.Globalization;
using System.Text.Json;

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
        ArgumentNullException.ThrowIfNull(data);

        int tableCount = data.Tables.Count;
        var tableNames = new string[tableCount];
        var tableColumns = new string[tableCount][];
        var seenTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long remainingCells = MaxCells;
        for (int i = 0; i < tableCount; i++)
        {
            DataTable table = data.Tables[i];
            string name = table.TableName;
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException($"Table at index {i} needs a non-empty name.", nameof(data));
            if (!IsValidUtf16(name))
                throw new ArgumentException($"Table at index {i} has an invalid UTF-16 name.", nameof(data));
            if (!seenTables.Add(name))
                throw new ArgumentException($"Duplicate table name '{name}'. Table names must be distinct without regard to letter case or namespace.", nameof(data));
            tableNames[i] = name;
            tableColumns[i] = ValidateTable(table, ref remainingCells, nameof(data), name);
        }

        ValidateColumnNames(tableNames, tableColumns, nameof(data));

        return Encode(nameof(data), writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("tables");
            CheckJsonSize(writer, nameof(data));

            for (int i = 0; i < tableCount; i++)
            {
                string name = tableNames[i];
                CheckJsonRoom(writer, name.Length, nameof(data));
                writer.WritePropertyName(name);
                CheckJsonSize(writer, nameof(data));
                WriteTable(writer, data.Tables[i], tableColumns[i], nameof(data), name);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        });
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
