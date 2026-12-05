using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public class ConditionalObjectLayoutTests
{
    private static byte[] Template => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private static FormatTarget Field(ReportDocument doc, string binding) =>
        new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Binding == binding).FormatIndex!.Value);

    private static object Row(string name, string tier, string code, int id, decimal credit = 1) =>
        new Dictionary<string, object> { ["customer.name"] = name, ["customer.tier"] = tier,
            ["customer.account_code"] = code, ["customer.customer_id"] = id, ["customer.credit_limit"] = credit };

    private static async Task<string[]> Pages(byte[] report, object[] rows)
    {
        var printed = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new { rows }));
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        return pdf.GetPages().Select(page => page.Text).ToArray();
    }

    [Theory]
    [InlineData("Basic", true)]
    [InlineData("Crystal", false)]
    public async Task IndependentNativeRulesRetainBothCheckboxDefaultsAndClearSeparately(string language, bool initial)
    {
        var doc = ReportDocument.Open(Template);
        var target = Field(doc, "customer.name");
        string grow = (language == "Basic" ? "Formula = " : "") + "{customer.tier} = \"A\"";
        const string keep = "Formula = {customer.tier} <> \"C\"";
        var bytes = doc.SetObjectFormat(new(target, [new("CanGrow", initial ? "true" : "false", grow, language),
            new("KeepTogether", "true", keep, "Basic")]));
        doc = ReportDocument.Open(bytes);
        var props = doc.InspectFormat(target).Properties.ToDictionary(p => p.Key);
        Assert.Equal(("Boolean", grow, language, initial ? "true" : "false"),
            (props["CanGrow"].ResultType, props["CanGrow"].Formula, props["CanGrow"].Syntax, props["CanGrow"].Value));
        Assert.Equal(("Boolean", keep, "Basic", "true"),
            (props["KeepTogether"].ResultType, props["KeepTogether"].Formula, props["KeepTogether"].Syntax, props["KeepTogether"].Value));
        var native = Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(NativeReportFixture.Payload(bytes))
            .Where(r => r.Tag == 253).Select(r => FormatProperties.Block.Read(r, 0, 0))
            .Single(b => b?.Slots.ElementAtOrDefault(5).Name == "Expand");
        Assert.Equal("Keep_Object_Together", native!.Slots[3].Name);
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("CanGrow", Formula: "\"bigger\"", Syntax: "Crystal")])));
        var printed = Assert.Single(await Pages(bytes, [Row("AmberOne\r\nAmberTwo", "A", "C1", 1), Row("BirchOne\r\nBirchTwo", "B", "C2", 2)]));
        Assert.Contains("AmberTwo", printed);
        Assert.Contains("BirchOne", printed);
        Assert.DoesNotContain("BirchTwo", printed);
        var cleared = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("CanGrow", Formula: "")])));
        var after = cleared.InspectFormat(target).Properties.ToDictionary(p => p.Key);
        Assert.Null(after["CanGrow"].Formula);
        Assert.Equal(props["CanGrow"].Value, after["CanGrow"].Value);
        Assert.Equal(props["KeepTogether"], after["KeepTogether"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AKeptFieldMovesToANewPageAndAnUnkeptFieldContinuesBelowTheRepeatedHeader(bool twoColumns)
    {
        var doc = ReportDocument.Open(Template);
        var bytes = doc.SetObjectFormat(new(Field(doc, "customer.name"), [
            new("CanGrow", "false", "{customer.tier} <> \"C\"", "Crystal"),
            new("KeepTogether", "false", "Formula = {customer.tier} = \"A\"", "Basic")]));
        if (twoColumns)
        {
            doc = ReportDocument.Open(bytes);
            bytes = doc.SetObjectFormat(new(Field(doc, "customer.account_code"), [
                new("CanGrow", "false", "{customer.tier} <> \"C\"", "Crystal"),
                new("KeepTogether", "false", "{customer.tier} = \"B\"", "Crystal")]));
        }
        var rows = new List<object>();
        void Add(string name, string tier, string? code = null) => rows.Add(Row(name, tier, code ?? $"C{rows.Count + 1}", rows.Count + 1));
        for (int i = 1; i <= 50; i++) Add($"Short{i:D3}", "C");
        foreach (string tier in new[] { "A", "B" })
        {
            static string Lines(string prefix, int count) => string.Join("\r\n", Enumerable.Range(1, count).Select(i => $"{prefix}{i:D2}"));
            Add(Lines("Long" + tier, twoColumns && tier == "A" ? 76 : 19), tier, twoColumns ? Lines("Acct" + tier, 22) : null);
            for (int i = 1; i <= 34; i++) Add($"Tail{tier}{i:D2}", "C");
        }
        var pages = await Pages(bytes, rows.ToArray());
        var positions = pages.Select(p => Regex.Matches(p, @"(?:Short|Long[AB]|Tail[AB])\d{2,3}").Select(m => m.Value).ToArray()).ToArray();
        Assert.Equal(twoColumns ? [50, 68, 42, 53] : [50, 63, 43], positions.Select(p => p.Length));
        Assert.Equal("Short050", positions[0][^1]);
        Assert.Equal("LongA01", positions[1][0]);
        if (twoColumns)
        {
            Assert.Equal("LongA68", positions[1][^1]); Assert.Equal("LongA69", positions[2][0]);
            Assert.Contains("AcctA22", pages[1]); Assert.DoesNotContain("AcctA01", pages[2]);
            Assert.Equal("LongB01", positions[3][0]); Assert.Contains("AcctB22", pages[3]);
        }
        else
        {
            Assert.Equal("LongB10", positions[1][^1]); Assert.Equal("LongB11", positions[2][0]);
        }
        Assert.Equal("TailB34", positions[^1][^1]);
        Assert.All(positions.SelectMany(p => p).GroupBy(name => name), group => Assert.Single(group));
    }

    [Fact]
    public async Task RecordConditionsAreEvaluatedBeforeMeasuringAndKeepTheCappedNumberOfLines()
    {
        var doc = ReportDocument.Open(Template);
        var bytes = doc.SetObjectFormat(new(Field(doc, "customer.name"), [
            new("CanGrow", "false", "Formula = RecordNumber Mod 2 = 1", "Basic"), new("MaxLines", "2"),
            new("KeepTogether", "true", "OnFirstRecord", "Crystal")]));
        var text = Assert.Single(await Pages(bytes, [Row("Afirst\r\nAsecond\r\nAthird", "A", "P1", 1),
            Row("Bfirst\r\nBsecond", "A", "P2", 2)]));
        Assert.Contains("Asecond", text); Assert.DoesNotContain("Athird", text);
        Assert.Contains("Bfirst", text); Assert.DoesNotContain("Bsecond", text);
    }

    [Fact]
    public async Task AConditionalNumericDisplayUsesItsStringResultAndARecordLevelBasicSelectPrintsItsValue()
    {
        var doc = ReportDocument.Open(Template);
        var bytes = doc.SetObjectFormat(new(Field(doc, "customer.credit_limit"), [
            new("DisplayString", Formula: "If {customer.tier} = \"A\" Then \"Copy\" & ToText(CurrentFieldValue) Else DefaultAttribute")]));
        var text = Assert.Single(await Pages(bytes, [Row("Alder", "A", "C1", 1, 1234.50m), Row("Birch", "B", "C2", 2, 175000m)]));
        Assert.Contains("Copy1,234.50", text);
        Assert.DoesNotContain("175,000.00", text);
        Assert.Contains("350,000.00", text);
    }
}
