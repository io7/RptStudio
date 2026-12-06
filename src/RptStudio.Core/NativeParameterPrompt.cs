using System.Globalization;
using System.Text.Json;

namespace RptStudio.Core;

// A native multi-value prompt declares the element type independently of its current selection.
internal sealed record NativeParameterPrompt(int Id, string Name, byte NativeType, bool Multiple, bool Discrete, bool Range, bool Optional)
{
    internal int FormulaType
    {
        get
        {
            int scalar = ReportScripts.ResultKind(NativeType);
            if (!Range) return Multiple ? scalar + 14 : scalar;
            int range = scalar + (scalar <= 2 ? 8 : 7);
            return Multiple ? range + 13 : range;
        }
    }

    internal JsonElement BindArray(JsonElement input, bool alreadyBound = false)
    {
        if (input.ValueKind == JsonValueKind.Array && input.GetArrayLength() is 0 or > 1000)
            throw new ArgumentException($"Supply one to 1,000 selected values for '{Name}'." +
                (Optional ? " Use null for No Value." : ""));
        var values = input.ValueKind == JsonValueKind.Array ? input.EnumerateArray().ToArray() : [input];
        return JsonSerializer.SerializeToElement(values.Select(item => Bind(item, alreadyBound)));
    }

    private object Bind(JsonElement item, bool alreadyBound)
    {
        if (alreadyBound && item.ValueKind == JsonValueKind.Object)
        {
            string key = NativeType == 7 ? "currency" : "date";
            if (NativeType is 7 or 9 or 10 or 15 && item.EnumerateObject().Count() == 1 && item.TryGetProperty(key, out var stored))
                item = stored;
        }
        var culture = CultureInfo.InvariantCulture;
        switch (NativeType)
        {
            case 6 when item.ValueKind == JsonValueKind.Number && item.TryGetDecimal(out var n): return n;
            case 7 when item.ValueKind == JsonValueKind.Number && item.TryGetDecimal(out var c): return new { currency = c };
            case 11 when item.ValueKind == JsonValueKind.String: return item.GetString()!;
            case 9 when item.ValueKind == JsonValueKind.String && DateOnly.TryParseExact(item.GetString(), "yyyy-MM-dd", culture, DateTimeStyles.None, out var d):
                return new { date = d.ToString("yyyy-MM-dd", culture) };
            case 10 when item.ValueKind == JsonValueKind.String && TimeOnly.TryParseExact(item.GetString(), "HH:mm:ss", culture, DateTimeStyles.None, out var t):
                return new { date = t.ToString("HH:mm:ss", culture) };
            case 15 when item.ValueKind == JsonValueKind.String && DateTime.TryParseExact(item.GetString(), ["yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss"], culture, DateTimeStyles.None, out var dt):
                return new { date = dt.ToString("yyyy-MM-dd HH:mm:ss", culture) };
            default: throw new ArgumentException($"Invalid {TypeName} selection for '{Name}'.");
        }
    }

    internal string TypeName => NativeType switch { 6 => "Number", 7 => "Currency", 8 => "Boolean", 9 => "Date",
        10 => "Time", 11 => "String", 15 => "DateTime", _ => throw new InvalidDataException("Unknown parameter type.") };

    internal static void RequireAnswers(ReportLayout layout, IEnumerable<string> supplied, IEnumerable<ReportFormula> sources)
    {
        if (layout.Inputs is not { } inputs || inputs.Prompts.Count == 0) return;
        var missing = inputs.Prompts.Values.Where(p => p.Multiple).ToDictionary(p => "?" + p.Name, StringComparer.OrdinalIgnoreCase);
        foreach (string name in supplied) missing.Remove(name);
        if (missing.Count == 0) return;
        var inspected = new HashSet<ReportFormula>();
        var pending = sources.Where(ReferencesFields).Distinct().ToArray();
        while (pending.Length > 0)
        {
            inspected.UnionWith(pending);
            var checks = FormulaEngine.CheckFormulas(pending, inputs.Types, layout.Functions);
            var called = new HashSet<ReportFormula>();
            foreach (var reference in checks.SelectMany(c => c.References))
            {
                if (missing.TryGetValue(reference.Name, out var prompt))
                    throw new ArgumentException($"Missing parameter values. Supply '{prompt.Name}'." + (prompt.Optional ? " Use null for No Value." : ""));
                if (reference.Name.StartsWith('@') && layout.Formulas.TryGetValue(reference.Name[1..], out var formula) &&
                    !inspected.Contains(formula) && ReferencesFields(formula)) called.Add(formula);
            }
            pending = called.ToArray();
        }

        static bool ReferencesFields(ReportFormula f) => f.Text.Contains("{?", StringComparison.Ordinal) || f.Text.Contains("{@", StringComparison.Ordinal);
    }
}
