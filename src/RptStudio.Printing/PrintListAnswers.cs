using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using RptStudio.Core;

namespace RptStudio.Printing;

// An earlier answer can drop out of a list that refuses other values when the list is fetched or imported again.
// The print keeps the answer as it was given and names it, so that it never passes for a choice from the list.
internal static class PrintListAnswers
{
    // The answer that the print uses: a preview edit, else the given answer, else the answer saved in the report.
    internal static IEnumerable<string> Warnings(byte[] template, JsonElement data, JsonElement edits,
        IReadOnlyDictionary<string, NativeParameterPrompt>? prompts)
    {
        var closed = prompts?.Values.Where(p => p.Choices != null).ToArray() ?? [];
        if (closed.Length == 0) return [];
        var given = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("parameters", out var parameters) ? parameters : default;
        Dictionary<string, JsonElement>? saved = null;
        var warnings = new List<string>();
        foreach (var prompt in closed)
        {
            JsonElement? answer = Answer(edits, prompt.Name) ?? Answer(given, prompt.Name);
            if (answer == null && (saved ??= Saved(template, prompts!)).TryGetValue("?" + prompt.Name, out var stored)) answer = stored;
            if (answer is { } found) warnings.AddRange(Unlisted(prompt, found, ""));
        }
        return warnings;
    }

    // An answer that subreportParameters gives to an embedded report, checked against that report's own list.
    internal static IEnumerable<string> SubreportWarnings(ReportDefinition report, ReportLayout layout, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("subreportParameters", out var answers) ||
            answers.ValueKind != JsonValueKind.Object) return [];
        var layouts = new Dictionary<string, ReportLayout>(StringComparer.Ordinal);
        Collect(layout);
        var children = PrintData.ScopedSubreports(report).ToArray();
        var warnings = new List<string>();
        foreach (var entry in answers.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object) continue;
            foreach (var placement in PrintData.ResolveSubreportKey(children, entry.Name))
            {
                string scope = children.First(c => ReferenceEquals(c.Placement, placement)).Scope;
                if (layouts.GetValueOrDefault(scope)?.Inputs?.Prompts is not { } prompts) continue;
                foreach (var property in entry.Value.EnumerateObject())
                    if (prompts.Values.FirstOrDefault(p => p.Name.Equals(property.Name, StringComparison.OrdinalIgnoreCase)) is { Choices: not null } prompt)
                        warnings.AddRange(Unlisted(prompt, property.Value, $" in '{entry.Name}'"));
            }
        }
        return warnings.Distinct(StringComparer.Ordinal);

        void Collect(ReportLayout scope)
        {
            foreach (var child in scope.Subreports)
            {
                layouts[child.Id] = child.Layout;
                Collect(child.Layout);
            }
        }
    }

    private static IEnumerable<string> Unlisted(NativeParameterPrompt prompt, JsonElement answer, string where)
    {
        var shape = new ParameterDefinition { Name = prompt.Name, Type = prompt.TypeName };
        var listed = prompt.Choices!.Select(c => Canonical(shape, c, bound: false) ?? c).ToHashSet(StringComparer.Ordinal);
        var items = answer.ValueKind == JsonValueKind.Array ? answer.EnumerateArray().ToArray() : [answer];
        foreach (var item in items)
            if (Value(shape, item) is var (value, shown) && !listed.Contains(value))
                yield return $"The answer \"{shown}\" for '{prompt.Name}'{where} is not in its list of values. The report uses it as given.";
    }

    // The print matches a parameter's name without regard to case.
    private static JsonElement? Answer(JsonElement answers, string name)
    {
        if (answers.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in answers.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        return null;
    }

    private static Dictionary<string, JsonElement> Saved(byte[] template, IReadOnlyDictionary<string, NativeParameterPrompt> prompts)
    {
        // A saved answer that cannot be read stops the print before this point; here it only means no warning.
        try { return NativeParameterSelection.ReadForRow(template, prompts); }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or IOException) { return []; }
    }

    // One answer in comparable form, and as the warning shows it. A real range, an empty one, a null and an answer of the
    // wrong type are left to the checks that read the answer. A range whose two ends are one value and both included is a
    // discrete answer.
    private static (string Value, string Shown)? Value(ParameterDefinition shape, JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Object && item.EnumerateObject().Count() == 1 &&
            (item.TryGetProperty("date", out var tagged) || item.TryGetProperty("currency", out tagged)))
            item = tagged;
        if (item.ValueKind != JsonValueKind.Object)
        {
            if (Text(item) is not { } text || Canonical(shape, text, item.ValueKind == JsonValueKind.Number) is not { } value) return null;
            // A number shows as it was given; a long one is cut, so that a warning stays one short line.
            string shown = shape.Type is "Number" or "Currency" ? text.Trim() : value;
            if (shown.Length <= 64) return (value, shown);
            int cut = char.IsHighSurrogate(shown[63]) ? 63 : 64;
            return (value, shown[..cut] + "…");
        }
        JsonElement? lower = null, upper = null;
        foreach (var bound in item.EnumerateObject())
        {
            if (bound.Name.Equals("lower", StringComparison.OrdinalIgnoreCase)) lower = bound.Value;
            else if (bound.Name.Equals("upper", StringComparison.OrdinalIgnoreCase)) upper = bound.Value;
            else if ((bound.Name.Equals("includeLower", StringComparison.OrdinalIgnoreCase) ||
                bound.Name.Equals("includeUpper", StringComparison.OrdinalIgnoreCase)) && bound.Value.ValueKind != JsonValueKind.True) return null;
        }
        if (lower is not { } low || upper is not { } high || Value(shape, low) is not { } start || Value(shape, high) is not { } end) return null;
        return start.Value == end.Value ? start : null;
    }

    private static string? Text(JsonElement item) => item.ValueKind switch
    {
        JsonValueKind.String => item.GetString(),
        JsonValueKind.Number => item.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null
    };

    // The print also reads a date and time with a zone or fractions of a second, and a time with a date; it keeps whole
    // seconds of the time as written, as NativeParameterPrompt.BindTemporal does.
    private static readonly string[] Temporal = ["yyyy-MM-dd", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFFK"];

    // A number compares by its exact value: "1.50" is the listed 1.5, and 1.0000000000000000000000000001 is not the listed 1.
    // A JSON number is the decimal that the print binds, so 1.00000000000000000000000000001, which a decimal rounds to 1,
    // is the listed 1. A listed value and a quoted answer keep their exact text.
    private static string? Canonical(ParameterDefinition shape, string text, bool bound)
    {
        if (shape.Type is "Number" or "Currency")
        {
            try { shape.Canonical(text, "answer"); }
            catch (ArgumentException) { return null; }
            if (bound && decimal.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal binds))
                text = binds.ToString(CultureInfo.InvariantCulture);
            return ParameterValueLists.DecimalForm(text) ?? text.Trim();
        }
        // A DateTime answer also takes a civil date at midnight, as the print reads it.
        if (shape.Type == "DateTime" && text.Length == 10) text += "T00:00:00";
        try
        {
            return shape.Canonical(text, "answer");
        }
        catch (ArgumentException)
        {
            if (shape.Type is not ("Date" or "Time" or "DateTime") ||
                !DateTime.TryParseExact(text, Temporal, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var moment))
                return null;
            string format = shape.Type switch { "Date" => "yyyy-MM-dd", "Time" => "HH:mm:ss", _ => "yyyy-MM-ddTHH:mm:ss" };
            return moment.ToString(format, CultureInfo.InvariantCulture);
        }
    }
}
