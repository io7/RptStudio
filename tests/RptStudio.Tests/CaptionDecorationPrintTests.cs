using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class CaptionDecorationPrintTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PlainCaptionPaintsBothLiteralDecorationsIndependently(bool grow, bool multiline)
    {
        var caption = multiline ? "MarkFirst\nMarkSecond" : "MarkFirst";
        var inserted = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(new("", 0, "Text", "DecorProbe",
            new(90, 60, 4300, grow || !multiline ? 300 : 720), caption));
        var target = new FormatTarget("", 0) { FormatDialog = true };
        foreach (var (underline, strike) in new[] { (false, false), (false, true), (true, false), (true, true) })
        {
            var saved = ReportDocument.Open(inserted).SetObjectFormat(new(target, [new("FontName", "Arial"),
                new("FontStyle", "1"), new("FontSize", "12"), new("FontColor", "#285A71"), new("CanGrow", grow ? "true" : "false"),
                new("Underline", underline ? "true" : "false"), new("Strikeout", strike ? "true" : "false")]));
            using var pdf = await Print(saved);
            var page = Assert.Single(pdf.GetPages());
            var words = page.GetWords().ToList();
            Assert.Equal(caption.Split('\n'), words.Select(word => word.Text));
            var marks = page.Paths.Where(path => path.IsStroked).Select(path => path.GetBoundingRectangle()!.Value).ToArray();
            Assert.Equal(words.Count * ((underline ? 1 : 0) + (strike ? 1 : 0)), marks.Length);
            foreach (var word in words)
            {
                var first = word.Letters[0];
                var end = word.Letters[^1].EndBaseLine.X;
                var row = marks.Where(mark => Math.Abs(mark.Top - first.StartBaseLine.Y) < first.PointSize * .6).ToArray();
                Assert.All(row, mark =>
                {
                    Assert.InRange(Math.Abs(mark.Left - first.StartBaseLine.X), 0, 1);
                    Assert.InRange(Math.Abs(mark.Right - end), 0, 1);
                });
                Assert.Equal(underline, row.Any(mark => mark.Top < first.StartBaseLine.Y));
                Assert.Equal(strike, row.Any(mark => mark.Top > first.StartBaseLine.Y));
            }
        }
    }

    [Theory]
    [InlineData(false, false, 2, 0)]
    [InlineData(true, false, 2, 2)]
    [InlineData(true, true, 0, 0)]
    public async Task RepeatedFixedCaptionOnlyMarksItsVisibleFirstLine(bool strike, bool suppress, int lines, int strokes)
    {
        var source = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.rpt")));
        var section = source.Layout.Sections.Single(section => section.Name == "Details");
        var saved = source.InsertControl(new("", source.Layout.Sections.ToList().IndexOf(section), "Text", "SizeProbe",
            new(1200, 820, 2600, 220), "MarkFirst\nMarkSecond"));
        var doc = ReportDocument.Open(saved);
        var placement = doc.Layout.Sections.SelectMany(s => s.Objects).Single(obj => obj.Name == "SizeProbe");
        saved = doc.SetObjectFormat(new(new("", placement.FormatIndex!.Value) { FormatDialog = true },
            [new("FontName", "Arial"), new("FontSize", "12"), new("FontStyle", "1"), new("FontColor", "#285A71"),
             new("CanGrow", "false"), new("Strikeout", strike ? "true" : "false"), new("Suppress", Formula: suppress ? "True" : "False")]));
        var rows = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json")));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(saved, rows)).Pdf);
        var page = Assert.Single(pdf.GetPages());
        var marks = page.GetWords().Where(w => w.Text.StartsWith("Mark", StringComparison.Ordinal)).ToList();
        Assert.Equal(Enumerable.Repeat("MarkFirst", lines), marks.Select(word => word.Text));
        var paths = page.Paths.Where(path => path.IsStroked && path.StrokeColor != null &&
            Math.Abs(path.StrokeColor.ToRGBValues().r * 255 - 40) < 1).Select(path => path.GetBoundingRectangle()!.Value).ToList();
        Assert.Equal(strokes, paths.Count);
        if (strike) Assert.All(marks, word => Assert.Contains(paths,
            mark => mark.Top > word.Letters[0].StartBaseLine.Y && mark.Top < word.Letters[0].StartBaseLine.Y + 5));
    }

    [Fact]
    public async Task AFirstRunWithStrikeoutDoesNotDecorateTheOtherParagraph()
    {
        var inserted = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(new("", 0, "Text", "Mixed",
            new(90, 60, 4300, 900), "MarkFirst\nMarkSecond"));
        var mixed = NativeReportFixture.ReplaceContents(inserted, "", encoded =>
        {
            var bytes = ContentsCodec.Decode(encoded);
            var font = FontRecord.Read(bytes, TslvReader.ReadAll(bytes).First(r => r.Tag == 8), "")!;
            using var output = new MemoryStream();
            output.Write(bytes, 0, font.Face.Offset);
            font.Write(output, bytes, font.Format with { Strikeout = true });
            output.Write(bytes.AsSpan(font.Face.End));
            return ContentsCodec.Encode(output.ToArray(), encoded);
        });
        Assert.Null(ReportDocument.Open(mixed).Layout.Sections.SelectMany(section => section.Objects).Single(obj => obj.Name == "Mixed").Font);
        using var pdf = await Print(mixed);
        var page = Assert.Single(pdf.GetPages());
        var second = Assert.Single(page.GetWords(), word => word.Text == "MarkSecond").Letters[0];
        Assert.DoesNotContain(page.Paths.Where(path => path.IsStroked).Select(path => path.GetBoundingRectangle()!.Value),
            mark => Math.Abs(mark.Top - second.StartBaseLine.Y) < second.PointSize * .6);
    }

    private static async Task<PdfDocument> Print(byte[] bytes) => PdfDocument.Open((await PrintedReport.RenderAsync(bytes,
        JsonSerializer.SerializeToElement(new { rows = new[] { new { } } }))).Pdf);
}
