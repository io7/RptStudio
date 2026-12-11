using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace RptStudio.Tests;

// A subreport that runs onto later pages. Crystal prints the parent's page header and page footer on
// every page the subreport continues onto, places the continuing lines below that header, and fills the
// page footer from the last record printed on the page. The fixtures are invented reports (a blank report,
// an invented Item table and an embedded "Lines" report) saved by SAP SP40; each expected page lists what
// SP40 prints for the same file and rows: the text and the bottom of each kept line, from the page top.
public sealed partial class SubreportContinuationPrintTests
{
    // SAP case InvSub3: one row whose 75 lines run over four pages; the child's blank report footer and
    // page footer print after its last line.
    [Fact]
    public Task OneRowPrintsTheParentHeaderAndFooterOnEveryPageItsSubreportContinues() =>
        AssertPrint("SubreportContinuation.rpt", 1, 75,
        [
            [("Name of row", 76.2), ("Page 1 of 4", 93.2), ("Parent1", 106.2), ("Name of line", 129.2), ("C001", 178.4), ("C022", 693.0), ("Page 1 of 4 Parent1", 740.0)],
            [("Name of row", 46.9), ("Page 2 of 4", 64.0), ("C023", 77.0), ("C048", 689.5), ("Page 2 of 4 Parent1", 740.0)],
            [("Name of row", 46.9), ("Page 3 of 4", 64.0), ("C049", 77.0), ("C074", 689.5), ("Page 3 of 4 Parent1", 740.0)],
            [("Name of row", 46.9), ("Page 4 of 4", 64.0), ("C075", 77.0), ("Page 4 of 4 Parent1", 740.0)],
        ]);

    // SAP case InvTwoSplit: both rows' subreports split. The second row starts below the end of the first
    // row's subreport and its footers, and the page footer names the last row printed on the page.
    [Fact]
    public Task EachSplitRowContinuesBelowThePageHeader() =>
        AssertPrint("SubreportContinuation.rpt", 2, 40,
        [
            [("Name of row", 76.2), ("Page 1 of 4", 93.2), ("Parent1", 106.2), ("Name of line", 129.2), ("C001", 178.4), ("C022", 693.0), ("Page 1 of 4 Parent1", 740.0)],
            [("Name of row", 46.9), ("Page 2 of 4", 64.0), ("C023", 77.0), ("C040", 493.4), ("Parent2", 578.0), ("Name of line", 600.9), ("C001", 650.2), ("C003", 699.2), ("Page 2 of 4 Parent2", 740.0)],
            [("Name of row", 46.9), ("Page 3 of 4", 64.0), ("C004", 77.0), ("C029", 689.5), ("Page 3 of 4 Parent2", 740.0)],
            [("Name of row", 46.9), ("Page 4 of 4", 64.0), ("C030", 77.0), ("C040", 321.9), ("Page 4 of 4 Parent2", 740.0)],
        ]);

    // SAP case InvKeepShort: the second row's subreport would fit on a fresh page, and Details keeps its
    // section together, but the placement's own Keep Together is off. Crystal splits the section at the
    // subreport, so the row starts below the first one and its subreport continues on page 2.
    [Fact]
    public Task SectionKeepTogetherDoesNotMoveARowWhoseSubreportCanSplit() =>
        AssertPrint("SubreportContinuation.rpt", 2, 12,
        [
            [("Name of row", 76.2), ("Page 1 of 2", 93.2), ("Parent1", 106.2), ("Name of line", 129.2), ("C001", 178.4), ("C012", 447.9), ("Parent2", 532.5), ("Name of line", 555.4), ("C001", 604.7), ("C005", 702.7), ("Page 1 of 2 Parent2", 740.0)],
            [("Name of row", 46.9), ("Page 2 of 2", 64.0), ("C006", 77.0), ("C012", 223.9), ("Page 2 of 2 Parent2", 740.0)],
        ]);

    // SAP cases InvBareTwoSplit and InvBareKeepShort: the same rows with the child's report footer and
    // page footer suppressed. They take no room, so each second row starts 60 pt higher.
    [Fact]
    public Task SuppressedChildFootersTakeNoRoom() =>
        AssertPrint("SubreportContinuationBare.rpt", 2, 40,
        [
            [("Name of row", 76.2), ("Page 1 of 4", 93.2), ("Parent1", 106.2), ("Name of line", 129.2), ("C001", 178.4), ("C022", 693.0), ("Page 1 of 4 Parent1", 740.0)],
            [("Name of row", 46.9), ("Page 2 of 4", 64.0), ("C023", 77.0), ("C040", 493.4), ("Parent2", 518.0), ("Name of line", 540.9), ("C001", 590.2), ("C005", 688.2), ("Page 2 of 4 Parent2", 740.0)],
            [("Name of row", 46.9), ("Page 3 of 4", 64.0), ("C006", 77.0), ("C031", 689.5), ("Page 3 of 4 Parent2", 740.0)],
            [("Name of row", 46.9), ("Page 4 of 4", 64.0), ("C032", 77.0), ("C040", 272.9), ("Page 4 of 4 Parent2", 740.0)],
        ]);

