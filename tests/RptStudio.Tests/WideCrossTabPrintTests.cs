using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class WideCrossTabPrintTests
{
    private static readonly byte[] Invoice = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));

    private static JsonElement Regions(int count) => JsonSerializer.SerializeToElement(
        Enumerable.Range(1, count).Reverse().Select(n => new Dictionary<string, object>
        {
            ["@AgingBucket"] = "Current", ["name"] = "R" + n.ToString("00", CultureInfo.InvariantCulture),
            ["amount_gross"] = n + 0.25m, ["invoice_id"] = n
        }));

    [Theory]
    [InlineData(1, "2")]
    [InlineData(7, "8")]
    [InlineData(8, "8,1")]
    [InlineData(12, "8,5")]
    [InlineData(16, "8,9")]
    [InlineData(17, "8,9,1")]
    [InlineData(26, "8,9,9,1")]
    public async Task MoveWholeColumnsIncludingBothMeasuresAndTheirTotals(int count, string split)
    {
        var data = Regions(count);
        var doc = ReportDocument.Open(Invoice);
        var grid = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var table = doc.PreviewCrossTab(grid.Id, data.GetRawText(), null);
        var printed = await PrintedReport.RenderAsync(Invoice, data);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        int[] widths = split.Split(',').Select(v => int.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(widths.Length, pdf.NumberOfPages);

        int start = 2;
        for (int index = 0; index < widths.Length; index++)
        {
            var page = pdf.GetPage(index + 1);
            var words = page.GetWords().ToArray();
            Assert.All(words, w => Assert.InRange(w.BoundingBox.Right, 0, page.Width));
            Assert.Equal(index == 0, words.Any(w => w.Text == "Current"));
            Assert.Equal(index == 0, words.Any(w => w.Text == "Invoice"));
            // Each sheet has a heading and two complete stacks (Current and Total).
            // Only the first has the row captions and their four boundary lines.
            var strokes = page.Paths.Where(p => p.IsStroked).ToArray();
            Assert.Equal(2 * (widths[index] + 1) + 4 + (index == 0 ? 4 : 0), strokes.Length);
            Assert.All(strokes, p => Assert.Equal(0, p.LineWidth));
            // Both measures and the totals keep their logical row even on a sheet
            // that contains only the grand total column.
            var lines = PrintedReport.ReadPage(printed.Pdf, index + 1).Text
                .Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Skip(index == 0 ? 1 : 0).Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray();
            Assert.Equal(table.Rows.Count + 1, lines.Length);
            var expected = table.Rows.Prepend(table.Headers).ToArray();
            for (int r = 0; r < lines.Length; r++)
            {
                int skip = index == 0 && (r == 1 || r == 3) ? 1 : 0;
                Assert.Equal(expected[r].Skip(start).Take(widths[index]), lines[r].Skip(skip));
            }
            start += widths[index];
        }
        Assert.Equal(table.Headers.Count, start);
    }

    [Fact]
    public async Task AColumnWithTwoAdjacentMeasuresStaysTogether()
    {
        var bytes = NativeReportFixture.ReplaceContents(Invoice, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            foreach (var cell in TslvReader.ReadAll(payload).Where(r => r.Tag == 215))
            {
                var box = cell.ParseChildren().Single(b => b.Tag == 214);
                int start = cell.StreamOffset + 8 + box.StreamOffset + 8;
                Write(12, 2000);
                Write(14, 250);
                void Write(int offset, int value)
                {
                    payload[start + offset] = (byte)((value >> 8) ^ 215 ^ 214);
                    payload[start + offset + 1] = (byte)(value ^ 215 ^ 214);
                }
            }
            return ContentsCodec.Encode(payload, envelope);
        });
        var printed = await PrintedReport.RenderAsync(bytes, Regions(7));
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        for (int i = 1; i <= 2; i++)
        {
            var page = pdf.GetPage(i);
            var words = page.GetWords().Select(w => w.Text).ToArray();
            Assert.Equal(8, words.Count(w => w == "1") + words.Count(w => w == "7"));
            Assert.Equal(8, words.Count(w => w.EndsWith(".25", StringComparison.Ordinal) || w == "29.75"));
            Assert.Equal(i == 2, words.Contains("R05"));
            Assert.Equal(i == 2, words.Contains("5.25"));
            Assert.All(page.GetWords(), w => Assert.InRange(w.BoundingBox.Right, 0, page.Width));
        }
    }

    [Fact]
    public async Task SideSheetsFollowTheirOwnPageAndAllRowsRetainTheRightTotal()
    {
        // Each bucket has just one amount, in the ninth column. Its row label
        // remains on the main sheet. Its amount and total go on the side sheet.
        var rows = Enumerable.Range(1, 36).SelectMany(row => Enumerable.Range(1, 9)
            .Select(col => new Dictionary<string, object>
            {
                ["@AgingBucket"] = "B" + row.ToString("00", CultureInfo.InvariantCulture),
                ["name"] = "R" + col.ToString("00", CultureInfo.InvariantCulture),
                ["amount_gross"] = col == 9 ? row + 0.75m : 0m, ["invoice_id"] = row * 10 + col
            }));
        var printed = await PrintedReport.RenderAsync(Invoice, JsonSerializer.SerializeToElement(rows));
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.True(pdf.NumberOfPages >= 4);
        Assert.Equal(0, pdf.NumberOfPages % 2);
        var seen = new List<string>();
        for (int n = 1; n <= pdf.NumberOfPages; n += 2)
        {
            var labels = pdf.GetPage(n).GetWords().Where(w => w.Text.Length == 3 && w.Text[0] == 'B').ToArray();
            var amounts = pdf.GetPage(n + 1).GetWords().Where(w => w.Text.EndsWith(".75", StringComparison.Ordinal)).ToArray();
            Assert.Equal(labels.Length * 2, amounts.Length);
            foreach (var label in labels.OrderByDescending(w => w.BoundingBox.Bottom))
            {
                int row = int.Parse(label.Text.AsSpan(1), CultureInfo.InvariantCulture);
                seen.Add(label.Text);
                var values = amounts.Where(w => w.Text == row.ToString(CultureInfo.InvariantCulture) + ".75").ToArray();
                Assert.Equal(2, values.Length);
                Assert.All(values, value => Assert.InRange(Math.Abs(value.BoundingBox.Bottom - label.BoundingBox.Bottom), 0, 2));
            }
        }
        Assert.Equal(Enumerable.Range(1, 36).Select(n => "B" + n.ToString("00", CultureInfo.InvariantCulture)), seen);
    }

    [Theory]
    [InlineData(8, 1)]
    [InlineData(9, 2)]
    public async Task SuppressingTheLastColumnChangesThePageCountOnlyWhenItFits(int regions, int expected)
    {
        var doc = ReportDocument.Open(Invoice);
        var obj = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var grid = new FormatTarget("", obj.FormatIndex!.Value) { CrossTabExpert = true };
        var bytes = doc.SetObjectFormat(new(grid, [new("SuppressRowGrandTotals", "true")]));
        var printed = await PrintedReport.RenderAsync(bytes, Regions(regions));
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(expected, pdf.NumberOfPages);
        Assert.Single(pdf.GetPages().SelectMany(p => p.GetWords()), w => w.Text == "Total");
        if (expected > 1) Assert.Contains("R09", PrintedReport.ReadPage(printed.Pdf, 2).Text);
    }
}
