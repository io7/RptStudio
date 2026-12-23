using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace RptStudio.Tests;

// How a text object in several styles prints. The archived SP40 pages have no line with two font
// sizes and no fixed box with lines in several sizes. There the tests check that no text is lost and
// that a line stands as it does in a text of one font. SP40's own positions are unmeasured.
public sealed class TextContentPrintTests
{
    private static readonly ReportFont Arial = new("Arial", 10, false, false, false, false);
    private static readonly ReportFont Bold = Arial with { Bold = true };
    private const string Long = "Ada of the invented northern harbour office and its many warehouses along the coast";

    private static TextContentParagraph Line(params TextContentRun[] runs) => new(runs);
    private static TextContentRun Literal(string text, ReportFont? font = null, string color = "#000000") => new(text, font ?? Arial) { Color = color };
    private static TextContentRun Field(string kind, string name) => new("", Arial) { FieldKind = kind, Field = name, Color = "#000000" };

    /// <summary>The letter alone in Details, with the plain caption "Next" under its box.</summary>
    private static ReportDocument Letter(int height, bool grow = false, bool next = true)
    {
        var doc = TextContentTests.Letter(height: height);
        foreach (string id in doc.Layout.Sections.SelectMany(s => s.Objects).Where(o => o.CanDelete && o.Name != "Letter").Select(o => o.Name).ToArray())
            doc = ReportDocument.Open(doc.DeleteControl(TextContentTests.Named(doc, id).Id));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        if (next) doc = ReportDocument.Open(doc.InsertControl(new("", details, "Text", "Below", new(200, 40 + height, 4000, 260), "Next")));
        if (grow) doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", TextContentTests.Named(doc, "Letter").FormatIndex!.Value), [new("CanGrow", "true")])));
        return doc;
    }

    private static byte[] Set(ReportDocument doc, params TextContentParagraph[] text) => TextContentTests.Set(doc, "Letter", text);

    private static async Task<PdfDocument> Print(byte[] file, params string[] names)
    {
        var rows = names.Select((name, i) => new Dictionary<string, object> { ["customer.name"] = name, ["customer.credit_limit"] = (i + 1) * 100, ["customer.tier"] = "Gold" });
        var print = await PrintedReport.RenderAsync(file, JsonSerializer.SerializeToElement(new { rows }));
        Assert.Empty(print.Warnings);
        return PdfDocument.Open(print.Pdf);
    }

    private sealed record Printed(string Text, double Baseline, double Left, double Size, string Font, (double, double, double) Color);

    // In reading order.
    private static Printed[] Words(PdfDocument pdf, int page = 1)
    {
        var words = pdf.GetPage(page).GetWords().Select(w => new Printed(w.Text, Math.Round(pdf.GetPage(page).Height - w.Letters[0].StartBaseLine.Y, 2),
            w.Letters[0].StartBaseLine.X, w.Letters[0].PointSize, w.Letters[0].FontName ?? "", w.Letters[0].Color.ToRGBValues())).ToArray();
        double[] lines = Baselines(words);
        return [.. words.OrderBy(w => lines.Last(y => y <= w.Baseline)).ThenBy(w => w.Left)];
    }

