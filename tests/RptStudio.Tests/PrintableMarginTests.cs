using System.Buffers.Binary;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class PrintableMarginTests
{
    // The archived BasicSyntax page has width 594.95 pt before PDF truncation.
    // Its header fill ends at 559.35 pt. The printable area cuts it at 558.95 pt.
    [Theory]
    [InlineData(1)]
    [InlineData(94)]
    public async Task RepeatedHeaderStopsAtTheMarginWithoutResizingItsColumns(int count)
    {
        var contents = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var rows = Enumerable.Range(1, count).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = $"Name{i}", ["customer.account_code"] = $"N{i}",
            ["customer.credit_limit"] = 10 + i, ["customer.tier"] = "A"
        });
        var result = await PrintedReport.RenderAsync(contents, JsonSerializer.SerializeToElement(new { rows }));
        using var raw = PdfDocument.Open(result.Pdf);
        using var visible = PdfDocument.Open(result.Pdf, new ParsingOptions { ClipPaths = true });
        Assert.Equal(count > 1, raw.NumberOfPages > 1);
        foreach (var page in raw.GetPages())
        {
            static double Right(UglyToad.PdfPig.Content.Page p)
            {
                var fill = Assert.Single(p.Paths, x => x.IsFilled && x.GetBoundingRectangle() is { Width: > 500 });
                var box = fill.GetBoundingRectangle()!.Value;
                Assert.Equal(36, box.Left, 2);
                Assert.Equal(15, box.Height, 2);
                return box.Right;
            }
            Assert.Equal(559.35, Right(page), 2);
            Assert.Equal(558.95, Right(visible.GetPage(page.Number)), 2);
        }
    }

    // A report left on the default margins stores 0x80000000 in all four margin fields of
    // record 102. Where it names neither a printer (record 3) nor No Printer (record 5), as
    // RptStudio's blank template does, SP40 printed it like a No Printer report: the 26
    // archived SP40 prints of such reports all start 18 pt from the left and top of the
    // sheet, and none starts at 12 pt. A report with stored margins keeps them.
    [Fact]
    public async Task AReportWithDefaultMarginsAndNoPrinterRecordPrintsWithTheNoPrinterMargins()
    {
        var blank = MarkedBlank();
        var stored = await FillBounds(blank);
        var at240 = await FillBounds(WithMargins(blank, 240));
        var at360 = await FillBounds(WithMargins(blank, 360));

        Assert.Equal(18 + 36, stored.Left, 2);
        Assert.Equal(18 + 36 + 72, stored.Right, 2);
        Assert.Equal(12 + 36, at240.Left, 2);
        Assert.Equal(at360, stored);
        Assert.Equal(6, at240.Top - stored.Top, 2);
    }

    [Fact]
    public void TheEditorsShowTheBodyBetweenTheMarginsThatPrint()
    {
        var blank = ReportDocument.CreateBlank();
        using var input = new MemoryStream(blank);
        int sheet = RptParser.Parse(input).Report!.Page.WidthTwips;
        Assert.Equal(sheet - 720, ReportDocument.Open(blank).Layout.WidthTwips);
        Assert.Equal(sheet - 480, ReportDocument.Open(WithMargins(blank, 240)).Layout.WidthTwips);
    }

    [Theory]
    [InlineData(new int[0], true)]
    [InlineData(new[] { 3 }, false)]
    [InlineData(new[] { 5 }, false)]
    public void OnlyAReportWithoutAPrinterRecordFollowsTheScreen(int[] printerTags, bool expected)
    {
        var records = printerTags.Select(tag => new TslvRecord { Tag = tag }).Append(Margins(int.MinValue)).ToList();
        Assert.Equal(expected, DefaultPageMargins.FollowsScreen(records));
        records[^1] = Margins(240);
        Assert.False(DefaultPageMargins.FollowsScreen(records));
        Assert.False(DefaultPageMargins.FollowsScreen(records.SkipLast(1).ToList()));
    }

    private static TslvRecord Margins(int value)
    {
        var data = new byte[19];
        foreach (int offset in new[] { 3, 7, 11, 15 }) BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(offset), value);
        return new TslvRecord { Tag = 102, Data = data };
    }

    // The blank template with one filled box, 1 inch wide, half an inch from the body's left edge.
    private static byte[] MarkedBlank()
    {
        var document = ReportDocument.Open(ReportDocument.CreateBlank());
        int header = document.Layout.Sections.ToList().FindIndex(s => s.Name == "Report header");
        document = ReportDocument.Open(document.InsertControl(new("", header, "Box", "Mark", new ObjectBounds(720, 120, 1440, 240))));
        var mark = document.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Mark");
        return document.SaveDesign(new DesignChanges { DrawingStyles = { [mark.Id] = new(1, 20, "#000000", "#FF0000") } });
    }

    // A copy whose four stored margins are all the given number of twips.
    private static byte[] WithMargins(byte[] source, int twips)
    {
        var payload = NativeReportFixture.Payload(source);
        var margins = TslvReader.ReadAll(payload).Single(r => r.Tag == 102);
        foreach (int offset in new[] { 3, 7, 11, 15 })
        {
            Assert.Equal(int.MinValue, margins.ReadInt32BE(offset));
            BinaryPrimitives.WriteInt32BigEndian(margins.Data.AsSpan(offset), twips);
        }
        NativeFieldPool.Frame(margins.Tag, margins.Schema, margins.Data).CopyTo(payload, margins.StreamOffset);
        return NativeReportFixture.ReplaceContents(source, "", stream => ContentsCodec.Encode(payload, stream));
    }

    // The red fill's edges in PDF points: left, right, and top measured up from the sheet's foot.
    private static async Task<(double Left, double Right, double Top)> FillBounds(byte[] template)
    {
        var result = await PrintedReport.RenderAsync(template, JsonSerializer.SerializeToElement(new { }));
        using var pdf = PdfDocument.Open(result.Pdf);
        var fill = Assert.Single(pdf.GetPage(1).Paths, p => p.IsFilled && p.FillColor?.ToRGBValues() is (1, 0, 0));
        var box = fill.GetBoundingRectangle()!.Value;
        return (Math.Round(box.Left, 2), Math.Round(box.Right, 2), Math.Round(box.Top, 2));
    }
}
