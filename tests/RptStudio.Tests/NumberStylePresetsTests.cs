using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed class NumberStylePresetsTests
{
    private static readonly byte[] BasicSample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private static readonly byte[] InvoiceAging = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
    private static readonly byte[] InvoiceGroupFooter = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAgingGroupFooter.rpt"));
    private static readonly byte[] OperationalManifest = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "OperationalManifest.rpt"));

    private static FormatTarget Target(ReportDocument doc, string name, bool formatDialog = true) => new("",
        doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value)
    { FormatDialog = formatDialog };

    [Fact]
    public void NativePresetListMatchesSapOrderAndRoundingOrdinals()
    {
        var expectedLabels = new[]
        {
            "System Default Number Format",
            "-1,123.00",
            "-1123",
            "-1,123",
            "-1123.00",
            "-1123.0000",
            "-1,123.0000",
            "(1123)",
            "(1,123)",
            "(1123.00)",
            "(1,123.00)",
            "(1123.0000)",
            "(1,123.0000)"
        };
        Assert.Equal(expectedLabels, NumberFormatPresets.All.Select(p => p.Label));
        Assert.True(NumberFormatPresets.All[0].SystemDefaults);
        foreach (var preset in NumberFormatPresets.All.Skip(1))
        {
            Assert.False(preset.SystemDefaults);
            Assert.Contains(preset.Negative, new[] { "1", "3" });
            Assert.Contains(preset.Thousands, new[] { "true", "false" });
            int digits = int.Parse(preset.DecimalPlaces!);
            Assert.Equal((11 - digits).ToString(), preset.Rounding);
        }
    }

    [Fact]
    public void NumberStyleCatalogIsEmittedOnlyForNumericFormatDialogs()
    {
        var doc = ReportDocument.Open(BasicSample);
        var numeric = Target(doc, "DetCreditLimit", formatDialog: true);
        var dialog = doc.InspectFormat(numeric);
        Assert.NotNull(dialog.NumberStyles);
        Assert.Equal(13, dialog.NumberStyles!.Count);

        var decimals = dialog.Properties.Single(p => p.Key == "DecimalPlaces");
        Assert.Equal("Decimals", decimals.Label);
        Assert.Equal("Number", decimals.ResultType);

        var rounding = dialog.Properties.Single(p => p.Key == "Rounding");
        Assert.Equal("Rounding", rounding.Label);
        Assert.Equal("Number", rounding.ResultType);
        Assert.Equal(17, rounding.Choices!.Count);
        Assert.Equal("1", rounding.Choices[0].Value);
        Assert.Equal("0.0000000001", rounding.Choices[0].Label);
        Assert.Equal("9", rounding.Choices[8].Value);
        Assert.Equal("0.01", rounding.Choices[8].Label);
        Assert.Equal("17", rounding.Choices[16].Value);
        Assert.Equal("1000000", rounding.Choices[16].Label);

        var currencyType = dialog.Properties.Single(p => p.Key == "CurrencySymbolType");
        Assert.Equal("Currency symbol type", currencyType.Label);
        Assert.Equal("Number", currencyType.ResultType);
        Assert.Equal(["0", "1", "2"], currencyType.Choices!.Select(c => c.Value));

        var currencyPosition = dialog.Properties.Single(p => p.Key == "CurrencyPosition");
        Assert.Equal("Currency symbol position", currencyPosition.Label);
        Assert.Equal("Number", currencyPosition.ResultType);
        Assert.Equal(["0", "1", "2", "3"], currencyPosition.Choices!.Select(c => c.Value));

        var currencySymbol = dialog.Properties.Single(p => p.Key == "CurrencySymbol");
        Assert.Equal("Currency symbol", currencySymbol.Label);
        Assert.Equal("String", currencySymbol.ResultType);

        Assert.Null(doc.InspectFormat(numeric with { FormatDialog = false }).NumberStyles);
        Assert.Null(doc.InspectFormat(Target(doc, "DetName", formatDialog: true)).NumberStyles);
        Assert.Null(doc.InspectFormat(new("", Section: 0) { IncludeSections = true }).NumberStyles);

        var aging = ReportDocument.Open(InvoiceAging);
        var grid = aging.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        Assert.Null(aging.InspectFormat(new("", grid.FormatIndex!.Value) { FormatDialog = true }).NumberStyles);
        Assert.Null(aging.InspectFormat(new("", grid.FormatIndex!.Value) { CrossTabExpert = true }).NumberStyles);
        var summaryCell = aging.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.GridId != null && o.FormatIndex == 10);
        Assert.Equal(13, aging.InspectFormat(new("", summaryCell.FormatIndex!.Value) { FormatDialog = true }).NumberStyles!.Count);
    }

    [Fact]
    public void AllTwelvePresetsAndSystemDefaultRoundtripAndPreserveUnrelatedSettings()
    {
        var doc = ReportDocument.Open(BasicSample);
        var target = Target(doc, "DetCreditLimit");
        var sibling = Target(doc, "DetBasicDoubleFn");
        var baseline = ReportDocument.Open(doc.SetObjectFormat(new(target, [
            new("BackColor", "#DDEEFF"),
            new("FontColor", Formula: "crRed", Syntax: "Crystal"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "kr ")
        ])));
        Assert.Equal(NumberFormatPresets.SystemId, NumberFormatPresets.Classify(baseline.InspectFormat(target).Properties));

        var current = baseline;
        foreach (var preset in NumberFormatPresets.All.Skip(1))
        {
            byte[] saved = current.SetObjectFormat(new(target, [
                new("SystemDefaults", "false"),
                new("Negative", preset.Negative),
                new("Thousands", preset.Thousands),
                new("DecimalPlaces", preset.DecimalPlaces),
                new("Rounding", preset.Rounding)
            ]));
            var reopened = ReportDocument.Open(saved);
            var props = reopened.InspectFormat(target).Properties;
            Assert.Equal(preset.Id, NumberFormatPresets.Classify(props));
            Assert.Equal("false", props.Single(p => p.Key == "SystemDefaults").Value);
            Assert.Equal(preset.Negative, props.Single(p => p.Key == "Negative").Value);
            Assert.Equal(preset.Thousands, props.Single(p => p.Key == "Thousands").Value);
            Assert.Equal(preset.DecimalPlaces, props.Single(p => p.Key == "DecimalPlaces").Value);
            Assert.Equal(preset.Rounding, props.Single(p => p.Key == "Rounding").Value);
            Assert.Equal("#DDEEFF", props.Single(p => p.Key == "BackColor").Value);
            Assert.Equal("crRed", props.Single(p => p.Key == "FontColor").Formula);
            Assert.Equal("2", props.Single(p => p.Key == "CurrencySymbolType").Value);
            Assert.Equal("kr ", props.Single(p => p.Key == "CurrencySymbol").Value);
            Assert.Equal(NumberFormatPresets.SystemId, NumberFormatPresets.Classify(reopened.InspectFormat(sibling).Properties));
            // Re-applying identical preset properties is byte-identical.
            Assert.Equal(saved, reopened.SetObjectFormat(new(target, [
                new("SystemDefaults", "false"),
                new("Negative", preset.Negative),
                new("Thousands", preset.Thousands),
                new("DecimalPlaces", preset.DecimalPlaces),
                new("Rounding", preset.Rounding)
            ])));
            current = reopened;
        }

        var restored = ReportDocument.Open(current.SetObjectFormat(new(target, [new("SystemDefaults", "true")])));
        var restoredProps = restored.InspectFormat(target).Properties;
        Assert.Equal(NumberFormatPresets.SystemId, NumberFormatPresets.Classify(restoredProps));
        Assert.Equal("3", restoredProps.Single(p => p.Key == "Negative").Value);
        Assert.Equal("4", restoredProps.Single(p => p.Key == "DecimalPlaces").Value);
        Assert.Equal("7", restoredProps.Single(p => p.Key == "Rounding").Value);
        Assert.Equal("crRed", restoredProps.Single(p => p.Key == "FontColor").Formula);
    }

    [Fact]
    public void OldNativeFixturesClassifyAccurately()
    {
        var basic = ReportDocument.Open(BasicSample);
        Assert.Equal(NumberFormatPresets.SystemId, NumberFormatPresets.Classify(basic.InspectFormat(Target(basic, "DetCreditLimit")).Properties));

        var groupFooter = ReportDocument.Open(InvoiceGroupFooter);
        var customRoundingCells = groupFooter.Layout.Sections.SelectMany(s => s.Objects)
            .Where(o => o.FormatIndex != null)
            .Select(o => groupFooter.InspectFormat(new("", o.FormatIndex!.Value) { FormatDialog = true }))
            .Where(s => s.NumberStyles != null && s.Properties.Any(p => p.Key == "DecimalPlaces" && p.Value == "4"))
            .ToArray();
        Assert.NotEmpty(customRoundingCells);
        Assert.All(customRoundingCells, cell =>
        {
            Assert.Equal("9", cell.Properties.Single(p => p.Key == "Rounding").Value);
            Assert.Equal(NumberFormatPresets.CustomId, NumberFormatPresets.Classify(cell.Properties));
        });

        var manifest = ReportDocument.Open(OperationalManifest);
        var noLeadZero = manifest.Layout.Sections.SelectMany(s => s.Objects)
            .Where(o => o.FormatIndex != null)
            .Select(o => manifest.InspectFormat(new("", o.FormatIndex!.Value) { FormatDialog = true }))
            .Where(s => s.NumberStyles != null && s.Properties.Any(p => p.Key == "SystemDefaults" && p.Value == "false") &&
                s.Properties.Any(p => p.Key == "LeadingZero" && p.Value == "false"))
            .ToArray();
        Assert.NotEmpty(noLeadZero);
        Assert.All(noLeadZero, cell => Assert.Equal(NumberFormatPresets.CustomId, NumberFormatPresets.Classify(cell.Properties)));

        var target = Target(basic, "DetCreditLimit");
        var withFormulaOnSystem = ReportDocument.Open(basic.SetObjectFormat(new(target, [new("DecimalPlaces", Formula: "3")])));
        Assert.Equal("true", withFormulaOnSystem.InspectFormat(target).Properties.Single(p => p.Key == "SystemDefaults").Value);
        Assert.Equal(NumberFormatPresets.CustomId, NumberFormatPresets.Classify(withFormulaOnSystem.InspectFormat(target).Properties));

        var withRoundingOnSystem = ReportDocument.Open(basic.SetObjectFormat(new(target, [new("Rounding", Formula: "-1")])));
        Assert.Equal("true", withRoundingOnSystem.InspectFormat(target).Properties.Single(p => p.Key == "SystemDefaults").Value);
        Assert.Equal(NumberFormatPresets.CustomId, NumberFormatPresets.Classify(withRoundingOnSystem.InspectFormat(target).Properties));

        var withCurrencyType = ReportDocument.Open(basic.SetObjectFormat(new(target, [new("CurrencySymbolType", "2")])));
        Assert.Equal("true", withCurrencyType.InspectFormat(target).Properties.Single(p => p.Key == "SystemDefaults").Value);
        Assert.Equal(NumberFormatPresets.SystemId, NumberFormatPresets.Classify(withCurrencyType.InspectFormat(target).Properties));

        var withCurrencyTypePreset = ReportDocument.Open(basic.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("Negative", "1"),
            new("Thousands", "true"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", "2")
        ])));
        Assert.Equal("minus-grouped-2", NumberFormatPresets.Classify(withCurrencyTypePreset.InspectFormat(target).Properties));

        var withCurrencyFormula = ReportDocument.Open(basic.SetObjectFormat(new(target, [new("CurrencySymbol", Formula: "\"kr \"")])));
        Assert.Equal("true", withCurrencyFormula.InspectFormat(target).Properties.Single(p => p.Key == "SystemDefaults").Value);
        Assert.Equal(NumberFormatPresets.CustomId, NumberFormatPresets.Classify(withCurrencyFormula.InspectFormat(target).Properties));

        var withCurrencyTypeFormula = ReportDocument.Open(basic.SetObjectFormat(new(target, [new("CurrencySymbolType", Formula: "crFloatingCurrencySymbol")])));
        Assert.Equal("true", withCurrencyTypeFormula.InspectFormat(target).Properties.Single(p => p.Key == "SystemDefaults").Value);
        Assert.Equal(NumberFormatPresets.CustomId, NumberFormatPresets.Classify(withCurrencyTypeFormula.InspectFormat(target).Properties));

        var withCurrencyPositionLiteral = ReportDocument.Open(basic.SetObjectFormat(new(target, [new("CurrencyPosition", "2")])));
        Assert.Equal("true", withCurrencyPositionLiteral.InspectFormat(target).Properties.Single(p => p.Key == "SystemDefaults").Value);
        Assert.Equal(NumberFormatPresets.SystemId, NumberFormatPresets.Classify(withCurrencyPositionLiteral.InspectFormat(target).Properties));

        var withCurrencyPositionFormula = ReportDocument.Open(basic.SetObjectFormat(new(target, [new("CurrencyPosition", Formula: "crTrailingCurrencyInsideNegative")])));
        Assert.Equal("true", withCurrencyPositionFormula.InspectFormat(target).Properties.Single(p => p.Key == "SystemDefaults").Value);
        Assert.Equal(NumberFormatPresets.CustomId, NumberFormatPresets.Classify(withCurrencyPositionFormula.InspectFormat(target).Properties));
    }

    [Fact]
    public void LiteralRoundingRespectsRasEnumLimitsAndRemainsIndependentOfDirectDecimalEdits()
    {
        var doc = ReportDocument.Open(BasicSample);
        var target = Target(doc, "DetCreditLimit");
        foreach (string ordinal in new[] { "1", "10", "17" })
        {
            var edited = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("SystemDefaults", "false"), new("Rounding", ordinal)])));
            var props = edited.InspectFormat(target).Properties;
            Assert.Equal(ordinal, props.Single(p => p.Key == "Rounding").Value);
            Assert.Equal(NumberFormatPresets.CustomId, NumberFormatPresets.Classify(props));
        }
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("Rounding", "0")])));
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("Rounding", "18")])));

        var directDecimals = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("DecimalPlaces", "4")])));
        var directProps = directDecimals.InspectFormat(target).Properties;
        Assert.Equal("false", directProps.Single(p => p.Key == "SystemDefaults").Value);
        Assert.Equal("4", directProps.Single(p => p.Key == "DecimalPlaces").Value);
        Assert.Equal("9", directProps.Single(p => p.Key == "Rounding").Value);
        Assert.Equal(NumberFormatPresets.CustomId, NumberFormatPresets.Classify(directProps));

        var directRounding = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("Rounding", "12")])));
        var directRoundingProps = directRounding.InspectFormat(target).Properties;
        Assert.Equal("false", directRoundingProps.Single(p => p.Key == "SystemDefaults").Value);
        Assert.Equal("12", directRoundingProps.Single(p => p.Key == "Rounding").Value);
        Assert.Equal(NumberFormatPresets.CustomId, NumberFormatPresets.Classify(directRoundingProps));
    }

    [Fact]
    public void ClearingConditionalFormulaWhileApplyingPresetRoundtripsCleanly()
    {
        var doc = ReportDocument.Open(BasicSample);
        var target = Target(doc, "DetCreditLimit");
        var withFormula = ReportDocument.Open(doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("FontColor", Formula: "crBlue", Syntax: "Crystal"),
            new("DecimalPlaces", Formula: "If CurrentFieldValue < 0 Then 3 Else 1", Syntax: "Crystal"),
            new("Rounding", Formula: "If CurrentFieldValue < 0 Then 1 Else 0", Syntax: "Crystal")
        ])));
        Assert.Equal(NumberFormatPresets.CustomId, NumberFormatPresets.Classify(withFormula.InspectFormat(target).Properties));

        var preset = NumberFormatPresets.All.Single(p => p.Label == "(1123)");
        var cleared = ReportDocument.Open(withFormula.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("Negative", preset.Negative),
            new("Thousands", preset.Thousands),
            new("DecimalPlaces", Value: preset.DecimalPlaces, Formula: ""),
            new("Rounding", Value: preset.Rounding, Formula: "")
        ])));
        var props = cleared.InspectFormat(target).Properties;
        Assert.Equal(preset.Id, NumberFormatPresets.Classify(props));
        Assert.Null(props.Single(p => p.Key == "DecimalPlaces").Formula);
        Assert.Null(props.Single(p => p.Key == "Rounding").Formula);
        Assert.Equal("0", props.Single(p => p.Key == "DecimalPlaces").Value);
        Assert.Equal("11", props.Single(p => p.Key == "Rounding").Value);
        Assert.Equal("crBlue", props.Single(p => p.Key == "FontColor").Formula);
    }

    [Theory]
    [InlineData(true, false, "1", true, true, 2, 9, ",", ".", "-55,555.56")]
    [InlineData(false, false, "1", true, true, 2, 9, ",", ".", "-55,555.56")]
    [InlineData(false, false, "1", false, true, 0, 11, ",", ".", "-55556")]
    [InlineData(false, false, "1", true, true, 0, 11, ",", ".", "-55,556")]
    [InlineData(false, false, "1", false, true, 2, 9, ",", ".", "-55555.56")]
    [InlineData(false, false, "1", false, true, 4, 7, ",", ".", "-55555.5556")]
    [InlineData(false, false, "1", true, true, 4, 7, ",", ".", "-55,555.5556")]
    [InlineData(false, false, "3", false, true, 0, 11, ",", ".", "(55556)")]
    [InlineData(false, false, "3", true, true, 0, 11, ",", ".", "(55,556)")]
    [InlineData(false, false, "3", false, true, 2, 9, ",", ".", "(55555.56)")]
    [InlineData(false, false, "3", true, true, 2, 9, ",", ".", "(55,555.56)")]
    [InlineData(false, false, "3", false, true, 4, 7, ",", ".", "(55555.5556)")]
    [InlineData(false, false, "3", true, true, 4, 7, ",", ".", "(55,555.5556)")]
    [InlineData(false, false, "1", true, true, 4, 9, ",", ".", "-55,555.5600")]
    [InlineData(false, false, "1", true, true, 2, 12, ",", ".", "-55,560.00")]
    [InlineData(false, false, "2", true, true, 2, 9, " ", ",", "55 555,56-")]
    [InlineData(false, false, "0", false, true, 10, 1, ",", ".", "55555.5555555556")]
    [InlineData(false, false, "1", true, false, 2, 17, ",", ".", ".00")]
    [InlineData(false, true, "1", true, true, 2, 17, ",", ".", "")]
    public void SamplePreviewMatchesSapFormatAcrossPresetsAndCustomRounding(bool systemDefaults, bool zero, string negative,
        bool thousands, bool leadingZero, int decimals, int rounding, string thousandsSymbol, string decimalSymbol, string expected)
    {
        string actual = systemDefaults
            ? NumberFormatSample.Format(false, "1", true, true, 2, 9, ",", ".", currencyPosition: "1")
            : NumberFormatSample.Format(zero, negative, thousands, leadingZero, decimals, rounding, thousandsSymbol, decimalSymbol);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(false, "1", true, true, 2, 9, ",", ".", "0", "$", "0", "-55,555.56")]
    [InlineData(true, "1", true, true, 2, 17, ",", ".", "2", "$", "0", "")]
    [InlineData(false, "1", true, true, 2, 9, ",", ".", "2", "$", "0", "$-55,555.56")]
    [InlineData(false, "1", true, true, 2, 9, ",", ".", "2", "$", "1", "-$55,555.56")]
    [InlineData(false, "1", true, true, 2, 9, ",", ".", "2", "$", "2", "-55,555.56$")]
    [InlineData(false, "1", true, true, 2, 9, ",", ".", "2", "$", "3", "-55,555.56$")]
    [InlineData(false, "3", true, true, 2, 9, ",", ".", "1", "kr ", "0", "kr (55,555.56)")]
    [InlineData(false, "3", true, true, 2, 9, ",", ".", "1", "$", "1", "($55,555.56)")]
    [InlineData(false, "3", true, true, 2, 9, ",", ".", "1", "$", "2", "(55,555.56)$")]
    [InlineData(false, "3", true, true, 2, 9, ",", ".", "1", "$", "3", "(55,555.56$)")]
    [InlineData(false, "2", true, true, 2, 9, " ", ",", "2", "€", "0", "€55 555,56-")]
    [InlineData(false, "2", true, true, 2, 9, " ", ",", "2", "€", "2", "55 555,56-€")]
    [InlineData(false, "2", true, true, 2, 9, " ", ",", "2", "€", "3", "55 555,56€-")]
    [InlineData(false, "0", false, true, 2, 9, ",", ".", "2", "$", "0", "$55555.56")]
    [InlineData(false, "0", false, true, 2, 9, ",", ".", "2", "$", "2", "55555.56$")]
    public void SamplePreviewAppliesCurrencySymbolWhenEnabled(bool zero, string negative,
        bool thousands, bool leadingZero, int decimals, int rounding, string thousandsSymbol, string decimalSymbol,
        string currencySymbolType, string currencySymbol, string currencyPosition, string expected)
    {
        Assert.Equal(expected, NumberFormatSample.Format(
            zero, negative, thousands, leadingZero, decimals, rounding, thousandsSymbol, decimalSymbol,
            currencySymbolType, currencySymbol, currencyPosition));
    }

    [Fact]
    public void MixedPropertiesClassifyAsMultipleValues()
    {
        static FormatProperty Prop(string key, string? value, bool mixed = false, string? formula = null) =>
            new(key, "Number", key, mixed ? null : value, "text", null, key == "DecimalPlaces" ? "Number" : null, formula, null) { Mixed = mixed };

        Assert.Equal("", NumberFormatPresets.Classify([
            Prop("SystemDefaults", null, mixed: true),
            Prop("DecimalPlaces", "2"),
            Prop("Rounding", "9")
        ]));
        Assert.Equal("", NumberFormatPresets.Classify([
            Prop("SystemDefaults", "false"),
            Prop("Negative", "1"),
            Prop("Thousands", "true"),
            Prop("DecimalPlaces", null, mixed: true),
            Prop("Rounding", "9")
        ]));
        Assert.Equal(NumberFormatPresets.SystemId, NumberFormatPresets.Classify([
            Prop("SystemDefaults", "true"),
            Prop("DecimalPlaces", null, mixed: true),
            Prop("Rounding", null, mixed: true)
        ]));
    }
}