    [Fact]
    public Task SuppressedChildFootersLeaveRoomForMoreLinesBelowTheFirstRow() =>
        AssertPrint("SubreportContinuationBare.rpt", 2, 12,
        [
            [("Name of row", 76.2), ("Page 1 of 2", 93.2), ("Parent1", 106.2), ("Name of line", 129.2), ("C001", 178.4), ("C012", 447.9), ("Parent2", 472.4), ("Name of line", 495.4), ("C001", 544.7), ("C007", 691.7), ("Page 1 of 2 Parent2", 740.0)],
            [("Name of row", 46.9), ("Page 2 of 2", 64.0), ("C008", 77.0), ("C012", 174.9), ("Page 2 of 2 Parent2", 740.0)],
        ]);

    // SAP case InvGroupFooter: the placement is in the group footer of one group with two rows.
    [Fact]
    public Task GroupFooterSubreportContinuesBelowThePageHeader() =>
        AssertPrint("SubreportContinuationGroupFooter.rpt", 2, 75,
        [
            [("Name of row", 76.2), ("Page 1 of 4", 93.2), ("Parent1", 118.7), ("Parent2", 143.2), ("Name of line", 192.7), ("C001", 241.9), ("C020", 707.5), ("Page 1 of 4 Parent2", 740.0)],
            [("Name of row", 46.9), ("Page 2 of 4", 64.0), ("C021", 77.0), ("C046", 689.5), ("Page 2 of 4 Parent2", 740.0)],
            [("Name of row", 46.9), ("Page 3 of 4", 64.0), ("C047", 77.0), ("C072", 689.5), ("Page 3 of 4 Parent2", 740.0)],
            [("Name of row", 46.9), ("Page 4 of 4", 64.0), ("C073", 77.0), ("C075", 126.0), ("Page 4 of 4 Parent2", 740.0)],
        ]);

    private static Task AssertPrint(string fixture, int rows, int lines, (string Text, double Bottom)[][] expected) =>
        AssertPrint(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, fixture)), rows, lines, expected);

    // Parent rows Parent1, Parent2, ... and, for each, the child lines C001, C002, ...
    private static JsonElement Rows(int rows, int lines)
    {
        static Dictionary<string, string> Row(string name, string code) => new() { ["Item.Name"] = name, ["Item.Code"] = code };
        return JsonSerializer.SerializeToElement(new
        {
            rows = Enumerable.Range(1, rows).Select(i => Row("Parent" + i, "K")),
            subreports = new Dictionary<string, object> { ["Lines"] = Enumerable.Range(1, lines).Select(i => Row($"C{i:000}", "L")) }
        });
    }

    private static async Task AssertPrint(byte[] report, int rows, int lines, (string Text, double Bottom)[][] expected)
    {
        var printed = await PrintedReport.RenderAsync(report, Rows(rows, lines));
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(expected.Length, pdf.NumberOfPages);
        foreach (var page in pdf.GetPages())
        {
            var actual = Kept(page);
            var want = expected[page.Number - 1];
            Assert.Equal(want.Select(w => w.Text), actual.Select(a => a.Text));
            foreach (var (w, a) in want.Zip(actual))
                Assert.True(Math.Abs(w.Bottom - a.Bottom) <= 0.3, $"Page {page.Number}, '{w.Text}': {a.Bottom:0.0} instead of {w.Bottom:0.0}");
        }
    }

    // The page number lines, the labels, the parent rows, and the first and last line of each run of
    // child lines (a run ends where the numbering starts again), in page order.
    private static List<(string Text, double Bottom)> Kept(Page page)
    {
        var words = new List<List<Word>>();
        foreach (var word in page.GetWords().OrderBy(w => page.Height - w.BoundingBox.Bottom))
        {
            if (words.Count > 0 && word.BoundingBox.Bottom - words[^1][0].BoundingBox.Bottom > -1) words[^1].Add(word);
            else words.Add([word]);
        }
        var lines = words.Select(line => (Text: string.Join(" ", line.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text)),
            Bottom: page.Height - line[0].BoundingBox.Bottom)).ToList();
        var kept = new List<(string Text, double Bottom)>();
        var runs = new List<List<(string Text, double Bottom)>>();
        foreach (var line in lines)
        {
            if (ChildLine().IsMatch(line.Text))
            {
                if (runs.Count == 0 || int.Parse(line.Text[1..]) <= int.Parse(runs[^1][^1].Text[1..])) runs.Add([]);
                runs[^1].Add(line);
            }
            else if (line.Text.Split(' ').Contains("Page") || line.Text.StartsWith("Name of", StringComparison.Ordinal) || ParentLine().IsMatch(line.Text))
                kept.Add(line);
        }
        foreach (var run in runs) kept.AddRange(run.Count == 1 ? [run[0]] : [run[0], run[^1]]);
        return kept.OrderBy(k => k.Bottom).ToList();
    }

    [GeneratedRegex(@"^C\d{3}$")]
    private static partial Regex ChildLine();

    [GeneratedRegex(@"^Parent\d+$")]
    private static partial Regex ParentLine();
}
