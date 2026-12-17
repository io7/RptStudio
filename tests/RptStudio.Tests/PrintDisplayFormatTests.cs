using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class PrintDisplayFormatTests
{
    private static LayoutObject ObjectWith(NumberDisplay? number = null, BooleanDisplay? boolean = null, TemporalDisplay? temporal = null) =>
        new("Field1", "Field", "", false, new(0, 0, 1000, 240), "Arial", 10, false, false, false, null, null, "Left")
        {
            NumberDisplay = number,
            BooleanDisplay = boolean,
            TemporalDisplay = temporal
        };

    [Theory]
    [InlineData("DecimalPlaces", "Number")]
    [InlineData("CurrencySymbol", "Number")]
    [InlineData("OneCurrencySymbolPerPage", "Number")]
    [InlineData("BooleanOutput", "Boolean")]
    [InlineData("DateWindowsDefault", "Temporal")]
    [InlineData("TimeBase", "Temporal")]
    [InlineData("DisplayString", null)]
    [InlineData("FontColor", null)]
    [InlineData("Suppress", null)]
    public void ClassifiesDisplayFormatPropertiesByFamily(string property, string? expected)
    {
        Assert.Equal(expected, PrintDisplayFormats.PropertyKind(property)?.ToString());
        Assert.Equal(expected != null, PrintDisplayFormats.IsFormatProperty(property));
    }

    [Fact]
    public void MatchesRulesAndSiblingsWithinTheSameDisplayFamily()
    {
        var number = new NumberDisplay(2, 2, 2);
        var boolean = new BooleanDisplay(1, null);
        var temporal = new TemporalDisplay(10, true, null, null, null, []);

        var numberObj = ObjectWith(number: number);
        var boolObj = ObjectWith(boolean: boolean);
        var temporalObj = ObjectWith(temporal: temporal);

        var numberTarget = PrintDisplayFormats.TargetFor(numberObj);
        var boolTarget = PrintDisplayFormats.TargetFor(boolObj);
        var temporalTarget = PrintDisplayFormats.TargetFor(temporalObj);

        Assert.Equal(PrintDisplayKind.Number, numberTarget?.Kind);
        Assert.Equal(PrintDisplayKind.Boolean, boolTarget?.Kind);
        Assert.Equal(PrintDisplayKind.Temporal, temporalTarget?.Kind);

        Assert.NotNull(PrintDisplayFormats.MatchRule(numberTarget, "DecimalPlaces"));
        Assert.NotNull(PrintDisplayFormats.MatchRule(numberTarget, "DisplayString"));
        Assert.Null(PrintDisplayFormats.MatchRule(numberTarget, "BooleanOutput"));
        Assert.Null(PrintDisplayFormats.MatchRule(numberTarget, "DateWindowsDefault"));
        Assert.Null(PrintDisplayFormats.MatchRule(numberTarget, "FontColor"));

        Assert.NotNull(PrintDisplayFormats.MatchRule(boolTarget, "BooleanOutput"));
        Assert.NotNull(PrintDisplayFormats.MatchRule(boolTarget, "DisplayString"));
        Assert.Null(PrintDisplayFormats.MatchRule(boolTarget, "DecimalPlaces"));

        Assert.NotNull(PrintDisplayFormats.MatchRule(temporalTarget, "DateWindowsDefault"));
        Assert.NotNull(PrintDisplayFormats.MatchRule(temporalTarget, "DisplayString"));
        Assert.Null(PrintDisplayFormats.MatchRule(temporalTarget, "BooleanOutput"));

        Assert.True(PrintDisplayFormats.SameFamily("DecimalPlaces", "CurrencySymbol"));
        Assert.True(PrintDisplayFormats.SameFamily("DateWindowsDefault", "TimeBase"));
        Assert.False(PrintDisplayFormats.SameFamily("DecimalPlaces", "DateWindowsDefault"));
        Assert.False(PrintDisplayFormats.SameFamily("DecimalPlaces", "DisplayString"));

        Assert.True(PrintDisplayFormats.SupportsProperty(numberObj, "DecimalPlaces"));
        Assert.False(PrintDisplayFormats.SupportsProperty(numberObj, "BooleanOutput"));
        Assert.True(PrintDisplayFormats.SupportsProperty(numberObj, "FontColor"));
    }

    [Fact]
    public void MapsPlacedValueBindingsAndPhaseRestrictionsConsistently()
    {
        Assert.Equal(("\u0002PlacedNumber", "Decimal"), PrintDisplayFormats.PlacedValueBinding(PrintDisplayKind.Number));
        Assert.Equal(("\u0002PlacedBoolean", "Boolean"), PrintDisplayFormats.PlacedValueBinding(PrintDisplayKind.Boolean));
        Assert.Equal(("\u0002PlacedTemporal", "DateTime"), PrintDisplayFormats.PlacedValueBinding(PrintDisplayKind.Temporal));

        var checks = FormulaEngine.CheckFormulas([
            new("WhileReadingRecords; 1"),
            new("BeforeReadingRecords; 1"),
            new("WhilePrintingRecords; 1")
        ]);
        Assert.Equal("this script needs a record or summary evaluation phase before printing.", PrintDisplayFormats.UnsupportedPhase(checks[0], isCondition: true));
        Assert.Equal("BeforeReadingRecords needs a named formula field.", PrintDisplayFormats.UnsupportedPhase(checks[1], isCondition: true));
        Assert.Null(PrintDisplayFormats.UnsupportedPhase(checks[1], isCondition: false));
        Assert.Null(PrintDisplayFormats.UnsupportedPhase(checks[2], isCondition: true));
    }

    [Fact]
    public void DetectsOneCurrencySymbolPerPageOnlyForNumericTargets()
    {
        var staticOne = new NumberDisplay(2, 2, 2) { OneSymbolPerPage = true };
        var dynamicOne = new NumberDisplay(2, 2, 2);
        var boolTarget = PrintDisplayFormats.TargetFor(ObjectWith(boolean: new BooleanDisplay(1, null)));

        Assert.True(PrintDisplayFormats.UsesOneSymbolPerPage(PrintDisplayFormats.TargetFor(ObjectWith(number: staticOne)), "DecimalPlaces"));
        Assert.True(PrintDisplayFormats.UsesOneSymbolPerPage(PrintDisplayFormats.TargetFor(ObjectWith(number: dynamicOne)), "OneCurrencySymbolPerPage"));
        Assert.False(PrintDisplayFormats.UsesOneSymbolPerPage(PrintDisplayFormats.TargetFor(ObjectWith(number: dynamicOne)), "DecimalPlaces"));
        Assert.False(PrintDisplayFormats.UsesOneSymbolPerPage(boolTarget, "OneCurrencySymbolPerPage"));
    }
}
