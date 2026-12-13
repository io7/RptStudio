using System.Globalization;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

// NumberStyleRules is linked into Core and the Visual Studio host (as NumberFormatSample is).
public sealed class NumberStyleRulesTests
{
    private static readonly NumberStylePreset SystemPreset = NumberFormatPresets.All[0];
    private static readonly NumberStylePreset MinusGrouped2 = NumberFormatPresets.All.Single(p => p.Id == "minus-grouped-2");

    private static List<(string Key, string? Value)> Staged(NumberStylePreset p) =>
        NumberStyleRules.PresetValues(p.SystemDefaults, p.Negative, p.Thousands, p.DecimalPlaces, p.Rounding);

    private static List<(string Key, string? Value)> With(List<(string Key, string? Value)> values, string key, string? value) =>
        values.Select(v => v.Key == key ? (key, value) : v).ToList();

    // Calls the shared rule with effective values, as a host does after it has resolved its drafts.
    private static string Classify(IEnumerable<(string Key, string? Value)> values, bool anyFormula = false, string[]? mixed = null)
    {
        var byKey = values.ToDictionary(v => v.Key, v => v.Value);
        mixed ??= [];
        return NumberStyleRules.Classify(anyFormula, byKey.GetValueOrDefault("SystemDefaults"), mixed.Contains("SystemDefaults"),
            key => mixed.Contains(key) ? (null, true) : (byKey.GetValueOrDefault(key), false),
            NumberFormatPresets.All.Select(p => (p.Id, p.SystemDefaults, p.Negative, p.Thousands, p.DecimalPlaces, p.Rounding)));
    }

    private static FormatProperty Prop(string key, string? value, string? formula = null, string? resultType = "Number") =>
        new(key, "Number", key, value, "text", null, resultType, formula, null);

    [Fact]
    public void EveryPresetRoundTripsThroughStagingAndClassification()
    {
        foreach (var preset in NumberFormatPresets.All)
        {
            var staged = Staged(preset);
            Assert.Equal(preset.Id, Classify(staged));
            Assert.Equal(preset.Id, NumberFormatPresets.Classify(staged.Select(v => Prop(v.Key, v.Value)).ToArray()));
        }
    }

    [Fact]
    public void StagingKeepsTheHostOrderAndFixedDefaults()
    {
        Assert.Equal(new (string, string?)[]
        {
            ("SystemDefaults", "false"), ("Negative", "1"), ("Thousands", "true"), ("DecimalPlaces", "2"), ("Rounding", "9"),
            ("Zero", "false"), ("LeadingZero", "true"), ("ThousandsSymbol", ","), ("DecimalSymbol", "."),
            ("DisplayReverseSign", "false"), ("ZeroValueString", "<Default Format>")
        }, Staged(MinusGrouped2));
        Assert.Equal(new (string, string?)[] { ("SystemDefaults", "true") }, Staged(SystemPreset));
    }

