using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class CrossTabCalculationTests
{
    private static readonly byte[] Original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));

    private static LayoutObject Grid(ReportDocument doc) =>
        Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.CrossTab != null);

    private static FormatTarget Expert(ReportDocument doc) => new("", Grid(doc).FormatIndex!.Value) { CrossTabExpert = true };

    [Theory]
    [InlineData("Average", "Avg", 1)]
    [InlineData("Variance", "Var", 2)]
    [InlineData("StandardDeviation", "StdDev", 3)]
    [InlineData("Maximum", "Max", 4)]
    [InlineData("Minimum", "Min", 5)]
    [InlineData("Count", "Count", 6)]
    [InlineData("PopulationVariance", "PopVar", 7)]
    [InlineData("PopulationStandardDeviation", "PopStdDev", 8)]
    [InlineData("DistinctCount", "DistinctCount", 9)]
    [InlineData("Median", "Median", 13)]
    [InlineData("Percentile", "Pth percentile (P = 50)", 14, 50)]
    [InlineData("NthLargest", "Nth largest (N = 2)", 15, 2)]
    [InlineData("NthSmallest", "Nth smallest (N = 2)", 16, 2)]
    [InlineData("Mode", "Mode", 17)]
    [InlineData("NthMostFrequent", "Nth most freq (N = 1)", 18, 1)]
    public void SaveTheCalculationTypeParameterAndNativeCaptions(string function, string prefix, int code, int parameter = 0)
    {
        var doc = ReportDocument.Open(Original);
        var target = Expert(doc);
        var changes = new List<PropertyEdit> { new("SummaryOperation0", function) };
        if (parameter > 0)
            changes.Add(new(code == 14 ? "SummaryPercentile0" : "SummaryRank0", parameter.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        byte[] saved = doc.SetObjectFormat(new(target, changes));
        var records = TslvReader.ReadAll(NativeReportFixture.Payload(saved));
        var summary = records.First(r => r.Tag == 127).ParseChildren().First(c => c.Tag == 126);
        var type = summary.ParseChildren().First(c => c.Tag == 113);
        int at = type.StreamOffset + 8 + type.Data.Length;
        Assert.Equal(code, summary.Data[at]);
        Assert.Equal(parameter, summary.ReadInt16BE(at + 2));
        Assert.Equal(code is 6 or 9 ? 4 : 6, type.Data[5]);
        Assert.Equal(code is 6 or 9 ? 4 : 8, type.ReadInt16BE(6));
        Assert.Equal(code is 6 or 9 ? 4 : 8, type.ReadInt32BE(13));
        var captions = records.Where(r => r.Tag == 161).Select(r => r.ParseChildren().First(c => c.Tag == 159))
            .Where(c => c.Data[^1] == 2 && c.Data[^2] == 0).Select(c =>
                c.ReadMutf8String(8 + c.ParseChildren().First().Data.Length, out _)).ToArray();
        Assert.Equal(4, captions.Length);
        Assert.All(captions, c => Assert.Equal(prefix + " of invoice.amount_gross" + (code == 15 ? " " : ""), c));
        var reopened = ReportDocument.Open(saved);
        Assert.Equal(function, Grid(reopened).CrossTab!.Measures[0].Function);
        Assert.Equal(saved, reopened.SetObjectFormat(new(target, changes)));
        var reverse = reopened.SetObjectFormat(new(target, [new("SummaryOperation0", "Sum")]));
        Assert.Equal(NativeReportFixture.Payload(Original), NativeReportFixture.Payload(reverse));
    }

    [Theory]
    [InlineData("Correlation", null, null)]
    [InlineData("Sum", "SummaryRank0", "2")]
    [InlineData("Median", "SummaryPercentile0", "50")]
    [InlineData("Percentile", "SummaryPercentile0", "-1")]
    [InlineData("Percentile", "SummaryPercentile0", "101")]
    [InlineData("Percentile", "SummaryPercentile0", "12.5")]
    [InlineData("NthLargest", "SummaryRank0", "0")]
    [InlineData("NthSmallest", "SummaryRank0", "65536")]
    [InlineData("NthMostFrequent", "SummaryRank0", "")]
    [InlineData("NthMostFrequent", "SummaryRank0", "1,1")]
    [InlineData("Average", "SummaryOperation1", "Sum")]
    [InlineData("Average", "SummaryOperation0", "Average")]
    [InlineData("Average", "SummaryOperation00", "Sum")]
    [InlineData("Average", "SuppressRowGrandTotals", "invalid")]
    public void InvalidChangesLeaveTheWholeGridAlone(string function, string? key, string? value)
    {
        var doc = ReportDocument.Open(Original);
        var target = Expert(doc);
        var edits = new List<PropertyEdit> { new("ShowGrid", "false"), new("SummaryOperation0", function) };
        if (key != null) edits.Add(new(key, value));
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, edits)));
        Assert.Equal(Original, doc.SetObjectFormat(new(target, [new("SummaryOperation0", "Sum")])));
        Assert.Equal("Sum", Grid(doc).CrossTab!.Measures[0].Function);
    }

    [Fact]
    public void ACustomPercentageCaptionKeepsThePlainSumsCalculationChoice()
    {
        // This synthetic grid has a valid percentage in the pool and the previous count caption in the cells.
        var report = ReportDocument.Open(CrossTabLevelTests.ColumnPercentage(Original, target: 1));
        var target = Expert(report);
        var sheet = report.InspectFormat(target).Properties;
        Assert.DoesNotContain(sheet, p => p.Key == "SummarizedField");
        Assert.Contains(sheet, p => p.Key == "SummaryOperation0");
        Assert.DoesNotContain(sheet, p => p.Key == "SummaryOperation1");
        var saved = report.SetObjectFormat(new(target, [new("SummaryOperation0", "Average")]));
        var measures = Grid(ReportDocument.Open(saved)).CrossTab!.Measures;
        Assert.Equal("Average", measures[0].Function);
        Assert.True(measures[1].ColumnPercentage);
    }

    [Fact]
    public void ChangingASavedPairCanDeclareTheNewNumericField()
    {
        var pair = NativeReportFixture.ReplaceContents(CrossTabLevelTests.ColumnPercentage(Original, target: 1), "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            foreach (var record in TslvReader.ReadAll(payload).Where(r => r.Tag == 161).Reverse())
            {
                var cell = record.ParseChildren().Single(c => c.Tag == 159);
                if (cell.Data[^1] != 2 || cell.Data[^2] != 1) continue;
                int end = 8 + cell.ParseChildren().First().Data.Length;
                var caption = NativeControlWriter.String("Percentage of Sum of invoice.amount_gross");
                var updated = NativeControlWriter.Frame(161, NativeControlWriter.Frame(159, [..cell.Data[..end], ..caption, ..cell.Data[^12..]]));
                payload = [..payload[..record.StreamOffset], ..updated, ..payload[(record.StreamOffset + 8 + record.Data.Length)..]];
            }
            return ContentsCodec.Encode(payload, envelope);
        });
        var report = ReportDocument.Open(pair);
        var target = Expert(report);
        int Count(byte[] file) => TslvReader.ReadAll(NativeReportFixture.Payload(file)).Count(r => r.Tag == 115);
        var edit = new ObjectFormatChange(target, [new("SummarizedField", "invoice.amount_net")]);
        var saved = report.SetObjectFormat(edit);
        var reopened = ReportDocument.Open(saved);
        Assert.Equal(Count(pair) + 1, Count(saved));
        Assert.Equal(saved, reopened.SetObjectFormat(edit));
        Assert.All(Grid(reopened).CrossTab!.Measures, m => Assert.Equal("invoice.amount_net", m.Field));
        var restored = reopened.SetObjectFormat(new(target, [new("SummarizedField", "invoice.amount_gross")]));
        Assert.Equal(Count(saved), Count(restored));
        static byte[][] Records(byte[] file) => TslvReader.ReadAll(NativeReportFixture.Payload(file))
            .Where(r => r.Tag is not 111 and not 115).Select(r => r.Data).ToArray();
        Assert.Equal(Records(pair), Records(restored));
    }

    [Fact]
    public void ACustomCellCaptionIsNeverOverwritten()
    {
        var bytes = NativeReportFixture.ReplaceContents(Original, "", envelope =>
        {
            var data = ContentsCodec.Decode(envelope);
            var record = TslvReader.ReadAll(data).First(r => r.Tag == 161 &&
                r.ParseChildren().First(c => c.Tag == 159).Data.AsSpan().IndexOf("Sum of "u8) >= 0);
            var inner = record.ParseChildren().First(c => c.Tag == 159);
            int position = record.StreamOffset + 8 + inner.StreamOffset + 8 + inner.Data.AsSpan().IndexOf("Sum of "u8);
            data[position] ^= (byte)('S' ^ 'X');
            return ContentsCodec.Encode(data, envelope);
        });
        var doc = ReportDocument.Open(bytes);
        var target = Expert(doc);
        Assert.Equal("Sum", Grid(doc).CrossTab!.Measures[0].Function);
        Assert.DoesNotContain(doc.InspectFormat(target).Properties, p => p.Key == "SummaryOperation0");
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("SummaryOperation0", "Count")])));
    }

    [Fact]
    public void ACalculationRequiresTheExpertAndACurrentValidBinding()
    {
        var doc = ReportDocument.Open(Original);
        var target = Expert(doc);
        var edit = new PropertyEdit("SummaryOperation0", "Variance");
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target with { CrossTabExpert = false }, [edit])));
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [edit with { Formula = "true" }])));
        var bytes = NativeReportFixture.ReplaceContents(Original, "", envelope =>
        {
            var data = ContentsCodec.Decode(envelope);
            var entry = TslvReader.ReadAll(data).First(r => r.Tag == 127);
            // A private extension in the otherwise empty final word of the 126.
            data[entry.StreamOffset + 8 + entry.Data.Length - 5] ^= 1;
            return ContentsCodec.Encode(data, envelope);
        });
        var extended = ReportDocument.Open(bytes);
        Assert.DoesNotContain(extended.InspectFormat(target).Properties, p => p.Key == "SummaryOperation0");
        Assert.Throws<ArgumentException>(() => extended.SetObjectFormat(new(target, [edit])));
        var styled = ReportDocument.Open(extended.SetObjectFormat(new(target, [new("SuppressRowGrandTotals", "true")])));
        Assert.False(Grid(styled).CrossTab!.Options.RowGrandTotals);
    }

    [Theory]
    [InlineData("NthSmallest", "SummaryRank0", "37", 37)]
    [InlineData("NthLargest", "SummaryRank0", "65535", 65535)]
    [InlineData("NthMostFrequent", "SummaryRank0", "2", 2)]
    [InlineData("Percentile", "SummaryPercentile0", "0", 0)]
    [InlineData("Percentile", "SummaryPercentile0", "100", 100)]
    public void ApplyStyleAndCalculationAsOneEditAndThenAdjustOnlyTheParameter(string operation, string key, string text, int number)
    {
        var doc = ReportDocument.Open(Original);
        var target = Expert(doc);
        var saved = doc.SetObjectFormat(new(target, [new("SummaryOperation0", operation), new(key, text),
            new("ShowGrid", "false"), new("SuppressRowGrandTotals", "true")]));
        var reopened = ReportDocument.Open(saved);
        var grid = Grid(reopened).CrossTab!;
        Assert.False(grid.Options.ShowGrid);
        Assert.False(grid.Options.RowGrandTotals);
        Assert.Equal(operation, grid.Measures[0].Function);
        Assert.Equal(number, grid.Measures[0].Parameter);
        Assert.Equal(text, reopened.InspectFormat(target).Properties.Single(p => p.Key == key).Value);
        var updated = ReportDocument.Open(reopened.SetObjectFormat(new(target, [new(key, "7")])));
        var result = Grid(updated).CrossTab!;
        Assert.Equal(7, result.Measures[0].Parameter);
        Assert.Equal(operation, result.Measures[0].Function);
        Assert.Equal(grid.Options, result.Options);
    }

    [Fact]
    public async Task ChangeOneCalculationAndItsFourCaptionsTogether()
    {
        var doc = ReportDocument.Open(Original);
        var target = Expert(doc);
        var props = doc.InspectFormat(target).Properties;
        var choice = Assert.Single(props, p => p.Key == "SummaryOperation0");
        Assert.Equal("Sum", choice.Value);
        Assert.Equal(16, choice.Choices!.Count);
        Assert.Equal("Distinct count of invoice.invoice_id", props.Single(p => p.Key == "Measures").Value);
        Assert.DoesNotContain(props, p => p.Value == "Sum of invoice.amount_gross");
        Assert.DoesNotContain(props, p => p.Key == "SummaryOperation1");
        var bytes = doc.SetObjectFormat(new(target, [new("SummaryOperation0", "Average")]));
        var reopened = ReportDocument.Open(bytes);
        var grid = Grid(reopened);
        Assert.Equal("Average", grid.CrossTab!.Measures[0].Function);
        Assert.Equal("DistinctCount", grid.CrossTab.Measures[1].Function);
        var before = TslvReader.ReadAll(NativeReportFixture.Payload(Original));
        var after = TslvReader.ReadAll(NativeReportFixture.Payload(bytes));
        Assert.Equal(before.Count, after.Count);
        var changed = before.Zip(after).Where(pair => !pair.First.Data.SequenceEqual(pair.Second.Data)).ToArray();
        Assert.Equal(new[] { 127, 161, 161, 161, 161 }, changed.Select(p => (int)p.Second.Tag));
        foreach (var pair in changed.Skip(1))
        {
            var old = pair.First.ParseChildren().First(c => c.Tag == 159);
            var next = pair.Second.ParseChildren().First(c => c.Tag == 159);
            Assert.Equal(old.ParseChildren().First().Data, next.ParseChildren().First().Data);
            Assert.Equal(old.Data[^12..], next.Data[^12..]);
            Assert.True(next.Data.AsSpan().IndexOf("Avg of invoice.amount_gross\0"u8) >= 0);
        }
        const string json = """
            [{"@AgingBucket":"Current","name":"East","amount_gross":10,"invoice_id":1},
             {"@AgingBucket":"Current","name":"East","amount_gross":2,"invoice_id":2}]
            """;
        Assert.Equal("6.00", reopened.PreviewCrossTab(grid.Id, json).Rows[^1][^1]);
        using var data = JsonDocument.Parse(json);
        var output = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Empty(output.Warnings);
        Assert.Contains("Total 6.00 6.00\n2 2", PrintedReport.ReadPage(output.Pdf, 1).Text.ReplaceLineEndings("\n"));
        var restored = reopened.SetObjectFormat(new(target, [new("SummaryOperation0", "Sum")]));
        Assert.Equal(NativeReportFixture.Payload(Original), NativeReportFixture.Payload(restored));
    }
}
