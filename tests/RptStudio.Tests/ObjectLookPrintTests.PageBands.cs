using RptStudio.Core;
using Xunit;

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