    [Fact]
    public void DefaultsAndUnsetValues()
    {
        // A stored null counts as the fixed default, so the four preset values alone pick the preset.
        Assert.Equal("minus-plain-4", Classify([("SystemDefaults", "false"), ("Negative", "1"), ("Thousands", "false"), ("DecimalPlaces", "4"), ("Rounding", "7")]));
        // Nothing stored matches no preset.
        Assert.Equal(NumberStyleRules.CustomId, Classify([("SystemDefaults", "false")]));
        Assert.Equal(NumberStyleRules.CustomId, Classify([]));
        Assert.Equal(2, NumberStyleRules.DefaultDecimals);
        Assert.All(NumberFormatPresets.All.Skip(1), p => Assert.Equal(
            NumberStyleRules.DefaultRounding(int.Parse(p.DecimalPlaces!, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture), p.Rounding));
        Assert.Equal("-55,555.56", NumberStyleRules.SystemSample("0", ""));
        Assert.Equal("-$55,555.56", NumberStyleRules.SystemSample("2", "$"));
    }

    [Fact]
    public void AFormulaOverridesEveryStoredValue()
    {
        Assert.Equal(NumberStyleRules.CustomId, Classify(Staged(MinusGrouped2), anyFormula: true));
        Assert.Equal(NumberStyleRules.CustomId, Classify(Staged(SystemPreset), anyFormula: true));
        Assert.Equal(NumberStyleRules.CustomId, Classify(Staged(MinusGrouped2), anyFormula: true, mixed: ["SystemDefaults", "Rounding"]));
        Assert.Equal(NumberStyleRules.CustomId, NumberFormatPresets.Classify(
            Staged(MinusGrouped2).Select(v => v.Key == "Rounding" ? Prop(v.Key, v.Value, "9") : Prop(v.Key, v.Value)).ToArray()));
    }

    [Fact]
    public void ACustomDigitOrSymbolIsCustomStyle()
    {
        var staged = Staged(MinusGrouped2);
        Assert.Equal(NumberStyleRules.CustomId, Classify(With(staged, "DecimalPlaces", "3")));
        Assert.Equal(NumberStyleRules.CustomId, Classify(With(With(staged, "DecimalPlaces", "3"), "Rounding", "8")));
        Assert.Equal(NumberStyleRules.CustomId, Classify(With(staged, "Rounding", "12")));
        Assert.Equal(NumberStyleRules.CustomId, Classify(With(staged, "ThousandsSymbol", " ")));
        Assert.Equal(NumberStyleRules.CustomId, Classify(With(staged, "ZeroValueString", "NIL")));
        Assert.Equal("minus-grouped-4", Classify(With(With(staged, "DecimalPlaces", "4"), "Rounding", "7")));
    }

    [Fact]
    public void MixedInputsAreIndeterminateUnlessSystemDefaultsDecides()
    {
        var staged = Staged(MinusGrouped2);
        Assert.Equal(NumberStyleRules.Indeterminate, Classify(staged, mixed: ["SystemDefaults"]));
        Assert.Equal(NumberStyleRules.Indeterminate, Classify(staged, mixed: ["Rounding"]));
        Assert.Equal(NumberStyleRules.Indeterminate, Classify(staged, mixed: ["ZeroValueString"]));
        Assert.Equal(NumberStyleRules.SystemId, Classify(Staged(SystemPreset), mixed: ["DecimalPlaces", "Rounding"]));
        // A key the rule does not read never makes the style indeterminate.
        Assert.Equal(MinusGrouped2.Id, Classify(staged, mixed: ["CurrencySymbolType"]));
    }

    [Fact]
    public void TheTwoLegacyEdgesStayWithEachCaller()
    {
        // Edge 1: SystemDefaults is present, not mixed and unset. Core falls through to the presets.
        var unsetSystem = Staged(MinusGrouped2).Select(v => Prop(v.Key, v.Key == "SystemDefaults" ? null : v.Value)).ToArray();
        Assert.Equal(MinusGrouped2.Id, NumberFormatPresets.Classify(unsetSystem));
        // The hosts pass an unset SystemDefaults as mixed, which gives "".
        Assert.Equal(NumberStyleRules.Indeterminate, Classify(With(Staged(MinusGrouped2), "SystemDefaults", null), mixed: ["SystemDefaults"]));

        // Edge 2: a formula on a Number property without a result type. Core counts it.
        var zeroFormula = Staged(MinusGrouped2)
            .Select(v => v.Key == "ZeroValueString" ? Prop(v.Key, v.Value, "\"NIL\"", resultType: null) : Prop(v.Key, v.Value)).ToArray();
        Assert.Equal(NumberStyleRules.CustomId, NumberFormatPresets.Classify(zeroFormula));
        // The hosts leave it out of anyFormula, so the stored values decide.
        Assert.Equal(MinusGrouped2.Id, Classify(Staged(MinusGrouped2), anyFormula: false));
    }
}
