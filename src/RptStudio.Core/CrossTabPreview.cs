using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model.Objects;

namespace RptStudio.Core;

public sealed record CrossTabPreview(IReadOnlyList<string> Headers, IReadOnlyList<string[]> Rows)
{
    private sealed class Accumulator
    {
        private decimal sum, min, max;
        private int count;

        public void Add(JsonElement value, string fn)
        {
            if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return;
            if (fn == "Count") { count++; return; }
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out decimal n))
                throw new ArgumentException("The summary field must contain JSON numbers.");
            min = count == 0 ? n : Math.Min(min, n);
            max = count == 0 ? n : Math.Max(max, n);
            if (fn is "Sum" or "Average") sum = checked(sum + n);
            count++;
        }

        public decimal? Result(string fn) => fn switch
        {
            "Count" => count,
            _ when count == 0 => null,
            "Sum" => sum,
            "Average" => sum / count,
            "Minimum" => min,
            "Maximum" => max,
            _ => throw new ArgumentException("This summary function is unsupported.")
        };
    }

    /// <summary>Evaluate the selected measure against caller-supplied rows. The report is never connected to a database.</summary>
    public static CrossTabPreview Build(CrossTabDefinition grid, string json, int measureIndex = 0) =>
        Build(grid, json, measureIndex, null);

    internal static CrossTabPreview Build(CrossTabDefinition grid, string json, int measureIndex, ReportLayout? layout)
    {
        if ((uint)measureIndex >= grid.Measures.Count) throw new ArgumentException("Choose an available cross-tab measure.");
        var measure = grid.Measures[measureIndex];
        if (measure.Function is not ("Sum" or "Average" or "Count" or "Minimum" or "Maximum"))
            throw new ArgumentException("This summary function is unsupported.");
        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("input", out var input)) data = input;
        var reportDate = RecordFormulas.ReportDate(data);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("rows", out var supplied)) data = supplied;
        if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() > 5000)
            throw new ArgumentException("Choose a JSON array of up to 5,000 rows.");
        var rows = new SortedDictionary<Group, int>();
        var columns = new SortedDictionary<Group, int>();
        var values = new Dictionary<(int? Row, int? Column), Accumulator>();
        var formats = new Dictionary<(int RowLevel, int ColumnLevel), string>();
        foreach (var cell in grid.CellLayouts)
        {
            if (grid.SummaryFormat(cell, measureIndex)?.FormatString is { Length: > 0 } format
                && format.IndexOfAny(['0', '#']) >= 0 && !format.Contains(ObjectFormat.CurrencySymbolStandIn))
                formats.TryAdd((cell.RowLevel, cell.ColumnLevel), format);
        }
        var culture = CultureInfo.InvariantCulture;
        if (grid.NumberLanguage is { } language)
        {
            try { culture = CultureInfo.GetCultureInfo(language); }
            catch (CultureNotFoundException) { /* A runtime with invariant globalization can still preview the grid. */ }
        }
        var formulaFields = grid.Rows.Concat(grid.Columns).Select(axis => axis.Field).Append(measure.Field)
            .Where(field => field.StartsWith('@')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var row in RecordFormulas.Project(data.EnumerateArray(), layout, formulaFields, reportDate))
        {
            if (row.ValueKind != JsonValueKind.Object) throw new ArgumentException("Every preview row must be a JSON object.");
            int y = Index(rows, Axis(row, grid.Rows));
            int x = Index(columns, Axis(row, grid.Columns));
            if ((long)rows.Count * columns.Count > 4096) throw new ArgumentException("The preview exceeds 4,096 cells.");
            var value = Field(row, measure.Field);
            Add(y, x, value); Add(y, null, value); Add(null, x, value); Add(null, null, value);
        }

        var headers = new List<string> { string.Join(" / ", grid.Rows.Select(a => a.Field)) };
        headers.AddRange(columns.Keys.Select(group => group.Label));
        if (grid.Options.RowGrandTotals) headers.Add("Total");
        var result = rows.Select(r => MakeRow(r.Value, r.Key.Label)).ToList();
        if (grid.Options.ColumnGrandTotals) result.Add(MakeRow(null, "Total"));
        return new(headers, result);

        static int Index(SortedDictionary<Group, int> groups, Group key)
        {
            if (!groups.TryGetValue(key, out int index)) groups.Add(key, index = groups.Count);
            return index;
        }
        void Add(int? row, int? column, JsonElement value)
        {
            if (!values.TryGetValue((row, column), out var acc)) values[(row, column)] = acc = new();
            try { acc.Add(value, measure.Function); }
            catch (OverflowException) { throw new ArgumentException("The numeric total exceeds the supported range."); }
        }
        string[] MakeRow(int? row, string label)
        {
            var line = new List<string> { label };
            foreach (var index in columns.Values) line.Add(Formatted(row, index));
            if (grid.Options.RowGrandTotals) line.Add(Formatted(row, null));
            return line.ToArray();
        }
        string Formatted(int? row, int? column)
        {
            int rowLevel = row.HasValue ? grid.Rows.Count : 0;
            int columnLevel = column.HasValue ? grid.Columns.Count : 0;
            formats.TryGetValue((rowLevel, columnLevel), out var format);
            values.TryGetValue((row, column), out var acc);
            decimal? result = acc?.Result(measure.Function);
            if (result == null && (acc != null || (row.HasValue && column.HasValue))
                && format != null && measure.Function is "Sum" or "Count")
                result = 0;
            return result?.ToString(format ?? "G29", culture) ?? "";
        }
    }

    // Keep typed group values: numeric 2 sorts before 10 and text "2" is a distinct group.
    private sealed class Group(object?[] parts) : IComparable<Group>
    {
        private readonly object?[] values = parts;
        public string Label => string.Join(" / ", values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)));

        public int CompareTo(Group? other)
        {
            if (other == null) return 1;
            for (int i = 0; i < values.Length; i++)
            {
                var a = values[i];
                var b = other.values[i];
                int result = (a, b) switch
                {
                    (decimal x, decimal y) => x.CompareTo(y),
                    (string x, string y) => StringComparer.Ordinal.Compare(x, y),
                    (bool x, bool y) => x.CompareTo(y),
                    _ => Convert.GetTypeCode(a).CompareTo(Convert.GetTypeCode(b))
                };
                if (result != 0) return result;
            }
            return 0;
        }
    }

    private static Group Axis(JsonElement row, IReadOnlyList<CrossTabAxis> axes)
    {
        var values = new object?[axes.Count];
        for (int i = 0; i < axes.Count; i++)
        {
            var axis = axes[i];
            var cell = Field(row, axis.Field);
            if (cell.ValueKind == JsonValueKind.Null) continue;
            if (axis.Period == "Monthly")
            {
                string? text = cell.ValueKind == JsonValueKind.String ? cell.GetString() : null;
                if (text == null || !DateOnly.TryParseExact(text[..Math.Min(10, text.Length)],
                    new[] { "yyyy-MM-dd", "yyyy-MM" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    throw new ArgumentException("Monthly groups require ISO dates (YYYY-MM-DD) or months (YYYY-MM).");
                values[i] = day.ToString("yyyy-MM", CultureInfo.InvariantCulture);
                continue;
            }
            values[i] = cell.ValueKind switch
            {
                JsonValueKind.String => cell.GetString(),
                JsonValueKind.Number when cell.TryGetDecimal(out decimal n) => n,
                JsonValueKind.True or JsonValueKind.False => cell.GetBoolean(),
                _ => throw new ArgumentException("Group fields must contain text, numbers, booleans or null.")
            };
        }
        return new(values);
    }

    private static JsonElement Field(JsonElement row, string field)
    {
        if (row.TryGetProperty(field, out var exact)) return exact;
        string shortName = field[(field.LastIndexOf('.') + 1)..];
        if (shortName != field && row.TryGetProperty(shortName, out var shortValue)) return shortValue;
        throw new ArgumentException($"Preview data is missing the field '{field}'.");
    }
}
