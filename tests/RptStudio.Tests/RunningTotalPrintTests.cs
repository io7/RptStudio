using System.Globalization;
using System.Text;
using System.Text.Json;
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
    // details print the formula the totals read, and the Date fixture's runtime read its date
    // column as a DateTime.
    [Theory]
    // All 19 operations over each field type, printed in the report footer.
    [InlineData("RtOpsNumber-placed", "Rows16.json", null)]
    [InlineData("RtOpsInt-placed", "Rows16.json", null)]
    [InlineData("RtOpsCurrency-placed", "Rows16.json", null)]
    [InlineData("RtOpsString-placed", "Rows16.json", null)]
    [InlineData("RtOpsBoolean-placed", "Rows16.json", null)]
    [InlineData("RtOpsTime-placed", "Rows16.json", "Time ")]
    [InlineData("RtOpsDateTime-placed2", "Rows16.json", "DateTime ")]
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

    // The runtime read the Date fixture's column as a DateTime, so its operations that keep the
    // field's type printed a time of 12:00:00AM. The rest it printed as for a Date: an operation
    // on numbers counts the records.
    [Fact]
    public async Task OperationsOnADateFieldCountItsRecordsAndKeepItsType()
    {
        string[] keepType = ["Date Max ", "Date Min ", "Date Lg2 ", "Date Sm3 ", "Date Mode "];
        bool KeepsType(string line) => keepType.Any(op => Text(line).StartsWith(op, StringComparison.Ordinal));
        var runtime = File.ReadAllLines(Path.Combine(Folder, "RtOpsDate-placed.sap.txt"))
            .Where(line => Text(line).StartsWith("Date ", StringComparison.Ordinal)).ToArray();
        var printed = (await Print("RtOpsDate-placed", "Rows16.json"))
            .Where(line => Text(line).StartsWith("Date ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(19, printed.Length);
        Assert.Equal(runtime.Where(line => !KeepsType(line)), printed.Where(line => !KeepsType(line)));
        string[] dates = ["1 Date Max 4/26/2025", "1 Date Min 5/3/2017", "1 Date Lg2 4/26/2025", "1 Date Sm3 5/3/2017", "1 Date Mode 5/3/2017"];
        Assert.Equal(dates, printed.Where(KeepsType));
        // The runtime printed the same values with the DateTime column's time.
        Assert.Equal(dates.Select(line => line + " 12:00:00AM"), runtime.Where(KeepsType));
    }

    private static string Text(string line) => line[(line.IndexOf(' ') + 1)..];

    private static async Task<string[]> Print(string stem, string rows)
    {
        var report = File.ReadAllBytes(Path.Combine(Folder, stem + ".rpt"));
        using var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder, rows)));
        var result = await PrintedReport.RenderAsync(report, data.RootElement);
        Assert.Empty(result.Warnings);
        return Lines(result.Pdf);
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
