using System.Globalization;
using System.Text;

namespace RptStudio.Core;

/// <summary>One row of a parameter's static list of values.</summary>
public sealed record ParameterListValue(string Value, string? Description = null);

/// <summary>
/// The fields of the Create/Edit Parameter dialog. Values are invariant text: <c>1.5</c>, <c>true</c>,
/// <c>2024-01-15</c>, <c>08:30:00</c> and <c>2024-01-15T08:30:00</c>.
/// </summary>
public sealed record ParameterDefinition
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public string PromptText { get; init; } = "";
    public bool DescriptionOnly { get; init; }
    public bool Optional { get; init; }
    public bool AllowCustomValues { get; init; } = true;
    public bool AllowMultipleValues { get; init; }
    public string ValueKind { get; init; } = "Discrete";
    public IReadOnlyList<ParameterListValue> Values { get; init; } = [];
    public string? DefaultValue { get; init; }
    public int? MinLength { get; init; }
    public int? MaxLength { get; init; }
    public string EditMask { get; init; } = "";
    public string? MinValue { get; init; }
    public string? MaxValue { get; init; }
    public string ShowOnPanel { get; init; } = "None";

    public static IReadOnlyList<string> Types { get; } = ParameterTypeRules.Types;
    public static IReadOnlyList<string> ValueKinds { get; } = ["Discrete", "Range", "DiscreteAndRange"];
    public static IReadOnlyList<string> PanelOptions { get; } = ["None", "Editable", "ReadOnly"];
    internal const int MaxNameLength = 255;
    internal const int MaxTextLength = 65_534;

    internal bool SameAs(ParameterDefinition other) =>
        Name == other.Name && Type == other.Type && PromptText == other.PromptText && DescriptionOnly == other.DescriptionOnly &&
        Optional == other.Optional && AllowCustomValues == other.AllowCustomValues && AllowMultipleValues == other.AllowMultipleValues &&
        ValueKind == other.ValueKind && Values.SequenceEqual(other.Values) && DefaultValue == other.DefaultValue &&
        MinLength == other.MinLength && MaxLength == other.MaxLength && EditMask == other.EditMask && MinValue == other.MinValue &&
        MaxValue == other.MaxValue && ShowOnPanel == other.ShowOnPanel;

    /// <summary>Check the dialog against the SP40 rules and return the definition in canonical value text.</summary>
    internal ParameterDefinition Normalize()
    {
        string name = Name ?? "";
        ValidateName(name);
        if (!ParameterTypeRules.IsKnownType(Type)) throw new ArgumentException("Choose a parameter type: String, Number, Currency, Boolean, Date, Time or DateTime.");
        if (ValueKind is null || !ValueKinds.Contains(ValueKind)) throw new ArgumentException("Choose discrete values, range values, or discrete and range values.");
        if (ShowOnPanel is null || !PanelOptions.Contains(ShowOnPanel)) throw new ArgumentException("Choose how the parameter shows on the viewer panel.");
        if (ValueKind == "DiscreteAndRange" && !AllowMultipleValues)
            throw new ArgumentException("Discrete and range values need Allow multiple values.");
        if (!ParameterTypeRules.AllowsRange(Type) && ValueKind != "Discrete") throw new ArgumentException("A Boolean parameter takes discrete values only.");
        CheckText(PromptText ?? "", "prompt text");
        string mask = EditMask ?? "";
        if ((!ParameterTypeRules.AllowsEditMask(Type) && mask.Length > 0) ||
            (!ParameterTypeRules.AllowsLengthLimits(Type) && (MinLength.HasValue || MaxLength.HasValue)))
            throw new ArgumentException("Only a String parameter has an edit mask or length limits.");
        CheckText(mask, "edit mask");
        if (mask.Length > 0 && (MinLength.HasValue || MaxLength.HasValue))
            throw new ArgumentException("The parameter has an edit mask already. It cannot take a length limit.");
        if (MinLength.HasValue != MaxLength.HasValue) throw new ArgumentException("Enter both a minimum and a maximum length, or neither.");
        if (MinLength is < 0 || MaxLength is < 0 || MinLength > MaxLength)
            throw new ArgumentException("The minimum length must be zero or more and not above the maximum length.");
        if (!ParameterTypeRules.AllowsValueBounds(Type) && (MinValue != null || MaxValue != null))
            throw new ArgumentException("Minimum and maximum values apply to Number, Currency, Date, Time and DateTime parameters.");
        if ((MinValue == null) != (MaxValue == null)) throw new ArgumentException("Enter both a minimum and a maximum value, or neither.");
        string? min = MinValue == null ? null : Canonical(MinValue, "minimum value");
        string? max = MaxValue == null ? null : Canonical(MaxValue, "maximum value");
        if (min != null && Compare(min, max!) > 0) throw new ArgumentException("The minimum value must not be above the maximum value.");
        var values = new List<ParameterListValue>();
        foreach (var row in Values ?? [])
        {
            if (row is null || string.IsNullOrEmpty(row.Value)) throw new ArgumentException("Enter a value in every row of the list of values.");
            string value = Canonical(row.Value, "list value");
            string? description = string.IsNullOrEmpty(row.Description) ? null : row.Description;
            if (description != null) CheckText(description, "description");
            if (values.Any(v => Compare(v.Value, value) == 0)) throw new ArgumentException($"The list of values has {Show(value)} twice.");
            InsideLimits(value, min, max, "list value");
            values.Add(new(value, description));
        }
        if (Type == "Boolean" && values.Count > 2) throw new ArgumentException("A Boolean list of values has at most True and False.");
        string? defaultValue = string.IsNullOrEmpty(DefaultValue) ? null : Canonical(DefaultValue, "default value");
        if (defaultValue != null)
        {
            if (ValueKind == "Range") throw new ArgumentException("A range parameter has no default value.");
            InsideLimits(defaultValue, min, max, "default value");
            if (!AllowCustomValues && !values.Any(v => Compare(v.Value, defaultValue) == 0))
                throw new ArgumentException("The default value must be in the list of values when custom values are not allowed.");
        }
        if (!AllowCustomValues && values.Count == 0) throw new ArgumentException("Add a list of values or allow custom values.");
        return this with { Name = name, PromptText = PromptText ?? "", EditMask = mask, Values = values, DefaultValue = defaultValue, MinValue = min, MaxValue = max };

        void InsideLimits(string value, string? low, string? high, string what)
        {
            if (low != null && (Compare(value, low) < 0 || Compare(value, high!) > 0))
                throw new ArgumentException($"The {what} {Show(value)} is outside the minimum and maximum values.");
            if (MinLength is int shortest && MaxLength is int longest && ParameterTypeRules.AllowsLengthLimits(Type) &&
                (value.Length < shortest || value.Length > longest))
                throw new ArgumentException($"The {what} {Show(value)} must have {shortest} to {longest} characters.");
        }
    }

    internal static void ValidateName(string name)
    {
        if (name.Length == 0) throw new ArgumentException("There is no field name defined for parameter field.");
        if (name.Length > MaxNameLength) throw new ArgumentException($"Use a parameter name of up to {MaxNameLength} characters.");
        if (name.IndexOfAny(['{', '}']) >= 0) throw new ArgumentException("A parameter name cannot contain { or }.");
        if (!TextRecord.IsSupported(name) || name.Any(char.IsControl)) throw new ArgumentException("Use letters, digits, spaces and punctuation in the parameter name.");
    }

    private static readonly char[] Unstorable =
        [.. Enumerable.Range(1, 31).Where(c => c is not (9 or 10 or 13)).Select(c => (char)c), '\uFFFE', '\uFFFF'];

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static void CheckText(string text, string what)
    {
        int bytes;
        try { bytes = StrictUtf8.GetByteCount(text); }
        catch (EncoderFallbackException) { throw new ArgumentException($"Use valid Unicode text in the {what}."); }
        if (text.Contains('\0') || bytes > MaxTextLength)
            throw new ArgumentException($"Use a {what} of up to {MaxTextLength} UTF-8 bytes without NUL characters.");
        // XML 1.0 cannot hold the other control characters, and SP40 cannot load a report whose prompt text, edit mask or
        // default value contains one (R-004 review B2). Tab, CR and LF are allowed: CR and LF are stored as references.
        int bad = text.IndexOfAny(Unstorable);
        if (bad >= 0)
            throw new ArgumentException($"Remove the character U+{(int)text[bad]:X4} from the {what}. Crystal Reports cannot load a report that stores it.");
    }

    internal static string Show(string value) => "\"" + value + "\"";

    /// <summary>
    /// Check one canonical list value against the minimum and maximum value and length, as OK checks each row. A limit the
    /// dialog does not offer for the type is not checked here; OK refuses it.
    /// </summary>
    internal void CheckLimits(string value, string where)
    {
        if (ParameterTypeRules.AllowsValueBounds(Type) &&
            (MinValue != null && Compare(value, Canonical(MinValue, "minimum value")) < 0 ||
             MaxValue != null && Compare(value, Canonical(MaxValue, "maximum value")) > 0))
            throw new ArgumentException($"The value {Show(value)} on {where} is outside the minimum and maximum values.");
        if (!ParameterTypeRules.AllowsLengthLimits(Type)) return;
        if (MinLength is int shortest && value.Length < shortest)
            throw new ArgumentException($"The value {Show(value)} on {where} must have at least {shortest} characters.");
        if (MaxLength is int longest && value.Length > longest)
            throw new ArgumentException($"The value {Show(value)} on {where} must have at most {longest} characters.");
    }

    /// <summary>Parse invariant value text for this type and return it in canonical form.</summary>
    internal string Canonical(string text, string what)
    {
        string t = text.Trim();
        switch (Type)
        {
            case "String":
                CheckText(text, what);
                return text;
            case "Number" or "Currency":
                if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number) || Math.Abs(number) > 1e300)
                    throw new ArgumentException($"Enter the {what} as a number, for example 1.5.");
                return number.ToString("R", CultureInfo.InvariantCulture);
            case "Boolean":
                if (bool.TryParse(t, out bool flag)) return flag ? "true" : "false";
                throw new ArgumentException($"Enter the {what} as true or false.");
            case "Date":
                if (DateOnly.TryParseExact(t, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                throw new ArgumentException($"Enter the {what} as a date, for example 2024-01-15.");
            case "Time":
                if (TimeOnly.TryParseExact(t, ["HH:mm:ss", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) return time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                throw new ArgumentException($"Enter the {what} as a time, for example 08:30:00.");
            default:
                if (DateTime.TryParseExact(t, ["yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm", "yyyy-MM-dd HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var moment))
                    return moment.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
                throw new ArgumentException($"Enter the {what} as a date and time, for example 2024-01-15T08:30:00.");
        }
    }

    private int Compare(string a, string b) => Type switch
    {
        "Number" or "Currency" => double.Parse(a, CultureInfo.InvariantCulture).CompareTo(double.Parse(b, CultureInfo.InvariantCulture)),
        "String" => string.CompareOrdinal(a, b),
        _ => string.CompareOrdinal(a, b) // canonical date and time text sorts in time order
    };
}

/// <summary>A Field Explorer parameter command: Create, Edit, Rename or Delete in one report scope.</summary>
public sealed record ParameterChange(string Scope, string Action, string? Name = null, ParameterDefinition? Definition = null, string? NewName = null);

/// <summary>An authored parameter as the editors show it, with what the Field Explorer may do with it.</summary>
public sealed record LayoutParameterDefinition(ParameterDefinition Definition, bool CanEdit, bool CanRename, bool CanDelete)
{
    public string? ReadOnlyReason { get; init; }
    public IReadOnlyList<string> Uses { get; init; } = [];
    public int PlacedCount { get; init; }
    public string? StoredDefaultsNotice { get; init; }
    public string? Restriction { get; init; }
}
