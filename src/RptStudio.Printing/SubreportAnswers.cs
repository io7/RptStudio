using System.Data;
using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

/// <summary>
/// The parameter values of a subreport. The main report can have a parameter with the same name, and its answer is the
/// subreport's only when nothing else gives the subreport a value.
/// </summary>
internal static class SubreportAnswers
{
    /// <summary>The values that every place of a subreport has for the whole print. One that a record of the main report sets,
    /// or that differs from place to place, is not among them: it is known when the subreport opens. One without an answer is there with null.</summary>
    internal static Dictionary<string, object?> Known(ReportDefinition root, ReportDefinition definition, ReportLayout asked, IReadOnlyDictionary<string, object?> answers)
    {
        var known = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var places = PrintGroupOrders.Placements(root, answers).GetValueOrDefault(definition) ?? [];
        foreach (var parameter in definition.Fields.OfType<ParameterField>())
        {
            if (places.Count == 0 || places.Any(p => p.Linked.Contains(parameter.Name))) continue;
            var prompt = asked.Inputs?.Prompts.GetValueOrDefault(parameter.Name);
            var values = places.Select(p => Own(parameter, prompt, p.Values.GetValueOrDefault(parameter.Name))).DistinctBy(v => JsonSerializer.Serialize(v)).Take(2).ToArray();
            if (values.Length == 1) known[parameter.Name] = values[0];
        }
        return known;
    }

    // The print converts a single value to the type of its parameter. A list in the main report is no value for a parameter that takes one.
    private static object? Own(ParameterField parameter, NativeParameterPrompt? prompt, object? value)
    {
        if (prompt is { Multiple: true } or { Range: true }) return Takes(prompt, value) ? value : null;
        if (value is JsonElement { ValueKind: not (JsonValueKind.Array or JsonValueKind.Object or JsonValueKind.Null) } element)
            value = element.ValueKind switch { JsonValueKind.Number => element.GetDecimal(), JsonValueKind.True => true, JsonValueKind.False => false, _ => element.GetString() };
        if (value == null && !string.IsNullOrEmpty(parameter.DefaultValue)) value = parameter.DefaultValue;
        if (value is not IConvertible) return null;
        return ParameterCoercion.Coerce(new ReportDefinition { Fields = [parameter] }, new Dictionary<string, object?> { [parameter.Name] = value }).Values?[RdlConverter.ParameterRdlName(parameter)];
    }

    /// <summary>Whether a parameter can take this value. The main report's parameter with the same name can be of another kind:
    /// a list or a range is no value for a parameter that takes one, and one value is no range.</summary>
    internal static bool Takes(NativeParameterPrompt? prompt, object? value)
    {
        if (value == null) return false;
        var element = JsonSerializer.SerializeToElement(value);
        if (element.ValueKind == JsonValueKind.Null) return false;
        JsonElement[] items = element.ValueKind == JsonValueKind.Array ? [.. element.EnumerateArray()] : [element];
        if (items.Length == 0 || element.ValueKind == JsonValueKind.Array && prompt is not { Multiple: true } && (prompt is not { Range: true } || items.Length > 1)) return false;
        // The formula engine has a date and an amount in currency as an object with one name.
        return items.All(item => item.ValueKind != JsonValueKind.Object || item.TryGetProperty("date", out _) || item.TryGetProperty("currency", out _) ? prompt is not { Range: true, Discrete: false } : prompt is { Range: true });
    }