    // Words within a point of each other stand on one line: two fonts can round to other baselines.
    private static double[] Baselines(IEnumerable<Printed> words)
    {
        var lines = new List<double>();
        foreach (double y in words.Select(w => w.Baseline).Order()) if (lines.Count == 0 || y - lines[^1] > 1) lines.Add(y);
        return [.. lines];
    }
    private static string[] Lines(IReadOnlyCollection<Printed> words) => Baselines(words).Select(y =>
        string.Join(" ", words.Where(w => w.Baseline >= y && w.Baseline <= y + 1).OrderBy(w => w.Left).Select(w => w.Text))).ToArray();
    private static bool IsBold(Printed word) => word.Font.Contains("Bold", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public async Task TheInventedTextPrintsItsStylesFieldLineBreakAndFormula()
    {
        using var pdf = await Print(Set(Letter(600), TextContentTests.Invented), "Ada", "Grace");
        var words = Words(pdf);
        Assert.Equal(["Dear Ada, your terms:", "Limit 100", "Next", "Dear Grace, your terms:", "Limit 200", "Next"], Lines(words));
        Assert.Equal(["Dear", "Dear"], words.Where(IsBold).Select(w => w.Text));
        // A caption in one style has the same lines. The converter sets a line under bold words half a point lower.
        using var plain = await Print(Set(Letter(600), Line(Literal("Dear Ada, your terms:")), Line(Literal("Limit 100"))), "Ada", "Grace");
        Assert.All(Baselines(Words(plain)).Zip(Baselines(words)), p => Assert.InRange(p.Second - p.First, 0, 0.5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LongValuesAreCutInAFixedBoxAndGrowTheRowInAGrowingOne(bool grow)
    {
        TextContentParagraph[] text = [Line(Literal("Dear ", Bold), Field("Database", "customer.name"), Literal(", your terms:")), Line(Field("Formula", "@Limit"))];
        // Enough rows to pass a page break. Every third name takes more lines than the box has.
        string[] names = Enumerable.Range(1, 40).Select(i => i % 3 == 0 ? Long : "Ada").ToArray();
        using var pdf = await Print(Set(Letter(500, grow), text), names);
        Assert.True(pdf.NumberOfPages > 1);
        var pages = Enumerable.Range(1, pdf.NumberOfPages).Select(p => Words(pdf, p)).ToArray();
        var lines = pages.SelectMany(p => Lines(p)).ToArray();
        // No row is lost, and none prints twice at the page break.
        Assert.Equal(40, pages.SelectMany(p => p).Count(w => w.Text == "Dear" && IsBold(w)));
        Assert.Equal(40, lines.Count(l => l == "Next"));
        Assert.Equal(grow ? 40 : 27, lines.Count(l => l.StartsWith("Limit ", StringComparison.Ordinal)));
        Assert.Equal(grow ? 13 : 0, lines.Count(l => l.Contains("coast, your terms:", StringComparison.Ordinal)));

        // The object under the box keeps its place in the row, as under a growing caption in one style.
        // The row itself is as high as the text.
        var starts = pages[0].Where(w => w.Text == "Dear").Select(w => w.Baseline).ToArray();
        var under = pages[0].Where(w => w.Text == "Next").Select(w => w.Baseline).ToArray();
        Assert.All(starts.Zip(under).Take(6), p => Assert.Equal(under[0] - starts[0], p.Second - p.First, 1));
        double shortRow = starts[1] - starts[0], longRow = starts[3] - starts[2];
        if (grow) Assert.True(longRow > shortRow + 5, $"{longRow} after {shortRow}");
        else Assert.Equal(shortRow, longRow, 1);
    }

    // The same text, one line of 260 twips, printed "Total due" in the plain font of its last run before.
    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("3")]
    public async Task ABoxOfOneLineKeepsTheStylesOfItsRuns(string alignment)
    {
        var doc = Letter(260);
        var plain = Set(doc, Line(Literal("Total due now")));
        byte[] Aligned(byte[] file)
        {
            var saved = ReportDocument.Open(file);
            return saved.SetObjectFormat(new(new("", TextContentTests.Named(saved, "Letter").FormatIndex!.Value), [new("Alignment", alignment)]));
        }
        using var one = await Print(Aligned(plain), "Ada");
        using var several = await Print(Aligned(Set(doc, Line(Literal("Total ", Bold), Literal("due ", color: "#FF0000"), Literal("now")))), "Ada");
        var words = Words(several);
        Assert.Equal(["Total due now", "Next"], Lines(words));
        Assert.Equal([true, false, false], words.Take(3).Select(IsBold));
        Assert.Equal((1d, 0d, 0d), words[1].Color);
        Assert.Equal(Words(one)[0].Baseline, words[0].Baseline, 1);
        using var bold = await Print(Aligned(Set(doc, Line(Literal("Total ", Bold), Literal("due now")))), "Ada");
        Assert.Equal([true, false, false], Words(bold).Take(3).Select(IsBold));
        // The line is not wrapped. Too long for the box, it is cut at the side.
        using var cut = await Print(Aligned(Set(doc, Line(Literal("Total ", Bold), Literal(Long + " " + Long)))), "Ada");
        Assert.Equal(2, Baselines(Words(cut)).Length);
    }

    [Fact]
    public async Task EachLineOfACaptionHasItsOwnColorAndDecorations()
    {
        using var pdf = await Print(Set(Letter(1200), Line(Literal("Overdue", color: "#FF0000")), Line(Literal("Paid", color: "#0000FF")), Line(Literal("Open"))), "Ada");
        var words = Words(pdf);
        Assert.Equal(["Overdue", "Paid", "Open", "Next"], Lines(words));
        Assert.Equal([(1d, 0d, 0d), (0d, 0d, 1d), (0d, 0d, 0d), (0d, 0d, 0d)], words.Select(w => w.Color));
    }

    [Fact]
    public async Task SeveralSizesKeepTheirTextAndTheFirstLineItsPlace()
    {
        var big = Arial with { Size = 18 };
        using var pdf = await Print(Set(Letter(1400), Line(Literal("Notice ", big), Literal("of terms")), Line(Literal("Small")), Line(Literal("Large", big)), Line(Literal("End"))), "Ada");
        var words = Words(pdf);
        Assert.Equal(["Notice of terms", "Small", "Large", "End", "Next"], Lines(words));
        Assert.Equal([true, false, false, false, true, false, false], words.Select(w => w.Size > 12));
        double[] at = Baselines(words);
        // A line in 18 points takes more room above it than one in 10.
        Assert.True(at[2] - at[1] > at[1] - at[0], string.Join(" ", at));
        using var one = await Print(Set(Letter(1400), Line(Literal("Notice of terms", big))), "Ada");
        Assert.Equal(Words(one)[0].Baseline, at[0], 1);
        // A line that does not fit in the box is cut, as in a caption of one font.
        using var cut = await Print(Set(Letter(900), Line(Literal("Notice ", big), Literal("of terms")), Line(Literal("Small")), Line(Literal("Large", big)), Line(Literal("End"))), "Ada");
        Assert.Equal(["Notice of terms", "Small", "Next"], Lines(Words(cut)));
    }

    // Bold beside regular text in one font and size keeps the place that the converter gives it.
    [Fact]
    public async Task AMostlyBoldLineStandsWhereABoldOneDoes()
    {
        using var mixed = await Print(Set(Letter(600), Line(Literal("Total due now ", Bold), Literal("x", color: "#FF0000")), Line(Literal("Second"))), "Ada");
        using var bold = await Print(Set(Letter(600), Line(Literal("Total due now", Bold))), "Ada");
        Assert.Equal(Words(bold)[0].Baseline, Words(mixed)[0].Baseline, 1);
    }

    [Fact]
    public async Task AnEmptyLineHasTheHeightOfItsOwnFont()
    {
        async Task<double> Gap(double size)
        {
            using var pdf = await Print(Set(Letter(1400), Line(Literal("Dear ", Arial with { Size = 12 }, "#FF0000"), Field("Database", "customer.name")), Line(Literal("", Arial with { Size = size })), Line(Literal("Two"))), "Ada");
            var words = Words(pdf);
            Assert.Equal(["Dear Ada", "Two", "Next"], Lines(words));
            return words[2].Baseline - words[0].Baseline;
        }
        double normal = await Gap(10), large = await Gap(20);
        Assert.InRange(large - normal, 10, 13);
    }

    // Only a field that was inserted is a field. RptStudio prints {name} in a caption of one style as
    // the value, as before, and what Crystal does with such a caption is unmeasured.
    [Fact]
    public async Task TypedBracesBesideAFieldStayText()
    {
        using var pdf = await Print(Set(Letter(600), Line(Literal("Type {customer.name} for ", Bold), Field("Database", "customer.name"))), "Ada");
        Assert.Equal("Type {customer.name} for Ada", Lines(Words(pdf))[0]);
    }

    // An empty result prints the static sections from a copy that the converter makes of each text.
    [Fact]
    public async Task AnEmptyResultPrintsTheSameText()
    {
        var doc = Letter(600);
        int header = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report header");
        doc = ReportDocument.Open(doc.InsertControl(new("", header, "Text", "Top", new(200, 0, 4000, 600), "x")));
        using var pdf = await Print(TextContentTests.Set(doc, "Top", Line(Literal("Type {customer.name} ", Bold, "#FF0000"), Literal("for: "), Field("Database", "customer.name"))));
        var words = Words(pdf);
        Assert.Equal("Type {customer.name} for:", Lines(words)[0]);
        Assert.Equal((1d, 0d, 0d), words[0].Color);
    }

    // A formula on one run keeps the converter from dividing the text. All its lines still fit.
    [Fact]
    public async Task AFontFormulaBesideSeveralSizesLosesNoLine()
    {
        var big = Arial with { Size = 18 };
        var doc = ReportDocument.Open(Set(Letter(1400), Line(Literal("Notice", big)), Line(Field("Database", "customer.name")), Line(Literal("Small")), Line(Literal("Next to last")), Line(Literal("End"))));
        var file = doc.SetObjectFormat(new(new("", TextContentTests.Named(doc, "Letter").FormatIndex!.Value) { TextElement = 1 }, [new("FontColor", Formula: "crRed")]));
        using var pdf = await Print(file, "Ada");
        Assert.Equal(["Notice", "Ada", "Small", "Next to last", "End", "Next"], Lines(Words(pdf)));
        Assert.Equal((1d, 0d, 0d), Words(pdf)[1].Color);
    }

    // The converter keeps a text with a border in one box.
    private static byte[] Bordered(byte[] file)
    {
        var doc = ReportDocument.Open(file);
        return doc.SetObjectFormat(new(new("", TextContentTests.Named(doc, "Letter").FormatIndex!.Value), [new("LeftLine", "1")]));
    }

    [Fact]
    public async Task ALineOfACaptionKeepsItsFontInABoxOfOneLine()
    {
        using var pdf = await Print(Bordered(Set(Letter(260), Line(Literal("Total due", Bold)), Line(Literal("Not shown")))), "Ada");
        var words = Words(pdf);
        Assert.Equal(["Total due", "Next"], Lines(words));
        Assert.True(IsBold(words[0]));
    }

    [Fact]
    public async Task ACaptionWithABorderAndSeveralSizesLosesNoLine()
    {
        using var pdf = await Print(Bordered(Set(Letter(1400), Line(Literal("Notice", Arial with { Size = 18 })), Line(Literal("Small")), Line(Literal("Next to last")), Line(Literal("Last but one")), Line(Literal("End")))), "Ada");
        Assert.Equal(["Notice", "Small", "Next to last", "Last but one", "End", "Next"], Lines(Words(pdf)));
    }

    // The converter divides this text into two boxes. The second has two decorations, which the engine draws one by one.
    [Fact]
    public async Task ALineInAnotherSizeKeepsBothItsDecorations()
    {
        var both = Arial with { Underline = true, Strikeout = true };
        async Task<int> Strokes(ReportFont font)
        {
            using var pdf = await Print(Set(Letter(1200), Line(Literal("Notice", Arial with { Size = 18 }), Literal("!", Arial with { Size = 18 }, "#FF0000")), Line(Literal("Withdrawn", font))), "Ada");
            var word = pdf.GetPage(1).GetWords().Single(w => w.Text == "Withdrawn");
            // Marks through or under the letters, none over them.
            var marks = pdf.GetPage(1).Paths.Select(p => p.GetBoundingRectangle()).OfType<UglyToad.PdfPig.Core.PdfRectangle>()
                .Where(r => r.Left < word.BoundingBox.Right && r.Right > word.BoundingBox.Left && Math.Abs(r.Bottom - word.BoundingBox.Bottom) < 14).ToArray();
            Assert.All(marks, r => Assert.True(r.Top < word.BoundingBox.Top - 0.5, $"{r} over {word.BoundingBox}"));
            return marks.Length;
        }
        Assert.Equal((0, 2), (await Strokes(Arial), await Strokes(both)));
    }

    // The converter leaves out the lines under a full box. The last one that prints keeps its own indent.
    [Fact]
    public async Task ALineAtTheFootOfAFullBoxKeepsItsIndent()
    {
        // The first paragraph of this text is centered and the second indented. The box is 52.5 points high.
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "MixedTextParagraphs.rpt")));
        TextContentRun Of(string text, double size, string color = "#000000") => Literal(text, Arial with { Size = size }, color);
        async Task<double> Left(params TextContentParagraph[] below)
        {
            var file = TextContentTests.Set(doc, "SizeProbe", [Line(Of("One", 18), Of("more", 18, "#FF0000")) with { Source = 0 }, Line(Of("Two", 24)) with { Source = 0 },
                Line(Of("Indented", 10)) with { Source = 1 }, Line(Of("Out", 10)) with { Source = 0 }, ..below]);
            var rows = new[] { new Dictionary<string, object> { ["customer.account_code"] = "A1" } };
            using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(file, JsonSerializer.SerializeToElement(new { rows }))).Pdf);
            return Words(pdf).Single(w => w.Text == "Indented").Left;
        }
        Assert.Equal(await Left(), await Left(Line(Of("Out too", 9)) with { Source = 0 }), 1);
    }
}
