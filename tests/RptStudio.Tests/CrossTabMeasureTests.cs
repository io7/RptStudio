using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class CrossTabMeasureTests
{
    private const string Sum = "Sum of invoice.amount_gross", Count = "Distinct count of invoice.invoice_id";
    private static readonly byte[] Invoice = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
    private static readonly string Invoices = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AgingInvoices.json"));

    [Fact]
    public async Task StackedInvoiceMeasuresMatchEveryPrintedRow()
    {
        var report = ReportDocument.Open(Invoice);
        var id = GridId(report);
        var table = report.PreviewCrossTab(id, Invoices, null);
        Assert.Equal(new[] { "@AgingBucket", "Summary", "East", "West", "Total" }, table.Headers);
        string[][] expected = [
            ["31-60", Sum, "0.00", "1,234.50", "1,234.50"], ["31-60", Count, "0", "1", "1"],
            ["Current", Sum, "-2.25", "0.00", "-2.25"], ["Current", Count, "1", "0", "1"],
            ["Total", Sum, "-2.25", "1,234.50", "1,232.25"], ["Total", Count, "1", "1", "2"]];
        Assert.Equal(expected, table.Rows.ToArray());
        var countOnly = report.PreviewCrossTab(id, Invoices, 1);
        Assert.Equal(new[] { "Total", "1", "1", "2" }, countOnly.Rows[^1]);
        string printed = await Page(Invoice, Invoices);
        for (int i = 0; i < expected.Length; i += 2)
            Assert.Contains(expected[i][0] + " " + string.Join(" ", expected[i][2..]) + "\n" + string.Join(" ", expected[i + 1][2..]), printed);
        Assert.Equal(Invoice, report.SaveDesign(new()));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 38)]
    public async Task StackedCountsFollowTheirSavedPositionsInsideEachCell(bool lines, int gap)
    {
        var report = ReportDocument.Open(Invoice);
        var bytes = report.SaveDesign(new() { Grids = { [GridId(report)] = new(lines, true, true) } });
        if (gap > 0)
        {
            // Move the four count fields down within their cells, leaving each cell's height alone.
            bytes = NativeReportFixture.ReplaceContents(bytes, "", envelope =>
            {
                var payload = ContentsCodec.Decode(envelope);
                var places = TslvReader.ReadAll(payload).Where(r => r.Tag == 190 && r.ReadInt16BE(2) is 1261 or 1913).ToArray();
                Assert.Equal(4, places.Length);
                foreach (var place in places)
                {
                    BinaryPrimitives.WriteInt16BigEndian(place.Data.AsSpan(2), (short)(place.ReadInt16BE(2) + gap));
                    NativeFieldPool.Frame(place.Tag, place.Schema, place.Data).CopyTo(payload, place.StreamOffset);
                }
                return ContentsCodec.Encode(payload, envelope);
            });
        }
        using var data = JsonDocument.Parse(Invoices);
        var result = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var words = pdf.GetPage(1).GetWords().ToArray();
        var amounts = words.Where(w => w.Text.Contains('.')).OrderByDescending(w => w.Letters[0].StartBaseLine.Y)
            .ThenBy(w => w.BoundingBox.Right).ToArray();
        var counts = words.Where(w => w.Text is "0" or "1" or "2").OrderByDescending(w => w.Letters[0].StartBaseLine.Y)
            .ThenBy(w => w.BoundingBox.Right).ToArray();
        Assert.Equal(9, amounts.Length);
        Assert.Equal(9, counts.Length);
        // Two 226-twip fields share the margins of a single 652-twip cell.
        for (int i = 0; i < amounts.Length; i++)
        {
            var baseline = amounts[i].Letters[0].StartBaseLine.Y;
            Assert.Equal((226 + gap) / 20d, baseline - counts[i].Letters[0].StartBaseLine.Y, 2);
            Assert.InRange(Math.Abs(amounts[i].BoundingBox.Right - counts[i].BoundingBox.Right), 0, 1);
            if (i >= 3) Assert.Equal(32.60, amounts[i - 3].Letters[0].StartBaseLine.Y - baseline, 2);
        }
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public async Task GridLinesEncloseWholeStacksAndTheirLabels(bool lines, bool rowTotals, bool columnTotals)
    {
        var report = ReportDocument.Open(Invoice);
        var bytes = report.SaveDesign(new() { Grids = { [GridId(report)] = new(lines, rowTotals, columnTotals) } });
        using var data = JsonDocument.Parse(Invoices);
        var result = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var page = Assert.Single(pdf.GetPages());
        var strokes = page.Paths.Where(p => p.IsStroked).ToArray();
        if (!lines)
        {
            Assert.Empty(strokes);
            return;
        }
        // Separate header, stub and body. No horizontal stroke between the amount and count.
        int columns = rowTotals ? 3 : 2;
        int rows = columnTotals ? 3 : 2;
        Assert.Equal(2 * (rows + 1) + 2 * (columns + 1) + 2, strokes.Length);
        Assert.All(strokes, p => Assert.Equal(0, p.LineWidth));
        var rectangles = strokes.Select(p => p.GetBoundingRectangle()!.Value).ToArray();
        var labels = rectangles.Where(r => Math.Abs(r.Width - 83.9) < 0.1).ToArray();
        var body = rectangles.Where(r => Math.Abs(r.Width - columns * 57.75) < 0.1).ToArray();
        Assert.Equal(rows + 1, labels.Length);
        Assert.Equal(rows + 2, body.Length);
        var levels = labels.Select(r => r.Top).OrderDescending().ToArray();
        for (int i = 0; i <= rows; i++)
        {
            Assert.Single(body, r => Math.Abs(r.Top - levels[i]) < 0.01);
            Assert.Equal(32.60 * i, levels[0] - levels[i], 2);
        }
        Assert.Equal(columns + 2, rectangles.Count(r => Math.Abs(r.Height - rows * 32.6) < 0.1));
        Assert.Equal(columns + 1, rectangles.Count(r => Math.Abs(r.Height - 21.75) < 0.1));
    }

    [Fact]
    public async Task AStyledSummaryKeepsItsOwnBorderInsideTheStack()
    {
        var bytes = ReportDocument.Open(Invoice).SetObjectFormat(new(new("", 14) { FormatDialog = true },
            [new("BottomLine", "1")]));
        using var data = JsonDocument.Parse(Invoices);
        var result = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var page = Assert.Single(pdf.GetPages());
        var amounts = page.GetWords().Where(w => w.Text == "0.00").ToArray();
        Assert.Equal(2, amounts.Length);
        Assert.All(amounts, amount => Assert.Contains(page.Paths, p => p.IsStroked && p.LineWidth == 1 &&
            p.GetBoundingRectangle() is { } line && line.Width > 0 &&
            line.Left < amount.BoundingBox.Left && line.Right > amount.BoundingBox.Right &&
            line.Top < amount.Letters[0].StartBaseLine.Y && line.Top > amount.Letters[0].StartBaseLine.Y - 5));
    }

    [Theory]
    [InlineData("8", null, 7.15)]
    [InlineData("12", null, 10.75)]
    [InlineData("8", "If CurrentFieldValue > 200 Then 18 Else 6", 16.10)]
    [InlineData("8", "If CurrentFieldValue < 200 Then 18 Else 6", 5.40)]
    public async Task SummaryFontUsesItsOwnStoredCellAndAggregatedValue(string fixedSize, string? rule, double selected)
    {
        var target = new FormatTarget("", 10) { FormatDialog = true };
        var formatted = ReportDocument.Open(Invoice).SetObjectFormat(new(target, [new("FontSize", fixedSize, rule)]));
        using var data = JsonDocument.Parse("""
            [{"@AgingBucket":"Current","name":"East","amount_gross":125.03,"invoice_id":1},
             {"@AgingBucket":"Current","name":"East","amount_gross":150.09,"invoice_id":2}]
            """);
        var result = await PrintedReport.RenderAsync(formatted, data.RootElement);
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var amounts = pdf.GetPage(1).GetWords().Where(w => w.Text == "275.12").ToArray();
        Assert.Equal(4, amounts.Length);
        var upperRight = amounts.OrderByDescending(w => w.BoundingBox.Bottom).Take(2).MaxBy(w => w.BoundingBox.Left)!;
        Assert.Equal(selected, upperRight.Letters[0].PointSize, 2);
        Assert.All(amounts.Except([upperRight]), w => Assert.Equal(8.95, w.Letters[0].PointSize, 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportHeaderCellRulesReadTheFirstRecordForEveryIntersection(bool reverse)
    {
        const string condition = "If {invoice.amount_net} = 111 Then crRed Else crBlue";
        var report = ReportDocument.Open(Invoice);
        foreach (int index in new[] { 8, 10, 12, 14 })
            report = ReportDocument.Open(report.SetObjectFormat(new(new("", index), [new("FontColor", Formula: condition)])));
        var rows = new[]
        {
            new Dictionary<string, object> { ["@AgingBucket"] = "Current", ["name"] = "West", ["amount_net"] = 111, ["amount_gross"] = 1.11, ["invoice_id"] = 1 },
            new Dictionary<string, object> { ["@AgingBucket"] = "Late", ["name"] = "East", ["amount_net"] = 222, ["amount_gross"] = 2.22, ["invoice_id"] = 2 }
        };
        var data = JsonSerializer.SerializeToElement(reverse ? rows.Reverse() : rows);
        var printed = await PrintedReport.RenderAsync(report.SaveDesign(new()), data);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var amounts = pdf.GetPage(1).GetWords().Where(w => w.Text is "0.00" or "1.11" or "2.22" or "3.33").ToArray();
        Assert.Equal(9, amounts.Length);
        Assert.Equal(2, amounts.Count(w => w.Text == "0.00"));
        Assert.All(amounts, word => Assert.Equal(reverse ? (0d, 0d, 1d) : (1d, 0d, 0d), word.Letters[0].Color.ToRGBValues()));
    }

    [Theory]
    [InlineData("InvoiceAgingGroupFooter.rpt", false, 0x0000ff, 0x00ffff)]
    [InlineData("InvoiceAgingGroupFooter.rpt", true, 0xff0000, 0x008000)]
    [InlineData("InvoiceAgingReportFooter.rpt", false, 0xff00ff, null)]
    [InlineData("InvoiceAgingReportFooter.rpt", true, 0xff0000, null)]
    [InlineData("InvoiceAgingRecordSort.rpt", false, 0x00ffff, null)]
    [InlineData("InvoiceAgingRecordSort.rpt", true, 0x00ffff, null)]
    public async Task CellRulesUseTheEnclosingBandsPrintedRecord(string sample, bool reverse, int firstGrid, int? secondGrid)
    {
        // These InvoiceAging variants were reopened and exported by Crystal SP40. The rule
        // colors each sum by the containing band's invoice.amount_net. The group-footer
        // report groups on currency, the report footer groups on region, and the final
        // report sorts invoices by descending net amount without a details object.
        using var input = JsonDocument.Parse("""
            [{"@AgingBucket":"Late","name":"West","currency_code":"A","amount_net":111,"amount_gross":1.11,"invoice_id":11},
             {"@AgingBucket":"Current","name":"East","currency_code":"A","amount_net":222,"amount_gross":2.22,"invoice_id":22},
             {"@AgingBucket":"Late","name":"East","currency_code":"B","amount_net":333,"amount_gross":4.44,"invoice_id":33},
             {"@AgingBucket":"Current","name":"West","currency_code":"B","amount_net":444,"amount_gross":8.88,"invoice_id":44},
             {"@AgingBucket":"Late","name":"East","currency_code":"B","amount_net":555,"amount_gross":16.16,"invoice_id":55}]
            """);
        var rows = input.RootElement.EnumerateArray();
        var data = JsonSerializer.SerializeToElement(reverse ? rows.Reverse() : rows);
        var result = await PrintedReport.RenderAsync(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, sample)), data);
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var amounts = pdf.GetPages().SelectMany(page => page.GetWords()
            .Where(w => w.Text.Contains('.') && decimal.TryParse(w.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
            .OrderByDescending(w => w.BoundingBox.Bottom).ThenBy(w => w.BoundingBox.Left)).ToArray();
        int[] colors = secondGrid.HasValue ? [firstGrid, secondGrid.Value] : [firstGrid];
        if (secondGrid.HasValue)
        {
            var strokes = pdf.GetPages().SelectMany(p => p.Paths).Where(p => p.IsStroked).ToArray();
            Assert.Equal(36, strokes.Length);
            Assert.All(strokes, p => Assert.Equal(0, p.LineWidth));
        }
        Assert.Equal(9 * colors.Length, amounts.Length);
        for (int i = 0; i < amounts.Length; i++)
        {
            var (r, g, b) = amounts[i].Letters[0].Color.ToRGBValues();
            int color = (int)Math.Round(r * 255) << 16 | (int)Math.Round(g * 255) << 8 | (int)Math.Round(b * 255);
            Assert.Equal(colors[i / 9], color);
        }
    }

    [Theory]
    [InlineData(246.8549, "246.8500", "CurrentFieldValue > 246.852", 16.10)]
    [InlineData(246.8551, "246.8600", "CurrentFieldValue > 246.858", 5.40)]
    public async Task CellFormatRulesSeeTheAggregateBeforeDisplayRounding(decimal amount, string displayed, string comparison, double points)
    {
        var target = new FormatTarget("", 10) { FormatDialog = true };
        var report = ReportDocument.Open(Invoice).SetObjectFormat(new(target,
            [new("SystemDefaults", "false"), new("DecimalPlaces", "4"), new("FontSize", "8", $"If {comparison} Then 18 Else 6")]));
        var data = JsonSerializer.SerializeToElement(new[] { new Dictionary<string, object> {
            ["@AgingBucket"] = "Current", ["name"] = "East", ["amount_gross"] = amount, ["invoice_id"] = 1 } });
        var printed = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var subtotal = Assert.Single(pdf.GetPage(1).GetWords(), w => w.Text == displayed);
        Assert.Equal(points, subtotal.Letters[0].PointSize, 2);
    }

    [Theory]
    [InlineData("246.8537", "246.8500", "246.85")]
    [InlineData("1.225", "1.2300", "1.23")]
    [InlineData("-1.225", "-1.2300", "-1.23")]
    public async Task DecimalPlacesAndRoundingApplyOnlyToTheSelectedSubtotal(string amount, string expected, string unchanged)
    {
        var target = new FormatTarget("", 10) { FormatDialog = true };
        var formatted = ReportDocument.Open(Invoice).SetObjectFormat(new(target, [new("SystemDefaults", "false"), new("DecimalPlaces", "4")]));
        using var data = JsonDocument.Parse($$"""[{"@AgingBucket":"Current","name":"East","amount_gross":{{amount}},"invoice_id":1}]""");
        var reopened = ReportDocument.Open(formatted);
        var preview = reopened.PreviewCrossTab(GridId(reopened), data.RootElement.GetRawText(), 0);
        Assert.Equal(expected, preview.Rows[0][^1]);
        var result = await PrintedReport.RenderAsync(formatted, data.RootElement);
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var words = pdf.GetPage(1).GetWords().ToArray();
        var selected = Assert.Single(words, w => w.Text == expected);
        var adjacent = words.Where(w => w.Text == unchanged).ToArray();
        Assert.Equal(3, adjacent.Length);
        Assert.True(selected.BoundingBox.Left > adjacent.OrderByDescending(w => w.BoundingBox.Bottom).First().BoundingBox.Left);
    }

    [Fact]
    public async Task SystemFormattedSummaryIgnoresADormantCustomDecimalSetting()
    {
        var report = ReportDocument.Open(Invoice);
        // Explicitly preserve the machine setting as some historical files do.
        foreach (int index in new[] { 8, 10, 12, 14 })
            report = ReportDocument.Open(report.SetObjectFormat(new(new("", index),
                [new("SystemDefaults", "true"), new("DecimalPlaces", "4")])));
        using var data = JsonDocument.Parse("""[{"@AgingBucket":"Current","name":"East","amount_gross":246.8537,"invoice_id":1}]""");
        var result = await PrintedReport.RenderAsync(report.SaveDesign(new()), data.RootElement);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Equal(4, pdf.GetPage(1).GetWords().Count(w => w.Text == "246.85"));
    }

    [Fact]
    public void ConditionalCellFormatsKeepTheirValuesAcrossLargeBoundaryRowBatches()
    {
        var doc = ReportDocument.Open(Invoice);
        var formatted = ReportDocument.Open(doc.SetObjectFormat(new(new("", 14) { FormatDialog = true },
            [new("DecimalPlaces", Formula: "If CurrentFieldValue < 65 Then 1 Else 3")])));
        // The complete input fits in a cross-tab preview. Copying the boundary row for even 64
        // different cell values in one formula request would exceed the engine's 4 MiB limit.
        string memo = new('x', 72 * 1024);
        var rows = JsonSerializer.Serialize(Enumerable.Range(1, 135).Select(n => new Dictionary<string, object>
        {
            ["@AgingBucket"] = "Bucket " + n.ToString("D3", CultureInfo.InvariantCulture),
            ["name"] = "West", ["amount_gross"] = n + 0.25m, ["invoice_id"] = n,
            ["memo"] = n is 1 or 135 ? memo : ""
        }));
        Assert.True(rows.Length < 256 * 1024);
        var preview = formatted.PreviewCrossTab(GridId(formatted), rows, 0);
        Assert.Equal(136, preview.Rows.Count);
        for (int i = 0; i < 135; i++)
        {
            string number = (i + 1).ToString(CultureInfo.InvariantCulture);
            Assert.Equal(number + (i < 64 ? ".3" : ".250"), preview.Rows[i][1]);
            Assert.Equal(number + ".25", preview.Rows[i][2]);
        }
    }

    [Fact]
    public void ACellThatCannotFitByItselfStillReportsTheFormulaLimit()
    {
        var doc = ReportDocument.Open(Invoice);
        var formatted = ReportDocument.Open(doc.SetObjectFormat(new(new("", 14) { FormatDialog = true },
            [new("DecimalPlaces", Formula: "If CurrentFieldValue < 65 Then 1 Else 3")])));
        string rows = JsonSerializer.Serialize(new[] { new Dictionary<string, object>
        {
            ["@AgingBucket"] = "Late", ["name"] = "West", ["amount_gross"] = 3m,
            ["invoice_id"] = 1, ["memo"] = new string('x', 4 * 1024 * 1024)
        } });
        var error = Assert.Throws<ArgumentException>(() => formatted.PreviewCrossTab(GridId(formatted), rows, 0));
        Assert.Contains("4 MiB", error.Message);
    }

    [Fact]
    public async Task ConditionalDecimalPlacesOnOrdinaryCellUsesUnroundedValueRoundingAndLeavesNeighbors()
    {
        // Cell 14 is the ordinary detail intersection (1,1); cell 10 is the row total (1,0).
        // 246.8549 rounds to 246.85 at native 2-place rounding, so CurrentFieldValue > 246.852
        // proves the formula receives the exact unrounded aggregate. 1.25 rounds to 1.3 at 1
        // decimal away from zero; 10.126 takes DefaultAttribute and keeps fixed 2-decimal output.
        const string decimalRule =
            "If CurrentFieldValue > 246.852 And CurrentFieldValue < 246.855 Then 4 " +
            "Else If CurrentFieldValue > 1 And CurrentFieldValue < 2 Then 1 Else DefaultAttribute";
        var doc = ReportDocument.Open(Invoice);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", 14) { FormatDialog = true },
            [new("DecimalPlaces", Formula: decimalRule)])));
        byte[] formatted = doc.SetObjectFormat(new(new("", 10) { FormatDialog = true },
            [new("FontSize", "8", "If CurrentFieldValue > 250 Then 18 Else 6")]));
        const string rows = """
            [{"@AgingBucket":"Current","name":"East","amount_gross":120.004,"invoice_id":1},
             {"@AgingBucket":"Current","name":"East","amount_gross":126.8509,"invoice_id":2},
             {"@AgingBucket":"Current","name":"West","amount_gross":10.126,"invoice_id":3},
             {"@AgingBucket":"Late","name":"East","amount_gross":246.8551,"invoice_id":4},
             {"@AgingBucket":"Late","name":"West","amount_gross":1.25,"invoice_id":5}]
            """;
        var reopened = ReportDocument.Open(formatted);
        var preview = reopened.PreviewCrossTab(GridId(reopened), rows, 0);
        Assert.Equal(new[] { "Current", "246.8500", "10.13", "256.98" }, preview.Rows[0]);
        Assert.Equal(new[] { "Late", "246.86", "1.3", "248.11" }, preview.Rows[1]);
        Assert.Equal(new[] { "Total", "493.71", "11.38", "505.09" }, preview.Rows[2]);

        using var input = JsonDocument.Parse(rows);
        var printed = await PrintedReport.RenderAsync(formatted, input.RootElement);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var words = pdf.GetPage(1).GetWords().ToArray();
        Assert.Single(words, w => w.Text == "246.8500");
        Assert.Single(words, w => w.Text == "1.3");
        Assert.Single(words, w => w.Text == "10.13");
        Assert.Single(words, w => w.Text == "246.86");
        Assert.Single(words, w => w.Text == "493.71");
        Assert.Single(words, w => w.Text == "11.38");
        Assert.Single(words, w => w.Text == "505.09");
        var largeRowTotal = Assert.Single(words, w => w.Text == "256.98");
        var smallRowTotal = Assert.Single(words, w => w.Text == "248.11");
        Assert.Equal(16.10, largeRowTotal.Letters[0].PointSize, 2);
        Assert.Equal(5.40, smallRowTotal.Letters[0].PointSize, 2);
    }

    [Theory]
    [InlineData("Crystal", "If CurrentFieldValue > 250 Then 3 Else DefaultAttribute")]
    [InlineData("Basic", "If CurrentFieldValue > 250 Then\nFormula = 3\nElse\nFormula = DefaultAttribute\nEnd If")]
    public async Task ConditionalDecimalPlacesOnRowTotalAppliesOnlyToTheSelectedTotal(string syntax, string formula)
    {
        var target = new FormatTarget("", 10) { FormatDialog = true };
        byte[] formatted = ReportDocument.Open(Invoice).SetObjectFormat(new(target,
            [new("SystemDefaults", "false"), new("DecimalPlaces", "4", formula, syntax)]));
        const string rows = """
            [{"@AgingBucket":"Current","name":"East","amount_gross":256.9809,"invoice_id":1},
             {"@AgingBucket":"Late","name":"East","amount_gross":248.0801,"invoice_id":2}]
            """;
        var reopened = ReportDocument.Open(formatted);
        var preview = reopened.PreviewCrossTab(GridId(reopened), rows, 0);
        Assert.Equal(new[] { "Current", "256.98", "256.980" }, preview.Rows[0]);
        Assert.Equal(new[] { "Late", "248.08", "248.0800" }, preview.Rows[1]);
        Assert.Equal(new[] { "Total", "505.06", "505.06" }, preview.Rows[2]);

        using var input = JsonDocument.Parse(rows);
        var printed = await PrintedReport.RenderAsync(formatted, input.RootElement);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var words = pdf.GetPage(1).GetWords().ToArray();
        Assert.Single(words, w => w.Text == "256.980");
        Assert.Single(words, w => w.Text == "248.0800");
        Assert.Single(words, w => w.Text == "256.98");
        Assert.Single(words, w => w.Text == "248.08");
        Assert.Equal(2, words.Count(w => w.Text == "505.06"));
    }

    [Theory]
    [InlineData("0", "-2")]
    [InlineData("10", "-1.5000000000")]
    public async Task ConditionalDecimalPlacesHonorsZeroThroughTenAndNegativeAwayFromZeroOnGrandTotal(string digits, string expected)
    {
        // Cell 8 is the grand total intersection (0,0); use a compact font so 10 decimals stay on one PDF line.
        var target = new FormatTarget("", 8) { FormatDialog = true };
        byte[] formatted = ReportDocument.Open(Invoice).SetObjectFormat(new(target,
            [new("FontSize", "5"), new("DecimalPlaces", Formula: $"If CurrentFieldValue < 0 Then {digits} Else DefaultAttribute")]));
        const string rows = """[{"@AgingBucket":"Current","name":"East","amount_gross":-1.504,"invoice_id":1}]""";
        var reopened = ReportDocument.Open(formatted);
        var preview = reopened.PreviewCrossTab(GridId(reopened), rows, 0);
        Assert.Equal(new[] { "Current", "-1.50", "-1.50" }, preview.Rows[0]);
        Assert.Equal(new[] { "Total", "-1.50", expected }, preview.Rows[1]);

        using var input = JsonDocument.Parse(rows);
        var printed = await PrintedReport.RenderAsync(formatted, input.RootElement);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var words = pdf.GetPage(1).GetWords().ToArray();
        Assert.Single(words, w => w.Text == expected);
        Assert.Equal(3, words.Count(w => w.Text == "-1.50"));
    }

    [Fact]
    public async Task SubtotalFormatReadsItsOwnListPromptWithoutAffectingTheOtherMeasure()
    {
        var definition = new ParameterDefinition { Name = "Regions", Type = "String", AllowMultipleValues = true, Optional = true };
        var withList = ReportDocument.Open(Invoice).SetParameter(new("", "Create", Definition: definition));
        const string rule = """If HasValue({?Regions}) Then (If {region.name} In {?Regions} Then 3 Else 1) Else 2""";
        byte[] bytes = ReportDocument.Open(withList).SetObjectFormat(new(new("", 10) { FormatDialog = true },
            [new("DecimalPlaces", Formula: rule)]));
        var doc = ReportDocument.Open(bytes);
        string grid = GridId(doc);
        var rows = new[] { new { due_date = "2025-11-01", name = "East", amount_gross = 17.25m, invoice_id = 1 } };
        var missing = JsonSerializer.SerializeToElement(new { reportDate = "2025-10-31", rows });
        Assert.Equal("1", doc.PreviewCrossTab(grid, missing.GetRawText(), 1).Rows[0][^1]);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(bytes, missing));
        Assert.Contains("Supply 'Regions'", error.Message);
        foreach (var (answer, expected) in new (string[]?, string)[] { (["East"], "17.250"), (null, "17.25"), (["West"], "17.3") })
        {
            var data = JsonSerializer.SerializeToElement(new { reportDate = "2025-10-31", rows, parameters = new { Regions = answer } });
            var result = doc.PreviewCrossTab(grid, data.GetRawText());
            Assert.Equal(new[] { "Current", "17.25", expected }, result.Rows[0]);
            var printed = await PrintedReport.RenderAsync(bytes, data);
            Assert.Empty(printed.Warnings);
            using var pdf = PdfDocument.Open(printed.Pdf);
            var words = pdf.GetPage(1).GetWords().Select(w => w.Text).ToArray();
            Assert.Equal(expected == "17.25" ? 4 : 1, words.Count(word => word == expected));
        }
        Assert.Equal(error.Message, Assert.Throws<ArgumentException>(() => doc.PreviewCrossTab(grid, missing.GetRawText())).Message);
        Assert.Equal(error.Message, Assert.Throws<ArgumentException>(() => doc.PreviewCrossTab(grid, missing.GetRawText(), null)).Message);
    }

    [Fact]
    public void RowSuppliedListPromptSatisfiesCalculatedGroupingKeyAndOverridesSavedDefaultInFormat()
    {
        var listDef = new ParameterDefinition { Name = "Areas", Type = "String", AllowMultipleValues = true, Optional = false };
        byte[] withList = ReportDocument.Open(Invoice).SetParameter(new("", "Create", Definition: listDef));
        var withListDoc = ReportDocument.Open(withList);
        int bucketOrdinal = withListDoc.Layout.Scripts.Single(s => s.Name == "AgingBucket").Ordinal;
        byte[] withGroupFormula = withListDoc.SetScript(new("", "AgingBucket", "Crystal", "String",
            "If {region.name} In {?Areas} Then \"Local\" Else \"Other\"") { Ordinal = bucketOrdinal });
        var docList = ReportDocument.Open(withGroupFormula);
        var listRows = """[{"due_date":"2025-11-01","name":"East","amount_gross":17.25,"invoice_id":1,"?Areas":["East"]}]""";
        var listPreview = docList.PreviewCrossTab(GridId(docList), listRows);
        Assert.Equal(new[] { "Local", "17.25", "17.25" }, listPreview.Rows[0]);

        var savedDef = new ParameterDefinition { Name = "Area", Type = "String", DefaultValue = "West" };
        byte[] withSaved = ReportDocument.Open(Invoice).SetParameter(new("", "Create", Definition: savedDef));
        const string decimalRule = """If {?Area} = "East" Then 3 Else 1""";
        byte[] formatted = ReportDocument.Open(withSaved).SetObjectFormat(new(new("", 10) { FormatDialog = true },
            [new("DecimalPlaces", Formula: decimalRule)]));
        var docSaved = ReportDocument.Open(formatted);
        var overrideRows = """[{"@AgingBucket":"Current","name":"East","amount_gross":17.25,"invoice_id":1,"?Area":"East"}]""";
        var overridePreview = docSaved.PreviewCrossTab(GridId(docSaved), overrideRows);
        Assert.Equal(new[] { "Current", "17.25", "17.250" }, overridePreview.Rows[0]);
    }

    [Fact]
    public async Task ConditionalDecimalPlacesCanReadEnclosingBandFieldsAndSkipUnselectedIntersections()
    {
        // Row total (10) is 150 while detail cells (8) are 50 and 100; an out-of-range branch
        // for CurrentFieldValue < 120 must not fire on neighboring detail cells.
        const string formula = "If CurrentFieldValue < 120 Then 11 Else If {invoice.amount_net} = 111 Then 3 Else 0";
        byte[] formatted = ReportDocument.Open(Invoice).SetObjectFormat(new(new("", 10) { FormatDialog = true },
            [new("DecimalPlaces", Formula: formula)]));
        const string rows = """
            [{"@AgingBucket":"Current","name":"East","amount_net":111,"amount_gross":50,"invoice_id":1},
             {"@AgingBucket":"Current","name":"West","amount_net":222,"amount_gross":100,"invoice_id":2}]
            """;
        var reopened = ReportDocument.Open(formatted);
        var preview = reopened.PreviewCrossTab(GridId(reopened), rows, 0);
        Assert.Equal(new[] { "Current", "50.00", "100.00", "150.000" }, preview.Rows[0]);
        Assert.Equal(new[] { "Total", "50.00", "100.00", "150.00" }, preview.Rows[1]);

        using var input = JsonDocument.Parse(rows);
        var printed = await PrintedReport.RenderAsync(formatted, input.RootElement);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var words = pdf.GetPage(1).GetWords().ToArray();
        Assert.Single(words, w => w.Text == "150.000");
        Assert.Single(words, w => w.Text == "150.00");
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("11")]
    [InlineData("2.5")]
    [InlineData("1 / (CurrentFieldValue - CurrentFieldValue)")]
    public async Task InvalidConditionalDecimalPlacesLeavesOnlyTheSelectedIntersectionBlank(string formula)
    {
        byte[] formatted = ReportDocument.Open(Invoice).SetObjectFormat(new(new("", 10) { FormatDialog = true },
            [new("DecimalPlaces", Formula: formula)]));
        const string rows = """[{"@AgingBucket":"Current","name":"East","amount_gross":12.34,"invoice_id":1}]""";
        var reopened = ReportDocument.Open(formatted);
        var preview = reopened.PreviewCrossTab(GridId(reopened), rows, 0);
        Assert.Equal(new[] { "Current", "12.34", "" }, preview.Rows[0]);
        Assert.Equal(new[] { "Total", "12.34", "12.34" }, preview.Rows[1]);

        using var input = JsonDocument.Parse(rows);
        var printed = await PrintedReport.RenderAsync(formatted, input.RootElement);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(3, pdf.GetPage(1).GetWords().Count(w => w.Text == "12.34"));
    }

    [Fact]
    public async Task ConditionalDecimalPlacesPreservesSignSeparatorsAndCoexistsWithCellFontRule()
    {
        var target = new FormatTarget("", 10) { FormatDialog = true };
        byte[] formatted = ReportDocument.Open(Invoice).SetObjectFormat(new(target,
        [
            new("SystemDefaults", "false"),
            new("Negative", "3"),
            new("Thousands", "true"),
            new("ThousandsSymbol", " "),
            new("DecimalSymbol", ","),
            new("DecimalPlaces", "2", "If CurrentFieldValue < 0 Then 3 Else 1"),
            new("FontSize", "10", "If CurrentFieldValue < 0 Then 8 Else 6")
        ]));
        const string rows = """
            [{"@AgingBucket":"Current","name":"East","amount_gross":-1234.564,"invoice_id":1},
             {"@AgingBucket":"Late","name":"East","amount_gross":1234.564,"invoice_id":2}]
            """;
        var reopened = ReportDocument.Open(formatted);
        var preview = reopened.PreviewCrossTab(GridId(reopened), rows, 0);
        Assert.Equal(new[] { "Current", "-1,234.56", "(1 234,560)" }, preview.Rows[0]);
        Assert.Equal(new[] { "Late", "1,234.56", "1 234,6" }, preview.Rows[1]);
        Assert.Equal(new[] { "Total", "0.00", "0.00" }, preview.Rows[2]);

        using var input = JsonDocument.Parse(rows);
        var printed = await PrintedReport.RenderAsync(formatted, input.RootElement);
        Assert.Empty(printed.Warnings);
        string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains("(1 234,560)", text);
        Assert.Contains("1 234,6", text);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var words = pdf.GetPage(1).GetWords().ToArray();
        Assert.Equal(7.15, Assert.Single(words, w => w.Text == "234,560)").Letters[0].PointSize, 2);
        Assert.Equal(5.40, Assert.Single(words, w => w.Text == "234,6").Letters[0].PointSize, 2);
    }

    [Theory]
    [InlineData("Crystal", "If CurrentFieldValue < 0 Then -6 Else If CurrentFieldValue > 200 Then -1 Else DefaultAttribute")]
    [InlineData("Basic", "If CurrentFieldValue < 0 Then\nFormula = -6\nElseIf CurrentFieldValue > 200 Then\nFormula = -1\nElse\nFormula = DefaultAttribute\nEnd If")]
    public async Task ConditionalRoundingOnCrossTabCellSupportsSignedPlacesAndCombinesWithDecimals(string syntax, string roundingFormula)
    {
        var target = new FormatTarget("", 10) { FormatDialog = true };
        byte[] formatted = ReportDocument.Open(Invoice).SetObjectFormat(new(target,
        [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2", "If CurrentFieldValue < 0 Then 3 Else 2", "Crystal"),
            new("Rounding", "9", roundingFormula, syntax)
        ]));
        const string rows = """
            [{"@AgingBucket":"Current","name":"East","amount_gross":256.98,"invoice_id":1},
             {"@AgingBucket":"Late","name":"East","amount_gross":-12.34,"invoice_id":2},
             {"@AgingBucket":"Zero","name":"East","amount_gross":15.25,"invoice_id":3}]
            """;
        var reopened = ReportDocument.Open(formatted);
        var preview = reopened.PreviewCrossTab(GridId(reopened), rows, 0);
        Assert.Equal(new[] { "Current", "256.98", "260.00" }, preview.Rows[0]);
        Assert.Equal(new[] { "Late", "-12.34", "0.000" }, preview.Rows[1]);
        Assert.Equal(new[] { "Zero", "15.25", "15.25" }, preview.Rows[2]);

        using var input = JsonDocument.Parse(rows);
        var printed = await PrintedReport.RenderAsync(formatted, input.RootElement);
        Assert.Empty(printed.Warnings);
        string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains("260.00", text);
        Assert.Contains("0.000", text);
        Assert.DoesNotContain("-0.000", text);
    }

    [Theory]
    [InlineData("-7")]
    [InlineData("11")]
    [InlineData("2.5")]
    [InlineData("1 / (CurrentFieldValue - CurrentFieldValue)")]
    public async Task InvalidConditionalRoundingLeavesOnlyTheSelectedIntersectionBlank(string formula)
    {
        byte[] formatted = ReportDocument.Open(Invoice).SetObjectFormat(new(new("", 10) { FormatDialog = true },
            [new("Rounding", Formula: formula)]));
        const string rows = """[{"@AgingBucket":"Current","name":"East","amount_gross":12.34,"invoice_id":1}]""";
        var reopened = ReportDocument.Open(formatted);
        var preview = reopened.PreviewCrossTab(GridId(reopened), rows, 0);
        Assert.Equal(new[] { "Current", "12.34", "" }, preview.Rows[0]);
        Assert.Equal(new[] { "Total", "12.34", "12.34" }, preview.Rows[1]);

        using var input = JsonDocument.Parse(rows);
        var printed = await PrintedReport.RenderAsync(formatted, input.RootElement);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(3, pdf.GetPage(1).GetWords().Count(w => w.Text == "12.34"));
    }

    [Fact]
    public async Task TotalsRecountInvoiceIdsSharedByRowsAndColumns()
    {
        const string data = """
            [{"@AgingBucket":"Current","name":"East","amount_gross":2,"invoice_id":10},
             {"@AgingBucket":"Current","name":"West","amount_gross":3,"invoice_id":10},
             {"@AgingBucket":"Late","name":"East","amount_gross":4,"invoice_id":10},
             {"@AgingBucket":"Late","name":"West","amount_gross":5,"invoice_id":11}]
            """;
        var report = ReportDocument.Open(Invoice);
        var table = report.PreviewCrossTab(GridId(report), data, null);
        Assert.Equal(new[] { "Current", Count, "1", "1", "1" }, table.Rows[1]);
        Assert.Equal(new[] { "Late", Count, "1", "1", "2" }, table.Rows[3]);
        Assert.Equal(new[] { "Total", Count, "1", "2", "2" }, table.Rows[^1]);
        Assert.Contains("Total 6.00 8.00 14.00\n1 2 2", await Page(Invoice, data));
    }

    private static byte[] HorizontalGrid()
    {
        // Change the four grid cell boxes in a fictional copy to the proportions of SAP's horizontal CrossTab.
        return NativeReportFixture.ReplaceContents(Invoice, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var cells = TslvReader.ReadAll(payload).Where(r => r.Tag == 215).ToArray();
            Assert.Equal(4, cells.Length);
            foreach (var cell in cells)
            {
                var box = cell.ParseChildren().Single(b => b.Tag == 214);
                int start = cell.StreamOffset + 8 + box.StreamOffset + 8;
                Write(12, 2200);
                Write(14, 250);
                void Write(int offset, int value)
                {
                    payload[start + offset] = (byte)((value >> 8) ^ 215 ^ 214);
                    payload[start + offset + 1] = (byte)(value ^ 215 ^ 214);
                }
            }
            return ContentsCodec.Encode(payload, envelope);
        });
    }

    [Fact]
    public async Task AStoredColumnPercentageCanPrintBesideTheSumOfTheSameField()
    {
        byte[] horizontal = CrossTabLevelTests.ColumnPercentage(HorizontalGrid(), target: 1);
        var report = ReportDocument.Open(horizontal);
        var table = report.PreviewCrossTab(GridId(report), Invoices, null);
        Assert.Equal("East · " + Sum, table.Headers[1]);
        Assert.Equal("East · " + Sum + " as a percentage of the column total", table.Headers[2]);
        Assert.Equal("-2.25", table.Rows[^1][1]);
        Assert.Equal(100m, decimal.Parse(table.Rows[^1][2], CultureInfo.InvariantCulture));
        Assert.Contains(string.Join(" ", table.Rows[^1]), await Page(horizontal, Invoices));
    }

    [Fact]
    public async Task AStoredColumnPercentageCanPrintBesideACount()
    {
        byte[] horizontal = CrossTabLevelTests.ColumnPercentage(HorizontalGrid());
        var report = ReportDocument.Open(horizontal);
        var table = report.PreviewCrossTab(GridId(report), Invoices, null);
        Assert.Equal("East · " + Sum + " as a percentage of the column total", table.Headers[1]);
        Assert.Equal(["Total", "100.00", "1", "100.00", "1", "100.00", "2"], table.Rows[^1]);
        Assert.Contains(string.Join(" ", table.Rows[^1]), await Page(horizontal, Invoices));
    }

    [Fact]
    public async Task ShortWideNativeCellsPutEachColumnsMeasuresSideBySide()
    {
        byte[] horizontal = HorizontalGrid();
        var report = ReportDocument.Open(horizontal);
        var table = report.PreviewCrossTab(GridId(report), Invoices, null);
        Assert.Equal(new[] { "@AgingBucket", "East · " + Sum, "East · " + Count, "West · " + Sum, "West · " + Count,
            "Total · " + Sum, "Total · " + Count }, table.Headers);
        Assert.Equal(new[] { "Total", "-2.25", "1", "1,234.50", "1", "1,232.25", "2" }, table.Rows[^1]);
        Assert.Contains(string.Join(" ", table.Rows[^1]), await Page(horizontal, Invoices));
    }

    [Fact]
    public void DistinctCountPreservesJsonScalarTypesAndIgnoresNulls()
    {
        var grid = new CrossTabDefinition([], [], [new("Id", "DistinctCount")], new(true,true,true));
        const string data = """[{"Id":1},{"Id":1.00},{"Id":"1"},{"Id":true},{"Id":"true"},{"Id":false},{"Id":null}]""";
        Assert.Equal("5", CrossTabPreview.Build(grid, data).Rows[^1][^1]);
        Assert.Equal("0", CrossTabPreview.Build(grid, """[{"Id":null}]""").Rows[^1][^1]);
        Assert.Contains("Distinct count", Assert.Throws<ArgumentException>(() => CrossTabPreview.Build(grid, """[{"Id":[]}]""")).Message);
    }

    [Fact]
    public void ChoosingOneMeasureRequiresOnlyItsInputAndNamesAnUnsupportedSummary()
    {
        var grid = new CrossTabDefinition([], [], [new("Amount", "Sum"), new("Other", "Percentage")], new(true,true,true));
        Assert.Equal("7", CrossTabPreview.Build(grid, """[{"Amount":7}]""").Rows[^1][^1]);
        Assert.Contains("Percentage of Other", Assert.Throws<ArgumentException>(() => CrossTabPreview.BuildAll(grid, "[]")).Message);
        var report = ReportDocument.Open(Invoice);
        string firstOnly = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AgingPreview.json"));
        Assert.Contains("invoice.invoice_id", Assert.Throws<ArgumentException>(() => report.PreviewCrossTab(GridId(report), firstOnly, null)).Message);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void MultipleMeasuresRespectBothStoredGrandTotalSwitches(bool rowTotals, bool columnTotals)
    {
        var before = ReportDocument.Open(Invoice);
        string id = GridId(before);
        var saved = before.SaveDesign(new() { Grids = { [id] = new(true, rowTotals, columnTotals) } });
        var table = ReportDocument.Open(saved).PreviewCrossTab(id, Invoices, null);
        Assert.Equal(rowTotals, table.Headers.Contains("Total"));
        Assert.Equal(columnTotals ? 6 : 4, table.Rows.Count);
        Assert.Equal(columnTotals, table.Rows[^1][0] == "Total");
        Assert.All(table.Rows, row => Assert.Equal(table.Headers.Count, row.Length));
    }

    [Fact]
    public void PreviewBudgetCountsEveryMeasure()
    {
        var grid = new CrossTabDefinition([new("r",null)], [new("c",null)], [new("v","Sum"),new("v","Count")], new(true,true,true));
        string data = JsonSerializer.Serialize(Enumerable.Range(0, 46).Select(i => new { r=i, c=i, v=i }));
        Assert.Equal(47, CrossTabPreview.Build(grid, data).Rows.Count);
        Assert.Contains("4,096", Assert.Throws<ArgumentException>(() => CrossTabPreview.BuildAll(grid, data)).Message);
    }

    [Fact]
    public void StackedMeasuresHonorATotalAboveAndToTheLeftOfTheDataCell()
    {
        var grid = new CrossTabDefinition([new("r", null)], [new("c", null)],
            [new("v", "Sum"), new("v", "Average")], new(true,true,true))
        {
            CellLayouts = [
                new() { RowLevel = 1, ColumnLevel = 1, Box = new(480, 480, 1000, 440) },
                new() { RowLevel = 0, ColumnLevel = 1, Box = new(480, 0, 1000, 440) },
                new() { RowLevel = 1, ColumnLevel = 0, Box = new(0, 480, 1000, 440) }]
        };
        var preview = CrossTabPreview.BuildAll(grid, """[{"r":"A","c":"East","v":4},{"r":"B","c":"East","v":6}]""");
        Assert.Equal(new[] { "r", "Summary", "Total", "East" }, preview.Headers);
        Assert.Equal(new[] { "Total", "Sum of v", "10", "10" }, preview.Rows[0]);
        Assert.Equal(new[] { "Total", "Average of v", "5", "5" }, preview.Rows[1]);
    }

    [Fact]
    public void ColumnOnlyGridHasOneLabeledRowPerStackedSummary()
    {
        var grid = new CrossTabDefinition([], [new("c", null)], [new("v", "Sum"), new("v", "Count")], new(true,true,true))
        {
            CellLayouts = [new() { ColumnLevel = 1, Box = new(0, 0, 1200, 600) }]
        };
        var preview = CrossTabPreview.BuildAll(grid, """[{"c":"East","v":4},{"c":"West","v":6}]""");
        Assert.Equal(new[] { "Summary", "East", "West", "Total" }, preview.Headers);
        Assert.Equal(new[] { "Sum of v", "4", "6", "10" }, preview.Rows[0]);
        Assert.Equal(new[] { "Count of v", "1", "1", "2" }, preview.Rows[1]);
        Assert.Equal(2, preview.Rows.Count);
    }

    [Theory]
    [InlineData("Crystal",
        "If CurrentFieldValue > 200 Then 0 Else If CurrentFieldValue < 0 Then DefaultAttribute Else 3",
        "If CurrentFieldValue > 200 Then \"¥\" Else If {invoice.amount_net} = 111 Then \"kr \" Else DefaultAttribute",
        "If CurrentFieldValue = 0 Then crNoCurrencySymbol Else If CurrentFieldValue < 0 Then crFixedCurrencySymbol Else crFloatingCurrencySymbol")]
    [InlineData("Basic",
        "If CurrentFieldValue > 200 Then\nFormula = 0\nElseIf CurrentFieldValue < 0 Then\nFormula = DefaultAttribute\nElse\nFormula = 3\nEnd If",
        "If CurrentFieldValue > 200 Then\nFormula = \"¥\"\nElseIf {invoice.amount_net} = 111 Then\nFormula = \"kr \"\nElse\nFormula = DefaultAttribute\nEnd If",
        "If CurrentFieldValue = 0 Then\nFormula = crNoCurrencySymbol\nElseIf CurrentFieldValue < 0 Then\nFormula = crFixedCurrencySymbol\nElse\nFormula = crFloatingCurrencySymbol\nEnd If")]
    public async Task ConditionalDecimalsPreservesDynamicCurrencySymbolTypeAndDefaultAttributeInCrossTabPrintAndPreview(
        string syntax, string decimalFormula, string symbolFormula, string typeFormula)
    {
        // Cell 14 is the ordinary detail intersection (1,1).
        byte[] withCurrency = ConditionalDecimalsTests.WithCurrencyFormulas(Invoice, 14, symbolFormula, typeFormula, syntax);
        var withCurrencyDoc = ReportDocument.Open(withCurrency);
        Assert.Equal(withCurrency, withCurrencyDoc.SaveDesign(new()));

        byte[] formatted = withCurrencyDoc.SetObjectFormat(new(new("", 14) { FormatDialog = true },
            [new("SystemDefaults", "false"), new("DecimalPlaces", "2", decimalFormula, syntax)]));
        const string rows = """
            [{"@AgingBucket":"Current","name":"East","amount_net":111,"amount_gross":246.8549,"invoice_id":1},
             {"@AgingBucket":"Current","name":"West","amount_net":111,"amount_gross":-12.345,"invoice_id":2},
             {"@AgingBucket":"Late","name":"East","amount_net":111,"amount_gross":0,"invoice_id":3},
             {"@AgingBucket":"Late","name":"West","amount_net":111,"amount_gross":15.254,"invoice_id":4}]
            """;
        var reopened = ReportDocument.Open(formatted);
        var preview = reopened.PreviewCrossTab(GridId(reopened), rows, 0);
        Assert.Equal(new[] { "Current", "¥247", "kr -12.35", "234.51" }, preview.Rows[0]);
        Assert.Equal(new[] { "Late", "0.000", "kr 15.250", "15.25" }, preview.Rows[1]);
        Assert.Equal(new[] { "Total", "246.85", "2.91", "249.76" }, preview.Rows[2]);

        using var input = JsonDocument.Parse(rows);
        var printed = await PrintedReport.RenderAsync(formatted, input.RootElement);
        Assert.Empty(printed.Warnings);
        string[] gridLines = PrintedReport.ReadPage(printed.Pdf, 1).Text.ReplaceLineEndings("\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith("Current ", StringComparison.Ordinal) || line.StartsWith("Late ", StringComparison.Ordinal) || line.StartsWith("Total ", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal([
            "Current ¥247 kr -12.35 234.51",
            "Late 0.000 kr 15.250 15.25",
            "Total 246.85 2.91 249.76"
        ], gridLines);
    }

    [Fact]
    public async Task ConditionalDecimalsPreservesTrailingCurrencySymbolAndParenthesesInCrossTab()
    {
        byte[] withCurrency = ConditionalDecimalsTests.WithCurrencyFormulas(Invoice, 10,
            "If CurrentFieldValue < 0 Then \"¥\" Else \" kr\"",
            "If CurrentFieldValue = 0 Then 0 Else DefaultAttribute",
            storedSymbol: "$", symbolType: 2, position: 2, negative: 3);
        byte[] formatted = ReportDocument.Open(withCurrency).SetObjectFormat(new(new("", 10) { FormatDialog = true },
            [new("SystemDefaults", "false"), new("DecimalPlaces", "2", "If CurrentFieldValue < 0 Then 0 Else 3", "Crystal")]));
        const string rows = """
            [{"@AgingBucket":"Current","name":"East","amount_net":111,"amount_gross":-246.8549,"invoice_id":1},
             {"@AgingBucket":"Late","name":"East","amount_net":111,"amount_gross":15.254,"invoice_id":2}]
            """;
        var reopened = ReportDocument.Open(formatted);
        var preview = reopened.PreviewCrossTab(GridId(reopened), rows, 0);
        Assert.Equal(new[] { "Current", "-246.85", "(247)¥" }, preview.Rows[0]);
        Assert.Equal(new[] { "Late", "15.25", "15.250 kr" }, preview.Rows[1]);
        Assert.Equal(new[] { "Total", "-231.60", "-231.60" }, preview.Rows[2]);

        using var input = JsonDocument.Parse(rows);
        var printed = await PrintedReport.RenderAsync(formatted, input.RootElement);
        Assert.Empty(printed.Warnings);
        string[] gridLines = PrintedReport.ReadPage(printed.Pdf, 1).Text.ReplaceLineEndings("\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith("Current ", StringComparison.Ordinal) || line.StartsWith("Late ", StringComparison.Ordinal) || line.StartsWith("Total ", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal([
            "Current -246.85 (247)¥",
            "Late 15.25 15.250 kr",
            "Total -231.60 -231.60"
        ], gridLines);
    }

    [Fact]
    public void CrossTabPreviewResolvesObjectFormatFormatsBySymbolTypeWhenDecimalRuleCoexists()
    {
        var format = new ObjectFormat
        {
            FormatString = "\"$\"#,##0.00;\"$\"-#,##0.00",
            CurrencySymbolType = 2,
            CurrencySymbolFormula = "If CurrentFieldValue > 100 Then \"¥\" Else \"kr \"",
            CurrencySymbolTypeFormula = "If CurrentFieldValue = 0 Then 0 Else 2",
            FormatsBySymbolType =
            [
                "#,##0.00;-#,##0.00",
                $"\"{ObjectFormat.CurrencySymbolStandIn}\"#,##0.00;\"{ObjectFormat.CurrencySymbolStandIn}\"-#,##0.00",
                $"\"{ObjectFormat.CurrencySymbolStandIn}\"#,##0.00;\"{ObjectFormat.CurrencySymbolStandIn}\"-#,##0.00"
            ]
        };
        var grid = new CrossTabDefinition([new("Team", null)], [], [new("Amount", "Sum")], new(true, false, false))
        {
            NumberLanguage = "en-US",
            CellLayouts = [new() { RowLevel = 1, ColumnLevel = 0, SummaryFormats = [format] }]
        };
        var cellPlacement = new LayoutObject("", "Field", "Sum of Amount", false, new(0, 0, 100, 100), null, null, false, false, false, null, null, "Right")
        {
            Id = "cell", GridId = "grid", FormatIndex = 0,
            NumberDisplay = new NumberDisplay(2, null, 2),
            NumberPattern = format.FormatString,
            NumberLanguage = "en-US",
            FormatRules = [new("cell#DecimalPlaces", "DecimalPlaces", "Decimals", "If CurrentFieldValue > 100 Then 0 Else 3", "Crystal")]
        };
        // Populate SummaryPlacements via a minimal Read-equivalent synthetic CrossTabDefinition with FormatIndex=0.
        var tags = new[] { 185, 215, 161, 216, 186 };
        var records = tags.Select(tag => new TslvRecord { Tag = tag }).ToList();
        var nativeCell = new ControlRecord
        {
            FormatIndex = 0, Start = 2, End = 2, Reference = "Sum of Amount", Name = "", Id = "cell",
            Section = 0, Kind = "Field", Bounds = new(0, 0, 0, 0)
        };
        var nativeGrid = new ControlRecord
        {
            Start = 0, End = 4, Name = "grid", Id = "grid", Section = 0, Kind = "Cross-tab", Bounds = new(0, 0, 0, 0)
        };
        var box214 = NativeControlWriter.Frame(214, [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0]);
        records[1] = new TslvRecord { Tag = 215, Data = box214 };
        var nativeObj = new CrossTabObject
        {
            RowGroupFields = ["Team"],
            Cells = [new("Amount", Majorsilence.Crystal.Model.Fields.AggregateFunction.Sum)],
            SuppressRowGrandTotals = true,
            SuppressColumnGrandTotals = true,
            CellLayouts = [new() { RowLevel = 1, ColumnLevel = 0, SummaryFormats = [format] }]
        };
        var built = CrossTabDefinition.Read(records, nativeGrid, nativeObj, [nativeCell], "en-US") with
        {
            Rows = [new("Team", null)],
            Measures = [new("Amount", "Sum")]
        };
        var gridObj = new LayoutObject("grid", "Cross-tab", "", false, new(0, 0, 100, 100), null, null, false, false, false, null, null, "Default")
        {
            Id = "grid", CrossTab = built
        };
        var layout = new ReportLayout(1000, [new LayoutSection("Report header", 100, false, [gridObj, cellPlacement])]);
        const string rows = """[{"Team":"A","Amount":1234.567},{"Team":"B","Amount":12.345},{"Team":"C","Amount":0}]""";
        var preview = CrossTabPreview.Build(built, rows, 0, layout);
        Assert.Equal(new[] { "A", "¥1,235" }, preview.Rows[0]);
        Assert.Equal(new[] { "B", "kr 12.350" }, preview.Rows[1]);
        Assert.Equal(new[] { "C", "0.000" }, preview.Rows[2]);
    }

    private static string GridId(ReportDocument report) =>
        Assert.Single(report.Layout.Sections.SelectMany(s => s.Objects), o => o.CrossTab != null).Id;

    private static async Task<string> Page(byte[] report, string rows)
    {
        using var input = JsonDocument.Parse(rows);
        var print = await PrintedReport.RenderAsync(report, input.RootElement);
        return PrintedReport.ReadPage(print.Pdf, 1).Text.ReplaceLineEndings("\n");
    }
}
