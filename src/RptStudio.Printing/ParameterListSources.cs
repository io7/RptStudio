using System.Globalization;
using System.Text;
using RptStudio.Core;

namespace RptStudio.Printing;

/// <summary>
/// Where a parameter's list of values comes from: the text of a CSV file that the editor read, a SQLite table, or a SQL
/// Server table or view. The editor host supplies the connection for this one request. The report never stores it.
/// </summary>
public sealed record ParameterListSource
{
    public string? Csv { get; init; }
    /// <summary>The file's name for messages. A folder is left out.</summary>
    public string? FileName { get; init; }
    public string? Sqlite { get; init; }
    public string? Table { get; init; }
    public SqlServerDatabase? SqlServer { get; init; }
    public SqlServerObject? Object { get; init; }
    public string? ValueColumn { get; init; }
    public string? LabelColumn { get; init; }
}

/// <summary>
/// Fill the dialog's list: its current rows, Append or Replace, its default value for the message, and one source. The
/// dialog's minimum and maximum value and length, when it has them, apply to every new value.
/// </summary>
public sealed record ParameterListRequest(string Type, ParameterListValue[]? Current, bool Replace, string? DefaultValue, ParameterListSource Source)
{
    public string? MinValue { get; init; }
    public string? MaxValue { get; init; }
    public int? MinLength { get; init; }
    public int? MaxLength { get; init; }
}

public static class ParameterListSources
{
    public static ParameterListResult Fill(ParameterListRequest request)
    {
        var source = request?.Source ?? throw new ArgumentException("Choose a source for the list of values.");
        int kinds = (source.Csv != null ? 1 : 0) + (source.Sqlite != null ? 1 : 0) + (source.SqlServer != null ? 1 : 0);
        if (kinds != 1) throw new ArgumentException("Choose one source for the list of values.");
        // Every refusal says that the dialog keeps its list.
        const string unchanged = "The list is unchanged.";
        try { return Read(request, source); }
        catch (ArgumentException e) when (!e.Message.EndsWith(unchanged, StringComparison.Ordinal))
        {
            throw new ArgumentException(e.Message + " " + unchanged, e);
        }
        catch (InvalidDataException e) when (!e.Message.EndsWith(unchanged, StringComparison.Ordinal))
        {
            throw new InvalidDataException(e.Message + " " + unchanged, e);
        }
    }

    private static ParameterListResult Read(ParameterListRequest request, ParameterListSource source)
    {
        IReadOnlyList<ParameterListRow> rows;
        string name;
        if (source.Csv != null)
        {
            if (Encoding.UTF8.GetByteCount(source.Csv) > ParameterValueLists.MaxFileBytes) throw TooLarge();
            name = Path.GetFileName(source.FileName ?? "") is { Length: > 0 } file ? file : "The file";
            rows = ParameterValueLists.ReadCsv(source.Csv);
        }
        else if (source.Sqlite != null)
        {
            name = source.Table + "." + source.ValueColumn;
            rows = SqliteRows(source.Sqlite, source.Table, source.ValueColumn, source.LabelColumn, request.Type);
        }
        else
        {
            name = source.Object?.Name + "." + source.ValueColumn;
            rows = SqlServerReportSource.ValueRows(source.SqlServer!, source.Object, source.ValueColumn, source.LabelColumn, request.Type);
        }
        return ParameterValueLists.Merge(request.Type, request.Current, rows, request.Replace, name, request.DefaultValue,
            new(request.MinValue, request.MaxValue, request.MinLength, request.MaxLength));
    }

    internal const int ReadLimit = 2 * ParameterValueLists.MaxValues + 1;

    internal static ArgumentException TooLarge() =>
        new($"Choose a file of {ParameterValueLists.MaxFileBytes / (1024 * 1024)} MiB or less. The list is unchanged.");

    // Recheck the chosen table and columns against the file before reading it. Every identifier
    // in the query comes from the database's own schema.
    internal static IReadOnlyList<ParameterListRow> SqliteRows(string path, string? table, string? valueColumn, string? labelColumn, string type)
    {
        var source = SqliteReportSource.Inspect(path).Tables.SingleOrDefault(t => t.Name == table);
        var value = source?.Columns.SingleOrDefault(c => c.Name == valueColumn);
        var label = labelColumn == null ? null : source?.Columns.SingleOrDefault(c => c.Name == labelColumn);
        if (source == null || value == null || labelColumn != null && label == null)
            throw new InvalidDataException("The table or its columns have changed. Choose the table again.");
        using var connection = SqlitePreviewData.LocalDatabase(path);
        SqlitePreviewData.OpenReadOnly(connection);
        using var transaction = connection.BeginTransaction(deferred: true);
        using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = ValuesQuery(source.Name, value.Name, label?.Name);
        using var reader = query.ExecuteReader();
        return Read(reader, label != null, type);
    }

