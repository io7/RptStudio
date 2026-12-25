using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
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
internal static partial class SubreportAnswers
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

    /// <summary>The value of a parameter, from this answer or else from its default. The print converts a single value to the type of the
    /// parameter. A list in the main report is no value for a parameter that takes one, and a text is none for a number.</summary>
    internal static object? Own(ParameterField parameter, NativeParameterPrompt? prompt, object? value)
    {
        if (prompt is { Multiple: true } or { Range: true }) return Takes(prompt, value) ? value : null;
        if (value is JsonElement { ValueKind: not (JsonValueKind.Array or JsonValueKind.Object or JsonValueKind.Null) } element)
            value = element.ValueKind switch { JsonValueKind.Number => element.GetDecimal(), JsonValueKind.True => true, JsonValueKind.False => false, _ => element.GetString() };
        if (value == null && !string.IsNullOrEmpty(parameter.DefaultValue)) value = parameter.DefaultValue;
        if (value is not IConvertible) return null;
        if (Typed(value) is { } typed) return typed;
        return string.IsNullOrEmpty(parameter.DefaultValue) || value.Equals(parameter.DefaultValue) ? null : Typed(parameter.DefaultValue);

        object? Typed(object given)
        {
            var (values, warnings) = ParameterCoercion.Coerce(new ReportDefinition { Fields = [parameter] }, new Dictionary<string, object?> { [parameter.Name] = given });
            return warnings.Count == 0 ? values?[RdlConverter.ParameterRdlName(parameter)] : null;
        }
    }

    /// <summary>Whether the main report's answer to a parameter with the same name is an answer here.</summary>
    internal static bool Inherits(ParameterField parameter, NativeParameterPrompt? prompt, object? value) => Takes(prompt, value) &&
        (prompt is { Multiple: true } or { Range: true } || value is JsonElement { ValueKind: JsonValueKind.Object } || Own(new() { Name = parameter.Name, DataType = parameter.DataType }, prompt, value) != null);

    /// <summary>Whether a parameter can take this value. The main report's parameter with the same name can be of another kind:
    /// a list or a range is no value for a parameter that takes one, and one value is no range.</summary>
    internal static bool Takes(NativeParameterPrompt? prompt, object? value)
    {
        if (value == null) return false;
        var element = JsonSerializer.SerializeToElement(Item(prompt, value));
        if (element.ValueKind == JsonValueKind.Null) return false;
        if (prompt is not ({ Multiple: true } or { Range: true })) return element.ValueKind != JsonValueKind.Array && (element.ValueKind != JsonValueKind.Object ||
            element.TryGetProperty("date", out _) || element.TryGetProperty("currency", out _));
        try
        {
            // The types can differ too.
            _ = prompt.Range ? prompt.BindRanges(element) : prompt.BindArray(element, alreadyBound: true);
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    /// <summary>One date of the main report as an item of a list, or as a range of one day.</summary>
    internal static object? Item(NativeParameterPrompt? prompt, object? value)
    {
        if (value is not DateTime civil || prompt is not ({ Multiple: true } or { Range: true })) return value;
        return civil.ToString(prompt.NativeType switch { 9 => "yyyy-MM-dd", 10 => "HH:mm:ss", _ => "yyyy-MM-dd HH:mm:ss" }, CultureInfo.InvariantCulture);
    }

    /// <summary>The value that the caption of an on-demand subreport carries as text. Nothing, when a list or a range cannot take it.</summary>
    internal static bool Carried(NativeParameterPrompt? prompt, string? text, out object? value)
    {
        value = text;
        if (text == null || prompt is not ({ Multiple: true } or { Range: true })) return true;
        if (prompt.NativeType is 6 or 7 && ParameterAnswer.Number(text) is { } number) value = number;
        else if (prompt.NativeType is 9 or 10 or 15 && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var civil)) value = Item(prompt, civil);
        return Takes(prompt, value);
    }

    /// <summary>The values in the form that the formula engine takes, with the names that a formula has for them. The layout is the one
    /// from before the read pass: a subreport has no prompts after it. A parameter without a value is left out.</summary>
    internal static JsonElement Bind(ReportDefinition definition, ReportLayout asked, IReadOnlyDictionary<string, object?> answers)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in definition.Fields.OfType<ParameterField>())
        {
            var prompt = asked.Inputs?.Prompts.GetValueOrDefault(parameter.Name);
            object? value = Item(prompt, answers.GetValueOrDefault(parameter.Name));
            if (!Takes(prompt, value)) continue;
            if (value is DateTime civil && prompt == null)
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

    /// <summary>Whether a record, by its number, can be in a subreport that its record selection links to the main report. Only a link of a
    /// column or a formula to a parameter counts, and only values that no comparison takes as equal leave a record out. The link is read
    /// from the stored selection, because the print writes a comparison of texts in another way.</summary>
    internal static Func<int, bool> MayBeLinked(ReportDefinition definition, ReportLayout layout, DataTable table, IReadOnlyDictionary<string, object?> answers, Func<string, object?[]?> formula)
    {
        string? selection = PrintScripts.RecordSelection(layout);
        if (string.IsNullOrWhiteSpace(selection)) return _ => true;
        var parameters = definition.Fields.OfType<ParameterField>().ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        // "Not HasValue({?Key}) Or {column} = {?Key}" is a link once the parameter has a value.
        selection = PrintParameters.FoldOptional(selection, parameters, name => answers.GetValueOrDefault(name) != null);
        var links = new List<(Func<int, object?> Key, object Value)>();
        foreach (var (field, parameter) in PrintSubreportParameters.LinkFields(selection, parameters.Keys))
        {
            if (answers.GetValueOrDefault(parameter) is not { } value) continue;
            if (field.StartsWith('@'))
            {
                if (PrintData.FindColumn(table, field) == null && formula(field) is { } keys) links.Add((row => keys[row], value));
            }
            else if (PrintData.FindColumn(table, field) is { } column) links.Add((row => table.Rows[row][column], value));
        }
        return row => links.All(link => link.Key(row) is null or DBNull || !Differ(link.Key(row)!, link.Value));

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

    /// <summary>The text of a formula that a link compares, for each record. It is the same in every opening, so it is calculated once.
    /// The report engine selects the records, and it writes a number or a date in another way than the formula engine. So this has only
    /// formulas that put texts of the record together.</summary>
    internal sealed partial class LinkFormulas(ReportLayout layout, ReadTimeFormulas? reading, PrintClock clock)
    {
        private readonly Dictionary<(DataTable Rows, string Name), object?[]?> known = [];

        internal object?[]? Values(DataTable rows, string name, Func<int, JsonElement> values)
        {
            if (known.TryGetValue((rows, name), out var keys)) return keys;
            if (layout.Formulas.TryGetValue(name[1..], out var formula) && PrintGroupSelection.Dependencies(formula, layout.Formulas, layout.Functions).All(IsText) &&
                !JoinedNumber().IsMatch(formula.Text))
            {
                keys = new object?[rows.Rows.Count];
                foreach (var batch in Batches(Enumerable.Range(0, keys.Length), values))
                {
                    var answers = FormulaEngine.EvaluateRows([.. batch.Select(r => r.Values)], layout.Formulas, [new("key", new("{" + name + "}"))], clock, false,
                        layout.Parameters.Select(p => p.Name).ToArray(), layout.Functions, selections: layout.Selections, inputs: layout.Inputs);
                    foreach (var ((row, _), answer) in batch.Zip(answers))
                        keys[row] = answer["key"] is { Error: null, Value: { ValueKind: JsonValueKind.String } value } ? value.GetString() : null;
                }
            }
            known[(rows, name)] = keys;
            return keys;

            bool IsText(FormulaEngine.Check check) => PrintConditionalFormats.HasRecordInputs(check) && !check.Variables.Any() &&
                check.Calls.All(call => call is "trim" or "trimleft" or "trimright" or "ltrim" or "rtrim" or "uppercase" or "ucase" or "lowercase" or "lcase" or "left" or "right" or "mid") &&
                check.References.All(r => reading?.IsColumn(r.Name) != true && (r.Name[0] == '@' ? !JoinedNumber().IsMatch(layout.Formulas.GetValueOrDefault(r.Name[1..])?.Text ?? "")
                    : PrintData.FindColumn(rows, r.Name)?.DataType == typeof(string)));
        }

        [GeneratedRegex(@"&\s*[\d.(\-]|\d[\s)]*&")]
        private static partial Regex JoinedNumber();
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
