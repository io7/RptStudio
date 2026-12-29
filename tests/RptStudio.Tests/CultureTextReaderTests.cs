using System.Globalization;
using System.Text.Json;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

/// <summary>
/// The print writes some values as text in the machine's culture: GroupName of a number group is "94,0"
/// under nb-NO and de-DE, and of a monthly group "januar - 2026" (nb-NO) or "Januar - 2026" (de-DE). The
/// formula readers read that text back in the same culture, as the value it holds.
/// </summary>
public sealed class CultureTextReaderTests
{
    private static JsonElement Value(string formula, bool basic = false)
    {
        var answer = FormulaEngine.Evaluate(JsonSerializer.SerializeToElement(new { }), new Dictionary<string, ReportFormula>(),
            [new("v", new ReportFormula(formula, basic))])["v"];
        Assert.Null(answer.Error);
        return answer.Value;
    }

    [Theory, Culture("nb-NO")]
    [InlineData("ToNumber(\"94,0\")", 94.0)]
    [InlineData("ToNumber(\"1 234,5\")", 1234.5)]
    [InlineData("CDbl(\"85,0\") + ToNumber(\" 1 234 567,25 \")", 1234652.25)]
    public void NorwegianNumberTextReadsAsItsNumber(string formula, double expected) =>
        Assert.Equal(expected, Value(formula).GetDouble());

    [Theory, Culture("nb-NO")]
    [InlineData("IsNumeric(\"94,0\") And IsNumeric(\"1 234,5\")", false)]
    [InlineData("IsDate(\"januar - 2026\")", false)]
    [InlineData("Formula = IsDate(\"januar - 2026\") And IsNumeric(\"94,0\")", true)]
    public void NorwegianTextIsANumberOrADate(string formula, bool basic) =>
        Assert.True(Value(formula, basic).GetBoolean());

    [Theory, Culture("nb-NO")]
    [InlineData("ToText(\"januar - 2026\") & \"/\" & ToText(CDate(\"januar - 2026\"), \"yyyy-MM-dd\")", "januar - 2026/2026-01-01")]
    [InlineData("ToText(DateValue(\"januar - 2026\"), \"yyyy-MM-dd\")", "2026-01-01")]
    [InlineData("ToText(CDateTime(\"2026-01-02 9:05p.m.\"), \"yyyy-MM-dd HH:mm\")", "2026-01-02 21:05")]
    public void NorwegianDateTextReadsAsItsDate(string formula, string expected) =>
        Assert.Equal(expected, Value(formula).GetString());

    // The machine's own minus sign: U+2212 under nb-NO with ICU (Linux), "-" with Windows' regional format.
    [Fact, Culture("nb-NO")]
    public void NorwegianNegativeNumberTextReadsAsItsNumber()
    {
        string minus = CultureInfo.CurrentCulture.NumberFormat.NegativeSign;
        Assert.Equal(-1234.5, Value($"ToNumber(\"{minus}1 234,5\")").GetDouble());
    }

    // Text the engine reads already keeps its reading: "94.0" stays 94 where "." separates thousands.
    [Theory, Culture("de-DE")]
    [InlineData("ToNumber(\"94,0\") + ToNumber(\"94.0\")", 188.0)]
    [InlineData("ToNumber(\"1.234,5\")", 1234.5)]
    public void GermanNumberTextReadsAsItsNumber(string formula, double expected) =>
        Assert.Equal(expected, Value(formula).GetDouble());

    [Fact, Culture("de-DE")]
    public void GermanMonthTextReadsAsItsFirstDate()
    {
        Assert.True(Value("IsDate(\"Januar - 2026\")").GetBoolean());
        Assert.Equal("2026-01-01/2026-03-01",
            Value("ToText(CDate(\"Januar - 2026\"), \"yyyy-MM-dd\") & \"/\" & ToText(DateValue(\"März - 2026\"), \"yyyy-MM-dd\")").GetString());
    }

    // Whatever a culture writes for a number or a monthly group, the readers read back its value. sv-SE and
    // fi-FI write the minus sign as nb-NO does, fr-FR separates groups with U+202F and de-CH with U+2019.
    [Theory]
    [InlineData("nb-NO")]
    [InlineData("de-DE")]
    [InlineData("sv-SE")]
    [InlineData("fi-FI")]
    [InlineData("fr-FR")]
    [InlineData("de-CH")]
    public void TextWrittenInACultureReadsBackInIt(string name)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
        try
        {
            foreach (decimal number in new[] { 94.0m, -1234.5m, 1234567.25m })
                foreach (string written in new[] { number.ToString(CultureInfo.CurrentCulture), number.ToString("N2", CultureInfo.CurrentCulture) })
                {
                    Assert.True(Value($"IsNumeric(\"{written}\")").GetBoolean(), written);
                    Assert.Equal((double)number, Value($"ToNumber(\"{written}\")").GetDouble());
                }
            for (int month = 1; month <= 12; month++)
            {
                string caption = new DateTime(2026, month, 15).ToString("MMMM - yyyy", CultureInfo.CurrentCulture);
                Assert.Equal($"2026-{month:00}-01", Value($"If IsDate(\"{caption}\") Then ToText(CDate(\"{caption}\"), \"yyyy-MM-dd\")").GetString());
            }
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    // Only what differs from the invariant culture is described, and nothing under en-US.
    [Fact]
    public void ACultureIsDescribedWhereItWritesOtherForms()
    {
        Assert.Null(FormulaCulture.Of(CultureInfo.InvariantCulture));
        Assert.Null(FormulaCulture.Of(CultureInfo.GetCultureInfo("en-US")));
        var norwegian = FormulaCulture.Of(CultureInfo.GetCultureInfo("nb-NO"))!;
        Assert.Equal("dd.MM.yyyy", norwegian.ShortDate);
        Assert.Equal("HH:mm:ss", norwegian.Time);
        Assert.Equal(",", norwegian.Decimal);
        Assert.Equal(" ", norwegian.Group);
        Assert.Contains("januar", norwegian.Months![0]);
        var german = FormulaCulture.Of(CultureInfo.GetCultureInfo("de-DE"))!;
        Assert.Equal((",", "."), (german.Decimal, german.Group));
        Assert.Contains("März", german.Months![2]);
        Assert.Null(german.Am);
    }
}
