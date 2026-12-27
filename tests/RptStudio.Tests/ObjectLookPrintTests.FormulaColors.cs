using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ObjectLookPrintTests
{
    private static ReportDocument WithColorTarget(string name)
    {
        var doc = FramedParent.Value;
        return name == "City" ? doc : CrewReport.Open(doc.InsertControl(new("", CrewReport.Section(doc, "Details"),
            "Text", name, new(2200, 0, 1800, 240), "Here")));
    }

    [Theory]
    [InlineData("City", "LeftLine", "{sales.amount}")]
    [InlineData("City", "RightLine", "RecordNumber")]
    [InlineData("Caption", "TopLine", "{sales.amount}")]
    [InlineData("Caption", "BottomLine", "RecordNumber")]
    public async Task FormulaBorderUsesTheChosenColorWithoutAFixedSide(string name, string side, string amount)
    {
        var doc = WithColorTarget(name);
        var (pdf, warnings) = await PrintFramed(Format(doc, name, new PropertyEdit("BorderColor", "#FF0000"),
            Formula(side, $"If {amount} > 2 Then crSingleLine Else crNoLine")));
        Assert.Empty(warnings);
        var strokes = Inks(pdf).Where(i => i.Stroke != null).ToArray();
        Assert.Equal(2, strokes.Length);
        Assert.All(strokes, i => Assert.Equal("FF0000", i.Stroke));
    }

    [Theory]
    [InlineData("{sales.amount}")]
    [InlineData("RecordNumber")]
    public async Task FormulaColorOverridesTheChosenBorderColor(string amount)
    {
        var doc = Format(FramedParent.Value, "City", new PropertyEdit("BorderColor", "#FF0000"));
        var (pdf, warnings) = await PrintFramed(Format(doc, "City",
            Formula("LeftLine", "If {sales.amount} > 0 Then crSingleLine Else crNoLine"),
            Formula("BorderColor", $"If {amount} > 2 Then crBlue Else DefaultAttribute")));
        Assert.Empty(warnings);
        Assert.Equal(["FF0000", "FF0000", "0000FF", "0000FF"],
            Inks(pdf).Where(i => i.Stroke != null).OrderBy(i => i.Top).Select(i => i.Stroke));
    }

    [Theory]
    [InlineData("City", "{sales.amount}")]
    [InlineData("City", "RecordNumber")]
    [InlineData("Caption", "{sales.amount}")]
    [InlineData("Caption", "RecordNumber")]
    public async Task FormulaFillOmitsNoColorAndKeepsWhite(string name, string amount)
    {
        var doc = Format(WithColorTarget(name), name, new PropertyEdit("BackColor", "#FF0000"));
        var (pdf, warnings) = await PrintFramed(Format(doc, name,
            Formula("BackColor", $"If {amount} < 3 Then crNoColor Else If {amount} = 3 Then crWhite Else crYellow")));
        Assert.Empty(warnings);
        Assert.Equal(["FFFFFF", "FFFF00"], Inks(pdf).Where(i => i.Fill != null).OrderBy(i => i.Top).Select(i => i.Fill));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("90")]
    public async Task FormulaFillWithoutAColorLeavesTheSectionVisible(string rotation)
    {
        var doc = FramedParent.Value;
        doc = CrewReport.Open(doc.SetObjectFormat(new(new("", Section: CrewReport.Section(doc, "Details")),
            [new("SectionBackColor", "#FFFF00")])));
        doc = Format(doc, "City", new PropertyEdit("Rotation", rotation));
        var (pdf, warnings) = await PrintFramed(Format(doc, "City", Formula("BackColor", "crNoColor")));
        Assert.Empty(warnings);
        Assert.Contains(Inks(pdf), i => i.Fill == "FFFF00");
        Assert.DoesNotContain(Inks(pdf), i => i.Fill == "FFFFFF");
    }

    [Theory]
    [InlineData("{sales.amount}")]
    [InlineData("RecordNumber")]
    public async Task FormulaFillOmitsOnlyTheObjectColorAboveASectionFormula(string amount)
    {
        var doc = FramedParent.Value;
        doc = CrewReport.Open(doc.SetObjectFormat(new(new("", Section: CrewReport.Section(doc, "Details")),
            [Formula("SectionBackColor", "If {sales.amount} = 1 Then crYellow Else crBlue")])));
        doc = Format(doc, "City", new PropertyEdit("BackColor", "#FF0000"));
        var (pdf, warnings) = await PrintFramed(Format(doc, "City",
            Formula("BackColor", $"If {amount} < 3 Then crNoColor Else If {amount} = 3 Then crWhite Else DefaultAttribute")));
        Assert.Empty(warnings);
        Assert.Equal(["FFFF00", "0000FF", "FFFFFF", "FF0000"],
            Inks(pdf).Where(i => i.Fill != null).OrderBy(i => i.Top).Select(i => i.Fill));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FormulaFillWithoutRecordColumnsKeepsTheSharedSectionColor(bool stored)
    {
        var doc = FramedParent.Value;
        doc = CrewReport.Open(doc.SetObjectFormat(new(new("", Section: CrewReport.Section(doc, "Details")),
            [new("SectionBackColor", "#FFFF00")])));
        if (stored) doc = Format(doc, "City", new PropertyEdit("BackColor", "#FF0000"));
        var (pdf, warnings) = await PrintFramed(Format(doc, "City",
            Formula("BackColor", "If RecordNumber < 3 Then crNoColor Else crWhite")));
        Assert.Empty(warnings);
        Assert.Equal(["FFFF00", "FFFF00", "FFFFFF", "FFFFFF"],
            Inks(pdf).Where(i => i.Fill != null).OrderBy(i => i.Top).Select(i => i.Fill));
    }

    [Theory]
    [InlineData("Report header")]
    [InlineData("Page header")]
    [InlineData("Page footer")]
    [InlineData("Report footer")]
    public async Task FormulaFillWithoutAColorMatchesTheUnfilledField(string section)
    {
        var field = CrewReport.Place(FramedParent.Value, section, "Heading", "sales.city", null, 0);
        var (pdf, warnings) = await PrintFramed(Format(field, "Heading", Formula("BackColor", "crNoColor")));
        Assert.Empty(warnings);
        Assert.Equal(Drawn((await PrintFramed(field)).Pdf), Drawn(pdf));
    }
}
