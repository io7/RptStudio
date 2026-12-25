using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace RptStudio.Tests;

// The guards of the continuation and of the footer room (PrintSubreportContinuation, SubreportCompanions.ApplyFooterRoom).
// Each test edits the invented SubreportContinuation.rpt in code (an added field, text, box or subreport, or a section
// property) and prints it with invented rows. No SP40 print exists for these edits: the expected values are what
// RptStudio prints for them, checked against the rule each guard states.
public sealed partial class SubreportContinuationPrintTests
{
    // Sections of SubreportContinuation.rpt in layout order, in the main report and in its "Lines" subreport.
    private const int PageHeader = 1, Details = 2, ChildReportFooter = 3, ChildPageFooter = 4;

    private static ReportDocument Continuation() =>
        ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SubreportContinuation.rpt")));

    // A record field in the parent's page header shows the record that continues onto the page, not one that starts
    // further down it: page 2 continues Parent1's lines, and Parent2 starts on that page below them.
    [Fact]
    public Task PageHeaderFieldShowsTheRecordThatContinuesOntoThePage()
    {
        var report = Continuation().InsertControl(new("", PageHeader, "Field", "HeadRow", new(3500, 40, 1800, 240)) { Binding = "Item.Name" });
        return AssertPrint(report, 2, 40,
        [
            [("Name of row Parent1", 76.2), ("Page 1 of 4", 93.2), ("Parent1", 106.2), ("Name of line", 129.2), ("C001", 178.4), ("C022", 693.0), ("Page 1 of 4 Parent1", 740.0)],
            [("Name of row Parent1", 46.9), ("Page 2 of 4", 64.0), ("C023", 77.0), ("C040", 493.4), ("Parent2", 578.0), ("Name of line", 600.9), ("C001", 650.2), ("C003", 699.2), ("Page 2 of 4 Parent2", 740.0)],
            [("Name of row Parent2", 46.9), ("Page 3 of 4", 64.0), ("C004", 77.0), ("C029", 689.5), ("Page 3 of 4 Parent2", 740.0)],
            [("Name of row Parent2", 46.9), ("Page 4 of 4", 64.0), ("C030", 77.0), ("C040", 321.9), ("Page 4 of 4 Parent2", 740.0)],
        ]);
    }

    // Copies of the page header and footer go only where the page left the band's room free. Here a growing text beside
    // the subreport runs into the page footer's room on page 1, so page 1 gets no copied footer, and nothing prints over
    // the text. Crystal would likely move the rest of the text to page 2; that case is unmeasured.
    [Fact]
    public async Task CopiedPageFooterLeavesOutAPageWhoseBandFillsItsRoom()
    {
        var doc = ReportDocument.Open(Continuation().InsertControl(new("", Details, "Text", "GrowText", new(3500, 0, 600, 240),
            string.Join(" ", Enumerable.Repeat("abcde", 57)))));
        var text = doc.Layout.Sections[Details].Objects.Single(o => o.Name == "GrowText");
        var report = doc.SetObjectFormat(new(new FormatTarget("", text.FormatIndex!.Value), [new PropertyEdit("CanGrow", "true")]));

        using var pdf = await Print(report, 1, 40);
        Assert.Equal(2, pdf.NumberOfPages);
        var first = pdf.GetPage(1);
        // The text's last line ends inside the room of the page footer, which a copy would take at 726 to 756 pt.
        double textEnd = first.GetWords().Where(w => w.Text == "abcde").Max(w => first.Height - w.BoundingBox.Bottom);
        Assert.InRange(textEnd, 726, 756);
        Assert.DoesNotContain(AllLines(first), l => l.Text.StartsWith("Page 1 of", StringComparison.Ordinal) && l.Bottom > 700);
        Assert.Contains(AllLines(pdf.GetPage(2)), l => l.Text == "Page 2 of 2 Parent1" && Math.Abs(l.Bottom - 740.0) <= 0.3);
        foreach (var page in pdf.GetPages()) AssertNoWordsOverlap(page);
    }

