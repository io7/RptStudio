using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

// ParameterTypeRules is linked into Core and the Visual Studio host (as NumberStyleRules is).
public sealed class ParameterTypeRulesTests
{
    public static TheoryData<string?> InvalidTypes => new()
    {
        null, "", " ", "string", "STRING", " String ", "Date Time", "Int", "Decimal", "Unknown"
    };

    [Fact]
    public void TypeCatalogMatchesParameterDefinitionOrder()
    {
        string[] expected = ["String", "Number", "Currency", "Boolean", "Date", "Time", "DateTime"];
        Assert.Equal(expected, ParameterTypeRules.Types);
        Assert.Equal(expected, ParameterDefinition.Types);
        Assert.All(ParameterTypeRules.Types, type => Assert.True(ParameterTypeRules.IsKnownType(type)));
    }

    [Theory]
    [InlineData("String", true, true, true, false)]
    [InlineData("Number", true, false, false, true)]
    [InlineData("Currency", true, false, false, true)]
    [InlineData("Boolean", false, false, false, false)]
    [InlineData("Date", true, false, false, true)]
    [InlineData("Time", true, false, false, true)]
    [InlineData("DateTime", true, false, false, true)]
    public void KnownTypesHaveExpectedCapabilities(
        string type, bool allowsRange, bool allowsLengthLimits, bool allowsEditMask, bool allowsValueBounds)
    {
        Assert.True(ParameterTypeRules.IsKnownType(type));
        Assert.Equal(allowsRange, ParameterTypeRules.AllowsRange(type));
        Assert.Equal(allowsLengthLimits, ParameterTypeRules.AllowsLengthLimits(type));
        Assert.Equal(allowsEditMask, ParameterTypeRules.AllowsEditMask(type));
        Assert.Equal(allowsValueBounds, ParameterTypeRules.AllowsValueBounds(type));
    }

    [Theory]
    [MemberData(nameof(InvalidTypes))]
    public void InvalidTypesHaveNoCapabilities(string? type)
    {
        Assert.False(ParameterTypeRules.IsKnownType(type));
        Assert.False(ParameterTypeRules.AllowsRange(type));
        Assert.False(ParameterTypeRules.AllowsLengthLimits(type));
        Assert.False(ParameterTypeRules.AllowsEditMask(type));
        Assert.False(ParameterTypeRules.AllowsValueBounds(type));
    }

    [Theory]
    [MemberData(nameof(InvalidTypes))]
    public void NormalizeRejectsInvalidTypesBeforeTypeDependentChecks(string? type)
    {
        var definition = new ParameterDefinition
        {
            Name = "Sample",
            Type = type!,
            ValueKind = "Bogus",
            ShowOnPanel = "Bogus",
            EditMask = "000",
            MinLength = 5,
            MaxLength = 1,
            MinValue = "bad"
        };
        var error = Assert.Throws<ArgumentException>(() => definition.Normalize());
        Assert.Equal("Choose a parameter type: String, Number, Currency, Boolean, Date, Time or DateTime.", error.Message);
    }

