using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using Xunit;

namespace RptStudio.Tests;

// A bordered child that runs onto later sheets. The stored print of a split child closes
// the frame on every sheet: one rectangle 1.5 pt outside the content on each page, with the
// sides beyond the printable area clipped. Each test prints the same invented design twice.
// A border in a color other than black keeps the writer's own open strokes along the
// engine's pieces, so it gives the piece geometry the black frame must follow.
public sealed partial class SplitSubreportFrameTests
{
    private const string Unsupported = "#C04000";

    // The stored print has the child in the report header, at the top of the page.
    // Its top and left strokes fall outside the printable area and are not visible.
    [Fact]
    public async Task AHeaderChildIsClosedOnBothSheets()
    {
        var (black, pieces) = await PrintBoth("Report header", 0, 0, 10400, 75);
        using var doc = PdfDocument.Open(black.Pdf);
        Assert.Equal(2, pieces.Count);
        Assert.Equal([(true, false), (false, true)], pieces.Select(p => (p.HasTop, p.HasBottom)));
        AssertFrames(doc, pieces);
        var area = Printable(black.Pdf);
        var (first, second) = (Frame(doc, pieces[0]), Frame(doc, pieces[1]));
        // Sheet one: right and bottom visible, top and left clipped.
        AssertSides(black, doc, pieces[0], first, area, top: false, left: false, right: true, bottom: true);
        // Sheet two: the top stroke stays inside the printable area.
        AssertSides(black, doc, pieces[1], second, area, top: true, left: false, right: true, bottom: true);
    }

    [Theory]
    [InlineData(0, 10400, 75)]
    [InlineData(3000, 4000, 75)]
    [InlineData(0, 10400, 150)]
    public async Task ADetailsChildIsClosedOnEverySheet(int left, int width, int count)
    {
        var (black, pieces) = await PrintBoth("Details", left, 300, width, count);
        using var doc = PdfDocument.Open(black.Pdf);
        Assert.Contains(pieces, p => !p.HasBottom);
        Assert.Contains(pieces, p => !p.HasTop);
        if (count > 100) Assert.Contains(pieces, p => !p.HasTop && !p.HasBottom);
        AssertFrames(doc, pieces);
        var area = Printable(black.Pdf);
        foreach (var piece in pieces)
            AssertSides(black, doc, piece, Frame(doc, piece), area, top: true, left: left > 0, right: true, bottom: true);
    }

    // Two main rows print the child twice. Each copy splits at a different break.
    [Fact]
    public async Task RepeatedChildrenAreClosedOnEverySheet()
    {
        var (black, pieces) = await PrintBoth("Details", 0, 300, 10400, 75, rows: 2);
        using var doc = PdfDocument.Open(black.Pdf);
        Assert.True(pieces.Count(p => !p.HasTop) >= 2);
        AssertFrames(doc, pieces);
    }

    // An empty sibling in the report footer prints after the split child. Without
    // suppression it prints its headings in a complete frame. With suppression it keeps
    // a blank frame without border room, and the writer's own strokes, as before.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEmptySiblingKeepsItsOwnFrame(bool suppress)
    {
        var (black, pieces) = await PrintBoth("Details", 0, 300, 10400, 75, sibling: suppress);
        using var doc = PdfDocument.Open(black.Pdf);
        var sibling = Assert.Single(pieces, p => p.HasTop && p.HasBottom);
        Assert.Equal(2, pieces.Count(p => p != sibling));
        if (suppress) AssertFrames(doc, pieces.Where(p => p != sibling).ToList(), [sibling]);
        else AssertFrames(doc, pieces);
    }

