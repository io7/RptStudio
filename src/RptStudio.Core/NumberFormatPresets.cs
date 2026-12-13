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
    public const string SystemId = NumberStyleRules.SystemId;
    public const string CustomId = NumberStyleRules.CustomId;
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
            NumberStyleRules.DefaultRounding(decimals).ToString(CultureInfo.InvariantCulture));

    // Core counts a formula on any Number property, and an unset SystemDefaults falls through to the presets.
    // The hosts differ on both edges; NumberStyleRules leaves that choice to each caller.
    public static string Classify(IReadOnlyList<FormatProperty> properties)
    {
        FormatProperty? Find(string key) => properties.FirstOrDefault(p => p.Key == key);
        var numberProps = properties.Where(p => p.Tab == "Number").ToArray();
        var system = Find("SystemDefaults");
        return NumberStyleRules.Classify(
            anyFormula: numberProps.Any(p => !string.IsNullOrWhiteSpace(p.Formula)),
            systemDefaults: system?.Value,
            systemDefaultsMixed: system is { Mixed: true },
            read: key => (Find(key)?.Value, numberProps.Any(p => p.Key == key && p.Mixed)),
            presets: All.Select(p => (p.Id, p.SystemDefaults, p.Negative, p.Thousands, p.DecimalPlaces, p.Rounding)));
    }
}