    [Fact]
    public void NormalizePreservesValidationOrderAcrossHostRules()
    {
        // Name validation still precedes type validation.
        var emptyName = Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "", Type = "Invalid" }.Normalize());
        Assert.Equal("There is no field name defined for parameter field.", emptyName.Message);

        // DiscreteAndRange requiring AllowMultipleValues precedes Boolean range rejection.
        var boolDiscreteAndRange = Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "Flag", Type = "Boolean", ValueKind = "DiscreteAndRange", AllowMultipleValues = false }.Normalize());
        Assert.Equal("Discrete and range values need Allow multiple values.", boolDiscreteAndRange.Message);

        // Boolean range rejection precedes non-String edit mask / length rejection.
        var boolRangeAndMask = Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "Flag", Type = "Boolean", ValueKind = "Range", EditMask = "AA" }.Normalize());
        Assert.Equal("A Boolean parameter takes discrete values only.", boolRangeAndMask.Message);

        // Non-String length/mask rejection precedes incomplete length pair and typed bounds checks.
        var numberMaskAndBounds = Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "Amount", Type = "Number", MinLength = 1, MinValue = "10" }.Normalize());
        Assert.Equal("Only a String parameter has an edit mask or length limits.", numberMaskAndBounds.Message);

        // Disallowed typed bounds rejection precedes incomplete min/max value pair check.
        var stringHalfBound = Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "Code", Type = "String", MinValue = "A" }.Normalize());
        Assert.Equal("Minimum and maximum values apply to Number, Currency, Date, Time and DateTime parameters.", stringHalfBound.Message);
    }

    [Theory]
    [InlineData("String")]
    [InlineData("Number")]
    [InlineData("Currency")]
    [InlineData("Date")]
    [InlineData("Time")]
    [InlineData("DateTime")]
    public void RangeCapableTypesAcceptRangeAndDiscreteAndRange(string type)
    {
        var range = new ParameterDefinition { Name = "P", Type = type, ValueKind = "Range" }.Normalize();
        Assert.Equal("Range", range.ValueKind);

        var both = new ParameterDefinition { Name = "P", Type = type, ValueKind = "DiscreteAndRange", AllowMultipleValues = true }.Normalize();
        Assert.Equal("DiscreteAndRange", both.ValueKind);
    }

    [Theory]
    [InlineData("Range", false)]
    [InlineData("Range", true)]
    [InlineData("DiscreteAndRange", true)]
    public void BooleanRejectsRangeValueKinds(string valueKind, bool allowMultiple)
    {
        var error = Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "Flag", Type = "Boolean", ValueKind = valueKind, AllowMultipleValues = allowMultiple }.Normalize());
        Assert.Equal("A Boolean parameter takes discrete values only.", error.Message);
    }

    [Fact]
    public void BooleanAcceptsDiscreteValueKind()
    {
        var normalized = new ParameterDefinition { Name = "Flag", Type = "Boolean", ValueKind = "Discrete", DefaultValue = "True" }.Normalize();
        Assert.Equal("Discrete", normalized.ValueKind);
        Assert.Equal("true", normalized.DefaultValue);
    }

    [Fact]
    public void StringSupportsLengthLimitsAndEditMask()
    {
        var withLengths = new ParameterDefinition
        {
            Name = "Code",
            Type = "String",
            MinLength = 2,
            MaxLength = 4,
            Values = [new("AB"), new("ABCD")],
            DefaultValue = "ABC"
        }.Normalize();
        Assert.Equal((2, 4, "ABC"), (withLengths.MinLength, withLengths.MaxLength, withLengths.DefaultValue));

        var tooShortList = Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "Code", Type = "String", MinLength = 2, MaxLength = 4, Values = [new("A")] }.Normalize());
        Assert.Equal("The list value \"A\" must have 2 to 4 characters.", tooShortList.Message);

        var tooLongDefault = Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "Code", Type = "String", MinLength = 2, MaxLength = 4, DefaultValue = "ABCDE" }.Normalize());
        Assert.Equal("The default value \"ABCDE\" must have 2 to 4 characters.", tooLongDefault.Message);

        var withMask = new ParameterDefinition { Name = "Masked", Type = "String", EditMask = "AAA-000" }.Normalize();
        Assert.Equal("AAA-000", withMask.EditMask);

        var maskAndLength = Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "Both", Type = "String", EditMask = "AAA", MinLength = 1, MaxLength = 3 }.Normalize());
        Assert.Equal("The parameter has an edit mask already. It cannot take a length limit.", maskAndLength.Message);
    }

    [Theory]
    [InlineData("Number")]
    [InlineData("Currency")]
    [InlineData("Boolean")]
    [InlineData("Date")]
    [InlineData("Time")]
    [InlineData("DateTime")]
    public void NonStringTypesRejectEditMaskAndLengthLimits(string type)
    {
        const string expected = "Only a String parameter has an edit mask or length limits.";
        Assert.Equal(expected, Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "P", Type = type, EditMask = "000" }.Normalize()).Message);
        Assert.Equal(expected, Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "P", Type = type, MinLength = 1, MaxLength = 5 }.Normalize()).Message);
        Assert.Equal(expected, Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "P", Type = type, MinLength = 1 }.Normalize()).Message);
        Assert.Equal(expected, Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "P", Type = type, MaxLength = 5 }.Normalize()).Message);
    }

    [Theory]
    [InlineData("String")]
    [InlineData("Boolean")]
    public void StringAndBooleanRejectTypedValueBounds(string type)
    {
        const string expected = "Minimum and maximum values apply to Number, Currency, Date, Time and DateTime parameters.";
        Assert.Equal(expected, Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "P", Type = type, MinValue = "1", MaxValue = "2" }.Normalize()).Message);
        Assert.Equal(expected, Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "P", Type = type, MinValue = "1" }.Normalize()).Message);
        Assert.Equal(expected, Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "P", Type = type, MaxValue = "2" }.Normalize()).Message);
    }

    [Theory]
    [InlineData("Number", "1", "10.5", "2.5", "1", "10.5", "2.5", "11", "bad", "Enter the minimum value as a number, for example 1.5.")]
    [InlineData("Currency", "0", "1e2", "50", "0", "100", "50", "-1", "bad", "Enter the minimum value as a number, for example 1.5.")]
    [InlineData("Date", "2026-01-01", "2026-12-31", "2026-06-15", "2026-01-01", "2026-12-31", "2026-06-15", "2025-12-31", "2026-02-30", "Enter the minimum value as a date, for example 2024-01-15.")]
    [InlineData("Time", "08:00", "17:30", "12:00", "08:00:00", "17:30:00", "12:00:00", "18:00:00", "25:00", "Enter the minimum value as a time, for example 08:30:00.")]
    [InlineData("DateTime", "2026-01-01T00:00", "2026-12-31T23:59:59", "2026-06-15 12:30:00", "2026-01-01T00:00:00", "2026-12-31T23:59:59", "2026-06-15T12:30:00", "2027-01-01T00:00:00", "2026-13-01T00:00:00", "Enter the minimum value as a date and time, for example 2024-01-15T08:30:00.")]
    public void BoundCapableTypesValidateCanonicalizeAndEnforceBounds(
        string type, string minInput, string maxInput, string inRangeInput,
        string expectedMin, string expectedMax, string expectedValue,
        string outOfRangeInput, string invalidMinInput, string expectedParseError)
    {
        var normalized = new ParameterDefinition
        {
            Name = "Bounded",
            Type = type,
            MinValue = minInput,
            MaxValue = maxInput,
            Values = [new(inRangeInput)],
            DefaultValue = inRangeInput
        }.Normalize();
        Assert.Equal((expectedMin, expectedMax, expectedValue), (normalized.MinValue, normalized.MaxValue, normalized.DefaultValue));
        Assert.Equal(expectedValue, Assert.Single(normalized.Values).Value);

        var halfBound = Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "Bounded", Type = type, MinValue = minInput }.Normalize());
        Assert.Equal("Enter both a minimum and a maximum value, or neither.", halfBound.Message);

        var reversed = Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "Bounded", Type = type, MinValue = maxInput, MaxValue = minInput }.Normalize());
        Assert.Equal("The minimum value must not be above the maximum value.", reversed.Message);

        var outside = Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "Bounded", Type = type, MinValue = minInput, MaxValue = maxInput, DefaultValue = outOfRangeInput }.Normalize());
        Assert.Equal($"The default value \"{outOfRangeInput}\" is outside the minimum and maximum values.", outside.Message);

        var invalid = Assert.Throws<ArgumentException>(() =>
            new ParameterDefinition { Name = "Bounded", Type = type, MinValue = invalidMinInput, MaxValue = maxInput }.Normalize());
        Assert.Equal(expectedParseError, invalid.Message);
    }
}