    // Styles without a stored split reference keep the writer's open pieces.
    [Theory]
    [InlineData("0", "#000000", "0")]
    [InlineData("1", "#000000", "0")]
    [InlineData("1", Unsupported, "1")]
    [InlineData("2", "#000000", "2")]
    [InlineData("1", "#000000", "2")]
    public async Task OtherSplitBordersKeepTheWritersOwnStrokes(string style, string color, string bottom)
    {
        var printed = await Print("Details", 0, 300, 10400, 75, style: style, color: color, bottom: bottom);
        using var doc = PdfDocument.Open(printed.Pdf);
        Assert.True(doc.NumberOfPages > 1);
        Assert.All(doc.GetPages(), page => Assert.Empty(Closed(page)));
        var lines = doc.GetPages().SelectMany(p => p.Paths).Where(p => p.IsStroked).ToList();
        if (style == "0") Assert.Empty(lines);
        else Assert.Contains(doc.GetPage(2).Paths, p => p.IsStroked && Math.Abs(p.GetBoundingRectangle()!.Value.Left - 36) < 0.01);
    }

    // The black and the reference print have the same words in the same places,
    // and the child prints every amount of its input once for each copy.
    private static async Task<(PrintedReport Black, List<Piece> Pieces)> PrintBoth(string band, int left, int top, int width,
        int count, int rows = 1, bool? sibling = null)
    {
        var black = await Print(band, left, top, width, count, rows: rows, sibling: sibling);
        var reference = await Print(band, left, top, width, count, color: Unsupported, rows: rows, sibling: sibling);
        using var a = PdfDocument.Open(black.Pdf);
        using var b = PdfDocument.Open(reference.Pdf);
        Assert.Equal(b.NumberOfPages, a.NumberOfPages);
        Assert.Equal(Words(b), Words(a));
        int copies = band == "Details" ? rows : 1;
        var expected = Enumerable.Range(1, count).SelectMany(n => Enumerable.Repeat(n, copies))
            .Concat(Enumerable.Repeat(Main, rows)).Order();
        Assert.Equal(expected, Amounts(a).Order());
        return (black, Pieces(b));
    }

    private const int Main = 999;