    // Group by the exact text, so that a column whose collation ignores case or trailing spaces still gives each spelling
    // and each label of a key. Rows without a value come last, so the limit counts only values.
    // Two spellings can still be one key of the parameter's type ("1" and "1 " as numbers), so the query reads up to
    // twice the limit, and the list counts the keys.
    internal static string ValuesQuery(string table, string value, string? label)
    {
        static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
        string columns = Quote(value), groups = Quote(value) + " COLLATE BINARY", order = Quote(value);
        if (label != null) columns += ", " + Quote(label);
        if (label != null && label != value)
        {
            groups += ", " + Quote(label) + " COLLATE BINARY";
            order = columns;
        }
        return $"SELECT {columns} FROM main.{Quote(table)} GROUP BY {groups} ORDER BY {Quote(value)} IS NULL, {order} " +
            $"LIMIT {ReadLimit}";
    }

    internal static IReadOnlyList<ParameterListRow> Read(System.Data.Common.DbDataReader reader, bool labelled, string type,
        Func<int, object?, object?>? convert = null)
    {
        var rows = new List<ParameterListRow>();
        int read = 0, values = 0;
        while (reader.Read())
        {
            string where = "row " + (++read).ToString(CultureInfo.InvariantCulture);
            object? Cell(int column)
            {
                object? cell = reader.GetValue(column);
                if (convert == null) return cell;
                return convert(column, cell);
            }
            // A row without a value is left out, whatever its label holds.
            string? value = Text(Cell(0), type, where);
            if (value == null)
            {
                rows.Add(new(null, null, where));
                continue;
            }
            if (++values >= ReadLimit)
                throw new ArgumentException($"The source gives more than {(ReadLimit - 1).ToString("N0", CultureInfo.InvariantCulture)} different rows. " +
                    $"A list of values can hold up to {ParameterValueLists.MaxValues.ToString("N0", CultureInfo.InvariantCulture)} values. The list is unchanged.");
            string? description = null;
            if (labelled) description = Text(Cell(1), "String", where, label: true);
            rows.Add(new(value, description, where));
        }
        return rows;
    }

    /// <summary>
    /// A database value in the invariant text of the parameter dialog. A value that would lose part of itself, such as
    /// fractions of a second, is refused rather than rounded. The parameter type then checks the text.
    /// </summary>
    internal static string? Text(object? value, string type, string where, bool label = false)
    {
        var invariant = CultureInfo.InvariantCulture;
        switch (value)
        {
            case null or DBNull: return null;
            case string text: return text;
            case bool flag: return flag ? "true" : "false";
            case sbyte or byte or short or ushort or int or uint or long or ulong or decimal:
                return ((IFormattable)value).ToString(null, invariant);
            case double or float:
                return Convert.ToDouble(value, invariant).ToString("R", invariant);
            case Guid id: return id.ToString("D");
            case DateTime moment:
                if (label) return moment.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFF", invariant).TrimEnd('.');
                if (moment.Ticks % TimeSpan.TicksPerSecond != 0) throw Fraction(where);
                if (moment.TimeOfDay == TimeSpan.Zero && type != "DateTime") return moment.ToString("yyyy-MM-dd", invariant);
                return moment.ToString("yyyy-MM-ddTHH:mm:ss", invariant);
            case TimeSpan span when span >= TimeSpan.Zero && span < TimeSpan.FromDays(1):
                if (label) return span.ToString(@"hh\:mm\:ss\.FFFFFFF", invariant).TrimEnd('.');
                if (span.Ticks % TimeSpan.TicksPerSecond != 0) throw Fraction(where);
                return span.ToString(@"hh\:mm\:ss", invariant);
            default:
                throw new ArgumentException($"RptStudio cannot read the {(label ? "label" : "value")} on {where} of this column. Choose a column of text, numbers or dates.");
        }

        static ArgumentException Fraction(string where) =>
            new($"The value on {where} has fractions of a second. A parameter value keeps whole seconds. The list is unchanged.");
    }
}
