using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Tests;

public sealed partial class ObjectLookPrintTests
{
    [Theory]
    [InlineData("Page header", false)]
    [InlineData("Page header", true)]
    [InlineData("Page footer", false)]
    [InlineData("Page footer", true)]
    public async Task FieldBoundPageBandFillsToBothMargins(string section, bool formula)
    {
        var field = CrewReport.Place(FramedParent.Value, section, "Heading", "sales.city", null, 0);
        var doc = CrewReport.Open(field.SetObjectFormat(new(new("", Section: CrewReport.Section(field, section)),
            [formula ? Formula("SectionBackColor", "If {sales.amount} > 0 Then crYellow Else crBlue")
                : new PropertyEdit("SectionBackColor", "#FFFF00")])));
        var (pdf, warnings) = await PrintFramed(doc, records: 70);
        Assert.Empty(warnings);
        int pages = Lines(pdf).Max(l => l.Page);
        Assert.True(pages > 1);
        var fills = Inks(pdf).Where(i => i.Fill == "FFFF00").ToArray();
        Assert.Equal(pages, fills.Length);
        foreach (int page in Enumerable.Range(1, pages))
        {
            var fill = Assert.Single(fills, i => i.Page == page);
            Assert.Equal(18, fill.Left, 1);
            Assert.Equal(594, fill.Right, 1);
        }
        Assert.Equal(Lines((await PrintFramed(field, records: 70)).Pdf), Lines(pdf));
    }

    [Theory]
    [InlineData("Page header")]
    [InlineData("Report header")]
    [InlineData("Page footer")]
    [InlineData("Report footer")]
    [InlineData("Details")]
    public async Task PageSpecialUsesTheCurrentPageInDisplayString(string section)
    {
        var field = CrewReport.Place(FramedParent.Value, section, "Counter", "Page Number", "Special", 2200);
        var doc = Format(field, "Counter", Formula("DisplayString", "\"p\" + ToText(CurrentFieldValue, 0)"));
        var (pdf, warnings) = await PrintFramed(doc, records: 70);
        Assert.Empty(warnings);
        var lines = Lines(pdf);
        int pages = lines.Max(l => l.Page);
        Assert.True(pages > 1);
        var marks = lines.Where(l => l.Text.StartsWith('p')).ToArray();
        Assert.Equal(section switch { "Details" => 70, "Page header" or "Page footer" => pages, _ => 1 }, marks.Length);
        Assert.All(marks, l => Assert.Equal("p" + l.Page, l.Text));
    }

    [Theory]
    [InlineData("Page Number", "Crystal")]
    [InlineData("Page Number", "Basic")]
    [InlineData("Total Page Count", "Crystal")]
    [InlineData("Total Page Count", "Basic")]
    public async Task PageSpecialKeepsLiteralsAndUsesTheTypedCounter(string special, string syntax)
    {
        var field = CrewReport.Place(FramedParent.Value, "Page footer", "Counter", special, "Special", 0);
        string expression = "\"CurrentFieldValue\" + ToText(cUrRentFieldValue, 0)";
        var doc = Format(field, "Counter", new PropertyEdit("DisplayString",
            Formula: syntax == "Basic" ? "Formula = " + expression : expression, Syntax: syntax));
        var (pdf, warnings) = await PrintFramed(doc, records: 70);
        Assert.Empty(warnings);
        var lines = Lines(pdf);
        int pages = lines.Max(l => l.Page);
        Assert.True(pages > 1);
        foreach (int page in Enumerable.Range(1, pages))
        {
            int counter = special == "Page Number" ? page : pages;
            Assert.Contains(lines, l => l.Page == page && l.Text == "CurrentFieldValue" + counter);
        }
    }

    [Theory]
    [InlineData("Page Number")]
    [InlineData("Total Page Count")]
    public async Task PageSpecialUsesTheOlderSingleOrdinalPlacement(string special)
    {
        var field = CrewReport.Place(FramedParent.Value, "Page footer", "Counter", special, "Special", 0);
        var doc = Format(field, "Counter", Formula("DisplayString", "\"p\" + ToText(CurrentFieldValue, 0)"));
        var older = NativeReportFixture.ReplaceContents(doc.SaveDesign(new()), "", stored =>
        {
            var payload = ContentsCodec.Decode(stored);
            var placed = TslvReader.ReadAll(payload).Single(r => r.Tag == 159 && r.ParseChildren()[0].ReadMutf8String(16, out _) == "Counter");
            // The older placement ends after the first seven bytes of the twelve-byte reference.
            return ContentsCodec.Encode(NativeFieldPool.Splice(payload, [(placed.StreamOffset, placed.StreamOffset + 8 + placed.Data.Length,
                Frame(159, placed.Data[..^5]))]), stored);
        });
        var (pdf, warnings) = await PrintFramed(ReportDocument.Open(older));
        Assert.Empty(warnings);
        Assert.Contains(Lines(pdf), l => l.Text == "p1");
    }

    [Fact]
    public async Task FieldBoundPageBandKeepsRepeatedColumnBackgroundsSeparate()
    {
        var doc = CrewReport.Place(FramedParent.Value, "Page header", "Heading", "sales.city", null, 0);
        doc = CrewReport.Open(doc.SetObjectFormat(new(new("", Section: CrewReport.Section(doc, "Page header")),
            [new("SectionBackColor", "#FFFF00")])));
        // Print down one column before starting the next. Each column repeats its own header.
        var columns = NativeReportFixture.ReplaceContents(doc.SaveDesign(new()), "", stored =>
        {
            var payload = ContentsCodec.Decode(stored);
            var records = TslvReader.ReadAll(payload);
            var layout = records.FirstOrDefault(r => r.Tag == 108);
            int start = layout?.StreamOffset ?? records[1].StreamOffset;
            int end = layout == null ? start : start + 8 + layout.Data.Length;
            var data = Frame(108, [.. Int32(0), .. Int32(0), .. Int32(5000), .. Int32(500), .. Int32(400), .. Int32(0), 1]);
            return ContentsCodec.Encode([.. payload[..start], .. data, .. payload[end..]], stored);
        });
        var (pdf, warnings) = await PrintFramed(ReportDocument.Open(columns), records: 70);
        Assert.Empty(warnings);
        var fills = Inks(pdf).Where(i => i.Fill == "FFFF00" && i.Page == 1).ToArray();
        Assert.Contains(Lines(pdf), l => l.Page == 1 && l.X > 250);
        Assert.Equal(2, fills.Length);
        Assert.True(fills.Min(i => i.Right) <= fills.Max(i => i.Left));
        Assert.All(fills, i => Assert.True(i.Right - i.Left <= 250, i.ToString()));
    }

    [Theory]
    [InlineData("Page header")]
    [InlineData("Page footer")]
    public async Task FieldBoundPageBandKeepsItsObjectFillAtTheSavedWidth(string section)
    {
        var doc = CrewReport.Place(FramedParent.Value, section, "Heading", "sales.city", null, 0);
        doc = Format(doc, "Heading", new PropertyEdit("BackColor", "#FF0000"));
        doc = CrewReport.Open(doc.SetObjectFormat(new(new("", Section: CrewReport.Section(doc, section)),
            [new("SectionBackColor", "#FFFF00")])));
        var (pdf, warnings) = await PrintFramed(doc);
        Assert.Empty(warnings);
        var fills = Inks(pdf);
        Assert.Equal(594, Assert.Single(fills, i => i.Fill == "FFFF00").Right, 1);
        Assert.Equal(113, Assert.Single(fills, i => i.Fill == "FF0000").Right, 1);
    }
}