    // A band is kept together unless every subreport in it can split. Row 2 holds the splitting "Lines" and a one-line
    // subreport whose own Keep Together is on, so the whole row moves to page 2 instead of starting below row 1.
    [Fact]
    public async Task ABandWithAKeptTogetherSubreportMovesToTheNextPageWhole()
    {
        var note = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(new("", 0, "Text", "NoteText", new(120, 0, 2400, 240), "Kept note"));
        var doc = ReportDocument.Open(Continuation().InsertControl(new("", Details, "Subreport", "Note", new(6000, 0, 3000, 240)) { Report = note, ReportName = "Note.rpt" }));
        var placed = doc.Layout.Sections[Details].Objects.Single(o => o.Name == "Note");
        var report = doc.SetObjectFormat(new(new FormatTarget("", placed.FormatIndex!.Value), [new PropertyEdit("KeepTogether", "true")]));

        using var pdf = await Print(report, 2, 12);
        Assert.Equal(2, pdf.NumberOfPages);
        var first = AllLines(pdf.GetPage(1));
        AssertLine(first, "Parent1 Kept note", 106.2);
        AssertLine(first, "C012", 448.0);
        Assert.DoesNotContain(first, l => l.Text.Contains("Parent2", StringComparison.Ordinal));
        var second = AllLines(pdf.GetPage(2));
        AssertLine(second, "Parent2 Kept note", 77.0);
        AssertLine(second, "C001", 149.2);
        AssertLine(second, "C012", 418.7);
    }

    // A band whose subreport ends on the page it started keeps its whole height: the next row starts below the box at
    // the foot of row 1's band, not right below row 1's subreport.
    [Fact]
    public async Task ABandWhoseSubreportEndsOnItsStartPageKeepsItsWholeHeight()
    {
        var report = Continuation().InsertControl(new("", Details, "Box", "LowBox", new(6000, 4000, 2000, 200)));

        using var pdf = await Print(report, 2, 3);
        var page = Assert.Single(pdf.GetPages());
        // The edges of the two 1pt boxes (inset 0.5pt inside 297.3..307.3 and 507.3..517.3).
        var edges = page.Paths.Where(p => p.IsStroked).Select(p => Math.Round(page.Height - p.GetBoundingRectangle()!.Value.Bottom, 2))
            .Distinct().Order().ToArray();
        Assert.Equal(4, edges.Length);
        foreach (var (want, got) in new[] { 297.8, 306.8, 507.8, 516.8 }.Zip(edges))
            Assert.True(Math.Abs(want - got) <= 0.3, $"Box edge at {got:0.0} instead of {want:0.0}");
        // Row 2's name; the page footer at the foot of the page names Parent2 as well.
        var parent2 = page.GetWords().Where(w => w.Text == "Parent2").MaxBy(w => w.BoundingBox.Top)!;
        Assert.True(page.Height - parent2.BoundingBox.Top >= 307.3, "Row 2 starts inside row 1's band.");
        AssertLine(AllLines(page), "Parent2", 316.2);
    }

    // A child footer that starts a new page prints as rows of its own; the blank footers get no room rows on top of
    // those. Row 2 starts below the footers that went to page 2: 60 pt when the report footer starts the page (both
    // blank footers follow), 30 pt when the page footer does.
    [Theory]
    [InlineData(ChildReportFooter, 30)]
    [InlineData(ChildPageFooter, 0)]
    public Task ChildFooterThatStartsANewPageGetsNoExtraRoom(int section, double below)
    {
        var doc = Continuation();
        var report = doc.SetObjectFormat(new(new FormatTarget(doc.Layout.Subreports.Single().Id, Section: section), [new PropertyEdit("NewPageBefore", "true")]));
        return AssertPrint(report, 2, 5,
        [
            [("Name of row", 76.2), ("Page 1 of 3", 93.2), ("Parent1", 106.2), ("Name of line", 129.2), ("C001", 178.4), ("C005", 276.5), ("Page 1 of 3 Parent1", 740.0)],
            [("Name of row", 46.9), ("Page 2 of 3", 64.0), ("Parent2", 107.0 + below), ("Name of line", 129.9 + below), ("C001", 179.2 + below), ("C005", 277.2 + below), ("Page 2 of 3 Parent2", 740.0)],
            [("Name of row", 46.9), ("Page 3 of 3", 64.0), ("Page 3 of 3 Parent2", 740.0)],
        ]);
    }

