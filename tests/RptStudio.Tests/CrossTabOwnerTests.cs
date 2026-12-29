using System.Buffers.Binary;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

// A stored cross-tab summary ends with the number of the grid that owns it. The
// sample's grid is number 119. These tests give the invented sample other numbers,
// and place its grid in a report footer beside a detail list.
public sealed class CrossTabOwnerTests
{
    private const int SampleNumber = 119;
    private static readonly byte[] Invoice = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));

    // Two rows by two columns, with a negative amount and unequal cell counts.
    private const string Rows = """
        [{"@AgingBucket":"Current","name":"East","amount_gross":10.25,"invoice_id":1},
         {"@AgingBucket":"Current","name":"West","amount_gross":4.75,"invoice_id":2},
         {"@AgingBucket":"Late","name":"East","amount_gross":7,"invoice_id":3},
         {"@AgingBucket":"Late","name":"East","amount_gross":3,"invoice_id":4},
         {"@AgingBucket":"Late","name":"West","amount_gross":-2,"invoice_id":5}]
        """;

    private static byte[] Edit(byte[] report, Action<byte[], List<TslvRecord>> change) =>
        NativeReportFixture.ReplaceContents(report, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            change(payload, TslvReader.ReadAll(payload));
            return ContentsCodec.Encode(payload, envelope);
        });

    // Records are stored under XOR masks. Flipping the difference between the
    // old and new value works without knowing them. `at` counts from the start of
    // the outer record's data, and `old` is the value read through the parser.
    private static void SetByte(byte[] payload, TslvRecord record, int at, int old, int value) =>
        payload[record.StreamOffset + 8 + at] ^= (byte)(old ^ value);

    // The grid object holds its number in one byte after its name record.
    private static void SetGridNumber(byte[] payload, List<TslvRecord> records, int number)
    {
        var grid = Assert.Single(records, r => r.Tag == 185);
        var body = Assert.Single(grid.ParseChildren(), c => c.Tag == 184);
        var header = body.ParseChildren().First(c => c.Tag == 158);
        int at = 8 + header.Data.Length + 20;
        Assert.Equal(SampleNumber, body.Data[at]);
        SetByte(payload, grid, 8 + at, SampleNumber, number);
    }

    private static void SetOwner(byte[] payload, TslvRecord summary, int number)
    {
        Assert.Equal(SampleNumber, summary.Data[^1]);
        SetByte(payload, summary, summary.Data.Length - 1, SampleNumber, number);
    }

    private static byte[] Renumber(int number, byte[]? report = null) => Edit(report ?? Invoice, (payload, records) =>
    {
        SetGridNumber(payload, records, number);
        foreach (var summary in records.Where(r => r.Tag == 127)) SetOwner(payload, summary, number);
    });

    private static LayoutObject Grid(ReportDocument doc) =>
        Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.CrossTab != null);

    private static string[][] Preview(byte[] report, int measure)
    {
        var doc = ReportDocument.Open(report);
        return doc.PreviewCrossTab(Grid(doc).Id, Rows, measure).Rows.Select(r => r.ToArray()).ToArray();
    }

    private static async Task<string> Print(byte[] report, string rows = Rows)
    {
        using var data = JsonDocument.Parse(rows);
        var output = await PrintedReport.RenderAsync(report, data.RootElement);
        Assert.Empty(output.Warnings);
        var page = PrintedReport.ReadPage(output.Pdf, 1);
        Assert.Equal(1, page.Count);
        return page.Text.ReplaceLineEndings("\n");
    }

    private static void AssertSums(byte[] report) => Assert.Equal(
        [["Current", "10.25", "4.75", "15.00"], ["Late", "10.00", "-2.00", "8.00"], ["Total", "20.25", "2.75", "23.00"]],
        Preview(report, 0));

    private static void AssertPrintedSums(string text)
    {
        foreach (string line in new[]
                 { "Current 10.25 4.75 15.00\n1 1 2", "Late 10.00 -2.00 8.00\n2 1 3", "Total 20.25 2.75 23.00\n3 2 5" })
            Assert.Contains(line, text);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(92)]
    [InlineData(127)]
    [InlineData(140)]
    [InlineData(246)]
    public async Task AGridCalculatesUnderItsOwnNumber(int number)
    {
        byte[] report = Renumber(number);
        var grid = Grid(ReportDocument.Open(report)).CrossTab!;
        Assert.DoesNotContain("Cannot", grid.Description);
        Assert.Equal(["Sum", "DistinctCount"], grid.Measures.Select(m => m.Function));
        AssertSums(report);
        AssertPrintedSums(await Print(report));
    }

    [Fact]
    public async Task ChangingTheCalculationKeepsTheGridNumber()
    {
        var doc = ReportDocument.Open(Renumber(92));
        var target = new FormatTarget("", Grid(doc).FormatIndex!.Value) { CrossTabExpert = true };
        byte[] saved = doc.SetObjectFormat(new(target, [new("SummaryOperation0", "Maximum")]));
        var summaries = TslvReader.ReadAll(NativeReportFixture.Payload(saved)).Where(r => r.Tag == 127).ToArray();
        Assert.Equal(2, summaries.Length);
        Assert.All(summaries, r => Assert.Equal(92, BinaryPrimitives.ReadInt32BigEndian(r.Data.AsSpan(r.Data.Length - 4))));
        Assert.Equal([["Current", "10.25", "4.75", "10.25"], ["Late", "7.00", "-2.00", "7.00"], ["Total", "10.25", "4.75", "10.25"]],
            Preview(saved, 0));
        Assert.Contains("Total 10.25 4.75 10.25\n3 2 5", await Print(saved));
    }

    [Theory]
    [InlineData(10, "a correlation of")]
    [InlineData(11, "a covariance of")]
    [InlineData(12, "a weighted average of")]
    [InlineData(19, "unsupported summary operation")]
    [InlineData(255, "unsupported summary operation")]
    public async Task AnOperationThatACrossTabCannotCalculateIsRefused(int operation, string message)
    {
        byte[] report = Edit(Renumber(92), (payload, records) =>
        {
            var record = records.First(r => r.Tag == 127);
            var summary = record.ParseChildren().First(c => c.Tag == 126);
            var type = summary.ParseChildren().First(c => c.Tag == 113);
            // The operation follows the result type inside the summary record.
            int at = 8 + type.Data.Length;
            SetByte(payload, record, 8 + at, summary.Data[at], operation);
        });
        var doc = ReportDocument.Open(report);
        var preview = Assert.Throws<ArgumentException>(() => doc.PreviewCrossTab(Grid(doc).Id, Rows, 0));
        Assert.Contains(message, preview.Message);
        var print = await Assert.ThrowsAsync<InvalidDataException>(() => Print(report));
        Assert.Contains(message, print.Message);
    }

    // After the summary's second field, a report saved by Crystal has the bytes 0, 0, 0, 1, 0, 0 or 0, 0, 0, 2, 0, 0 for a percentage.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task APercentageIsNamedAndNotPrintedAsASum(byte share)
    {
        byte[] report = Replace(Invoice, 127, record =>
        {
            Assert.True(NativeDatabaseFields.Nested(record.Data, 126, out var body));
            return NativeControlWriter.Frame(127, [..NativeControlWriter.Frame(126, [..body.AsSpan(0, body.Length - 4), 0, 0, 0, share, 0, 0]), ..record.Data.AsSpan(8 + body.Length)]);
        });
        var doc = ReportDocument.Open(report);
        string description = Grid(doc).CrossTab!.Description;
        Assert.True(description.Contains("Sum of invoice.amount_gross as a percentage", StringComparison.Ordinal), description);
        var expert = doc.InspectFormat(new("", Grid(doc).FormatIndex!.Value) { CrossTabExpert = true });
        Assert.Contains("percentage", Assert.Single(expert.Properties, p => p.Key == "Measures").Value);
        var preview = Assert.Throws<ArgumentException>(() => doc.PreviewCrossTab(Grid(doc).Id, Rows, 0));
        Assert.Contains("as a percentage", preview.Message);
        var print = await Assert.ThrowsAsync<InvalidDataException>(() => Print(report));
        Assert.Contains("which total it divides by", print.Message);
    }

    [Fact]
    public async Task AStoredColumnPercentageLeavesTheOtherMeasureAlone()
    {
        byte[] report = CrossTabLevelTests.ColumnPercentage(Invoice);
        Assert.Equal([["Current", "50.62", "172.73", "65.22"], ["Late", "49.38", "-72.73", "34.78"],
            ["Total", "100.00", "100.00", "100.00"]], Preview(report, 0));
        Assert.Equal(Preview(Invoice, 1), Preview(report, 1));
        string text = await Print(report);
        Assert.Contains("Current 50.62 172.73 65.22\n1 1 2", text);
        Assert.Contains("Late 49.38 -72.73 34.78\n2 1 3", text);
        Assert.Contains("Total 100.00 100.00 100.00\n3 2 5", text);
    }

    [Fact]
    public async Task AStoredColumnPercentageInAGroupFooterCannotUseTheWholeReport()
    {
        byte[] report = CrossTabLevelTests.ColumnPercentage(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAgingGroupFooter.rpt")));
        var rows = JsonSerializer.Deserialize<JsonElement>("""
            [{"@AgingBucket":"Current","name":"East","currency_code":"A","amount_net":1,"amount_gross":10,"invoice_id":1},
             {"@AgingBucket":"Late","name":"East","currency_code":"A","amount_net":2,"amount_gross":30,"invoice_id":2},
             {"@AgingBucket":"Current","name":"East","currency_code":"B","amount_net":3,"amount_gross":40,"invoice_id":3},
             {"@AgingBucket":"Late","name":"East","currency_code":"B","amount_net":4,"amount_gross":10,"invoice_id":4}]
            """);
        var preview = Assert.Throws<ArgumentException>(() => Preview(report, 0));
        Assert.Contains("report header or report footer", preview.Message);
        var print = await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(report, rows));
        Assert.Equal(preview.Message, print.Message);
    }

    // The group percentage form alone leaves a grid's Sum unscaled.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AGroupPercentageFlagHasNoEffectInAGrid(byte group)
    {
        byte[] report = Replace(Invoice, 127, record =>
        {
            Assert.True(NativeDatabaseFields.Nested(record.Data, 126, out var body));
            var value = NativeControlWriter.Frame(126, [..body[..^4], 0, 1, 0, group, 0, 0]);
            return NativeControlWriter.Frame(127, [..value, ..record.Data[(8 + body.Length)..]]);
        });
        AssertSums(report);
        AssertPrintedSums(await Print(report));
    }

    // Rewrite the first record of one kind.
    private static byte[] Replace(byte[] report, int tag, Func<TslvRecord, byte[]> rewrite) => NativeReportFixture.ReplaceContents(report, "", envelope =>
    {
        var payload = ContentsCodec.Decode(envelope);
        var record = TslvReader.ReadAll(payload).First(r => r.Tag == tag);
        byte[] result = [..payload.AsSpan(0, record.StreamOffset), ..rewrite(record), ..payload.AsSpan(record.StreamOffset + 8 + record.Data.Length)];
        TextRecord.ValidateFrames(result);
        return ContentsCodec.Encode(result, envelope);
    });

    [Theory]
    [InlineData("one summary", "belongs to another object")]
    [InlineData("every summary", "belongs to another object")]
    [InlineData("no owner", "Cannot find the stored definition")]
    [InlineData("group summary", "Cannot find the stored definition")]
    public async Task ASummaryFromElsewhereIsRefused(string damage, string reason)
    {
        byte[] report = Edit(Invoice, (payload, records) =>
        {
            var summaries = records.Where(r => r.Tag == 127).ToArray();
            if (damage == "every summary")
                foreach (var summary in summaries) SetOwner(payload, summary, 92);
            else if (damage == "group summary")
                SetByte(payload, summaries[0], summaries[0].Data.Length - 3, summaries[0].Data[^3], 1);
            else SetOwner(payload, summaries[0], damage == "no owner" ? 0 : 92);
        });
        var doc = ReportDocument.Open(report);
        var preview = Assert.Throws<ArgumentException>(() => doc.PreviewCrossTab(Grid(doc).Id, Rows, 0));
        Assert.Contains(reason, preview.Message);
        var print = await Assert.ThrowsAsync<InvalidDataException>(() => Print(report));
        Assert.Contains(reason, print.Message);
    }

    // Move the whole grid to the report footer and give the report a detail list.
    private static byte[] FooterGrid(byte[] report)
    {
        var doc = ReportDocument.Open(report);
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith("Details", StringComparison.Ordinal));
        byte[] listed = doc.InsertControl(new("", details, "Field", "ListedInvoice", new(0, 0, 900, 220))
            { Binding = "invoice.invoice_id" });
        return NativeReportFixture.ReplaceContents(listed, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            int first = records.FindIndex(r => r.Tag == 185), last = records.FindIndex(first, r => r.Tag == 186);
            int footerEnd = records.FindLastIndex(r => r.Tag == 144);
            Assert.True(first >= 0 && last > first && footerEnd > last);
            int start = records[first].StreamOffset, end = records[last + 1].StreamOffset,
                target = records[footerEnd].StreamOffset;
            byte[] moved = [.. payload[..start], .. payload[end..target], .. payload[start..end], .. payload[target..]];
            TextRecord.ValidateFrames(moved);
            return ContentsCodec.Encode(moved, envelope);
        });
    }

    [Fact]
    public async Task AReportFooterGridPrintsAfterADetailList()
    {
        byte[] report = FooterGrid(Renumber(92));
        var doc = ReportDocument.Open(report);
        var footer = Assert.Single(doc.Layout.Sections, s => s.Objects.Any(o => o.CrossTab != null));
        Assert.StartsWith("Report footer", footer.Name);
        string text = await Print(report);
        AssertPrintedSums(text);
        Assert.True(text.IndexOf("\n5\n", StringComparison.Ordinal) < text.IndexOf("Total 20.25", StringComparison.Ordinal));
        Assert.DoesNotContain("PageNumber", text);
    }

    [Fact]
    public async Task AReportFooterGridIsAbsentWithoutRecords()
    {
        string text = await Print(FooterGrid(Renumber(92)), "[]");
        Assert.DoesNotContain("Total", text);
    }

    [Fact]
    public async Task GridCellsKeepTheirSavedSeparators()
    {
        var doc = ReportDocument.Open(Renumber(92));
        string gridId = Grid(doc).Id;
        // The first value in each of the four cells is the amount.
        var cells = doc.Layout.Sections.SelectMany(s => s.Objects)
            .Where(o => o.GridId == gridId && o.Text.StartsWith("Sum of ", StringComparison.Ordinal))
            .Select(o => o.FormatIndex!.Value).ToArray();
        Assert.Equal(4, cells.Length);
        byte[] report = Renumber(92);
        foreach (int cell in cells)
            report = ReportDocument.Open(report).SetObjectFormat(new(new("", cell) { FormatDialog = true },
            [
                new("SystemDefaults", "false"), new("Thousands", "true"),
                new("ThousandsSymbol", "."), new("DecimalSymbol", ",")
            ]));
        const string rows = """[{"@AgingBucket":"Current","name":"East","amount_gross":1234.5,"invoice_id":1}]""";
        var saved = ReportDocument.Open(report);
        Assert.Equal(["Total", "1.234,50", "1.234,50"], saved.PreviewCrossTab(Grid(saved).Id, rows, 0).Rows[^1]);
        string text = await Print(report, rows);
        Assert.Contains("Total 1.234,50 1.234,50", text);
        Assert.DoesNotContain("1,234.50", text);
    }
}
