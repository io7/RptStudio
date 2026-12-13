using System;
using System.Collections.Generic;
using System.Linq;

namespace RptStudio;

// The Number tab's style presets: the values a preset stages, and the rule that maps effective values back to a preset.
// Linked into Core and the Visual Studio host. Each caller resolves its own drafts, formula scope, nulls and mixed values.
internal static class NumberStyleRules
{
    internal const string SystemId = "system";
    internal const string CustomId = "custom";
    internal const string Indeterminate = "";
    internal const int DefaultDecimals = 2;

    // The four values that tell the non-system presets apart.
    private static readonly string[] PresetKeys = { "Negative", "Thousands", "DecimalPlaces", "Rounding" };

    // Values every non-system preset stages besides its own four. A stored null also counts as the default.
    internal static readonly (string Key, string Value)[] FixedDefaults =
    {
        ("Zero", "false"),
        ("LeadingZero", "true"),
        ("ThousandsSymbol", ","),
        ("DecimalSymbol", "."),
        ("DisplayReverseSign", "false"),
        ("ZeroValueString", "<Default Format>")
    };

    internal static int DefaultRounding(int decimals) => 11 - decimals;

    // The values staged when a preset is chosen, in staging order.
    internal static List<(string Key, string? Value)> PresetValues(bool systemDefaults,
        string? negative, string? thousands, string? decimalPlaces, string? rounding)
    {
        var values = new List<(string Key, string? Value)> { ("SystemDefaults", systemDefaults ? "true" : "false") };
        if (systemDefaults) return values;
        values.Add(("Negative", negative));
        values.Add(("Thousands", thousands));
        values.Add(("DecimalPlaces", decimalPlaces));
        values.Add(("Rounding", rounding));
        foreach (var d in FixedDefaults) values.Add((d.Key, d.Value));
        return values;
    }

    // Returns a preset id, CustomId, or Indeterminate ("") when the targets differ.
    // read gives the effective value of a Number property and whether it is mixed.
    internal static string Classify(bool anyFormula, string? systemDefaults, bool systemDefaultsMixed,
        Func<string, (string? Value, bool Mixed)> read,
        IEnumerable<(string Id, bool SystemDefaults, string? Negative, string? Thousands, string? DecimalPlaces, string? Rounding)> presets)
    {
        if (anyFormula) return CustomId;
        if (systemDefaultsMixed) return Indeterminate;
        if (systemDefaults == "true") return SystemId;
        var values = PresetKeys.Concat(FixedDefaults.Select(d => d.Key)).ToDictionary(key => key, read);
        if (values.Values.Any(v => v.Mixed)) return Indeterminate;
        if (FixedDefaults.Any(d => values[d.Key].Value != null && values[d.Key].Value != d.Value)) return CustomId;
        foreach (var preset in presets)
        {
            if (!preset.SystemDefaults &&
                preset.Negative == values["Negative"].Value &&
                preset.Thousands == values["Thousands"].Value &&
                preset.DecimalPlaces == values["DecimalPlaces"].Value &&
                preset.Rounding == values["Rounding"].Value)
                return preset.Id;
        }
        return CustomId;
    }

    // The sample for "System Default Number Format".
    internal static string SystemSample(string currencySymbolType, string currencySymbol) =>
        NumberFormatSample.Format(false, "1", true, true, DefaultDecimals, DefaultRounding(DefaultDecimals), ",", ".",
            currencySymbolType, currencySymbol, "1");
}
