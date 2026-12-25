using System.Globalization;
using System.Text.Json;

namespace RptStudio.Core;

// A native multi-value prompt declares the element type independently of its current selection.
internal sealed record NativeParameterPrompt(int Id, string Name, byte NativeType, bool Multiple, bool Discrete, bool Range, bool Optional)
{
    internal bool CanReadSaved { get; init; } = true;
    /// <summary>The static list's values when the parameter refuses custom values, in the dialog's invariant text; otherwise null.</summary>
    internal IReadOnlyList<string>? Choices { get; init; }
    internal bool NeedsInterpreter => Multiple || !Range && NativeType is 7 or 9 or 10 or 15;

    internal void CheckSingleShape(JsonElement input)
    {
        if (!Multiple && !Range && input.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
            throw new ArgumentException($"'{Name}' accepts one {TypeName} value.");
    }

    // Checks an answer as it was given. A value saved in the report is taken as the file has it.
    internal void CheckAnswer(JsonElement input)
    {
        CheckSingleShape(input);
        CheckListEntries(input);
    }

    // An entry of a list without a bound would be a range that holds every value.
    internal void CheckListEntries(JsonElement input)
    {
        if (!Multiple || input.ValueKind == JsonValueKind.Null) return;
        foreach (var item in input.ValueKind == JsonValueKind.Array ? input.EnumerateArray().ToArray() : [input])
        {
            if (item.ValueKind == JsonValueKind.Null)
                throw new ArgumentException($"'{Name}' cannot take null as an entry in its list." + (Optional ? " Use null alone for No Value." : ""));
            if (Range && item.ValueKind == JsonValueKind.Object && OpenAtBothEnds(item))
                throw new ArgumentException($"A range for '{Name}' needs a lower or upper bound. Remove the range if it is not needed.");
        }

        static bool OpenAtBothEnds(JsonElement range)
        {
            var bounds = range.EnumerateObject().Where(p => p.Name.Equals("lower", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Equals("upper", StringComparison.OrdinalIgnoreCase)).ToArray();
            return bounds.Length > 0 && bounds.All(p => p.Value.ValueKind == JsonValueKind.Null);
        }
    }

    internal JsonElement BindTemporal(JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.Object && input.EnumerateObject().Count() == 1 && input.TryGetProperty("date", out var tagged))
            input = tagged;
        // Existing scalar DateTime inputs also accept a civil date at midnight. A coerced time may carry an RDL date.
        // Any other way to write it is read as the report engine reads it, such as a time without seconds.
        if (input.ValueKind == JsonValueKind.String &&
            (DateTime.TryParseExact(input.GetString(), ["yyyy-MM-dd", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss",
                "yyyy-MM-ddTHH:mm:ss.FFFFFFFK"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var civil) ||
            DateTime.TryParse(input.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out civil) ||
            DateTime.TryParse(input.GetString(), CultureInfo.CurrentCulture, DateTimeStyles.None, out civil)))
        {
            string format = NativeType switch { 9 => "yyyy-MM-dd", 10 => "HH:mm:ss", _ => "yyyy-MM-dd HH:mm:ss" };
            return JsonSerializer.SerializeToElement(new { date = civil.ToString(format, CultureInfo.InvariantCulture) });
        }
        return JsonSerializer.SerializeToElement(Bind(input, false));
    }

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

    internal JsonElement BindRanges(JsonElement input)
    {
        var supplied = input.ValueKind == JsonValueKind.Array ? input.EnumerateArray().ToArray() : [input];
        if (supplied.Length is 0 or > 128 || !Multiple && supplied.Length != 1)
            throw new ArgumentException($"Supply {(Multiple ? "one to 128 ranges" : "one range")} for '{Name}'.");
        var ranges = supplied.Select(Interval).ToArray();
        return JsonSerializer.SerializeToElement(Multiple ? ranges : (object)ranges[0]);

        object Interval(JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                if (!Discrete) throw new ArgumentException($"Supply lower and upper bounds for '{Name}'.");
                object point = Bind(item, false);
                return new { lower = point, upper = point };
            }
            var bounds = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in item.EnumerateObject())
            {
                string key = property.Name.ToLowerInvariant() switch
                {
                    "lower" => "lower", "upper" => "upper", "includelower" => "includeLower", "includeupper" => "includeUpper",
                    _ => throw new ArgumentException($"Unknown range property '{property.Name}' for '{Name}'.")
                };
                object? value;
                if (key is "lower" or "upper")
                    value = property.Value.ValueKind == JsonValueKind.Null ? null : Bind(property.Value, true);
                else if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    value = property.Value.GetBoolean();
                else throw new ArgumentException($"Use a Boolean for '{property.Name}'.");
                if (!bounds.TryAdd(key, value)) throw new ArgumentException($"Duplicate '{property.Name}' for '{Name}'.");
            }
            if (!bounds.ContainsKey("lower") && !bounds.ContainsKey("upper"))
                throw new ArgumentException($"Supply lower and upper bounds for '{Name}'.");
            return bounds;
        }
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
            case 8 when item.ValueKind is JsonValueKind.True or JsonValueKind.False: return item.GetBoolean();
            // A link writes its value as text, as for a parameter with one value.
            case 8 when item.ValueKind == JsonValueKind.String && bool.TryParse(item.GetString(), out bool truth): return truth;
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

internal sealed record PlacedParameter(NativeParameterPrompt Prompt, int ModelIndex, string? Format, string? NumberLanguage,
    bool MachineFormats = false, int JoinOrder = 0, string JoinSeparator = " ", BooleanDisplay? Truth = null)
{
    // Placing the parameter itself shows its first selection in the object's native format.
    // The formulas referencing the same parameter keep the entire ordered selection.
    internal string Text(JsonElement selected)
    {
        if (selected.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return "";
        var value = selected[0];
        if (value.ValueKind == JsonValueKind.Object)
            value = value.GetProperty(Prompt.NativeType == 7 ? "currency" : "date");
        if (Prompt.NativeType is 9 or 10 or 15) return TemporalText(value.GetString()!);
        if (Prompt.NativeType == 8) return (Truth ?? new(0, null)).Format(value.GetBoolean());
        if (Prompt.NativeType is 6 or 7) return value.GetDecimal().ToString(Format, CultureInfo.GetCultureInfo(NumberLanguage ?? "en-US"));
        return value.GetString()!;
    }

    // On the machine's formats a date or time prints as Crystal composes the printing machine's
    // formats, and a DateTime joins them as its date-time record says, as a database field does:
    // SP40 prints "2/3/2011   4:05:06AM" with the record's two spaces and a padded hour.
    private string TemporalText(string iso)
    {
        var value = DateTime.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault);
        if (MachineFormats) return Majorsilence.Crystal.Parser.MachineFormats.Current.Text(Prompt.NativeType, value, JoinOrder, JoinSeparator);
        return value.ToString(Format, CultureInfo.GetCultureInfo("en-US"));
    }
}
