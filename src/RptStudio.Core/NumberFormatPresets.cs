using System.Globalization;

namespace RptStudio.Core;

public sealed record NumberStylePreset(
    string Id,
    string Label,
    bool SystemDefaults,
    string? Negative = null,
    string? Thousands = null,
    string? DecimalPlaces = null,
    string? Rounding = null);

public static class NumberFormatPresets
{
    public const string SystemId = "system";
    public const string CustomId = "custom";
    public const string CustomLabel = "Custom Style";
    public const string FormulaWarningTitle = "Warning!";
    public const string FormulaWarningMessage = "A new format without formulas was selected.  This will delete your previous formulas.";

    public static IReadOnlyList<NumberStylePreset> All { get; } =
    [
        new(SystemId, "System Default Number Format", true),
        Preset("minus-grouped-2", "-1,123.00", "1", true, 2),
        Preset("minus-plain-0", "-1123", "1", false, 0),
        Preset("minus-grouped-0", "-1,123", "1", true, 0),
        Preset("minus-plain-2", "-1123.00", "1", false, 2),
        Preset("minus-plain-4", "-1123.0000", "1", false, 4),
        Preset("minus-grouped-4", "-1,123.0000", "1", true, 4),
        Preset("parens-plain-0", "(1123)", "3", false, 0),
        Preset("parens-grouped-0", "(1,123)", "3", true, 0),
        Preset("parens-plain-2", "(1123.00)", "3", false, 2),
        Preset("parens-grouped-2", "(1,123.00)", "3", true, 2),
        Preset("parens-plain-4", "(1123.0000)", "3", false, 4),
        Preset("parens-grouped-4", "(1,123.0000)", "3", true, 4)
    ];

    private static NumberStylePreset Preset(string id, string label, string negative, bool thousands, int decimals) =>
        new(id, label, false, negative, thousands ? "true" : "false",
            decimals.ToString(CultureInfo.InvariantCulture),
            (11 - decimals).ToString(CultureInfo.InvariantCulture));

    public static string Classify(IReadOnlyList<FormatProperty> properties)
    {
        FormatProperty? Find(string key) => properties.FirstOrDefault(p => p.Key == key);
        var numberProps = properties.Where(p => p.Tab == "Number").ToArray();
        if (numberProps.Any(p => !string.IsNullOrWhiteSpace(p.Formula)))
            return CustomId;
        var system = Find("SystemDefaults");
        if (system is { Mixed: true }) return "";
        if (system?.Value == "true") return SystemId;
        if (numberProps.Any(p => p.Mixed && p.Key is "Zero" or "Negative" or "Thousands" or "LeadingZero" or "DecimalPlaces" or "Rounding" or "ThousandsSymbol" or "DecimalSymbol" or "DisplayReverseSign" or "ZeroValueString"))
            return "";
        string? Value(string key) => Find(key)?.Value;
        if (Value("Zero") is not (null or "false") ||
            Value("LeadingZero") is not (null or "true") ||
            Value("ThousandsSymbol") is not (null or ",") ||
            Value("DecimalSymbol") is not (null or ".") ||
            Value("DisplayReverseSign") is not (null or "false") ||
            Value("ZeroValueString") is not (null or "<Default Format>"))
            return CustomId;
        string? negative = Value("Negative");
        string? thousands = Value("Thousands");
        string? decimals = Value("DecimalPlaces");
        string? rounding = Value("Rounding");
        foreach (var preset in All)
        {
            if (preset.SystemDefaults) continue;
            if (preset.Negative == negative &&
                preset.Thousands == thousands &&
                preset.DecimalPlaces == decimals &&
                preset.Rounding == rounding)
                return preset.Id;
        }
        return CustomId;
    }
}
