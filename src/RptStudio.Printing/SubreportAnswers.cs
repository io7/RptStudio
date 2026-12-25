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
    /// or that differs from place to place, is not among them: it is known when the subreport opens.</summary>
    internal static Dictionary<string, object?> Known(ReportDefinition root, ReportDefinition definition, ReportLayout asked, IReadOnlyDictionary<string, object?> answers)
    {
        var known = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var places = PrintGroupOrders.Placements(root, answers).GetValueOrDefault(definition) ?? [];
        foreach (var parameter in definition.Fields.OfType<ParameterField>())
        {
            if (places.Count == 0 || places.Any(p => p.Linked.Contains(parameter.Name))) continue;
            var prompt = asked.Inputs?.Prompts.GetValueOrDefault(parameter.Name);
            var values = places.Select(p => Own(parameter, prompt, p.Values.GetValueOrDefault(parameter.Name))).DistinctBy(v => JsonSerializer.Serialize(v)).Take(2).ToArray();
            if (values is [{ } value]) known[parameter.Name] = value;
        }
        return known;
    }

    // The print converts a single value to the type of its parameter. A list in the main report is no value for a parameter that takes one.
    private static object? Own(ParameterField parameter, NativeParameterPrompt? prompt, object? value)
    {
        if (prompt is { Multiple: true } or { Range: true }) return value;
        if (value is JsonElement { ValueKind: not (JsonValueKind.Array or JsonValueKind.Object or JsonValueKind.Null) } element)
            value = element.ValueKind switch { JsonValueKind.Number => element.GetDecimal(), JsonValueKind.True => true, JsonValueKind.False => false, _ => element.GetString() };
        if (value == null && !string.IsNullOrEmpty(parameter.DefaultValue)) value = parameter.DefaultValue;
        if (value is not IConvertible) return null;
        return ParameterCoercion.Coerce(new ReportDefinition { Fields = [parameter] }, new Dictionary<string, object?> { [parameter.Name] = value }).Values?[RdlConverter.ParameterRdlName(parameter)];
    }

    /// <summary>The values in the form that the formula engine takes, with the names that a formula has for them. The layout is the one
    /// from before the read pass: a subreport has no prompts after it. A parameter without a value is left out.</summary>
    internal static JsonElement Bind(ReportDefinition definition, ReportLayout asked, IReadOnlyDictionary<string, object?> answers)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in definition.Fields.OfType<ParameterField>())
        {
            object? value = answers.GetValueOrDefault(parameter.Name);
            if (value == null) continue;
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
            (byte or short or int or long or decimal, byte or short or int or long or decimal) =>
                Convert.ToDecimal(left, CultureInfo.InvariantCulture) != Convert.ToDecimal(right, CultureInfo.InvariantCulture),
            _ => false
        };
    }
}
