using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public class ObjectFormatEditorTests
{
    private static byte[] Example => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private static FormatTarget Target(ReportDocument doc, string name) =>
        new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value);
    private static FormatProperty Property(ReportDocument doc, FormatTarget target, string key) =>
        doc.InspectFormat(target).Properties.Single(p => p.Key == key);

    [Fact]
    public async Task NewConditionsOnAnOrdinaryFieldControlBothPdfGlyphSizeAndVisibility()
    {
        var doc = ReportDocument.Open(Example);
        var target = Target(doc, "DetName");
        Assert.Null(Property(doc, target, "FontSize").Formula);
        var saved = doc.SetObjectFormat(new(target, [
            new("Suppress", Formula:"{customer.credit_limit} = 0", Syntax:"Crystal"),
            new("FontSize", Value:"11", Formula:"Formula = IIf({customer.credit_limit} > 50, 20, 9)", Syntax:"Basic")]));
        var reopened = ReportDocument.Open(saved);
        Assert.Equal("Basic", Property(reopened, target, "FontSize").Syntax);
        Assert.Equal("11", Property(reopened, target, "FontSize").Value);
        using var rows = JsonDocument.Parse("""{"rows":[{"customer.name":"Birch","customer.credit_limit":90},{"customer.name":"Cedar","customer.credit_limit":5},{"customer.name":"Hidden","customer.credit_limit":0}]}""");
        var section = reopened.Layout.Sections.Select((s, i) => (s, i)).Single(s => s.s.Objects.Any(o => o.Name == "DetName"));
        int index = section.s.Objects.ToList().FindIndex(o => o.Name == "DetName");
        var evaluated = rows.RootElement.GetProperty("rows").EnumerateArray().Select(row =>
            reopened.PreviewRow("", row.GetRawText()).Sections[section.i].Objects[index]).ToArray();
        Assert.Equal("20", evaluated[0].Styles!["FontSize"]);
        Assert.Equal("9", evaluated[1].Styles!["FontSize"]);
        Assert.True(evaluated[2].Hidden);
        var print = await PrintedReport.RenderAsync(saved, rows.RootElement);
        using var pdf = PdfDocument.Open(print.Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).ToArray();
        var big = Assert.Single(words, w => w.Text == "Birch").Letters[0].PointSize;
        var small = Assert.Single(words, w => w.Text == "Cedar").Letters[0].PointSize;
        Assert.True(big > small * 1.9);
        Assert.DoesNotContain(words, w => w.Text == "Hidden");
    }

    [Theory]
    [InlineData("Formula = 22")]
    [InlineData("Formula = IIf(PageNumber = TotalPageCount, 22, 9)")]
    public async Task FontSizeInAPageHeaderPrintsWithNoData(string formula)
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt"));
        var doc = ReportDocument.Open(original);
        var target = Target(doc, "Text1");
        var edited = doc.SetObjectFormat(new(target, [new("FontSize", Formula: formula, Syntax: "Basic")]));
        using var rows = JsonDocument.Parse("""{"rows":[]}""");
        async Task<double> Points(byte[] data)
        {
            var print = await PrintedReport.RenderAsync(data, rows.RootElement);
            using var pdf = PdfDocument.Open(print.Pdf);
            return pdf.GetPages().SelectMany(p => p.GetWords()).First(w => w.Text == "List").Letters[0].PointSize;
        }
        var baseline = await Points(doc.SetObjectFormat(new(target, [new("FontSize", Value: "22")])));
        Assert.Equal(baseline, await Points(edited), 2);
        Assert.NotEqual(baseline, await Points(original));
    }

    [Theory]
    [InlineData("DetName", true)]
    [InlineData("DetName", false)]
    [InlineData("Text1", false)]
    public async Task CommonLineLimitSurvivesReopenAndCapsThePrintedPlacement(string name, bool explicitBreaks)
    {
        string[] lines = ["GreenLine", "RedLine", "BlueLine", "PinkLine", "AmberLine"];
        string value = string.Join(explicitBreaks ? "\r\n" : " ", lines);
        bool field = name == "DetName";
        var doc = ReportDocument.Open(field ? Example : File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt")));
        var target = Target(doc, name);
        if (!field)
        {
            var label = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);
            doc = ReportDocument.Open(doc.SaveDesign(new DesignChanges { Labels = { [label.Id] = value } }));
        }
        var rows = JsonSerializer.SerializeToElement(new[] { new Dictionary<string, string> { ["customer.name"] = value } });
        Assert.Equal("Common", Property(doc, target, "MaxLines").Tab);
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("MaxLines", "-1")])));
        foreach (int limit in new[] { 1, 2, 0 })
        {
            var saved = doc.SetObjectFormat(new(target, [new("CanGrow", "true"), new("Width", "1010"), new("MaxLines", limit.ToString())]));
            var reopened = ReportDocument.Open(saved);
            Assert.Equal(limit.ToString(), Property(reopened, target, "MaxLines").Value);
            Assert.Equal(saved, reopened.SetObjectFormat(new(target, [new("MaxLines", limit.ToString())])));
            var print = await PrintedReport.RenderAsync(saved, rows);
            using var pdf = PdfDocument.Open(print.Pdf);
            var words = pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text).ToHashSet();
            Assert.Equal(lines.Take(limit == 0 ? lines.Length : limit), lines.Where(words.Contains));
        }
    }

    [Fact]
    public async Task LinkedSubreportPlacementsKeepTheirLineLimitAcrossSimultaneousPrints()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.rpt")));
        var child = doc.Layout.Subreports.Single();
        var field = child.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "CustomerName1");
        var target = new FormatTarget(child.Id, field.FormatIndex!.Value);
        using var rows = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json"))
            .Replace("LineOne", "GreenLine\\r\\nRedLine\\r\\nBlueLine\\r\\nPinkLine"));
        async Task<string> Render(int limit)
        {
            byte[] report = doc.SetObjectFormat(new(target, [new("CanGrow", "true"), new("Width", "1100"), new("MaxLines", limit.ToString())]));
            var printed = await PrintedReport.RenderAsync(report, rows.RootElement);
            using var pdf = PdfDocument.Open(printed.Pdf);
            return string.Join(" ", pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text));
        }
        var output = await Task.WhenAll(Render(1), Render(2));
        Assert.All(output, page => { Assert.Contains("GreenLine", page); Assert.Contains("ParentA", page); Assert.DoesNotContain("BlueLine", page); });
        Assert.DoesNotContain("RedLine", output[0]);
        Assert.Contains("RedLine", output[1]);
    }

    [Fact]
    public void ExistingHooksAndClearedSlotsAreIndependentEvenWithTheSameReservedName()
    {
        var doc = ReportDocument.Open(Example);
        var a = Target(doc, "DetName"); var b = Target(doc, "DetAccount");
        byte[] Save(ReportDocument d, FormatTarget t, string text) => d.SetObjectFormat(new(t, [new("FontSize", Formula: text, Syntax: "Crystal")]));
        doc = ReportDocument.Open(Save(doc, a, "18"));
        doc = ReportDocument.Open(Save(doc, b, "11"));
        doc = ReportDocument.Open(Save(doc, a, ""));
        Assert.Null(Property(doc, a, "FontSize").Formula);
        Assert.Equal("11", Property(doc, b, "FontSize").Formula);
        var before = NativeReportFixture.Payload(Save(doc, b, "11"));
        var again = Save(doc, a, "20");
        var records = Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(before);
        Assert.Equal(records.Count(r => r.Tag == 119), Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(NativeReportFixture.Payload(again)).Count(r => r.Tag == 119));
        Assert.Equal("20", Property(ReportDocument.Open(again), a, "FontSize").Formula);
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(b, [new("FontSize", Value: "16"), new("Suppress", Formula: "123", Syntax: "Basic")])));
        Assert.Equal("9", Property(doc, b, "FontSize").Value);
    }

    [Fact]
    public void NumberAndTextFieldsOfferTheirOwnTabsAndSaveStaticBorderAndFontTogether()
    {
        var doc = ReportDocument.Open(Example);
        var number = Target(doc, "DetCreditLimit"); var text = Target(doc, "DetName");
        Assert.DoesNotContain(doc.InspectFormat(text).Properties, p => p.Tab == "Number");
        var outFile = doc.SetObjectFormat(new(number, [new("DecimalPlaces","1"),new("BackColor","#AABBCC"),
            new("LeftLine","1"), new("FontStyle","3"),new("FontName","Courier New"), new("FontSize","12.5")]));
        var updated = ReportDocument.Open(outFile);
        foreach (var (key, value) in new[]{("DecimalPlaces","1"),("BackColor","#AABBCC"),("LeftLine","1"),
            ("FontStyle","3"),("FontName","Courier New"),("FontSize","12.5")})
            Assert.Equal(value, Property(updated, number, key).Value);
        var field = updated.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetCreditLimit");
        Assert.Equal("#AABBCC", field.Background);
        Assert.True(field.Font!.Bold && field.Font.Italic);
    }
}
