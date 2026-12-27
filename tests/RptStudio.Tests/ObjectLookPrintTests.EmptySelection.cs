using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ObjectLookPrintTests
{
    public static TheoryData<string, bool> EmptySelections()
    {
        var data = new TheoryData<string, bool>();
        foreach (var section in new[] { "Report header", "Page header", "Page footer", "Report footer" })
        {
            data.Add(section, false);
            data.Add(section, true);
        }
        return data;
    }

    private static ReportDocument EmptyBand(string section, bool groups, params PropertyEdit[] edits)
    {
        var doc = CrewReport.Place(FramedParent.Value, section, "Heading", "sales.city", null, 0);
        doc = Format(doc, "Heading", edits);
        if (!groups) return CrewReport.Select(doc, "{sales.amount} < 0");
        doc = CrewReport.Open(doc.InsertGroup(new("", "sales.city", "Ascending")));
        return CrewReport.Select(doc, "Sum({sales.amount}, {sales.city}) < 0", "Group selection");
    }

    [Theory]
    [MemberData(nameof(EmptySelections))]
    public async Task EmptySelectionLeavesARecordDependentSideOff(string section, bool groups)
    {
        var doc = EmptyBand(section, groups, Formula("BottomLine", "If {sales.amount} > 2 Then crSingleLine Else crNoLine"));
        var (pdf, warnings) = await PrintFramed(doc);
        Assert.Empty(warnings);
        Assert.Empty(Lines(pdf));
        Assert.Empty(Inks(pdf));
    }

    [Theory]
    [MemberData(nameof(EmptySelections))]
    public async Task EmptySelectionKeepsAConstantDisplayAndFill(string section, bool groups)
    {
        var doc = EmptyBand(section, groups, Formula("DisplayString", "\"<all>\""), Formula("BackColor", "crYellow"));
        var (pdf, warnings) = await PrintFramed(doc);
        Assert.Empty(warnings);
        Assert.Equal("<all>", Assert.Single(Lines(pdf)).Text);
        Assert.Equal("FFFF00", Assert.Single(Inks(pdf)).Fill);
    }

    [Theory]
    [MemberData(nameof(EmptySelections))]
    public async Task EmptySelectionUsesTheStoredColorWhenTheRecordIsMissing(string section, bool groups)
    {
        var doc = EmptyBand(section, groups, new PropertyEdit("BackColor", "#FF0000"));
        doc = Format(doc, "Heading", Formula("BackColor", "If {sales.amount} > 0 Then crYellow Else crBlue"));
        var (pdf, warnings) = await PrintFramed(doc);
        Assert.Empty(warnings);
        Assert.Empty(Lines(pdf));
        Assert.Equal("FF0000", Assert.Single(Inks(pdf)).Fill);
    }

    [Theory]
    [MemberData(nameof(EmptySelections))]
    public async Task EmptySelectionAppliesAParameterAndKeepsQuotes(string section, bool groups)
    {
        var doc = CrewReport.Parameter(EmptyBand(section, groups), new() { Name = "Label", Type = "String" });
        doc = Format(doc, "Heading", Formula("DisplayString", "\"[\" + {?Label} + \"]\""),
            Formula("BackColor", "If Length({?Label}) > 0 Then crBlue Else crRed"));
        var data = JsonSerializer.SerializeToElement(new
        {
            parameters = new { Label = "A\"B" },
            rows = new[] { new Dictionary<string, object> { ["sales.city"] = "R1", ["sales.amount"] = 1 } }
        });
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), data);
        Assert.Empty(print.Warnings);
        Assert.Equal("[A\"B]", Assert.Single(Lines(print.Pdf)).Text);
        Assert.Equal("0000FF", Assert.Single(Inks(print.Pdf)).Fill);
    }

    [Theory]
    [MemberData(nameof(EmptySelections))]
    public async Task EmptySelectionWithAConstantNoLineOverridesTheStoredSide(string section, bool groups)
    {
        var doc = EmptyBand(section, groups, new PropertyEdit("BottomLine", "1"));
        doc = Format(doc, "Heading", Formula("BottomLine", "crNoLine"));
        var (pdf, warnings) = await PrintFramed(doc);
        Assert.Empty(warnings);
        Assert.Empty(Inks(pdf));
    }

    [Theory]
    [InlineData("Report header", "first", "0000FF")]
    [InlineData("Page header", "first", "0000FF")]
    [InlineData("Page footer", "last", "FFFF00")]
    [InlineData("Report footer", "last", "FFFF00")]
    public async Task SelectionWithRecordsKeepsTheSelectedBandValues(string section, string word, string fill)
    {
        var doc = CrewReport.Place(FramedParent.Value, section, "Heading", "sales.city", null, 0);
        doc = Format(doc, "Heading", Formula("DisplayString", "If {sales.amount} = 2 Then \"first\" Else \"last\""),
            Formula("BackColor", "If {sales.amount} = 3 Then crYellow Else crBlue"),
            Formula("BottomLine", "If {sales.amount} = 2 Then crSingleLine Else crNoLine"));
        doc = CrewReport.Select(doc, "{sales.amount} In 2 To 3");
        var (pdf, warnings) = await PrintFramed(doc);
        Assert.Empty(warnings);
        Assert.Contains(Lines(pdf), l => l.Text == word);
        Assert.Equal(fill, Assert.Single(Inks(pdf), i => i.Fill != null).Fill);
        Assert.Equal(word == "first" ? 1 : 0, Inks(pdf).Count(i => i.Stroke != null));
    }

    [Theory]
    [MemberData(nameof(EmptySelections))]
    public async Task EmptySelectionAppliesAConstantSideAndItsChosenColor(string section, bool groups)
    {
        var doc = EmptyBand(section, groups, new PropertyEdit("BorderColor", "#FF0000"), Formula("BottomLine", "crSingleLine"));
        var (pdf, warnings) = await PrintFramed(doc);
        Assert.Empty(warnings);
        Assert.Empty(Lines(pdf));
        Assert.Equal("FF0000", Assert.Single(Inks(pdf)).Stroke);
    }
}
