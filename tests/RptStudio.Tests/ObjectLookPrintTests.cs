using System.Text;
using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;
using static RptStudio.Tests.ObjectLookReport;

namespace RptStudio.Tests;

// Text rotation, vertical alignment, field indents and picture borders in the printed PDF. No print of
// them by Crystal Reports is on file (unmeasured); the tests follow SAP's user guide.
public sealed partial class ObjectLookPrintTests
{
    private static readonly PropertyEdit[] Box = [new("TopLine", "1"), new("BottomLine", "1"), new("LeftLine", "1"), new("RightLine", "1")];
    private static string Twips(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static readonly string[][] Values = [["North", "ANorth", "AOslo"], ["South", "ASouth", "AVoss"]];
    private const double Margin = 18, Baseline = 8.95;

    // A line of text by its baseline, in points from the top left corner of its page.
    private sealed record Line(int Page, string Text, int Degrees, double X, double Y, double EndX, double EndY);
    // A stroke or a filled area.
    private sealed record Ink(int Page, double Left, double Top, double Right, double Bottom, string? Stroke, string? Fill);

    private static Line[] Lines(byte[] pdf)
    {
        using var file = PdfDocument.Open(pdf);
        var lines = new List<Line>();
        foreach (var page in file.GetPages())
        {
            Letter? last = null;
            foreach (var letter in page.Letters)
            {
                int degrees = letter.TextOrientation switch { TextOrientation.Rotate270 => 90, TextOrientation.Rotate90 => 270, _ => 0 };
                double y = page.Height - letter.StartBaseLine.Y, endY = page.Height - letter.EndBaseLine.Y;
                if (last != null && last.TextOrientation == letter.TextOrientation &&
                    Math.Abs(last.EndBaseLine.X - letter.StartBaseLine.X) + Math.Abs(last.EndBaseLine.Y - letter.StartBaseLine.Y) < 1)
                    lines[^1] = lines[^1] with { Text = lines[^1].Text + letter.Value, EndX = letter.EndBaseLine.X, EndY = endY };
                else lines.Add(new(page.Number, letter.Value, degrees, letter.StartBaseLine.X, y, letter.EndBaseLine.X, endY));
                last = letter;
            }
        }
        return lines.Select(l => l with { Text = l.Text.Trim('\u00a0', ' ') }).Where(l => l.Text.Length > 0).ToArray();
    }

    private static Ink[] Inks(byte[] pdf)
    {
        static string? Name((double R, double G, double B)? color) => color is var (r, g, b) ? $"{(int)Math.Round(r * 255):X2}{(int)Math.Round(g * 255):X2}{(int)Math.Round(b * 255):X2}" : null;
        using var file = PdfDocument.Open(pdf);
        return file.GetPages().SelectMany(page => page.Paths.Where(p => (p.IsStroked || p.IsFilled) && p.GetBoundingRectangle() != null).Select(p =>
        {
            var box = p.GetBoundingRectangle()!.Value;
            return new Ink(page.Number, box.Left, page.Height - box.Top, box.Right, page.Height - box.Bottom,
                p.IsStroked ? Name(p.StrokeColor?.ToRGBValues()) : null, p.IsFilled ? Name(p.FillColor?.ToRGBValues()) : null);
        })).ToArray();
    }

    // What a reader sees of a print: each line of text, stroke, fill and picture in its place.
    private static string Drawn(byte[] pdf)
    {
        var text = new StringBuilder();
        foreach (var l in Lines(pdf)) text.Append(FormattableString.Invariant($"{l.Page} {l.Text} {l.Degrees} {l.X:0.0} {l.Y:0.0} {l.EndX:0.0} {l.EndY:0.0}")).Append('\n');
        foreach (var i in Inks(pdf)) text.Append(FormattableString.Invariant($"{i.Page} {i.Left:0.0} {i.Top:0.0} {i.Right:0.0} {i.Bottom:0.0} {i.Stroke} {i.Fill}")).Append('\n');
        using var file = PdfDocument.Open(pdf);
        foreach (var page in file.GetPages())
            foreach (var i in page.GetImages()) text.Append(FormattableString.Invariant($"{page.Number} {i.BoundingBox.Left:0.0} {i.BoundingBox.Bottom:0.0} {i.BoundingBox.Width:0.0} {i.BoundingBox.Height:0.0}")).Append('\n');
        return text.ToString();
    }

    // The record's own field, at the top of its section, tells where the section starts.
    private static (int Page, double Top) Record(Line[] lines, string value)
    {
        var name = Assert.Single(lines, l => l.Text == value && l.Degrees == 0 && Math.Abs(l.X - Margin - 94.5) < 0.1);
        return (name.Page, name.Y - Baseline);
    }

    private static (double Left, double Top, double Right, double Bottom) Place(double top, (int X, int Y, int Width, int Height) box) =>
        (Margin + box.X / 20d, top + box.Y / 20d, Margin + (box.X + box.Width) / 20d, top + (box.Y + box.Height) / 20d);

    private static Line In(Line[] lines, int page, (double Left, double Top, double Right, double Bottom) box, string text) =>
        Assert.Single(lines, l => l.Page == page && l.Text == text && l.X >= box.Left - 0.1 && l.X <= box.Right + 0.1 && l.Y >= box.Top - 0.1 && l.Y <= box.Bottom + 0.1);

    // The example has all four properties in both reports, with fixed values and with formulas. Its first
    // record prints on page 1 and its second on page 2, each with a line from each subreport.
    [Fact]
    public async Task TheExampleReportPrintsEveryPropertyOnBothPages()
    {
        byte[] stored = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "ObjectLooks.rpt"));
        var pdf = (await PrintedReport.RenderAsync(stored, Data)).Pdf;
        Assert.Equal(Drawn(await Example().PrintAsync()), Drawn(pdf));
        var lines = Lines(pdf);
        var inks = Inks(pdf);
        for (int page = 1; page <= 2; page++)
            foreach (string value in Values[page - 1])
            {
                double top = Record(lines, value).Top;
                // Text that reads upwards starts at the bottom, above its left indent.
                var turned = In(lines, page, Place(top, (3300, 240, 300, 1200)), value);
                Assert.Equal(90, turned.Degrees);
                Assert.InRange(top + 72 - turned.Y, 5.9, 6.1);
                // At the bottom of its object, its only line starts at both indents.
                var box = Place(top, FieldBox);
                var field = In(lines, page, box, value);
                Assert.InRange(field.X - box.Left, 8.9, 9.1);
                Assert.InRange(box.Bottom - field.Y, 1.5, 3.5);
                // Text that reads downwards has its top at the right.
                box = Place(top, TextBox);
                var text = In(lines, page, box, "Heading");
                Assert.Equal(270, text.Degrees);
                double fromTop = (box.Right - text.X - Baseline) / (TextBox.Width / 20d - 11.5);
                Assert.InRange(fromTop - (value == "North" ? 0.5 : 1), -0.05, 0.05);
                var frame = Around(inks, page, top);
                Assert.Equal(4, frame.Count(i => i.Stroke == (value == "North" ? "FF0000" : "0000FF")));
                Assert.Single(frame, i => i.Fill == "FFFF00");
                Assert.Equal(2, frame.Count(i => i.Fill == "000000"));
            }
    }

    [Theory]
    [InlineData("90")]
    [InlineData("270")]
    public async Task ATurnedObjectReadsAlongItsHeight(string rotation)
    {
        int degrees = int.Parse(rotation);
        var plain = Lines(await Create().PrintAsync());
        Assert.DoesNotContain(plain, l => l.Degrees != 0);
        var lines = Lines(await Create().Set("LookField", new PropertyEdit("Rotation", rotation)).Set("LookText", new PropertyEdit("Rotation", rotation)).PrintAsync());
        for (int page = 1; page <= 2; page++)
            foreach (string value in Values[page - 1])
            {
                var (printed, top) = Record(lines, value);
                Assert.Equal(page, printed);
                foreach (var (box, text) in new[] { (Place(top, FieldBox), value), (Place(top, TextBox), "Heading") })
                {
                    var line = In(lines, page, box, text);
                    Assert.Equal(degrees, line.Degrees);
                    // The first line runs along the side that the top of the text turns to. It starts at the foot for 90 degrees.
                    double side = degrees == 90 ? line.X - box.Left : box.Right - line.X;
                    double start = degrees == 90 ? box.Bottom - line.Y : line.Y - box.Top;
                    Assert.InRange(side, Baseline - 0.2, Baseline + 0.2);
                    Assert.InRange(start, -0.1, 0.1);
                    Assert.Equal(degrees == 90, line.EndY < line.Y);
                }
            }
    }

    [Fact]
    public async Task ATurnedFieldStaysOnOneLineInsideItsObject()
    {
        const string name = "A name that is far longer than the object is tall and that must stop at its edge";
        var data = Rows((name, "Oslo"));
        var report = Create().Set("LookField", [new("Rotation", "90"), new("CanGrow", "true"), ..Box]);
        var pdf = await report.PrintAsync(data);
        // Can Grow stays as it is stored, but a turned field does not grow: the record is as tall as before.
        Assert.Equal(1, Inks(pdf).Max(i => i.Page));
        var box = Place(Lines(pdf).Single(l => l.Text == "1" && l.Y < 200 && l.X < 90).Y - Baseline, FieldBox);
        using var file = PdfDocument.Open(pdf, new ParsingOptions { ClipPaths = true });
        var turned = Assert.Single(Lines(pdf), l => l.Page == 1 && l.Degrees == 90 && l.Y > box.Top && l.Y <= box.Bottom + 0.1);
        Assert.StartsWith("A name that", turned.Text);
        // The renderer writes the whole line and clips it at the object's length, as it does upright.
        using var image = SkiaSharp.SKBitmap.Decode(PrintedReport.ReadPage(pdf, 1).Image);
        double scale = image.Height / 792d;
        bool Dark(double left, double top, double right, double bottom)
        {
            for (int y = (int)(top * scale); y < bottom * scale; y++)
                for (int x = (int)(left * scale); x < right * scale; x++)
                    if (image.GetPixel(x, y).Red < 128) return true;
            return false;
        }
        Assert.True(Dark(box.Left + 1, box.Top + 1, box.Left + 11, box.Top + 10));
        Assert.False(Dark(box.Left + 1, box.Top - 9, box.Left + 11, box.Top - 3));
    }

    [Fact]
    public async Task ATurnedTextWrapsAtItsHeight()
    {
        var lines = Lines(await Create("Words that wrap inside it").Set("LookText", new PropertyEdit("Rotation", "90")).PrintAsync());
        var (page, top) = Record(lines, "North");
        var box = Place(top, TextBox);
        var turned = lines.Where(l => l.Page == page && l.Degrees == 90 && l.Y > box.Top && l.Y <= box.Bottom + 0.1).ToArray();
        Assert.Equal("Words that wrap inside it", string.Join(' ', turned.Select(l => l.Text)));
        Assert.True(turned.Length >= 2);
        // The next line is to the right of the one before it. No line is longer than the object is tall.
        Assert.Equal(turned.OrderBy(l => l.X), turned);
        Assert.All(turned, l => Assert.InRange(l.EndY, box.Top, box.Bottom));
        Assert.All(turned, l => Assert.InRange(l.X, box.Left, box.Right));
    }

    [Theory]
    [InlineData("1", 0.0)]
    [InlineData("2", 0.5)]
    [InlineData("3", 1.0)]
    public async Task ATurnedTextIsAlignedAlongItsHeight(string alignment, double part)
    {
        var lines = Lines(await Create().Set("LookText", new("Rotation", "90"), new("ParagraphAlignment", alignment)).PrintAsync());
        var (page, top) = Record(lines, "South");
        var box = Place(top, TextBox);
        var line = In(lines, page, box, "Heading");
        double room = box.Bottom - box.Top - (line.Y - line.EndY);
        Assert.InRange(box.Bottom - line.Y - part * room, -0.2, 0.2);
    }

    [Fact]
    public async Task ATurnedFixedCurrencySymbolKeepsItsDistanceFromTheAmount()
    {
        var report = Create();
        foreach (string scope in new[] { report.Child, "" })
        {
            report.Add(scope, "Field", "Upright", (7300, 240, 1200, 300), binding: Number);
            report.Add(scope, "Field", "Turned", (6950, 240, 300, 1200), binding: Number);
            foreach (string name in new[] { "Upright", "Turned" })
                report.SetIn(scope, name, new("SystemDefaults", "false"), new("CurrencySymbolType", "1"), new("CurrencySymbol", "$"), new("Alignment", "3"));
        }
        report.SetIn("", "Turned", new PropertyEdit("Rotation", "90"));
        var lines = Lines(await report.PrintAsync());
        var (page, _) = Record(lines, "North");
        var upright = lines.First(l => l.Page == page && l.Degrees == 0 && l.Text.StartsWith('$'));
        var turned = lines.First(l => l.Page == page && l.Degrees == 90 && l.Text.StartsWith('$'));
        Assert.Contains("  ", upright.Text);
        Assert.Equal(upright.Text, turned.Text);
        Assert.InRange(turned.Y - turned.EndY - (upright.EndX - upright.X), -0.1, 0.1);
    }

    [Theory]
    [InlineData("6", 0.0)]
    [InlineData("7", 0.5)]
    [InlineData("8", 1.0)]
    public async Task VerticalAlignmentMovesTheTextInItsObject(string value, double part)
    {
        var lines = Lines(await Create().Set("LookField", new PropertyEdit("VerticalAlignment", value)).Set("LookText", new PropertyEdit("VerticalAlignment", value)).PrintAsync());
        for (int page = 1; page <= 2; page++)
            foreach (string text in Values[page - 1])
            {
                var (_, top) = Record(lines, text);
                foreach (var (box, printed) in new[] { (Place(top, FieldBox), text), (Place(top, TextBox), "Heading") })
                {
                    // One line of Arial 10 is 11.5 points in an object of 60.
                    double down = In(lines, page, box, printed).Y - box.Top - Baseline;
                    Assert.InRange(down - part * (FieldBox.Height / 20d - 11.5), -0.6, 0.6);
                }
            }
    }

    // The same formula on the record's name in both reports. North is the first record, and the lines
    // of the subreports have other names, so they take the other result.
    private static PropertyEdit Rule(string key, string yes, string no, bool atPrint = false) => new(key,
        Formula: (atPrint ? "WhilePrintingRecords; NumberVar seen; seen := 1; " : "") + $"If {{{Name}}} = \"North\" Then {yes} Else {no}", Syntax: "Crystal");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AVerticalAlignmentFormulaGivesEachRecordItsOwnResult(bool atPrint)
    {
        var report = Create().Set("LookField", new PropertyEdit("VerticalAlignment", "7"));
        report.SetIn("", "LookField", Rule("VerticalAlignment", "crBottomAligned", "DefaultAttribute", atPrint));
        report.SetIn("", "LookText", Rule("VerticalAlignment", "crCenteredVertically", "crBottomAligned", atPrint));
        var lines = Lines(await report.PrintAsync());
        double Down(string record, (int X, int Y, int Width, int Height) box, string text)
        {
            var (page, top) = Record(lines, record);
            return (In(lines, page, Place(top, box), text).Y - Place(top, box).Top - Baseline) / (box.Height / 20d - 11.5);
        }
        Assert.InRange(Down("North", FieldBox, "North"), 0.98, 1.02);
        Assert.InRange(Down("South", FieldBox, "South"), 0.48, 0.52);
        Assert.InRange(Down("ASouth", FieldBox, "ASouth"), 0.48, 0.52);
        Assert.InRange(Down("North", TextBox, "Heading"), 0.48, 0.52);
        Assert.InRange(Down("South", TextBox, "Heading"), 0.98, 1.02);
    }

    [Fact]
    public async Task AFieldIsIndentedFromItsOwnEdges()
    {
        var report = Create().Set("LookField", new("LeftIndent", "200"), new("FirstIndent", "60"));
        var lines = Lines(await report.PrintAsync());
        for (int page = 1; page <= 2; page++)
            foreach (string value in Values[page - 1])
            {
                var box = Place(Record(lines, value).Top, FieldBox);
                // A field on one line has only a first line.
                Assert.InRange(In(lines, page, box, value).X - box.Left, 12.9, 13.1);
            }

        // Aligned to the right, the text ends at the right indent.
        lines = Lines(await Create().Set("LookField", new("Alignment", "3"), new("RightIndent", "100")).PrintAsync());
        var right = Place(Record(lines, "North").Top, FieldBox);
        Assert.InRange(right.Right - In(lines, 1, right, "North").EndX, 4.8, 5.2);
    }

    [Theory]
    [InlineData(100, 200, 15, 5)]
    [InlineData(300, -300, 0, 15)]
    [InlineData(0, 160, 8, 0)]
    public async Task EachParagraphOfAGrowingFieldIndentsItsFirstLine(int left, int first, double firstAt, double restAt)
    {
        var report = Create(heading: null);
        report.Set("LookField", new("LeftIndent", Twips(left)), new("FirstIndent", Twips(first)), new("RightIndent", "0"), new("CanGrow", "true"), new("Width", "1200"));
        var data = Rows(("One two three four\r\nfive & <six> seven eight", "Oslo"));
        var lines = Lines(await report.PrintAsync(data));
        var top = lines.Single(l => l.Text == "1" && l.Y < 200 && l.X < 90).Y - Baseline;
        var box = Place(top, FieldBox);
        var printed = lines.Where(l => l.X >= box.Left - 0.1 && l.X < box.Left + 60 && l.Y > box.Top && l.Y < box.Bottom + 60 && l.Page == 1).ToArray();
        // Take the words of each line that share a baseline.
        var rows = printed.GroupBy(l => Math.Round(l.Y, 1)).OrderBy(g => g.Key).Select(g => (Text: string.Join(' ', g.OrderBy(l => l.X).Select(l => l.Text)), X: g.Min(l => l.X) - box.Left)).ToArray();
        Assert.Equal("One two three four five & <six> seven eight", string.Join(' ', rows.Select(r => r.Text)));
        for (int i = 0; i < rows.Length; i++)
        {
            bool opens = i == 0 || rows[i].Text.StartsWith("five", StringComparison.Ordinal);
            Assert.InRange(rows[i].X - (opens ? firstAt : restAt), -0.1, 0.1);
        }
    }

    private static readonly double[] FramedPicture = [Margin + PictureBox.X / 20d - 1.5, PictureBox.Y / 20d - 1.5,
        Margin + (PictureBox.X + PictureBox.Width) / 20d + 1.5, (PictureBox.Y + PictureBox.Height) / 20d + 1.5];

    private static Ink[] Around(Ink[] inks, int page, double top) => inks.Where(i => i.Page == page && i.Left >= FramedPicture[0] - 0.6 &&
        i.Right <= FramedPicture[2] + 4 && i.Top >= top + FramedPicture[1] - 0.6 && i.Bottom <= top + FramedPicture[3] + 4).ToArray();

    [Fact]
    public async Task APictureHasItsBordersFillAndShadow()
    {
        var plain = await Create().PrintAsync();
        var pdf = await Create().Set("LookPicture", [..Box, new("BorderColor", "#0000FF"), new("BackColor", "#FFFF00"), new("DropShadow", "true")]).PrintAsync();
        var lines = Lines(pdf);
        for (int page = 1; page <= 2; page++)
            foreach (string value in Values[page - 1])
            {
                double top = Record(lines, value).Top;
                Assert.Empty(Around(Inks(plain), page, top));
                var frame = Around(Inks(pdf), page, top);
                // Four blue lines, 1.5 points outside the picture, as a frame around text stands.
                var strokes = frame.Where(i => i.Stroke == "0000FF").ToArray();
                Assert.Equal(4, strokes.Length);
                Assert.InRange(strokes.Min(i => i.Left) - FramedPicture[0], -0.6, 0.6);
                Assert.InRange(strokes.Max(i => i.Right) - FramedPicture[2], -0.6, 0.6);
                Assert.InRange(strokes.Min(i => i.Top) - top - FramedPicture[1], -0.6, 0.6);
                Assert.InRange(strokes.Max(i => i.Bottom) - top - FramedPicture[3], -0.6, 0.6);
                Assert.Single(frame, i => i.Fill == "FFFF00");
                Assert.Equal(2, frame.Count(i => i.Fill == "000000"));
            }
        // The picture itself has not moved.
        using var before = PdfDocument.Open(plain);
        using var after = PdfDocument.Open(pdf);
        Assert.Equal(before.GetPages().SelectMany(p => p.GetImages()).Select(i => i.BoundingBox.ToString()), after.GetPages().SelectMany(p => p.GetImages()).Select(i => i.BoundingBox.ToString()));
    }

    [Fact]
    public async Task OnePictureEdgeIsALineOfThePicturesLength()
    {
        var pdf = await Create().Set("LookPicture", new PropertyEdit("BottomLine", "1")).PrintAsync();
        double top = Record(Lines(pdf), "North").Top;
        var line = Assert.Single(Around(Inks(pdf), 1, top));
        Assert.Equal("000000", line.Stroke);
        Assert.InRange(line.Right - line.Left - PictureBox.Width / 20d, -0.1, 1.1);
        Assert.InRange((line.Top + line.Bottom) / 2 - top - FramedPicture[3], -0.1, 0.1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PictureBorderFormulasGiveEachRecordItsOwnResult(bool atPrint)
    {
        var report = Create().Set("LookPicture", new PropertyEdit("BorderColor", "#0000FF"));
        report.Set("LookPicture", Rule("TopLine", "crSingleLine", "crNoLine", atPrint), Rule("BottomLine", "crNoLine", "crSingleLine", atPrint),
            Rule("BorderColor", "crRed", "DefaultAttribute", atPrint), Rule("BackColor", "crYellow", "crNoColor", atPrint), Rule("DropShadow", "False", "True", atPrint));
        var pdf = await report.PrintAsync();
        var lines = Lines(pdf);
        var inks = Inks(pdf);
        double north = Record(lines, "North").Top, south = Record(lines, "South").Top;
        var first = Around(inks, 1, north);
        Assert.InRange(Assert.Single(first, i => i.Stroke == "FF0000").Bottom - north - FramedPicture[1], -0.6, 0.6);
        Assert.Single(first, i => i.Fill == "FFFF00");
        Assert.DoesNotContain(first, i => i.Fill == "000000");
        foreach (var (page, top) in new[] { (2, south), (1, Record(lines, "ANorth").Top), (2, Record(lines, "AVoss").Top) })
        {
            var other = Around(inks, page, top);
            Assert.InRange(Assert.Single(other, i => i.Stroke == "0000FF").Top - top - FramedPicture[3], -0.6, 0.6);
            Assert.DoesNotContain(other, i => i.Fill == "FFFF00");
            Assert.Equal(2, other.Count(i => i.Fill == "000000"));
        }
    }

    // Each placement of the subreport has format columns of its own, also when one formula is all there is.
    [Theory]
    [InlineData("BackColor", "crYellow", "crRed", "FFFF00", "FF0000")]
    [InlineData("DropShadow", "True", "False", "000000", null)]
    public async Task OnePictureFormulaPrintsInASubreportThatIsPlacedTwice(string key, string yes, string no, string first, string? second)
    {
        var pdf = await Create().Set("LookPicture", Rule(key, yes, no)).PrintAsync();
        var lines = Lines(pdf);
        var inks = Inks(pdf);
        for (int page = 1; page <= 2; page++)
            foreach (string value in Values[page - 1])
                Assert.Equal(value == "North" ? first : second, Around(inks, page, Record(lines, value).Top).Select(i => i.Fill).Distinct().SingleOrDefault());
    }

    [Fact]
    public async Task APictureLinkFormulaPrintsInASubreportThatIsPlacedTwice()
    {
        var report = Create().Set("LookPicture", new("HyperlinkType", "1"), new("Hyperlink", Formula: $"\"https://example.com/\" & {{{Name}}}", Syntax: "Crystal"));
        using var pdf = PdfDocument.Open(await report.PrintAsync());
        Assert.Equal(6, pdf.GetPages().Sum(p => p.GetHyperlinks().Count));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFormulaMovesAPictureWithItsFrame(bool atPrint)
    {
        var report = Create().Set("LookPicture", [..Box, new("DropShadow", "true")]);
        var plain = Drawn(await report.PrintAsync());
        report.Set("LookPicture", Rule("DeltaX", "200", "0", atPrint), Rule("DeltaWidth", "300", "0", atPrint));
        var pdf = await report.PrintAsync();
        using var file = PdfDocument.Open(pdf);
        var images = file.GetPages().Select(p => p.GetImages().MaxBy(i => i.BoundingBox.Top)!.BoundingBox).ToArray();
        Assert.InRange(images[0].Left - images[1].Left, 9.9, 10.1);
        Assert.InRange(images[0].Width - images[1].Width, 14.9, 15.1);
        var inks = Inks(pdf).Where(i => i.Page == 1 && i.Bottom < 180).ToArray();
        Assert.InRange(inks.Max(i => i.Right) - images[0].Right, 1.5 + 3, 1.5 + 3.3);
        Assert.InRange(images[0].Left - inks.Min(i => i.Left), 1, 2.1);
        // The records that the formula leaves alone print as they did.
        string[] second = Drawn(pdf).Split('\n').Where(l => l.StartsWith("2 ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(plain.Split('\n').Where(l => l.StartsWith("2 ", StringComparison.Ordinal)), second);
    }

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static LayoutObject Placed(byte[] report, string name) => ReportDocument.Open(report).Layout.Sections.SelectMany(x => x.Objects).Single(o => o.Name == name);
    private static byte[] Format(byte[] report, string name, params PropertyEdit[] edits) =>
        ReportDocument.Open(report).SetObjectFormat(new(new("", Placed(report, name).FormatIndex!.Value), edits));

    [Fact]
    public async Task ADatabasePictureHasItsOwnFrameOnEachRow()
    {
        var data = JsonSerializer.Deserialize<JsonElement>(Fixture("LinkedProducts.json"));
        byte[] report = Fixture("ProductCatalog.rpt");
        var plain = (await PrintedReport.RenderAsync(report, data)).Pdf;
        var pdf = (await PrintedReport.RenderAsync(Format(report, "image1", [..Box, new("BorderColor", "#0000FF")]), data)).Pdf;
        using var file = PdfDocument.Open(pdf);
        int pictures = 0;
        foreach (var page in file.GetPages())
        {
            var inks = Inks(pdf).Where(i => i.Page == page.Number && i.Stroke == "0000FF").ToArray();
            // The logo at the top of the page is a picture of its own.
            var products = page.GetImages().Select(i => i.BoundingBox).Where(b => b.Height < 20).ToArray();
            foreach (var box in products)
            {
                double top = page.Height - box.Top, bottom = page.Height - box.Bottom;
                // The frame of the next row overlaps this one, so look for each line in its own place.
                double left = box.Left - 1.5, right = box.Left + Placed(report, "image1").Bounds.Width / 20d + 1.5;
                foreach (double y in new[] { top - 1.5, bottom + 1.5 })
                    Assert.Single(inks, i => Math.Abs((i.Top + i.Bottom) / 2 - y) < 0.1 && Math.Abs(i.Left - left) < 0.6 && Math.Abs(i.Right - right) < 0.6);
                foreach (double x in new[] { left, right })
                    Assert.Single(inks, i => Math.Abs((i.Left + i.Right) / 2 - x) < 0.1 && Math.Abs(i.Top - top + 1.5) < 0.6 && Math.Abs(i.Bottom - bottom - 1.5) < 0.6);
                pictures++;
            }
            Assert.Equal(4 * products.Length, inks.Length);
        }
        Assert.True(pictures >= 2);
        Assert.Equal(Lines(plain), Lines(pdf));
    }

    [Theory]
    [InlineData("Logo")]
    [InlineData("EmbeddedSheet")]
    public async Task ABitmapAndAnOleObjectHaveFrames(string name)
    {
        var data = JsonSerializer.Deserialize<JsonElement>(Fixture("PrintPreview.json"));
        byte[] report = Fixture("ComponentGallery.rpt");
        var bounds = Placed(report, name).Bounds;
        var pdf = (await PrintedReport.RenderAsync(Format(report, name, [..Box, new("BorderColor", "#0000FF"), new("DropShadow", "true")]), data)).Pdf;
        var lines = Inks(pdf).Where(i => i.Stroke == "0000FF").GroupBy(i => i.Page).First().ToArray();
        Assert.Equal(4, lines.Length);
        Assert.InRange(lines.Max(i => i.Right) - lines.Min(i => i.Left) - bounds.Width / 20d, 2.9, 4.1);
        Assert.InRange(lines.Max(i => i.Bottom) - lines.Min(i => i.Top) - bounds.Height / 20d, 2.9, 4.1);
    }

    [Fact]
    public async Task LinesUnderAndThroughATurnedCaptionTurnWithIt()
    {
        var report = Create().Set("LookText", new("Rotation", "90"), new("Underline", "true"), new("Strikeout", "true"));
        var pdf = await report.PrintAsync();
        var lines = Lines(pdf);
        var (page, top) = Record(lines, "North");
        var text = In(lines, page, Place(top, TextBox), "Heading");
        var drawn = Inks(pdf).Where(i => i.Page == page && i.Left > text.X - 12 && i.Right < text.X + 6 && i.Top > text.EndY - 3 && i.Bottom < text.Y + 3).ToArray();
        Assert.Equal(2, drawn.Length);
        Assert.All(drawn, i => Assert.InRange(i.Bottom - i.Top - (text.Y - text.EndY), -1.5, 1.5));
        // One runs to the right of the baseline and one through the letters, which stand to its left.
        Assert.Single(drawn, i => i.Left > text.X);
        Assert.Single(drawn, i => i.Right < text.X);
    }

    [Fact]
    public async Task ALineLimitCountsTheLinesOfAnIndentedField()
    {
        var report = Create(heading: null);
        PropertyEdit[] grow = [new("CanGrow", "true"), new("MaxLines", "2"), new("Height", "240")];
        var data = Rows(("one two three four five six seven eight nine ten", "Oslo"));
        string[] Printed(byte[] pdf) => Lines(pdf).Where(l => l.Page == 1 && l.Y is > 90 and < 140 && l.X >= Margin + FieldBox.X / 20d - 0.1 && l.X < Margin + PictureBox.X / 20d)
            .GroupBy(l => Math.Round(l.Y, 1)).OrderBy(g => g.Key).Select(g => string.Join(' ', g.OrderBy(l => l.X).Select(l => l.Text))).ToArray();
        report.Set("LookField", grow);
        var level = Printed(await report.PrintAsync(data));
        report.Set("LookField", new PropertyEdit("FirstIndent", "300"));
        var indented = Printed(await report.PrintAsync(data));
        Assert.Equal((2, 2), (level.Length, indented.Length));
        Assert.True(indented[0].Length < level[0].Length);
        Assert.StartsWith(indented[0], level[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARecordThatCanSplitKeepsTheLeftIndentOfItsField()
    {
        var report = Create(heading: null).Set("LookField", new("CanGrow", "true"), new("LeftIndent", "100"), new("FirstIndent", "100"), new("Width", "1200"));
        report.SetIn("", "LookField", Rule("CanGrow", "True", "False"));
        var lines = Lines(await report.PrintAsync());
        var box = Place(Record(lines, "North").Top, FieldBox);
        Assert.InRange(In(lines, 1, box, "North").X - box.Left, 4.9, 5.1);
    }

    [Fact]
    public async Task AFieldInARowOfFieldsIsPlacedInItsOwnObject()
    {
        // This record has fields of its own only, so it prints as a table row. Its fields are as tall as each other.
        byte[] report = Fixture("LinkedSubreport.rpt");
        var name = ReportDocument.Open(report).Layout.Sections.Single(s => s.Name == "Details").Objects.First(o => o.Binding == Name);
        var data = Data;
        var plain = Lines((await PrintedReport.RenderAsync(report, data)).Pdf);
        report = ReportDocument.Open(report).SaveDesign(new DesignChanges { Bounds = { [name.Id] = name.Bounds with { Height = 700 } } });
        var tall = Lines((await PrintedReport.RenderAsync(report, data)).Pdf);
        double before = tall.First(l => l.Text == "North").Y;
        Assert.InRange(before - plain.First(l => l.Text == "North").Y, -0.1, 0.1);
        var bottom = Lines((await PrintedReport.RenderAsync(Format(report, name.Name, new PropertyEdit("VerticalAlignment", "8")), data)).Pdf);
        Assert.InRange(bottom.First(l => l.Text == "North").Y - before - (35 - 11.5), -0.6, 0.6);
        var turned = Lines((await PrintedReport.RenderAsync(Format(report, name.Name, new PropertyEdit("Rotation", "270")), data)).Pdf).Single(l => l.Text == "North");
        Assert.Equal(270, turned.Degrees);
        Assert.InRange(turned.Y - (before - Baseline), -0.2, 0.2);
        Assert.InRange(Margin + (name.Bounds.Left + name.Bounds.Width) / 20d - turned.X, Baseline - 0.2, Baseline + 0.2);
    }

    [Fact]
    public async Task AFieldHeadingIsPlacedAndTurned()
    {
        byte[] report = Fixture("ProductCatalog.rpt");
        var data = JsonSerializer.Deserialize<JsonElement>(Fixture("LinkedProducts.json"));
        var heading = ReportDocument.Open(report).Layout.Sections.SelectMany(s => s.Objects).First(o => o.Kind == "Field heading");
        report = ReportDocument.Open(report).SaveDesign(new DesignChanges { Bounds = { [heading.Id] = heading.Bounds with { Height = 700 } } });
        async Task<Line> Print(params PropertyEdit[] edits) => Lines((await PrintedReport.RenderAsync(edits.Length == 0 ? report : Format(report, heading.Name, edits), data)).Pdf)
            .First(l => l.Text == heading.Text);
        var plain = await Print();
        Assert.True((await Print(new PropertyEdit("VerticalAlignment", "8"))).Y > plain.Y + 5);
        Assert.True((await Print(new PropertyEdit("VerticalAlignment", Formula: "crBottomAligned", Syntax: "Crystal"))).Y > plain.Y + 5);
        Assert.Equal(90, (await Print(new PropertyEdit("Rotation", "90"))).Degrees);
    }

    [Fact]
    public async Task AFormulaWithoutRecordsStillPlacesAHeading()
    {
        var report = Create();
        report.Add("", "Text", "Top", (6000, 0, 900, 700), "Above", section: "Page header");
        report.SetIn("", "Top", new PropertyEdit("VerticalAlignment", Formula: "crBottomAligned", Syntax: "Crystal"));
        double Y(byte[] pdf) => Lines(pdf).First(l => l.Text == "Above").Y;
        double printed = Y(await report.PrintAsync()), empty = Y((await PrintedReport.RenderAsync(report.Bytes, Rows())).Pdf);
        Assert.InRange(empty - printed, -0.1, 0.1);
        report.SetIn("", "Top", new PropertyEdit("VerticalAlignment", "6", Formula: ""));
        Assert.InRange(printed - Y(await report.PrintAsync()) - (35 - 11.5), -0.6, 0.6);
    }

    [Fact]
    public async Task ASubreportHasItsBackgroundColorBehindItsLines()
    {
        var data = JsonSerializer.Deserialize<JsonElement>(Fixture("InvoiceHandoff.json"));
        byte[] report = Fixture("CustomerStatement.rpt");
        var plain = (await PrintedReport.RenderAsync(report, data)).Pdf;
        var pdf = (await PrintedReport.RenderAsync(Format(report, "Subreport1", new PropertyEdit("BackColor", "#C0FFC0")), data)).Pdf;
        Assert.Equal(Lines(plain), Lines(pdf));
        var fills = Inks(pdf).Where(i => i.Fill == "C0FFC0").ToArray();
        Assert.NotEmpty(fills);
        foreach (var fill in fills)
        {
            Assert.InRange(fill.Right - fill.Left - Placed(report, "Subreport1").Bounds.Width / 20d, -0.6, 0.6);
            var name = Lines(pdf).First(l => l.Page == fill.Page && l.Y > fill.Top + 8 && l.Y < fill.Bottom && l.X > fill.Left);
            // The text prints on top of the color.
            using var image = SkiaSharp.SKBitmap.Decode(PrintedReport.ReadPage(pdf, fill.Page).Image);
            using var file = PdfDocument.Open(pdf);
            double scale = image.Height / file.GetPage(fill.Page).Height;
            var pixels = Enumerable.Range(0, (int)((name.EndX - name.X) * scale)).SelectMany(x => Enumerable.Range(0, (int)(7 * scale))
                .Select(y => image.GetPixel((int)(name.X * scale) + x, (int)((name.Y - 7) * scale) + y))).ToArray();
            Assert.True(pixels.Distinct().Count() > 1);
        }
    }

    [Fact]
    public async Task AResetBringsTheOldPrintBack()
    {
        var report = Create().Set("LookField", new PropertyEdit("CanGrow", "true"));
        string old = Drawn(await report.PrintAsync());
        report.Set("LookField", new("Rotation", "270"), new("VerticalAlignment", "8"), new("LeftIndent", "100"), new("FirstIndent", "100"), new("RightIndent", "40"));
        report.Set("LookText", new("Rotation", "90"), Rule("VerticalAlignment", "7", "8") with { Value = "7" });
        report.Set("LookPicture", [..Box[1..], new("BackColor", "#FFFF00"), new("DropShadow", "true"), Rule("TopLine", "0", "1") with { Value = "1" }]);
        Assert.NotEqual(old, Drawn(await report.PrintAsync()));
        report.Set("LookField", new("Rotation", "0"), new("VerticalAlignment", "6"), new("LeftIndent", "0"), new("FirstIndent", "0"), new("RightIndent", "0"));
        report.Set("LookText", new("Rotation", "0"), new("VerticalAlignment", "6", Formula: ""));
        report.Set("LookPicture", new("TopLine", "0", Formula: ""), new("BottomLine", "0"), new("LeftLine", "0"), new("RightLine", "0"), new("BackColor", ""), new("DropShadow", "false"));
        Assert.Equal(old, Drawn(await report.PrintAsync()));
    }
}
