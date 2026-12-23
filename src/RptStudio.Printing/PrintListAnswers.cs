using System.Globalization;
using System.Text.Json;
using RptStudio.Core;

namespace RptStudio.Printing;

// An earlier answer can drop out of a list that refuses other values when the list is fetched or imported again.
// The print keeps the answer as it was given and names it, so that it never passes for a choice from the list.
internal static class PrintListAnswers
{
    internal static IEnumerable<string> Warnings(JsonElement data, IReadOnlyDictionary<string, NativeParameterPrompt>? prompts)
    {
        if (prompts == null || data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("parameters", out var answers) ||
            answers.ValueKind != JsonValueKind.Object) yield break;
        foreach (var answer in answers.EnumerateObject())
        {
            if (prompts.GetValueOrDefault(answer.Name) is not { Choices: { } choices } prompt) continue;
            var shape = new ParameterDefinition { Name = prompt.Name, Type = prompt.TypeName };
            var listed = choices.Select(c => Canonical(shape, c) ?? c).ToHashSet(StringComparer.Ordinal);
            var items = answer.Value.ValueKind == JsonValueKind.Array ? answer.Value.EnumerateArray().ToArray() : [answer.Value];
            foreach (var item in items)
                if (Text(item) is { } text && Canonical(shape, text) is { } value && !listed.Contains(value))
                    yield return $"The answer \"{value}\" for '{prompt.Name}' is not in its list of values. The report uses it as given.";
        }
    }

    // A range, a null and an answer of the wrong type are left to the checks that read the answer.
    private static string? Text(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Object && item.EnumerateObject().Count() == 1 &&
            (item.TryGetProperty("date", out var tagged) || item.TryGetProperty("currency", out tagged)))
            item = tagged;
        return item.ValueKind switch
        {
            JsonValueKind.String => item.GetString(),
            JsonValueKind.Number => item.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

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
            return null;
        }
    }
}
