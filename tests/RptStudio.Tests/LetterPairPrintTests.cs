using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace RptStudio.Tests;

// SP40 never moves the letters of a pair together in Tahoma. In Arial and Times New Roman it does,
// but only inside a run of letters or of digits: "6:41:47 AM" keeps the full space before the A,
// "Invoice Aging" does not. All 28,952 pairs in the archived SP40 pages follow this.
public sealed class LetterPairPrintTests
{
    [Theory]
    [InlineData("Arial", "Invoice Aging", " A", true)]
    [InlineData("Arial", "Crosstab — Aging", " A", true)]
    [InlineData("Arial", "11/23/21", "11", true)]
    [InlineData("Arial", "TierA", "Ti", true)]
    [InlineData("Times New Roman", "Valor Total", " T", true)]
    [InlineData("Arial", "6:41:47 AM", " A", false)]
    [InlineData("Arial", "Min=250.50 Tiers", " T", false)]
    [InlineData("Arial", "Wednesday, April 28", "y,", false)]
    [InlineData("Arial", "Wednesday, April 28", " A", false)]
    [InlineData("Times New Roman", "Nr.Ped.", "r.", false)]
    [InlineData("Tahoma", "Total", "To", false)]
    [InlineData("Tahoma", "Invoice Aging", " A", false)]
    public async Task APairMovesTogetherOnlyWhereSp40MovesIt(string font, string text, string pair, bool together)
    {
        var letters = await Letters(font, text);
        int at = text.IndexOf(pair, StringComparison.Ordinal);
        double space = letters[at + 1].StartBaseLine.X - letters[at].EndBaseLine.X;
        if (together) Assert.InRange(space / letters[at].PointSize, -0.15, -0.015);
        else Assert.InRange(space, -0.011, 0.011);
    }

    // Both contexts in one line: each space follows its own neighbor.
    [Fact]
    public async Task OneLineCanHoldBothKindsOfSpace()
    {
        const string text = "Invoice Aging 12 April";
        var letters = await Letters("Arial", text);
        double Space(int at) => letters[at + 1].StartBaseLine.X - letters[at].EndBaseLine.X;
        Assert.InRange(Space(text.IndexOf(" Aging", StringComparison.Ordinal)), -1, -0.3);
        Assert.InRange(Space(text.IndexOf(" April", StringComparison.Ordinal)), -0.011, 0.011);
    }

    // The line gets wider, so its start moves and not its aligned edge. The words of the
    // reference have no pairs.
    [Theory]
    [InlineData("Tahoma", "Total", "1")]
    [InlineData("Tahoma", "Total", "2")]
    [InlineData("Tahoma", "Total", "3")]
    [InlineData("Arial", "6:41:47 AM", "2")]
    [InlineData("Arial", "6:41:47 AM", "3")]
    public async Task AnAlignedLineKeepsItsEdge(string font, string text, string alignment)
    {
        double Edge(IReadOnlyList<Letter> line) => alignment switch
        {
            "1" => line[0].StartBaseLine.X,
            "2" => (line[0].StartBaseLine.X + line[^1].EndBaseLine.X) / 2,
            _ => line[^1].EndBaseLine.X
        };
        var line = await Letters(font, text, alignment);
        Assert.InRange(Edge(line) - Edge(await Letters(font, "noon on a sea", alignment)), -0.02, 0.02);
        if (alignment != "1") Assert.True(line[0].StartBaseLine.X > 100, "the line is not aligned");
    }

    [Theory]
    [InlineData("1", false)]
    [InlineData("3", false)]
    [InlineData("1", true)]
    [InlineData("3", true)]
    public async Task ADecorationIsAsLongAsItsText(string alignment, bool strike)
    {
        using var pdf = await Print("Tahoma", "Total To Tom", alignment, new("Underline", "true"), new("Strikeout", strike ? "true" : "false"));
        var page = pdf.GetPage(1);
        var marks = page.Paths.Where(path => path.IsStroked).Select(path => path.GetBoundingRectangle()!.Value).ToArray();
        Assert.Equal(strike ? 2 : 1, marks.Length);
        Assert.All(marks, mark =>
        {
            Assert.InRange(mark.Left - page.Letters[0].StartBaseLine.X, -0.02, 0.02);
            Assert.InRange(mark.Right - page.Letters[^1].EndBaseLine.X, -0.02, 0.02);
        });
    }

    private static async Task<IReadOnlyList<Letter>> Letters(string font, string text, string alignment = "1")
    {
        using var pdf = await Print(font, text, alignment);
        var letters = pdf.GetPage(1).Letters;
        Assert.Equal(text, string.Concat(letters.Select(letter => letter.Value)));
        return letters;
    }

    private static async Task<PdfDocument> Print(string font, string text, string alignment, params PropertyEdit[] more)
    {
        var inserted = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(new("", 0, "Text", "Caption",
            new(90, 60, 6000, 300), text));
        var saved = ReportDocument.Open(inserted).SetObjectFormat(new(new("", 0) { FormatDialog = true },
            [new("FontName", font), new("FontSize", "10"), new("ParagraphAlignment", alignment), .. more]));
        return PdfDocument.Open((await PrintedReport.RenderAsync(saved,
            JsonSerializer.SerializeToElement(new { rows = new[] { new { } } }))).Pdf);
    }
}
