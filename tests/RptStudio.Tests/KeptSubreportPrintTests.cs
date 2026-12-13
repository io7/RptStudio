using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class SubreportContinuationPrintTests
{
    // Change the header height and the placement's Keep Together flag on the
    // invented continuation report. Compare with SP40 InvKeepOn and InvKeepOff.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTheKeptChildStartsOnANewPage(bool keep)
    {
        using var pdf = await TallHeader(keep, 30);
        Assert.Equal(3, pdf.NumberOfPages);
        var pages = pdf.GetPages().Select(AllLines).ToArray();
        AssertLine(pages[0], "Parent1", 527.0);
        for (int i = 0; i < pages.Length; i++)
        {
            AssertLine(pages[i], "Page " + (i + 1) + " of 3", i == 0 ? 514.0 : 64.0);
            AssertLine(pages[i], "Page " + (i + 1) + " of 3 Parent1", 740.0);
            AssertLine(pages[i], "Name of row", i == 0 ? 496.9 : 46.9);
        }
        if (keep)
        {
            Assert.DoesNotContain(pages[0], l => l.Text == "Name of line" || l.Text.StartsWith('C'));
            AssertLine(pages[1], "Name of line", 86.9);
            AssertLine(pages[1], "C001", 136.2);
            AssertLine(pages[1], "C024", 699.7);
            AssertLine(pages[2], "C025", 77.0);
            AssertLine(pages[2], "C030", 199.4);
        }
        else
        {
            AssertLine(pages[0], "Name of line", 549.9);
            AssertLine(pages[0], "C001", 599.2);
            AssertLine(pages[0], "C005", 697.2);
            AssertLine(pages[1], "C006", 77.0);
            AssertLine(pages[1], "C030", 665.0);
        }
        Assert.Equal(Enumerable.Range(1, 30).Select(n => $"C{n:000}"),
            pages.SelectMany(p => p).Select(l => l.Text).Where(t => t.StartsWith('C')));
        foreach (var page in pdf.GetPages()) AssertNoWordsOverlap(page);
    }

    [Fact]
    public async Task AKeptChildThatFitsStaysInPlace()
    {
        using var pdf = await TallHeader(true, 1);
        var page = Assert.Single(pdf.GetPages());
        AssertLine(AllLines(page), "Parent1", 527.0);
        AssertLine(AllLines(page), "C001", 599.2);
        AssertLine(AllLines(page), "Page 1 of 1 Parent1", 740.0);
    }

    [Fact]
    public async Task AChildThatFitsOnAFreshPagePrintsThereOnce()
    {
        using var pdf = await TallHeader(true, 12);
        Assert.Equal(2, pdf.NumberOfPages);
        var first = AllLines(pdf.GetPage(1));
        AssertLine(first, "Parent1", 527.0);
        AssertLine(first, "Page 1 of 2 Parent1", 740.0);
        Assert.DoesNotContain(first, l => l.Text.StartsWith('C'));
        var second = AllLines(pdf.GetPage(2));
        AssertLine(second, "Name of line", 86.9);
        AssertLine(second, "Page 2 of 2 Parent1", 740.0);
        Assert.Equal(Enumerable.Range(1, 12).Select(n => $"C{n:000}"),
            second.Select(l => l.Text).Where(t => t.StartsWith('C')));
    }

    [Fact]
    public async Task AKeptChildWithNoRowsKeepsItsPrintableHeader()
    {
        using var kept = await TallHeader(true, 0);
        using var split = await TallHeader(false, 0);
        var text = AllLines(Assert.Single(kept.GetPages()));
        Assert.Equal(AllLines(Assert.Single(split.GetPages())), text);
        AssertLine(text, "Name of line", 549.9);
        AssertLine(text, "Page 1 of 1 Parent1", 740.0);
    }

    // With the section free to split, retain the previous row layout.
    [Fact]
    public async Task ASectionThatCanSplitKeepsTheFirstLinesWithTheParent()
    {
        using var pdf = await TallHeader(true, 30, keepSection: false);
        var first = AllLines(pdf.GetPage(1));
        AssertLine(first, "Parent1", 527.0);
        AssertLine(first, "C001", 599.2);
        AssertLine(first, "C005", 697.2);
    }

    [Fact]
    public async Task AFrameNeverStartsOnAPageWithoutItsChild()
    {
        using var pdf = await TallHeader(true, 30, border: true);
        var first = pdf.GetPage(1);
        Assert.Contains(first.Paths, p => p.IsStroked);
        AssertLine(AllLines(first), "Name of line", 549.9);
        AssertLine(AllLines(first), "C001", 599.2);
    }

    private static async Task<PdfDocument> TallHeader(bool keep, int lines, bool keepSection = true, bool border = false)
    {
        var source = Continuation();
        var child = source.Layout.Sections[Details].Objects.Single(o => o.Name == "Lines");
        var bytes = source.SetObjectFormat(new(new FormatTarget("", child.FormatIndex!.Value),
            [new PropertyEdit("KeepTogether", keep ? "true" : "false")]));
        if (border)
            bytes = ReportDocument.Open(bytes).SetObjectFormat(new(new FormatTarget("", child.FormatIndex.Value),
                [new("LeftLine", "1"), new("RightLine", "1"), new("TopLine", "1"), new("BottomLine", "1")]));
        if (!keepSection)
            bytes = ReportDocument.Open(bytes).SetObjectFormat(new(new("", Section: Details), [new("KeepSectionTogether", "false")]));
        var layout = ReportDocument.Open(bytes).Layout;
        Assert.Equal(keep, layout.Sections[Details].Objects.Single(o => o.Name == "Lines").KeepObjectTogether);
        using var input = new MemoryStream(bytes);
        var report = RptParser.Parse(input).Report!;
        Assert.Equal(keepSection, report.Sections.Single(s => s.Type == SectionType.Details).KeepTogether);
        report.Sections.Single(s => s.Type == SectionType.ReportHeader).HeightTwips = 9000;
        var printed = await ModelPrinter.RenderAsync(report, PrintData.Read(Rows(1, lines), report), new HashSet<string>(), layout: layout);
        Assert.Empty(printed.Warnings);
        return PdfDocument.Open(printed.Pdf);
    }
}
