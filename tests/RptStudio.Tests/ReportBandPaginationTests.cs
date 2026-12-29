using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class ReportBandPaginationTests
{
    private static ReportDocument Table() =>
        Place(Open(ReportDocument.CreateFromTable("line", [new("item", TableColumnType.Text), new("code", TableColumnType.Text)])), "Details", "Item", "line.item", null, 0);

    private static TextObject Caption(string text) => new() { Name = text, Text = text, Bounds = new(3000, 0, 1500, 240) };

    private static ReportDefinition Report(bool grouped = false)
    {
        var doc = Table();
        if (grouped) doc = Open(doc.InsertGroup(new("", "line.item", "Ascending")));
        using var input = new MemoryStream(doc.SaveDesign(new()));
        var report = RptParser.Parse(input).Report!;
        report.Sections.Single(s => s.Type == SectionType.Details).HeightTwips = 4000;
        report.Sections[report.Sections.FindIndex(s => s.Type == SectionType.ReportFooter)] = new()
            { Type = SectionType.ReportFooter, HeightTwips = 6000, Objects = [Caption("Signoff")] };
        if (grouped)
        {
            var group = report.Groups.Single();
            group.RepeatGroupHeader = true;
            group.KeepTogether = true;
            report.Sections[report.Sections.FindIndex(s => s.Type == SectionType.GroupHeader)] = new()
                { Type = SectionType.GroupHeader, RepeatGroupHeader = true, HeightTwips = 300, Objects = [Caption("Heading")] };
        }
        return report;
    }

    private static async Task<string[]> Pages(ReportDefinition report, params string[] items)
    {
        var data = JsonSerializer.SerializeToElement(new { rows = items.Select(name => new Dictionary<string, string> { ["line.item"] = name, ["line.code"] = "a" }) });
        var print = await ModelPrinter.RenderAsync(report, PrintData.Read(data, report), new HashSet<string>());
        using var pdf = PdfDocument.Open(print.Pdf);
        return pdf.GetPages().Select(p => string.Join(" ", p.GetWords().Select(w => w.Text))).ToArray();
    }

    [Theory]
    [InlineData("multiple")]
    [InlineData("formula")]
    [InlineData("blank")]
    [InlineData("suppress")]
    public async Task AnExplicitFooterBreakOnlyStartsOnePage(string kind)
    {
        var report = Report();
        int f = report.Sections.FindIndex(s => s.Type == SectionType.ReportFooter);
        report.Sections[f] = new()
        {
            Type = SectionType.ReportFooter, HeightTwips = 6000, Objects = [Caption("Signoff")],
            NewPageBefore = kind != "formula", NewPageBeforeFormula = kind == "formula" ? "{line.item} = \"Pear\"" : null,
            SuppressBlank = kind == "blank", SuppressFormula = kind == "suppress" ? "{line.item} = \"Plum\"" : null
        };
        if (kind == "multiple") report.Sections.Insert(f + 1, new() { Type = SectionType.ReportFooter, HeightTwips = 300, Objects = [Caption("End")] });
        Assert.Equal(["Pear Pear Pear", kind == "multiple" ? "Signoff End" : "Signoff"], await Pages(report, "Pear", "Pear", "Pear"));
    }

    [Theory]
    [InlineData(4000)]
    [InlineData(5000)]
    [InlineData(6000)]
    public async Task AKeptFinalGroupPrintsItsHeadingOnThePageItMovesTo(int height)
    {
        var report = Report(true);
        report.Sections.Single(s => s.Type == SectionType.Details).HeightTwips = height;
        var pages = await Pages(report, "Pear", "Pear", "Plum", "Plum");
        Assert.Equal(["Heading Pear Pear", "Heading Plum Plum", "Signoff"], pages);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 0)]
    public async Task AdjacentBreaksAroundHiddenDetailsDoNotAddABlankPageOrDuplicateTheTitle(bool grouped, int count)
    {
        var report = Report(grouped);
        int Index(SectionType type) => report.Sections.FindIndex(s => s.Type == type);
        var header = grouped ? SectionType.GroupHeader : SectionType.ReportHeader;
        report.Sections[Index(header)] = new() { Type = header, RepeatGroupHeader = grouped, HeightTwips = 300, NewPageAfter = true, Objects = [Caption("Title")] };
        int details = Index(SectionType.Details);
        report.Sections[details] = new() { Type = SectionType.Details, HeightTwips = 300, Suppress = true, Objects = report.Sections[details].Objects };
        if (grouped) report.Sections[Index(SectionType.GroupFooter)] = new() { Type = SectionType.GroupFooter, Suppress = true };
        report.Sections[Index(SectionType.ReportFooter)] = new() { Type = SectionType.ReportFooter, HeightTwips = 300, NewPageBefore = true, Objects = [Caption("Signoff")] };
        var pages = await Pages(report, count == 1 ? ["Pear"] : []);
        // The report header opens a page. A group header's break belongs to the
        // grouping, which has no next group here. Preserve the existing single title.
        if (grouped) Assert.Equal("Title Signoff", string.Join(" ", pages));
        else Assert.Equal(["Title", "Signoff"], pages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOverlappingGrowingFieldCanStillSplitBetweenItsLines(bool conditionalGrowth)
    {
        var doc = Place(Table(), "Details", "Code", "line.code", null, 1800);
        var item = doc.Layout.Sections[Section(doc, "Details")].Objects.Single(o => o.Name == "Item");
        var bytes = doc.SetObjectFormat(new(new("", item.FormatIndex!.Value), conditionalGrowth
            ? [new("CanGrow", "false", "{line.code} = \"X\"", "Crystal"), new("KeepTogether", "false")]
            : [new("CanGrow", "true"), new("KeepTogether", "true", "OnFirstRecord", "Crystal")]));
        var data = JsonSerializer.SerializeToElement(new { rows = new[] { "First", "Second" }.Select(name =>
            new Dictionary<string, string> { ["line.item"] = string.Join("\r\n", Enumerable.Range(1, 42).Select(i => name + i)), ["line.code"] = "X" }) });
        var print = await PrintedReport.RenderAsync(bytes, data);
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var pages = pdf.GetPages().Select(p => p.GetWords().Select(w => w.Text).ToArray()).ToArray();
        Assert.Equal(2, pages.Length);
        Assert.Contains("Second1", pages[0]);
        Assert.Contains("Second42", pages[1]);
        Assert.Equal(84, pages.SelectMany(p => p).Where(w => w != "X").Distinct().Count());
    }
}
