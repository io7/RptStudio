using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class CalendarScriptTests
{
    [Theory]
    [InlineData("Day(Date(2024, 2, 29))", 29)]
    [InlineData("Day(Date(-1.75))", 29)]
    [InlineData("Day(Date(50))", 18)]
    [InlineData("Day(Date(\"September 20, 1999\"))", 20)]
    [InlineData("Year(Date(#2025-06-15 14:30:08#))", 2025)]
    [InlineData("Hour(Time(13, 45, 12))", 13)]
    [InlineData("Minute(Time(0.5))", 0)]
    [InlineData("Hour(Time(-0.25))", 18)]
    [InlineData("Second(Time(#2025-06-15 14:30:08#))", 8)]
    [InlineData("Day(DateTime(Date(2024,2,29),Time(13,0,0)))", 29)]
    [InlineData("Minute(DateTime(2025,6,15,14,30,8))", 30)]
    public void CrystalCalendarConstructorsValidateAndEvaluate(string text, int expected)
    {
        var formula = new ReportFormula(text);
        Assert.Null(FormulaEngine.CheckFormulas([formula], new Dictionary<string, int>())[0].Error);
        var result = FormulaEngine.Evaluate(JsonSerializer.SerializeToElement(new { }), new Dictionary<string, ReportFormula>(), [new("v", formula)])["v"];
        Assert.Null(result.Error);
        Assert.Equal(expected, result.Value.GetDouble());
    }

    [Theory]
    [InlineData("Date(2024,2,29)", 4)]
    [InlineData("Time(13,45,12)", 5)]
    [InlineData("DateTime(2025,6,15,14,30,8)", 6)]
    public void ConstructorKeepsItsNativeResultTypeAndDialect(string source, int type)
    {
        Assert.Equal(type, FormulaEngine.CheckFormulas([new(source)], new Dictionary<string, int>())[0].ResultKind);
        var incorrect = FormulaEngine.CheckFormulas([new("Formula = " + source, true)], new Dictionary<string, int>())[0];
        Assert.Contains("Basic syntax", incorrect.Error);
        Assert.Null(FormulaEngine.CheckFormulas([new("Formula = C" + source, true)], new Dictionary<string, int>())[0].Error);
        Assert.NotNull(FormulaEngine.CheckFormulas([new("Date(2024, 2)")], new Dictionary<string, int>())[0].Error);
    }

    [Theory]
    [InlineData(false, "Local DateVar dayStamp := CDate(2024,2,28); Local TimeVar clockStamp := CTime(13,45,7); (dayStamp + 1) + clockStamp")]
    [InlineData(true, "Dim dayStamp As Date\nDim clockStamp As Time\ndayStamp = CDate(2024,2,28)\nclockStamp = CTime(13,45,7)\nFormula = (dayStamp + 1) + clockStamp")]
    public void AddingAClockToADateReturnsDateTime(bool basic, string source)
    {
        var formula = new ReportFormula(source, basic);
        var check = FormulaEngine.CheckFormulas([formula], new Dictionary<string, int>())[0];
        Assert.Null(check.Error);
        Assert.Equal(6, check.ResultKind);
        var result = FormulaEngine.Evaluate(JsonSerializer.SerializeToElement(new { }), new Dictionary<string, ReportFormula>(), [new("stamp", formula)])["stamp"];
        Assert.Null(result.Error);
        var literal = new ReportFormula("CDateTime(2024,2,29,13,45,7)");
        var expected = FormulaEngine.Evaluate(JsonSerializer.SerializeToElement(new { }), new Dictionary<string, ReportFormula>(), [new("stamp", literal)])["stamp"];
        Assert.Equal(expected.Value.GetString(), result.Value.GetString());
    }

    [Theory]
    [InlineData("CTime(1,0,0)", "CDate(2024,1,1)")]
    [InlineData("CDate(2024,1,1)", "CDate(2024,1,2)")]
    [InlineData("CTime(1,0,0)", "CTime(2,0,0)")]
    [InlineData("CDateTime(2024,1,1,0,0,0)", "CTime(1,0,0)")]
    public void TwoCalendarValuesMustBeADateFollowedByATime(string left, string right)
    {
        var crystal = new ReportFormula(left + " + " + right);
        var basic = new ReportFormula("Formula = " + crystal.Text, true);
        Assert.All(FormulaEngine.CheckFormulas([crystal, basic], new Dictionary<string, int>()), check => Assert.NotNull(check.Error));
    }

    [Fact]
    public void DateAdditionUsesTheCurrentRowsTypesAndEvaluatesBothOperandsOnce()
    {
        var rows = new[]
        {
            JsonSerializer.SerializeToElement(new { left = "2024-02-29", right = "13:45:07" }),
            JsonSerializer.SerializeToElement(new { left = new { date = "2024-02-29" }, right = new { date = "13:45:07" } }),
            JsonSerializer.SerializeToElement(new { left = 1, right = 2 })
        };
        var sum = new ReportFormula("{left} + {right}");
        var checks = FormulaEngine.EvaluateRows(rows, new Dictionary<string, ReportFormula>(), [new("sum", sum)], new DateOnly(2024,2,29), false);
        Assert.All(checks, c => Assert.Null(c["sum"].Error));
        Assert.Equal("2024-02-2913:45:07", checks[0]["sum"].Value.GetString());
        var explicitStamp = FormulaEngine.Evaluate(rows[1], new Dictionary<string, ReportFormula>(), [new("v", new("CDateTime({left},{right})"))])["v"];
        Assert.Equal(explicitStamp.Value.GetString(), checks[1]["sum"].Value.GetString());
        Assert.Equal(3, checks[2]["sum"].Value.GetDouble());

        const string expression = "Local NumberVar count := 0; Local DateTimeVar stamp := CDate(2024,2,(count := count + 1)) + CTime((count := count + 1),0,0); Day(stamp) * 100 + Hour(stamp) * 10 + count";
        var evaluated = FormulaEngine.Evaluate(rows[0], new Dictionary<string, ReportFormula>(), [new("v", new(expression))])["v"];
        Assert.Null(evaluated.Error);
        Assert.Equal(122, evaluated.Value.GetDouble());
    }

    [Fact]
    public async Task NamedDateAndTimeFieldsReopenAndPrintInBothDialects()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        bytes = ReportDocument.Open(bytes).SetScript(new("", "DeliveryDate", "Crystal", "Date", "CDate(2024,2,29)"));
        bytes = ReportDocument.Open(bytes).SetScript(new("", "DeliveryTime", "Basic", "Time", "Formula = CTime(13,45,7)"));
        const string row = """{"customer.name":"Example","customer.tier":"Strategic","customer.credit_limit":42}""";
        using var data = JsonDocument.Parse("[" + row + "]");
        foreach (var syntax in new[] { "Crystal", "Basic" })
        {
            const string expr = "ToText({@DeliveryDate} + {@DeliveryTime}, \"yyyy-MM-dd HH:mm:ss\")";
            string text = (syntax == "Basic" ? "Formula = " : "") + expr;
            var placed = ReportDocument.Open(bytes).Layout.Scripts.Single(s => s.Name == "BasicHello");
            bytes = ReportDocument.Open(bytes).SetScript(new("", placed.Name, syntax, "String", text) { Ordinal = placed.Ordinal });
            var reopened = ReportDocument.Open(bytes);
            Assert.Equal(text, reopened.Layout.Scripts.Single(s => s.Name == placed.Name).Text);
            const string expected = "2024-02-29 13:45:07";
            Assert.Contains(reopened.PreviewRow("", row).Sections.SelectMany(s => s.Objects), o => o.Text == expected);
            var pdf = await PrintedReport.RenderAsync(bytes, data.RootElement);
            Assert.Empty(pdf.Warnings);
            Assert.Contains(expected, PrintedReport.ReadPage(pdf.Pdf,1).Text);
        }
    }

    [Fact]
    public void UntypedInputAndSideEffectsAreEvaluatedOnce()
    {
        var values = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["units"] = -1.75, ["clock"] = 0.5, ["dateText"] = "2024-02-29" });
        var rules = new List<FormulaEngine.Rule> {
            new("day", new("Day(Date({units}))")), new("clock", new("Hour(Time({clock}))")),
            new("text", new("Day(Date({dateText}))")),
            new("once", new("Local NumberVar i := 0; Hour(Time(i := i + 0.5)) + i * 100"))
        };
        var results = FormulaEngine.Evaluate(values, new Dictionary<string, ReportFormula>(), rules);
        Assert.All(results.Values, a => Assert.Null(a.Error));
        Assert.Equal(new double[] { 29, 12, 29, 62 }, rules.Select(r => results[r.Id].Value.GetDouble()));
    }

    [Fact]
    public async Task CalendarConversionsReadTheSameNumbersInPreviewAndPdf()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var doc = ReportDocument.Open(bytes);
        var placed = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        const string source = "\"Day \" & ToText(Date({customer.credit_limit}), \"yyyy-MM-dd\") & \" hour \" & ToText(Hour(Time({customer.credit_limit})), 0)";
        bytes = doc.SetScript(new("", placed.Name, "Crystal", "String", source) { Ordinal = placed.Ordinal });
        doc = ReportDocument.Open(bytes);
        const string row = """{"customer.name":"Example","customer.tier":"Strategic","customer.credit_limit":-1.25}""";
        const string expected = "Day 1899-12-29 hour 18";
        Assert.Contains(doc.PreviewRow("", row).Sections.SelectMany(s => s.Objects), o => o.Text == expected);
        using var data = JsonDocument.Parse("[" + row + "]");
        var pdf = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Empty(pdf.Warnings);
        Assert.Contains(expected, PrintedReport.ReadPage(pdf.Pdf, 1).Text);
    }

    [Fact]
    public async Task NativeWorkshopReopensAndPrintsACrystalConstructorFromBasic()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var doc = ReportDocument.Open(bytes);
        const string body = "Function (NumberVar y)\nDate(y,2,29)";
        bytes = doc.SetScript(new("", "LeapDate", "Crystal", "Date", body) { Kind = "Custom function" });
        doc = ReportDocument.Open(bytes);
        var placed = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        bytes = doc.SetScript(new("", placed.Name, "Basic", "String", "Formula = \"Leap \" & ToText(LeapDate(2024), \"yyyy-MM-dd\")") { Ordinal = placed.Ordinal });
        doc = ReportDocument.Open(bytes);
        Assert.Equal(body, doc.Layout.Scripts.Single(s => s.Name == "LeapDate").Text.ReplaceLineEndings("\n"));
        const string row = """{"customer.name":"Example","customer.tier":"Strategic","customer.credit_limit":42}""";
        Assert.Contains(doc.PreviewRow("", row).Sections.SelectMany(s => s.Objects), o => o.Text == "Leap 2024-02-29");
        using var data = JsonDocument.Parse("[" + row + "]");
        var pdf = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Empty(pdf.Warnings);
        Assert.Contains("Leap 2024-02-29", PrintedReport.ReadPage(pdf.Pdf, 1).Text);
    }
}