    private static async Task<PrintedReport> Print(string band, int left, int top, int width, int count,
        string style = "1", string color = "#000000", string? bottom = null, int rows = 1, bool? sibling = null)
    {
        var basic = Read("BasicSyntax.rpt");
        var main = ReportDocument.Open(basic);
        int Section(string name) => main.Layout.Sections.ToList().FindIndex(s => s.Name == name);
        var file = main.InsertControl(new("", Section(band), "Subreport", "Child",
            new(left, top, width, 300)) { Report = basic, ReportName = "Child.rpt" });
        file = Format(file, "Child", style, color, bottom ?? style, false);
        var children = new Dictionary<string, object> { ["/1"] = Enumerable.Range(1, count).Select(Row) };
        if (sibling is { } suppress)
        {
            file = ReportDocument.Open(file).InsertControl(new("", Section("Report footer"), "Subreport", "Empty",
                new(0, 0, 10400, 300)) { Report = basic, ReportName = "Empty.rpt" });
            file = Format(file, "Empty", "1", color, "1", suppress);
            children["/2"] = Array.Empty<object>();
        }
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = Enumerable.Repeat(Row(Main), rows),
            subreports = children
        });
        var printed = await PrintedReport.RenderAsync(file, data);
        Assert.Empty(printed.Warnings);
        return printed;
    }

    private static byte[] Format(byte[] file, string name, string style, string color, string bottom, bool suppress)
    {
        var document = ReportDocument.Open(file);
        var placement = document.Layout.Sections.SelectMany(s => s.Objects)
            .Single(o => o.Kind == "Subreport" && o.Name == name);
        return document.SetObjectFormat(new(new("", placement.FormatIndex!.Value), [
            new("LeftLine", style), new("RightLine", style), new("TopLine", style),
            new("BottomLine", bottom), new("BorderColor", color),
            new("SuppressBlankSubreport", suppress ? "true" : "false")
        ]));
    }

    private static Dictionary<string, object> Row(int n) => new()
    {
        ["customer.name"] = $"Row{n}", ["customer.account_code"] = $"C{n}",
        ["customer.tier"] = "B", ["customer.credit_limit"] = n
    };

    private static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    // One engine piece of a frame on a page, from the reference print's open strokes.
    // Coordinates are PDF points with y measured down from the top of the page.
    internal sealed record Piece(int Page, double Left, double Top, double Right, double Bottom, bool HasTop, bool HasBottom);

    private static List<Piece> Pieces(PdfDocument doc)
    {
        var pieces = new List<Piece>();
        foreach (var page in doc.GetPages())
        {
            var lines = page.Paths.Where(p => p.IsStroked).Select(p => p.GetBoundingRectangle()!.Value)
                .Select(r => (Left: r.Left, Right: r.Right, Top: page.Height - r.Top, Bottom: page.Height - r.Bottom)).ToList();
            var sides = lines.Where(l => l.Right - l.Left < 0.01 && l.Bottom - l.Top > 1).ToList();
            var edges = lines.Where(l => l.Bottom - l.Top < 0.01 && l.Right - l.Left > 1).ToList();
            foreach (var span in sides.GroupBy(s => (Math.Round(s.Top, 2), Math.Round(s.Bottom, 2))))
            {
                double left = span.Min(s => s.Left), right = span.Max(s => s.Left);
                Assert.Equal(2, span.Count());
                bool Edge(double y) => edges.Any(e => Math.Abs(e.Top - y) < 0.01 &&
                    Math.Abs(e.Left - left) < 0.01 && Math.Abs(e.Right - right) < 0.01);
                pieces.Add(new(page.Number, left, span.Key.Item1, right, span.Key.Item2, Edge(span.Key.Item1), Edge(span.Key.Item2)));
            }
        }
        return pieces;
    }

    // The black frame of a piece. A piece the child continues onto has no content
    // above it on its page; the stroke stays half a point inside its top. The stored
    // print draws the foot 1.5 pt below the last row where the child continues, and
    // half a point above the foot of the 2 pt border room where the child ends.
    private static (double Left, double Top, double Right, double Bottom) Expected(Piece p) =>
        (p.Left - 1.5, p.HasTop ? p.Top - 1.5 : p.Top + 0.5, p.Right + 1.5, p.HasBottom ? p.Bottom - 0.5 : p.Bottom + 1.5);

    private static void AssertFrames(PdfDocument doc, List<Piece> pieces, List<Piece>? open = null)
    {
        foreach (var page in doc.GetPages())
        {
            var mine = pieces.Where(p => p.Page == page.Number).Select(Expected).OrderBy(r => r.Top).ToList();
            var kept = (open ?? []).Where(p => p.Page == page.Number).ToList();
            var drawn = Closed(page).Select(r => (Left: r.Left, Top: page.Height - r.Top, Right: r.Right, Bottom: page.Height - r.Bottom))
                .OrderBy(r => r.Top).ToList();
            Assert.Equal(mine.Count, drawn.Count);
            foreach (var (expected, actual) in mine.Zip(drawn))
            {
                Assert.Equal(expected.Left, actual.Left, 2);
                Assert.Equal(expected.Top, actual.Top, 2);
                Assert.Equal(expected.Right, actual.Right, 2);
                Assert.Equal(expected.Bottom, actual.Bottom, 2);
            }
            // The writer's open strokes remain only on the pieces that keep them.
            var lines = page.Paths.Where(p => p.IsStroked).Select(p => p.GetBoundingRectangle()!.Value)
                .Where(r => r.Width < 0.01 || r.Height < 0.01).ToList();
            Assert.Equal(4 * kept.Count, lines.Count);
            Assert.All(lines, r => Assert.Contains(kept, p =>
                r.Left >= p.Left - 0.01 && r.Right <= p.Right + 0.01 &&
                page.Height - r.Top >= p.Top - 0.01 && page.Height - r.Bottom <= p.Bottom + 0.01));
        }
    }

    private static (double Left, double Top, double Right, double Bottom) Frame(PdfDocument doc, Piece piece)
    {
        var page = doc.GetPage(piece.Page);
        var e = Expected(piece);
        Assert.Contains(Closed(page), r => Math.Abs(r.Left - e.Left) < 0.01 && Math.Abs(page.Height - r.Top - e.Top) < 0.01);
        return e;
    }

    private static PdfRectangle[] Closed(Page page) => page.Paths.Where(p => p.IsStroked && !p.IsFilled)
        .Select(p => p.GetBoundingRectangle()!.Value).Where(p => p.Width > 1 && p.Height > 1).ToArray();

    // The printable area in the same coordinates. The PDF page height is truncated to
    // whole points while the content keeps the paper's own top edge.
    private static (double Left, double Top, double Right, double Bottom) Printable(byte[] pdf)
    {
        using var input = new MemoryStream(Read("BasicSyntax.rpt"));
        var paper = RptParser.Parse(input).Report!.Page;
        using var doc = PdfDocument.Open(pdf);
        double height = doc.GetPage(1).Height, full = paper.HeightTwips / 20.0;
        return (paper.LeftMarginTwips / 20.0, height - (full - paper.TopMarginTwips / 20.0),
            (paper.WidthTwips - paper.RightMarginTwips) / 20.0, height - paper.BottomMarginTwips / 20.0);
    }

    private static void AssertSides(PrintedReport printed, PdfDocument doc, Piece piece,
        (double Left, double Top, double Right, double Bottom) frame, (double Left, double Top, double Right, double Bottom) area,
        bool top, bool left, bool right, bool bottom)
    {
        var page = doc.GetPage(piece.Page);
        using var raster = SKBitmap.Decode(PrintedReport.ReadPage(printed.Pdf, piece.Page).Image);
        double scale = raster.Width / page.Width;
        // The whole 1 pt stroke lies inside. On a continued sheet it can touch the edge.
        bool Inside(double v, double lo, double hi) => v >= lo + 0.49 && v <= hi - 0.49;
        // Each expected visibility also follows from the printable area.
        Assert.Equal(top, Inside(frame.Top, area.Top, area.Bottom));
        Assert.Equal(left, Inside(frame.Left, area.Left, area.Right));
        Assert.Equal(right, Inside(frame.Right, area.Left, area.Right));
        Assert.Equal(bottom, Inside(frame.Bottom, area.Top, area.Bottom));
        Assert.Equal(top, Ink(raster, scale, frame.Top, frame.Left, frame.Right, horizontal: true));
        Assert.Equal(bottom, Ink(raster, scale, frame.Bottom, frame.Left, frame.Right, horizontal: true));
        Assert.Equal(left, Ink(raster, scale, frame.Left, frame.Top, frame.Bottom, horizontal: false));
        Assert.Equal(right, Ink(raster, scale, frame.Right, frame.Top, frame.Bottom, horizontal: false));
    }

    // Visible along the whole side, or not at all. Samples stay clear of the corners.
    private static bool Ink(SKBitmap raster, double scale, double at, double from, double to, bool horizontal)
    {
        var samples = Enumerable.Range(1, 9).Select(i => from + (to - from) * i / 10).Select(along =>
        {
            int c = (int)(at * scale), a = (int)(along * scale);
            return Enumerable.Range(c - 1, 3).Any(v =>
            {
                var pixel = horizontal ? raster.GetPixel(a, v) : raster.GetPixel(v, a);
                return pixel.Red < 128 && pixel.Green < 128 && pixel.Blue < 128;
            });
        }).ToList();
        Assert.True(samples.All(s => s) || samples.All(s => !s), "a partly visible side");
        return samples[0];
    }

    private static List<(int Page, string Text, double Left, double Bottom)> Words(PdfDocument doc) =>
        doc.GetPages().SelectMany(p => p.GetWords().Select(w => (p.Number, w.Text,
            Math.Round(w.BoundingBox.Left, 2), Math.Round(w.BoundingBox.Bottom, 2)))).ToList();

    private static IEnumerable<int> Amounts(PdfDocument doc) => doc.GetPages().SelectMany(p => p.GetWords())
        .Select(w => AmountPattern().Match(w.Text)).Where(m => m.Success)
        .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));

    [GeneratedRegex(@"^(\d+)[.,]00$")]
    private static partial Regex AmountPattern();
}
