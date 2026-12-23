using System.Globalization;
using System.Text.Json;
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
            if (answer is { } found) warnings.AddRange(Unlisted(prompt, found));
        }
        return warnings;
    }

    private static IEnumerable<string> Unlisted(NativeParameterPrompt prompt, JsonElement answer)
    {
        var shape = new ParameterDefinition { Name = prompt.Name, Type = prompt.TypeName };
        var listed = prompt.Choices!.Select(c => Canonical(shape, c) ?? c).ToHashSet(StringComparer.Ordinal);
        var items = answer.ValueKind == JsonValueKind.Array ? answer.EnumerateArray().ToArray() : [answer];
        foreach (var item in items)
            if (Text(item) is { } text && Canonical(shape, text) is { } value && !listed.Contains(value))
                yield return $"The answer \"{value}\" for '{prompt.Name}' is not in its list of values. The report uses it as given.";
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

    // A real range, a null and an answer of the wrong type are left to the checks that read the answer. A range whose
    // two ends are one value is a discrete answer to a parameter that takes both.
    private static string? Text(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Object && item.EnumerateObject().Count() == 1 &&
            (item.TryGetProperty("date", out var tagged) || item.TryGetProperty("currency", out tagged)))
            item = tagged;
        if (item.ValueKind == JsonValueKind.Object)
        {
            JsonElement? lower = null, upper = null;
            foreach (var bound in item.EnumerateObject())
            {
                if (bound.Name.Equals("lower", StringComparison.OrdinalIgnoreCase)) lower = bound.Value;
                else if (bound.Name.Equals("upper", StringComparison.OrdinalIgnoreCase)) upper = bound.Value;
            }
            if (lower is not { } low || upper is not { } high || low.GetRawText() != high.GetRawText()) return null;
            return Text(low);
        }
        return item.ValueKind switch
        {
            JsonValueKind.String => item.GetString(),
            JsonValueKind.Number => item.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    // The print also reads a date and time with a zone or fractions of a second, and a time with a date; it keeps whole
    // seconds of the time as written, as NativeParameterPrompt.BindTemporal does.
    private static readonly string[] Temporal = ["yyyy-MM-dd", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFFK"];

    private static string? Canonical(ParameterDefinition shape, string text)
    {
        // A DateTime answer also takes a civil date at midnight, as the print reads it.
        if (shape.Type == "DateTime" && text.Length == 10) text += "T00:00:00";
        try
        {
            string value = shape.Canonical(text, "answer");
            return shape.Type is "Number" or "Currency" && double.Parse(value, CultureInfo.InvariantCulture) == 0 ? "0" : value;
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
