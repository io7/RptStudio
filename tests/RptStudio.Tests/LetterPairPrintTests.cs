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

    // The writer places a combining mark with the same moves that it uses for a pair.
    [Fact]
    public async Task ALineWithACombiningMarkStaysAsWritten()
    {
        using var pdf = await Print("Tahoma", "Tom m\u0308", "1");
        var letters = pdf.GetPage(1).Letters;
        Assert.InRange((letters[1].StartBaseLine.X - letters[0].EndBaseLine.X) / letters[0].PointSize, -0.15, -0.015);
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
        using var pdf = await Print("Tahoma", "Total To Tom", alignment,
            [new("Underline", "true"), new("Strikeout", strike ? "true" : "false")]);
        var page = pdf.GetPage(1);
        var marks = page.Paths.Where(path => path.IsStroked).Select(path => path.GetBoundingRectangle()!.Value).ToArray();
        Assert.Equal(strike ? 2 : 1, marks.Length);
        Assert.All(marks, mark =>
        {
            Assert.InRange(mark.Left - page.Letters[0].StartBaseLine.X, -0.02, 0.02);
            Assert.InRange(mark.Right - page.Letters[^1].EndBaseLine.X, -0.02, 0.02);
        });
    }

    // The writer draws the borders of a field with the same strokes as its underline.
    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("3")]
    public async Task TheBordersOfAnUnderlinedFieldStayInPlace(string alignment)
    {
        PropertyEdit[] looks = [new("Underline", "true"), new("LeftLine", "1"), new("RightLine", "1"), new("TopLine", "1"), new("BottomLine", "1")];
        using var pdf = await Print("Tahoma", "Total To Tom", alignment, looks);
        using var reference = await Print("Tahoma", "noon", alignment, looks);
        var letters = pdf.GetPage(1).Letters;
        var strokes = Strokes(pdf);
        var underline = Assert.Single(strokes, s => Math.Abs(s.Left - letters[0].StartBaseLine.X) < 0.02 && Math.Abs(s.Right - letters[^1].EndBaseLine.X) < 0.02);
        Assert.Equal(Frame(strokes.Where(s => s != underline)), Frame(Strokes(reference).Where(s => s.Right - s.Left is < 1 or > 200)));

        static string[] Frame(IEnumerable<(double Left, double Right, double Bottom, double Top)> strokes) =>
            strokes.Select(s => FormattableString.Invariant($"{s.Left:0.0} {s.Right:0.0} {s.Bottom:0.0} {s.Top:0.0}")).ToArray();
        static (double Left, double Right, double Bottom, double Top)[] Strokes(PdfDocument pdf) => pdf.GetPage(1).Paths.Where(path => path.IsStroked)
            .Select(path => path.GetBoundingRectangle()!.Value).Select(r => (r.Left, r.Right, r.Bottom, r.Top)).ToArray();
    }

    // The writer cuts a line that is too long for its field, with its underline. It measures the line with
    // its pairs together.
    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("3")]
    public async Task ALineThatOnlyFitsWithItsPairsTogetherIsCutAtTheField(string alignment)
    {
        const string text = "To To To To To";
        PropertyEdit[] oneLine = [new("CanGrow", "false"), new("Underline", "true")];
        var letters = await Letters("Tahoma", text);
        int wide = (int)((letters[^1].EndBaseLine.X - letters[0].StartBaseLine.X) * 20);
        using var roomy = await Print("Tahoma", text, alignment, oneLine, wide + 40, 240);
        using var tight = await Print("Tahoma", text, alignment, oneLine, wide - 40, 240);
        Assert.Equal(text, string.Concat(tight.GetPage(1).Letters.Select(letter => letter.Value)));
        Assert.Empty(Cuts(roomy));
        var cut = Assert.Single(Cuts(tight));
        Assert.InRange(cut.Width - (wide - 40) / 20d, -0.1, 0.1);
        var underline = Assert.Single(tight.GetPage(1).Paths, path => path.IsStroked).GetBoundingRectangle()!.Value;
        Assert.InRange(underline.Left, cut.X - 0.02, cut.X + 3);
        Assert.InRange(underline.Right, cut.X + cut.Width - 3, cut.X + cut.Width + 0.02);
        var operators = tight.GetPage(1).Operations.Select(o => o.Operator).ToArray();
        Assert.Equal(operators.Count(o => o == "q"), operators.Count(o => o == "Q"));

        // The rectangles that the text is cut to, without the page's own.
        static (double X, double Width)[] Cuts(PdfDocument pdf) => pdf.GetPage(1).Operations
            .OfType<UglyToad.PdfPig.Graphics.Operations.PathConstruction.AppendRectangle>()
            .Where(o => o.Height < 100).Select(o => ((double)o.LowerLeftX, (double)o.Width)).ToArray();
    }

    private static async Task<IReadOnlyList<Letter>> Letters(string font, string text, string alignment = "1")
    {
        using var pdf = await Print(font, text, alignment);
        var letters = pdf.GetPage(1).Letters;
        Assert.Equal(text, string.Concat(letters.Select(letter => letter.Value)));
        return letters;
    }

    private static async Task<PdfDocument> Print(string font, string text, string alignment, PropertyEdit[]? more = null, int width = 6000, int height = 300)
    {
        var inserted = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(new("", 0, "Text", "Caption",
            new(90, 60, width, height), text));
        var saved = ReportDocument.Open(inserted).SetObjectFormat(new(new("", 0) { FormatDialog = true },
            [new("FontName", font), new("FontSize", "10"), new("ParagraphAlignment", alignment), .. more ?? []]));
        return PdfDocument.Open((await PrintedReport.RenderAsync(saved,
            JsonSerializer.SerializeToElement(new { rows = new[] { new { } } }))).Pdf);
    }
}