    /// <summary>The values in the form that the formula engine takes, with the names that a formula has for them. The layout is the one
    /// from before the read pass: a subreport has no prompts after it. A parameter without a value is left out.</summary>
    internal static JsonElement Bind(ReportDefinition definition, ReportLayout asked, IReadOnlyDictionary<string, object?> answers)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in definition.Fields.OfType<ParameterField>())
        {
            object? value = answers.GetValueOrDefault(parameter.Name);
            if (!Takes(asked.Inputs?.Prompts.GetValueOrDefault(parameter.Name), value)) continue;
            if (value is DateTime civil && asked.Inputs?.Prompts.ContainsKey(parameter.Name) != true)
                value = new { date = civil.ToString(parameter.DateOnly ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) };
            values["?" + parameter.Name] = value;
        }
        var raw = JsonSerializer.SerializeToElement(values);
        return asked.Inputs?.Bind(raw) ?? raw;
    }

    /// <summary>The same values by the name of their parameter, for a caller that adds them to the fields of a record. A parameter that
    /// is there without a value stays: without it, the formula engine asks for the answer of a list.</summary>
    internal static Dictionary<string, object?> Typed(ReportDefinition definition, ReportLayout asked, IReadOnlyDictionary<string, object?> answers)
    {
        var typed = Bind(definition, asked, answers).EnumerateObject().ToDictionary(p => p.Name.TrimStart('?'), p => (object?)p.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in definition.Fields.OfType<ParameterField>())
            if (answers.TryGetValue(parameter.Name, out var value) && value == null) typed.TryAdd(parameter.Name, null);
        return typed;
    }

    /// <summary>Whether a record can be in a subreport that its record selection links to the main report. Only a link of a column
    /// to a parameter counts, and only values that no comparison takes as equal leave a record out. The link is read from the
    /// stored selection, because the print writes a comparison of texts in another way.</summary>
    internal static Func<DataRow, bool> MayBeLinked(ReportDefinition definition, ReportLayout layout, DataTable table, IReadOnlyDictionary<string, object?> answers)
    {
        string? selection = PrintScripts.RecordSelection(layout);
        if (string.IsNullOrWhiteSpace(selection)) return _ => true;
        var parameters = definition.Fields.OfType<ParameterField>().ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        // "Not HasValue({?Key}) Or {column} = {?Key}" is a link once the parameter has a value.
        selection = PrintParameters.FoldOptional(selection, parameters, name => answers.GetValueOrDefault(name) != null);
        var links = PrintSubreportParameters.LinkFields(selection, parameters.Keys)
            .Select(l => (Column: PrintData.FindColumn(table, l.Field), Value: answers.GetValueOrDefault(l.Parameter)))
            .Where(l => l.Column != null && l.Value != null).ToArray();
        if (links.Length == 0) return _ => true;
        return row => links.All(link => row.IsNull(link.Column!) || !Differ(row[link.Column!], link.Value!));

        static bool Differ(object left, object right) => (left, right) switch
        {
            (string a, string b) => string.Compare(a.Trim(), b.Trim(), CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreWidth) != 0,
            // The report engine has a parameter as a double, and a column can be a decimal.
            (byte or short or int or long or decimal or float or double, byte or short or int or long or decimal or float or double) =>
                Apart(Convert.ToDouble(left, CultureInfo.InvariantCulture), Convert.ToDouble(right, CultureInfo.InvariantCulture), left is float || right is float ? 1e-6 : 1e-12),
            // A time has the first day of a calendar, and there are several.
            (DateTime a, DateTime b) => a.Year > 1900 && b.Year > 1900 && a.Date != b.Date,
            _ => false
        };
        static bool Apart(double left, double right, double part) => Math.Abs(left - right) > part * Math.Max(1, Math.Abs(right));
    }

    /// <summary>The records in requests of at most 64 records and about 1 MiB of text. The formula engine takes 4 MiB.</summary>
    internal static IEnumerable<List<(int Row, JsonElement Values)>> Batches(IEnumerable<int> rows, Func<int, JsonElement> values)
    {
        var batch = new List<(int Row, JsonElement Values)>();
        long size = 0;
        foreach (int row in rows)
        {
            var record = values(row);
            int length = record.GetRawText().Length;
            if (batch.Count == 64 || batch.Count > 0 && size + length > 1024 * 1024)
            {
                yield return batch;
                (batch, size) = ([], 0);
            }
            batch.Add((row, record));
            size += length;
        }
        if (batch.Count > 0) yield return batch;
    }
}
