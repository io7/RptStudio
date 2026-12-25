using System.Text.Json;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class PrintVariableValuesTests
{
    [Fact]
    public void DuplicateComparisonIgnoresCaseAndTrailingSpacesOnStrings()
    {
        Assert.True(PrintVariableValues.SameDuplicateValue("North  ", "north"));
        Assert.False(PrintVariableValues.SameDuplicateValue("  North", "North"));
        Assert.True(PrintVariableValues.SameDuplicateValue(42d, 42d));
        Assert.False(PrintVariableValues.SameDuplicateValue(null, "0"));
        Assert.True(PrintVariableValues.SameDuplicateValue(null, null));

        using var doc = JsonDocument.Parse("""{"s":"East","n":12.5,"b":true,"z":null,"a":[1]}""");
        Assert.Equal("East", PrintVariableValues.DuplicateValue(doc.RootElement.GetProperty("s")));
        Assert.Equal(12.5d, PrintVariableValues.DuplicateValue(doc.RootElement.GetProperty("n")));
        Assert.Equal(true, PrintVariableValues.DuplicateValue(doc.RootElement.GetProperty("b")));
        Assert.Null(PrintVariableValues.DuplicateValue(doc.RootElement.GetProperty("z")));
        Assert.Equal("[1]", PrintVariableValues.DuplicateValue(doc.RootElement.GetProperty("a")));
    }

    [Fact]
    public void ReadNumberConsumesPipeDelimitedPrefixAndRejectsOutOfRangeValues()
    {
        ReadOnlySpan<char> tag = "12|0|tail";
        Assert.Equal(12, PrintVariableValues.ReadNumber(ref tag, "record number", 1));
        Assert.Equal(0, PrintVariableValues.ReadNumber(ref tag, "report of a section", 0));
        Assert.Equal("tail", tag.ToString());

        Assert.Throws<FormatException>(() =>
        {
            ReadOnlySpan<char> below = "0|rest";
            PrintVariableValues.ReadNumber(ref below, "subreport instance", 1);
        });
        Assert.Throws<FormatException>(() =>
        {
            ReadOnlySpan<char> missing = "42";
            PrintVariableValues.ReadNumber(ref missing, "record number", 0);
        });
    }

    [Fact]
    public void ScalarParsesSupportedTypesAndRejectsUnknownOnes()
    {
        Assert.Equal(true, PrintVariableValues.Scalar("1", "Boolean"));
        Assert.Equal(false, PrintVariableValues.Scalar("0", "Boolean"));
        Assert.Equal(true, PrintVariableValues.Scalar("true", "Boolean"));
        Assert.Equal("hello", PrintVariableValues.Scalar("hello", "String"));
        var dt = Assert.IsType<PrintDisplayFormats.DateInput>(PrintVariableValues.Scalar("2026-03-14T09:26:53", "DateTime"));
        Assert.Equal("2026-03-14 09:26:53", dt.date);
        Assert.Equal("""{"currency":1234.5}""", JsonSerializer.Serialize(PrintVariableValues.Scalar(1234.5m.ToString("N1"), "Currency")));
        Assert.Throws<FormatException>(() => PrintVariableValues.Scalar("1", "Money"));
    }

    [Fact]
    public void FormatRendersScalarsAndDatesAndRejectsArrays()
    {
        using var doc = JsonDocument.Parse("""{"n":1234.5,"s":"ok","d":{"iso":"2026-03-14T09:26:53","display":"3/14/2026"},"t":true,"f":false,"z":null,"a":[1]}""");
        Assert.Equal("1,234.50", PrintVariableValues.Format(doc.RootElement.GetProperty("n"), "N2", "en-US"));
        Assert.Equal("ok", PrintVariableValues.Format(doc.RootElement.GetProperty("s"), null, "en-US"));
        Assert.Equal("3/14/2026", PrintVariableValues.Format(doc.RootElement.GetProperty("d"), null, "en-US"));
        Assert.Equal("2026-03-14", PrintVariableValues.Format(doc.RootElement.GetProperty("d"), "yyyy-MM-dd", "en-US"));
        Assert.Equal(bool.TrueString, PrintVariableValues.Format(doc.RootElement.GetProperty("t"), null, "en-US"));
        Assert.Equal(bool.FalseString, PrintVariableValues.Format(doc.RootElement.GetProperty("f"), null, "en-US"));
        Assert.Equal("", PrintVariableValues.Format(doc.RootElement.GetProperty("z"), null, "en-US"));
        Assert.Throws<FormatException>(() => PrintVariableValues.Format(doc.RootElement.GetProperty("a"), null, "en-US"));
    }
}