    // Only a blank child footer becomes a room row. A child report footer with a text prints that text in its own row,
    // so it takes its 30 pt once: row 2 starts where it does with the blank footer (SAP case InvKeepShort). The name of a
    // line is stored at the top of its 24.5 pt row and the text 5 pt below the top of the footer, in the same font: so it
    // stands 29.5 pt below the last name, at 447.9 + 29.5 and 223.9 + 29.5.
    [Fact]
    public async Task ChildFooterWithContentTakesItsRoomOnce()
    {
        var doc = Continuation();
        var report = doc.InsertControl(new(doc.Layout.Subreports.Single().Id, ChildReportFooter, "Text", "LinesEnd", new(120, 100, 2400, 240), "End of lines"));
        await AssertPrint(report, 2, 12,
        [
            [("Name of row", 76.2), ("Page 1 of 2", 93.2), ("Parent1", 106.2), ("Name of line", 129.2), ("C001", 178.4), ("C012", 447.9), ("Parent2", 532.5), ("Name of line", 555.4), ("C001", 604.7), ("C005", 702.7), ("Page 1 of 2 Parent2", 740.0)],
            [("Name of row", 46.9), ("Page 2 of 2", 64.0), ("C006", 77.0), ("C012", 223.9), ("Page 2 of 2 Parent2", 740.0)],
        ]);
        using var pdf = await Print(report, 2, 12);
        AssertLine(AllLines(pdf.GetPage(1)), "End of lines", 477.4);
        AssertLine(AllLines(pdf.GetPage(2)), "End of lines", 253.4);
    }

    // A child whose table keeps page footer rows at the foot of the page gets no room rows: they would follow those
    // rows and take their place at the foot. A parsed .rpt never gives a subreport a page footer section (it reads one
    // as a report footer), so the model is edited in code: the child gets a page footer with a field.
    [Fact]
    public async Task ChildPageFooterRowsStayAtTheFootOfThePage()
    {
        using var input = new MemoryStream(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SubreportContinuation.rpt")));
        var model = RptParser.Parse(input).Report!;
        var child = model.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Single().Report!;
        var line = child.Sections.Single(s => s.Type == SectionType.Details).Objects.OfType<FieldObject>().Single();
        Assert.Equal(2, child.Sections.Count(s => s.Type == SectionType.ReportFooter && s.Objects.Count == 0));
        child.Sections.Add(new Section
        {
            Type = SectionType.PageFooter, HeightTwips = 600,
            Objects = [new FieldObject { Name = "LinesFootName", FieldName = line.FieldName, Bounds = new(3000, 100, 1800, 240), Format = line.Format }]
        });

        var printed = await ModelPrinter.RenderAsync(model, PrintData.Read(Rows(2, 3), model), new HashSet<string>());
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        foreach (var (page, parent, top) in new[] { (1, "Parent1", 106.2), (2, "Parent2", 77.0) })
        {
            var lines = AllLines(pdf.GetPage(page));
            AssertLine(lines, parent, top);
            // The child's page footer field, at 186 pt from the left, shows the last line at the foot of the page.
            var footer = pdf.GetPage(page).GetWords().Single(w => w.Text == "C003" && w.BoundingBox.Left > 150);
            double bottom = pdf.GetPage(page).Height - footer.BoundingBox.Bottom;
            Assert.True(Math.Abs(bottom - 710.0) <= 0.3, $"Page {page}: the child's page footer at {bottom:0.0} instead of 710.0");
        }
    }

    private static async Task<PdfDocument> Print(byte[] report, int rows, int lines)
    {
        var printed = await PrintedReport.RenderAsync(report, Rows(rows, lines));
        Assert.Empty(printed.Warnings);
        return PdfDocument.Open(printed.Pdf);
    }

    // Every line of the page, top to bottom: its words left to right and the bottom of its first word from the page top.
    private static List<(string Text, double Bottom)> AllLines(Page page)
    {
        var words = new List<List<Word>>();
        foreach (var word in page.GetWords().OrderBy(w => page.Height - w.BoundingBox.Bottom))
        {
            if (words.Count > 0 && word.BoundingBox.Bottom - words[^1][0].BoundingBox.Bottom > -1) words[^1].Add(word);
            else words.Add([word]);
        }
        return words.Select(line => (string.Join(" ", line.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text)),
            page.Height - line[0].BoundingBox.Bottom)).ToList();
    }

    private static void AssertLine(List<(string Text, double Bottom)> lines, string text, double bottom)
    {
        var line = Assert.Single(lines, l => l.Text == text);
        Assert.True(Math.Abs(line.Bottom - bottom) <= 0.3, $"'{text}': {line.Bottom:0.0} instead of {bottom:0.0}");
    }

    private static void AssertNoWordsOverlap(Page page)
    {
        var words = page.GetWords().ToList();
        for (int i = 0; i < words.Count; i++)
            for (int j = i + 1; j < words.Count; j++)
            {
                var a = words[i].BoundingBox;
                var b = words[j].BoundingBox;
                double width = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
                double height = Math.Min(a.Top, b.Top) - Math.Max(a.Bottom, b.Bottom);
                Assert.False(width > 0.5 && height > 0.5, $"Page {page.Number}: '{words[i].Text}' and '{words[j].Text}' overlap.");
            }
    }
}
