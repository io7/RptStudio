using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace RptStudio.Tests;

/// <summary>
/// Running totals print as the Crystal runtime (SP40) prints them. Each fixture is a report with
/// invented rows whose running totals the runtime printed; its <c>.sap.txt</c> holds the text
/// lines of that print, each with its page number, read from the PDF as <see cref="Lines"/> reads ours.
/// </summary>
public sealed class RunningTotalPrintTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "runningtotals");

    // A fixture's lines are compared whole, or only those that start with a label where its
    // other lines print a field the runtime typed differently: the Time and DateTime fixtures'
    // details print the formula the totals read.
    [Theory]
    // All 19 operations over each field type, printed in the report footer.
    [InlineData("RtOpsNumber-placed", "Rows16.json", null)]
    [InlineData("RtOpsInt-placed", "Rows16.json", null)]
    [InlineData("RtOpsCurrency-placed", "Rows16.json", null)]
    [InlineData("RtOpsString-placed", "Rows16.json", null)]
    [InlineData("RtOpsBoolean-placed", "Rows16.json", null)]
    [InlineData("RtOpsTime-placed", "Rows16.json", "Time ")]
    [InlineData("RtOpsDateTime-placed2", "Rows16.json", "DateTime ")]
    // A numeric operation over a Date field adds 0 for each record, and the operations that keep the
    // type print dates. The runtime printed it with the column bound as a Date (review of PR #137,
    // SP40 probe verify-testsF13-refute-sap, RtOpsDate-placed-xsd.pdf).
    [InlineData("RtOpsDate-placed", "Rows16.json", null)]
    // N and P, and the second field of a correlation, covariance and weighted average.
    [InlineData("E1C-Number", "Rows16.json", null)]
    [InlineData("E2-Number", "Rows16.json", null)]
    // Evaluate on each record, on change of field, on change of group and by a Crystal or Basic formula.
    [InlineData("RtEval-placed", "Rows16.json", null)]
    // Reset never, on change of field, on change of group and by a Crystal or Basic formula.
    [InlineData("RtReset-placed", "Rows16.json", null)]
    // A total evaluated by a formula that is never true, and a formula that reads a total.
    [InlineData("add", "Rows16.json", null)]
    // The reset totals in both group headers and footers.
    [InlineData("RtGroupBands", "Rows16.json", null)]
    // A page header and a page footer across two pages: the footer stops at the page's last record.
    [InlineData("RtPage-placed", "Rows60.json", null)]
    public async Task RunningTotalsPrintAsTheRuntimePrintsThem(string stem, string rows, string? label)
    {
        var expected = File.ReadAllLines(Path.Combine(Folder, stem + ".sap.txt"));
        var printed = await Print(stem, rows);
        if (label != null)
        {
            expected = expected.Where(line => Text(line).StartsWith(label, StringComparison.Ordinal)).ToArray();
            printed = printed.Where(line => Text(line).StartsWith(label, StringComparison.Ordinal)).ToArray();
            Assert.Equal(19, expected.Length);
        }
        Assert.Equal(expected, printed);
    }

    // SP40's percentile and median of N values 100, 200, ..., N·100: the fixture's first N rows with
    // those credit limits (review of PR #137, SP40 probe correctness/sp40/percentile).
    [Theory]
    [InlineData(2, "150.00", "100.00")]
    [InlineData(3, "200.00", "100.00")]
    [InlineData(4, "250.00", "150.00")]
    [InlineData(5, "300.00", "150.00")]
    [InlineData(6, "350.00", "150.00")]
    [InlineData(7, "400.00", "200.00")]
    [InlineData(8, "450.00", "250.00")]
    [InlineData(9, "500.00", "250.00")]
    [InlineData(10, "550.00", "250.00")]
    [InlineData(11, "600.00", "300.00")]
    [InlineData(12, "650.00", "350.00")]
    public async Task MedianAndPercentileFollowTheRuntimesRank(int count, string median, string percentile)
    {
        var rows = (JsonArray)JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "Rows16.json")))!["rows"]!.DeepClone();
        var first = new JsonArray(rows.Take(count).Select((row, i) =>
        {
            var copy = row!.DeepClone();
            copy["customer.credit_limit"] = 100 * (i + 1);
            return copy;
        }).ToArray());
        var printed = await Print(File.ReadAllBytes(Path.Combine(Folder, "E1C-Number.rpt")), new JsonObject { ["rows"] = first });
        Assert.Contains("1 Number Med " + median, printed);
        Assert.Contains("1 Number Pct25 " + percentile, printed);
    }

    // SP40's Pth percentile of the 16 credit limits of Rows16.json, and of 15 of them (review of
    // PR #137, SP40 probes sap-parity/sp40-pct and sap-parity/sp40/N15-P*).
    [Theory]
    [InlineData(16, 0, 300)]
    [InlineData(16, 1, 300)]
    [InlineData(16, 10, 400)]
    [InlineData(16, 20, 500)]
    [InlineData(16, 40, 700)]
    [InlineData(16, 50, 875)]
    [InlineData(16, 60, 1200)]
    [InlineData(16, 70, 1200)]
    [InlineData(16, 75, 1500)]
    [InlineData(16, 80, 2000)]
    [InlineData(16, 95, 4000)]
    [InlineData(16, 99, 4000)]
    [InlineData(16, 100, 4000)]
    [InlineData(15, 25, 500)]
    [InlineData(15, 40, 700)]
    [InlineData(15, 50, 800)]
    [InlineData(15, 75, 1200)]
    [InlineData(15, 90, 3250)]
    public void PercentileUsesTheRuntimesRank(int count, int p, double expected)
    {
        double[] limits = [300, 500, 500, 500, 500, 650, 750, 800, 950, 1200, 1200, 1200, 1800, 2200, 2500, 4000];
        var values = (count == 16 ? limits : limits.Where((_, i) => i != 13)).Select(v => (object)v).ToList();
        Assert.Equal(expected, PrintRunningTotals.Percentile(values, p));
    }

    // Numbers that arrive as JSON strings give the runtime's totals of the same numbers (review of
    // PR #137, regression-sweep type-mismatch). The details print the text as it is, so only the
    // totals are compared.
    [Fact]
    public async Task NumbersInJsonStringsGiveTheRuntimesTotals()
    {
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "Rows16.json")))!;
        foreach (var row in data["rows"]!.AsArray())
            row!["customer.credit_limit"] = ((double)row["customer.credit_limit"]!).ToString(CultureInfo.InvariantCulture);
        bool IsTotal(string line) => Text(line).StartsWith("Number ", StringComparison.Ordinal);
        var expected = File.ReadAllLines(Path.Combine(Folder, "RtOpsNumber-placed.sap.txt")).Where(IsTotal).ToArray();
        Assert.Equal(19, expected.Length);
        Assert.Equal(expected, (await Print(File.ReadAllBytes(Path.Combine(Folder, "RtOpsNumber-placed.rpt")), data)).Where(IsTotal));
    }

    private static string Text(string line) => line[(line.IndexOf(' ') + 1)..];

    private static Task<string[]> Print(string stem, string rows) =>
        Print(File.ReadAllBytes(Path.Combine(Folder, stem + ".rpt")), JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, rows)))!);

    // The runtime printed in en-US; the values the tests assert are that culture's text.
    private static async Task<string[]> Print(byte[] report, JsonNode data)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data));
            Assert.Empty(result.Warnings);
            return Lines(result.Pdf);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    /// <summary>The text of a PDF as lines, each its page number and its words left to right.
    /// Letters whose baselines lie within two points of each other share a line, and a gap of more
    /// than a tenth of the font size between two letters separates words. Both PDFs set a word's
    /// letters edge to edge, and a space or the room between two objects is wider, so the words do
    /// not depend on the platform's fonts as PdfPig's own word heuristics do.</summary>
    internal static string[] Lines(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        var lines = new List<string>();
        foreach (var page in document.GetPages())
        {
            var letters = page.Letters.Where(l => !string.IsNullOrWhiteSpace(l.Value)).OrderByDescending(l => l.StartBaseLine.Y).ToList();
            for (int start = 0; start < letters.Count;)
            {
                int end = start + 1;
                while (end < letters.Count && letters[end - 1].StartBaseLine.Y - letters[end].StartBaseLine.Y < 2) end++;
                var line = new StringBuilder(page.Number.ToString(CultureInfo.InvariantCulture));
                Letter? previous = null;
                foreach (var letter in letters[start..end].OrderBy(l => l.StartBaseLine.X))
                {
                    if (previous == null || letter.StartBaseLine.X - previous.EndBaseLine.X > letter.PointSize / 10) line.Append(' ');
                    line.Append(letter.Value);
                    previous = letter;
                }
                lines.Add(line.ToString());
                start = end;
            }
        }
        return lines.ToArray();
    }
}
