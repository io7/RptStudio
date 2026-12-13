using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class StoredCrossTabSummaryTests
{
    private static readonly byte[] Invoice = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));

    // Change the actual summary but leave "Sum of invoice.amount_gross" in the cell.
    // Crystal calculates from the definition and rewrites that caption on save.
    private static byte[] WithOperation(int operation, int parameter = 0, byte[]? report = null) =>
        NativeReportFixture.ReplaceContents(report ?? Invoice, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var record = TslvReader.ReadAll(payload).First(r => r.Tag == 127);
            var summary = record.ParseChildren().First(c => c.Tag == 126);
            var type = summary.ParseChildren().First(c => c.Tag == 113);
            int start = record.StreamOffset + 8 + summary.StreamOffset + 8;
            int at = start + type.StreamOffset + 8 + type.Data.Length;
            int mask = 127 ^ 126;
            Assert.Equal(0, payload[at] ^ mask);
            payload[at] = (byte)(operation ^ mask);
            payload[at + 2] = (byte)((parameter >> 8) ^ mask);
            payload[at + 3] = (byte)(parameter ^ mask);
            if (operation is 6 or 9)
            {
                // Counts return an Int32. The type, width and byte length all change.
                int body = start + type.StreamOffset + 8;
                foreach (int i in new[] { 5, 7, 16 }) payload[body + i] = (byte)(4 ^ mask ^ 113);
            }
            return ContentsCodec.Encode(payload, envelope);
        });

    private static JsonElement Rows(params decimal[] values) => JsonSerializer.SerializeToElement(new
    {
        reportDate = "2026-01-15",
        rows = values.Select((v, i) => new Dictionary<string, object>
        {
            ["invoice.invoice_id"] = i + 1, ["invoice.amount_gross"] = v,
            ["invoice.due_date"] = "2026-01-20", ["region.name"] = "East"
        })
    });

    private static LayoutObject Grid(ReportDocument doc) =>
        Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.CrossTab != null);

    private static async Task<string> Print(byte[] report, JsonElement rows)
    {
        var output = await PrintedReport.RenderAsync(report, rows);
        Assert.Empty(output.Warnings);
        var page = PrintedReport.ReadPage(output.Pdf, 1);
        Assert.Equal(1, page.Count);
        return page.Text.ReplaceLineEndings("\n");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VerifyTheTableNameWhenTwoSourcesShareAColumn(bool nullDefault)
    {
        var dataset = System.Xml.Linq.XDocument.Parse("""
            <Report>
              <DataSets><DataSet Name="Rows"><Fields>
                <Field Name="amount"><DataField>invoice.amount</DataField></Field>
                <Field Name="value"><Value>=IIf(Fields!amount.Value &lt;&gt; Nothing, Fields!amount.Value, 0)</Value></Field>
              </Fields></DataSet></DataSets>
              <Matrix><DataSetName>Rows</DataSetName></Matrix>
            </Report>
            """);
        var matrix = dataset.Root!.Element("Matrix")!;
        string expression = nullDefault ? "=Avg(Fields!value.Value)" : "=Avg(Fields!amount.Value)";
        PrintCrossTabFormats.VerifySummarySource(matrix, new("invoice.amount", "Median"), expression);
        Assert.Throws<InvalidDataException>(() =>
            PrintCrossTabFormats.VerifySummarySource(matrix, new("order.amount", "Median"), expression));
    }

    [Fact]
    public async Task NoDataLeavesTheSummaryBlank()
    {
        var bytes = WithOperation(13);
        var doc = ReportDocument.Open(bytes);
        var data = Rows();
        var grid = Grid(doc);
        var preview = doc.PreviewCrossTab(grid.Id, data.GetRawText());
        Assert.Equal("", preview.Rows[^1][^1]);
        var printed = await Print(bytes, data);
        Assert.DoesNotContain("0.00", printed);
    }

    [Fact]
    public async Task OnlyNullRecordsLeaveTheSummaryBlank()
    {
        var bytes = WithOperation(13);
        var doc = ReportDocument.Open(bytes);
        using var data = JsonDocument.Parse("""
            [{"@AgingBucket":"Current","name":"East","amount_gross":null,"invoice_id":1}]
            """);
        var preview = doc.PreviewCrossTab(Grid(doc).Id, data.RootElement.GetRawText());
        Assert.Equal("", preview.Rows[^1][^1]);
        var printed = await Print(bytes, data.RootElement);
        Assert.Contains("Total\n1 1", printed);
        Assert.DoesNotContain("0.00", printed);
    }

    [Fact]
    public async Task GroupFootersCalculateWithinTheirGroup()
    {
        var input = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAgingGroupFooter.rpt"));
        byte[] bytes = WithOperation(13, report: input);
        using var data = JsonDocument.Parse("""
            [{"@AgingBucket":"Current","name":"East","amount_gross":1,"invoice_id":1,"amount_net":111,"currency_code":"CAD"},
             {"@AgingBucket":"Current","name":"East","amount_gross":10,"invoice_id":2,"amount_net":222,"currency_code":"EUR"},
             {"@AgingBucket":"Current","name":"East","amount_gross":3,"invoice_id":3,"amount_net":333,"currency_code":"CAD"},
             {"@AgingBucket":"Current","name":"East","amount_gross":20,"invoice_id":4,"amount_net":444,"currency_code":"EUR"}]
            """);
        var printed = await Print(bytes, data.RootElement);
        Assert.Contains("Total 2.00 2.00\n2 2", printed);
        Assert.Contains("Total 15.00 15.00\n2 2", printed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectInconsistentCopiesOfTheSummarySlot(bool everyCell)
    {
        var bytes = NativeReportFixture.ReplaceContents(WithOperation(1), "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            int count = 0;
            foreach (var record in TslvReader.ReadAll(payload).Where(r => r.Tag == 161))
            {
                var inner = record.ParseChildren().First(c => c.Tag == 159);
                if (inner.Data[^1] != 2) continue;
                // Alter just one copy of the pool number in the placement.
                payload[record.StreamOffset + 8 + inner.StreamOffset + 8 + inner.Data.Length - 1] ^= 1;
                count++;
                if (!everyCell) break;
            }
            Assert.Equal(everyCell ? 8 : 1, count);
            return ContentsCodec.Encode(payload, envelope);
        });
        var doc = ReportDocument.Open(bytes);
        var data = Rows(1, 3);
        Assert.Throws<ArgumentException>(() => doc.PreviewCrossTab(Grid(doc).Id, data.GetRawText()));
        await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(bytes, data));
    }

    [Theory]
    [InlineData(0, "does not match")]
    [InlineData(1, "cannot find")]
    [InlineData(2, "cannot find")]
    public async Task BrokenStoredReferencesCannotSilentlyRevertToTheCaption(int damage, string reason)
    {
        byte[] bytes = NativeReportFixture.ReplaceContents(WithOperation(1), "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var record = TslvReader.ReadAll(payload).First(r => r.Tag == 127);
            var summary = record.ParseChildren().First(c => c.Tag == 126);
            int index = summary.Data.AsSpan().IndexOf("invoice.amount_gross"u8);
            Assert.True(index >= 0);
            int at = record.StreamOffset + 8 + summary.StreamOffset + 8 + index;
            // Change the database slot, source name or pool.
            payload[at + (damage switch { 0 => 23, 1 => 0, _ => 21 })] ^= 1;
            return ContentsCodec.Encode(payload, envelope);
        });
        var doc = ReportDocument.Open(bytes);
        var data = Rows(1, 4);
        var preview = Assert.Throws<ArgumentException>(() => doc.PreviewCrossTab(Grid(doc).Id, data.GetRawText()));
        Assert.Contains(reason, preview.Message, StringComparison.OrdinalIgnoreCase);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(bytes, data));
        Assert.Contains(reason, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0, "6.00")]
    [InlineData(6, "2")]
    [InlineData(9, "2")]
    [InlineData(1, "3.00")]
    [InlineData(2, "8.00")]
    [InlineData(13, "3.00")]
    [InlineData(15, "1.00")]
    public async Task ADatabaseNullDoesNotCountAsANumber(int operation, string expected)
    {
        var bytes = WithOperation(operation, 2);
        var doc = ReportDocument.Open(bytes);
        using var data = JsonDocument.Parse("""
            [{"@AgingBucket":"Current","name":"East","amount_gross":1,"invoice_id":1},
             {"@AgingBucket":"Current","name":"East","amount_gross":null,"invoice_id":2},
             {"@AgingBucket":"Current","name":"East","amount_gross":5,"invoice_id":3}]
            """);
        var preview = doc.PreviewCrossTab(Grid(doc).Id, data.RootElement.GetRawText());
        Assert.Equal(expected, preview.Rows[^1][^1]);
        Assert.Contains($"Total {expected} {expected}\n3 3", await Print(bytes, data.RootElement));
    }

    [Fact]
    public async Task VarianceRetainsSmallDifferencesInLargeNumbers()
    {
        var doc = ReportDocument.Open(WithOperation(2));
        const decimal large = 100_000_000_000_000_000m;
        var data = Rows(large - 2, large, large + 2);
        Assert.Equal("4.00", doc.PreviewCrossTab(Grid(doc).Id, data.GetRawText()).Rows[^1][^1]);
        Assert.Contains("Total 4.00 4.00", await Print(WithOperation(2), data));
    }

    [Fact]
    public void RangeErrorsInCalculatedValuesAreReported()
    {
        var doc = ReportDocument.Open(WithOperation(2));
        var data = Rows(-1_000_000_000_000_000m, 1_000_000_000_000_000m);
        Assert.Throws<ArgumentException>(() => doc.PreviewCrossTab(Grid(doc).Id, data.GetRawText()));
    }

    [Theory]
    [InlineData(10, 0, "unsupported summary")]
    [InlineData(63, 0, "unsupported summary")]
    [InlineData(14, 101, "invalid summary parameter")]
    [InlineData(15, 0, "invalid summary parameter")]
    [InlineData(16, 0, "invalid summary parameter")]
    [InlineData(18, 0, "invalid summary parameter")]
    public async Task RefuseUnknownOrInvalidCalculations(int operation, int parameter, string reason)
    {
        byte[] bytes = WithOperation(operation, parameter);
        var data = Rows(1, 3);
        var doc = ReportDocument.Open(bytes);
        var preview = Assert.Throws<ArgumentException>(() => doc.PreviewCrossTab(Grid(doc).Id, data.GetRawText(), null));
        Assert.Contains(reason, preview.Message);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(bytes, data));
        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public async Task ACaptionThatTheConverterDoesNotUnderstandKeepsBothMeasuresAndTheirPrecision()
    {
        byte[] bytes = NativeReportFixture.ReplaceContents(WithOperation(2), "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            int replacements = 0;
            foreach (var record in TslvReader.ReadAll(payload).Where(r => r.Tag == 161))
            {
                var inner = record.ParseChildren().First(c => c.Tag == 159);
                int i = inner.Data.AsSpan().IndexOf("Sum of "u8);
                if (i < 0) i = inner.Data.AsSpan().IndexOf("DistinctCount of "u8);
                if (i < 0) continue;
                int at = record.StreamOffset + 8 + inner.StreamOffset + 8 + i;
                payload[at] = (byte)('X' ^ 161 ^ 159);
                replacements++;
            }
            Assert.Equal(8, replacements);
            return ContentsCodec.Encode(payload, envelope);
        });
        var data = Rows(1, 3, 5, 7, 7);
        var doc = ReportDocument.Open(bytes);
        var grid = Grid(doc);
        Assert.Equal(2, grid.CrossTab!.Measures.Count);
        Assert.Equal("6.80", doc.PreviewCrossTab(grid.Id, data.GetRawText(), 0).Rows[^1][^1]);
        // The report uses a decimal point even if the machine uses a comma.
        var previous = CultureInfo.CurrentCulture;
        try
        {
            foreach (string locale in new[] { "en-US", "nb-NO" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(locale);
                Assert.Contains("Total 6.80 6.80\n5 5", await Print(bytes, data));
            }
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public async Task PrintUsesTheRowsLeftAfterReportSelection()
    {
        var doc = ReportDocument.Open(WithOperation(13));
        var slot = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        byte[] filtered = doc.SetScript(new("", slot.Name, "Crystal", "Boolean", "{invoice.invoice_id} <= 3")
            { Kind = slot.Kind, Ordinal = slot.Ordinal });
        Assert.Contains("Total 3.00 3.00\n3 3", await Print(filtered, Rows(1, 3, 5, 7, 7)));
    }

    [Fact]
    public async Task ConditionalPrecisionUsesTheCalculatedValue()
    {
        var doc = ReportDocument.Open(WithOperation(1));
        byte[] bytes = doc.SetObjectFormat(new(new("", 14) { FormatDialog = true },
            [new("DecimalPlaces", Formula: "If CurrentFieldValue < 5 Then 1 Else 0")]));
        var data = Rows(1, 3, 5, 7, 7);
        var reopened = ReportDocument.Open(bytes);
        Assert.Equal("4.6", reopened.PreviewCrossTab(Grid(reopened).Id, data.GetRawText(), 0).Rows[0][1]);
        Assert.Contains("Current 4.6 4.60", await Print(bytes, data));
    }

    [Fact]
    public async Task UnevenGroupsRecalculateTheAverageFromAllContributingRows()
    {
        var bytes = WithOperation(1);
        var data = JsonSerializer.SerializeToElement(new[]
        {
            new { name = "East", amount_gross = 4, invoice_id = 1 },
            new { name = "East", amount_gross = 6, invoice_id = 2 },
            new { name = "West", amount_gross = 2, invoice_id = 3 }
        }.Select(r => new Dictionary<string, object>
        {
            ["@AgingBucket"] = "Current", ["name"] = r.name, ["amount_gross"] = r.amount_gross, ["invoice_id"] = r.invoice_id
        }));
        var doc = ReportDocument.Open(bytes);
        Assert.Equal(new[] { "Total", "5.00", "2.00", "4.00" }, doc.PreviewCrossTab(Grid(doc).Id, data.GetRawText()).Rows[^1]);
        Assert.Contains("Total 5.00 2.00 4.00\n2 1 3", await Print(bytes, data));
    }

    [Fact]
    public async Task LargeRankUsesTheSortedValuesWithoutDroppingDuplicates()
    {
        var bytes = WithOperation(16, 2501);
        var data = Rows(Enumerable.Range(1, 5000).Reverse().Select(n => (decimal)(n % 20)).ToArray());
        var doc = ReportDocument.Open(bytes);
        var grid = Grid(doc);
        Assert.Equal(2501, grid.CrossTab!.Measures[0].Parameter);
        Assert.Equal("10.00", doc.PreviewCrossTab(grid.Id, data.GetRawText()).Rows[^1][^1]);
        Assert.Contains("Total 10.00 10.00", await Print(bytes, data));
    }

    [Fact]
    public async Task ARequestedRankCanBeMissing()
    {
        byte[] bytes = WithOperation(16, 3);
        var doc = ReportDocument.Open(bytes);
        var data = Rows(1, 2);
        var result = doc.PreviewCrossTab(Grid(doc).Id, data.GetRawText());
        Assert.Equal("", result.Rows[^1][^1]);
        var printed = await Print(bytes, data);
        Assert.Contains("Total\n2 2", printed);
    }

    [Theory]
    [InlineData(0, 0, "Sum", "23.00")]
    [InlineData(1, 0, "Average", "4.60")]
    [InlineData(2, 0, "Variance", "6.80")]
    [InlineData(3, 0, "StandardDeviation", "2.61")]
    [InlineData(4, 0, "Maximum", "7.00")]
    [InlineData(5, 0, "Minimum", "1.00")]
    [InlineData(6, 0, "Count", "5")]
    [InlineData(7, 0, "PopulationVariance", "5.44")]
    [InlineData(8, 0, "PopulationStandardDeviation", "2.33")]
    [InlineData(9, 0, "DistinctCount", "4")]
    [InlineData(13, 0, "Median", "5.00")]
    [InlineData(14, 25, "Percentile", "2.00")]
    [InlineData(15, 2, "NthLargest", "7.00")]
    [InlineData(16, 2, "NthSmallest", "3.00")]
    [InlineData(17, 0, "Mode", "7.00")]
    [InlineData(18, 2, "NthMostFrequent", "1.00")]
    public async Task PreviewAndPdfUseTheStoredOperation(int operation, int parameter, string function, string expected)
    {
        byte[] bytes = WithOperation(operation, parameter);
        var data = Rows(1, 3, 5, 7, 7);
        var doc = ReportDocument.Open(bytes);
        var grid = Grid(doc);
        var first = grid.CrossTab!.Measures[0];
        Assert.Equal(function, first.Function);
        Assert.Equal("invoice.amount_gross", first.Field);
        var both = doc.PreviewCrossTab(grid.Id, data.GetRawText(), null);
        Assert.Equal(new[] { "Current", first.Label, expected, expected }, both.Rows[0]);
        Assert.Equal(new[] { "Total", first.Label, expected, expected }, both.Rows[2]);
        Assert.Equal(new[] { "Total", "5", "5" }, doc.PreviewCrossTab(grid.Id, data.GetRawText(), 1).Rows[^1]);
        string printed = await Print(bytes, data);
        Assert.Contains($"Current {expected} {expected}\n5 5", printed);
        Assert.Contains($"Total {expected} {expected}\n5 5", printed);
    }
}
