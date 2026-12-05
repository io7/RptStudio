using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;

namespace RptStudio.Core;

// A report's database schema determines which JSON strings are dates and which
// unqualified names can be resolved to a single table.
internal sealed class FormulaInputs
{
    private const string DateTimeFormat = "yyyy-MM-dd HH:mm:ss";
    private readonly Dictionary<string, string> dateFormats = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> aliases = new(StringComparer.OrdinalIgnoreCase);

    internal static IEnumerable<(string Table, string Column, string Type)> Columns(ReportDefinition report) =>
        report.DataSources.SelectMany(s => s.Tables).SelectMany(t => t.Columns.Select(c =>
            (t.Alias.Length > 0 ? t.Alias : t.Name, c.Name, c.DataType)))
            .Concat(report.Fields.OfType<DatabaseField>().Select(f => (f.TableName, f.ColumnName, f.DataType)));

    internal FormulaInputs(ReportDefinition report)
    {
        var nativeDates = report.Fields.OfType<DatabaseField>().Where(f => f.DataType == "DateTime")
            .GroupBy(f => f.TableName.Length == 0 ? f.ColumnName : f.TableName + "." + f.ColumnName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.All(f => f.DateOnly) ? "yyyy-MM-dd" : g.All(f => f.TimeOnly) ? "HH:mm:ss" : DateTimeFormat,
                StringComparer.OrdinalIgnoreCase);
        foreach (var group in Columns(report).GroupBy(c => c.Column, StringComparer.OrdinalIgnoreCase))
        {
            var tables = group.Where(c => c.Table.Length > 0).GroupBy(c => c.Table, StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var table in tables)
            {
                string name = table.Key + "." + group.Key;
                if (table.All(c => c.Type == "DateTime")) dateFormats[name] = nativeDates.GetValueOrDefault(name, DateTimeFormat);
            }
            if (tables.Length == 1) aliases[group.Key] = tables[0].Key + "." + group.Key;
            if (group.All(c => c.Type == "DateTime"))
                dateFormats[group.Key] = tables.Length == 1 ? dateFormats[aliases[group.Key]] : nativeDates.GetValueOrDefault(group.Key, DateTimeFormat);
        }
    }

    internal JsonElement Bind(JsonElement record)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in record.EnumerateObject())
        {
            var value = field.Value;
            if (dateFormats.TryGetValue(field.Name, out var format) && value.ValueKind == JsonValueKind.String)
            {
                if (!value.TryGetDateTime(out var date))
                    throw new ArgumentException($"Use an ISO date for '{field.Name}'.");
                value = JsonSerializer.SerializeToElement(new { date = date.ToString(format, CultureInfo.InvariantCulture) });
            }
            if (!fields.TryAdd(field.Name, value)) throw new ArgumentException($"Duplicate input field '{field.Name}'.");
        }
        foreach (var field in record.EnumerateObject())
            if (aliases.TryGetValue(field.Name, out var qualified)) fields.TryAdd(qualified, fields[field.Name]);
        return JsonSerializer.SerializeToElement(fields);
    }
}

internal static class RecordFormulas
{
    internal static DateOnly ReportDate(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("reportDate", out var value))
            return DateOnly.FromDateTime(DateTime.Today);
        if (value.ValueKind != JsonValueKind.String || !DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new ArgumentException("Use YYYY-MM-DD for reportDate.");
        return date;
    }

    // Keep supplied values (including null and exact decimals). For missing
    // fields, evaluate the template's named formulas with this record's inputs.
    internal static IEnumerable<JsonElement> Project(IEnumerable<JsonElement> records, ReportLayout? layout,
        IReadOnlyList<string> fields, DateOnly reportDate, Action<int, string, string>? onFieldError = null)
    {
        if (layout == null || fields.Count == 0) return records;
        return ProjectRows();

        IEnumerable<JsonElement> ProjectRows()
        {
            var rules = fields.Select(field => new FormulaEngine.Rule(field, new("{" + field + "}"))).ToList();
            int offset = 0;
            foreach (var batch in records.Chunk(64))
            {
                var missing = new List<int>();
                for (int i = 0; i < batch.Length; i++)
                {
                    if (batch[i].ValueKind != JsonValueKind.Object) throw new ArgumentException("Every preview row must be a JSON object.");
                    if (fields.Any(f => !batch[i].TryGetProperty(f, out _))) missing.Add(i);
                }
                if (missing.Count > 0)
                {
                    var bound = missing.Select(i => layout.Inputs?.Bind(batch[i]) ?? batch[i]).ToArray();
                    var parameters = layout.Parameters.Select(p => p.Name).ToArray();
                    var results = FormulaEngine.EvaluateRows(bound, layout.Formulas, rules, reportDate, true, parameters, layout.Functions, selections: layout.Selections);
                    for (int i = 0; i < missing.Count; i++)
                    {
                        int index = missing[i];
                        var row = batch[index].EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
                        foreach (var (field, answer) in results[i])
                        {
                            if (row.ContainsKey(field)) continue;
                            if (answer.Error is { } error)
                            {
                                if (onFieldError == null) throw new ArgumentException($"{field}: {error}");
                                onFieldError(offset + index, field, error);
                                row.Add(field, JsonSerializer.SerializeToElement<object?>(null));
                            }
                            else row.Add(field, answer.Value);
                        }
                        batch[index] = JsonSerializer.SerializeToElement(row);
                    }
                }
                foreach (var row in batch) yield return row;
                offset += batch.Length;
            }
        }
    }
}
