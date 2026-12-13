using System.Data;
using System.Globalization;
using System.Text.Json;

namespace RptStudio.Printing;

/// <summary>
/// Prints an existing native report from one in-memory <see cref="DataTable"/>
/// using the flat JSON row semantics of <see cref="PrintedReport.RenderAsync"/>.
/// </summary>
public static class DataTableReport
{
    internal const long MaxCells = 2_000_000;
    internal const int MaxJsonBytes = 8 * 1024 * 1024;

    private static readonly DateOnly TimeOnlyBaseDate = new(1899, 12, 30);

    /// <summary>
    /// Renders <paramref name="template"/> from a single flat <see cref="DataTable"/>.
    /// Rows in <see cref="DataRowState.Unchanged"/>, <see cref="DataRowState.Added"/> and
    /// <see cref="DataRowState.Modified"/> states are printed in table order using their current values;
    /// <see cref="DataRowState.Deleted"/> rows are skipped. Neither <paramref name="template"/>
    /// nor <paramref name="rows"/> is mutated.
    /// </summary>
    public static async Task<PrintedReport> RenderAsync(byte[] template, DataTable rows)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(rows);
        using var data = ToJson(rows);
        return await PrintedReport.RenderAsync(template, data.RootElement);
    }

    internal static JsonDocument ToJson(DataTable rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        int columnCount = rows.Columns.Count;
        var columns = new string[columnCount];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int c = 0; c < columnCount; c++)
        {
            DataColumn column = rows.Columns[c];
            string name = column.ColumnName;
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException($"Column at index {c} needs a non-empty name.", nameof(rows));
            if (!IsValidUtf16(name))
                throw new ArgumentException($"Column at index {c} has an invalid UTF-16 name.", nameof(rows));
            if (!seen.Add(name))
                throw new ArgumentException($"Duplicate column name '{name}'. Column names must be distinct without regard to letter case.", nameof(rows));
            if (!IsSupportedColumnType(column.DataType))
                throw new ArgumentException($"Unsupported column type '{column.DataType.FullName ?? column.DataType.Name}' for column '{name}'.", nameof(rows));
            columns[c] = name;
        }

        long activeRowCount = 0;
        for (int r = 0; r < rows.Rows.Count; r++)
        {
            if (rows.Rows[r].RowState is not (DataRowState.Deleted or DataRowState.Detached))
                activeRowCount++;
        }
        long width = Math.Max(1, columnCount);
        if (activeRowCount > MaxCells / width)
            throw new ArgumentException("Choose fewer rows or columns. Print preview can contain up to two million cells.", nameof(rows));

        long activeRows = 0;
        using var buffer = new MemoryStream();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartArray();
        for (int r = 0; r < rows.Rows.Count; r++)
        {
            DataRow row = rows.Rows[r];
            if (row.RowState is DataRowState.Deleted or DataRowState.Detached) continue;

            activeRows++;

            writer.WriteStartObject();
            for (int c = 0; c < columnCount; c++)
            {
                string name = columns[c];
                writer.WritePropertyName(name);
                object? value = row[c];
                if (value is null || value == DBNull.Value)
                    writer.WriteNullValue();
                else
                    WriteValue(writer, value, name, activeRows);

                if (writer.BytesCommitted + writer.BytesPending > MaxJsonBytes)
                    throw new ArgumentException("Choose fewer rows or smaller values. Print preview data is limited to 8 MiB.", nameof(rows));
            }
            writer.WriteEndObject();
            if (writer.BytesCommitted + writer.BytesPending > MaxJsonBytes)
                throw new ArgumentException("Choose fewer rows or smaller values. Print preview data is limited to 8 MiB.", nameof(rows));
        }
        writer.WriteEndArray();
        writer.Flush();
        if (buffer.Length > MaxJsonBytes)
            throw new ArgumentException("Choose fewer rows or smaller values. Print preview data is limited to 8 MiB.", nameof(rows));

        return JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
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

    private static void WriteValue(Utf8JsonWriter writer, object value, string columnName, long rowNumber)
    {
        switch (value)
        {
            case string text:
                if (!IsValidUtf16(text))
                    throw new ArgumentException($"Column '{columnName}' on row {rowNumber} contains an invalid UTF-16 surrogate character.");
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
                writer.WriteNumberValue(ToExactDecimal(n, columnName, rowNumber));
                break;
            case float n:
                writer.WriteNumberValue(ToExactDecimal(n, columnName, rowNumber));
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
                throw new ArgumentException($"Unsupported value type '{value.GetType().FullName ?? value.GetType().Name}' for column '{columnName}' on row {rowNumber}.");
        }
    }

    private static decimal ToExactDecimal(double value, string columnName, long rowNumber)
    {
        if (!double.IsFinite(value))
            throw new ArgumentException($"Column '{columnName}' on row {rowNumber} contains a non-finite number.");
        if (value == 0d) return 0m;
        string text = value.ToString(CultureInfo.InvariantCulture);
        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal exact) || (double)exact != value)
            throw new ArgumentException($"Column '{columnName}' on row {rowNumber} contains a floating-point value outside the exact decimal range supported by print preview.");
        return exact;
    }

    private static decimal ToExactDecimal(float value, string columnName, long rowNumber)
    {
        if (!float.IsFinite(value))
            throw new ArgumentException($"Column '{columnName}' on row {rowNumber} contains a non-finite number.");
        if (value == 0f) return 0m;
        string text = value.ToString(CultureInfo.InvariantCulture);
        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal exact) || (float)exact != value)
            throw new ArgumentException($"Column '{columnName}' on row {rowNumber} contains a floating-point value outside the exact decimal range supported by print preview.");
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
