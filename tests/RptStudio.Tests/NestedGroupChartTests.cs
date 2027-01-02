using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Tests;

[InvariantCulture]
public sealed class NestedGroupChartTests
{
    private const string Amount = "ledger.amount";

    // Willow (11050) outranks Birch (9500) only if both identical January rows count.
    // Alder (8000) has a month of its own. Neither its caption nor April should print.
    private static readonly JsonElement Rows = JsonSerializer.SerializeToElement(new[]
    {
        new { id = 2, region = "Birch", posted = "2025-03-09", amount = 9000 },
        new { id = 1, region = "Alder", posted = "2025-04-12", amount = 8000 },
        new { id = 3, region = "Willow", posted = "2025-10-01", amount = 50 },
        new { id = 3, region = "Willow", posted = "2025-01-11", amount = 5000 },
        new { id = 2, region = "Birch", posted = "2025-02-05", amount = 300 },
        new { id = 3, region = "Willow", posted = "2025-02-23", amount = 1000 },
        new { id = 2, region = "Birch", posted = "2025-01-30", amount = 150 },
        new { id = 2, region = "Birch", posted = "2025-02-27", amount = 50 },
        new { id = 3, region = "Willow", posted = "2025-01-11", amount = 5000 }
    });

    [Fact]
    public async Task MonthlySumsRepeatInRankedGroupOrder()
    {
        var printed = await PrintedReport.RenderAsync(Report("Sum"), Rows);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var words = pdf.GetPage(1).GetWords().OrderByDescending(w => w.BoundingBox.Bottom)
            .ThenBy(w => w.BoundingBox.Left).ToArray();
        var months = words.Select(w => w.Text).Where(t => Regex.IsMatch(t, @"^\d+/\d{4}$")).ToArray();
        string[] expected = ["1/2025", "2/2025", "10/2025", "1/2025", "2/2025", "3/2025"];
        Assert.Equal(expected, months);
        var page = pdf.GetPage(1);
        var bars = page.Paths.Where(p => p.IsFilled).Select(p => p.GetBoundingRectangle()!.Value)
            .Where(r => r.Width > 12 && r.Height > 12).OrderBy(r => r.Left).ToArray();
        double[] sums = [10000, 1000, 50, 150, 350, 9000];
        Assert.Equal(sums.Length, bars.Length);
        for (int i = 0; i < bars.Length; i++)
        {
            // Three equal log intervals between 10 and 10000.
            Assert.InRange(Math.Abs(bars[i].Height / bars[0].Height - (Math.Log10(sums[i]) - 1) / 3), 0, 0.001);
            Assert.Contains(page.Paths, p => p.IsStroked && p.GetBoundingRectangle() is { } stroke &&
                Math.Abs(stroke.Left - bars[i].Left) < 0.2 && Math.Abs(stroke.Height - bars[i].Height) < 0.2);
        }
        Assert.Equal(["Willow", "Birch"], words.Where(w => w.Text is "Willow" or "Birch" or "Alder")
            .OrderBy(w => w.BoundingBox.Left).Select(w => w.Text));
        Assert.Empty(printed.Warnings);
    }

    [Fact]
    public async Task MonthlySumsFollowTheLowestGroupsWhenRankingFromTheBottom()
    {
        var printed = await PrintedReport.RenderAsync(Report("Sum", bottom: true), Rows);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = pdf.GetPage(1);
        var words = page.GetWords().OrderByDescending(w => w.BoundingBox.Bottom).ThenBy(w => w.BoundingBox.Left).ToArray();
        Assert.Equal(["Alder", "Birch"], words.Where(w => w.Text is "Willow" or "Birch" or "Alder")
            .OrderBy(w => w.BoundingBox.Left).Select(w => w.Text));
        Assert.Equal(["4/2025", "1/2025", "2/2025", "3/2025"], words.Select(w => w.Text).Where(t => Regex.IsMatch(t, @"^\d+/\d{4}$")));
        Assert.Empty(printed.Warnings);
    }

    [Fact]
    public async Task OnlyEqualFirstDatesShareASeriesAcrossGroups()
    {
        var rows = JsonSerializer.SerializeToElement(new[]
        {
            new { id = 1, region = "Dale", posted = "2025-01-16", amount = 100 },
            new { id = 2, region = "Hill", posted = "2025-01-16", amount = 200 },
            new { id = 1, region = "Dale", posted = "2025-01-06", amount = 300 },
            new { id = 1, region = "Dale", posted = "2025-02-01", amount = 20 },
            new { id = 2, region = "Hill", posted = "2025-02-02", amount = 50 }
        });
        var printed = await PrintedReport.RenderAsync(Report("Sum"), rows);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = pdf.GetPage(1);
        var months = page.GetWords().Select(w => w.Text).Where(t => Regex.IsMatch(t, @"^\d+/\d{4}$")).ToArray();
        Assert.Single(months, m => m == "1/2025");
        Assert.Equal(2, months.Count(m => m == "2/2025"));
        Assert.Equal(4, page.Paths.Count(p => p.IsFilled && p.GetBoundingRectangle() is { Width: > 12, Height: > 12 }));
    }

    [Fact]
    public async Task NonpositiveMonthKeepsTheIncompleteWarning()
    {
        var rows = JsonSerializer.SerializeToElement(new[]
        {
            new { id = 1, region = "Hill", posted = "2025-02-12", amount = -100 },
            new { id = 1, region = "Hill", posted = "2025-02-14", amount = 100 },
            new { id = 2, region = "Lake", posted = "2025-01-03", amount = 1500 }
        });
        var printed = await PrintedReport.RenderAsync(Report("Sum"), rows);
        Assert.Contains(printed.Warnings, w => w.Contains("MonthlyChart") && w.Contains("incomplete"));
    }

    [Fact]
    public async Task UnsupportedMonthlyAverageStillWarns()
    {
        var printed = await PrintedReport.RenderAsync(Report("Average"), Rows);
        Assert.Contains("The chart \"MonthlyChart\" uses multiple group levels. It may be missing or incomplete in this PDF.",
            printed.Warnings);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AdditionalDrawingOptionsKeepTheWarning(int option)
    {
        var printed = await PrintedReport.RenderAsync(Report("Sum", option), Rows);
        Assert.Contains(printed.Warnings, w => w.Contains("MonthlyChart") && w.Contains("incomplete"));
    }

    private static byte[] Report(string function, int? drawingOption = null, bool bottom = false)
    {
        var doc = ReportDocument.Open(Table());
        doc = ReportDocument.Open(doc.InsertControl(new("", 2, "Field", "DetailDate", new(0, 0, 3000, 220))
            { Binding = "ledger.posted" }));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "ledger.id", "Ascending", Amount)));
        Assert.Contains("ledger.posted", doc.Layout.GroupDateFields);
        doc = ReportDocument.Open(doc.InsertGroup(new("", "ledger.posted", "Ascending") { Interval = "Monthly" }));
        doc = ReportDocument.Open(doc.InsertGroupSummary(new(doc.Layout.Groups[1].Id, Amount, function)));
        // Hide the generated group names so only the chart can supply the labels.
        foreach (var group in doc.Layout.Groups)
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: group.HeaderSection), [new("SectionSuppress", "true")])));
        var report = doc.InsertControl(new("", ChartAuthoringTests.Section(doc, "Report header"), "Chart", "MonthlyChart",
            new(0, 0, 9600, 5400)) { Chart = new("Bar", "ledger.id", [new(Amount)]) });
        report = TopNPrintTests.Rank(DescribeOuterGroup(report), 2, bottom: bottom);
        report = NativeReportFixture.ReplaceContents(report, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            var source = records.Single(r => r.Tag == 284);
            var layout = records.Single(r => r.Tag == 289);
            var labels = NativeChart.Captions("ledger.id", [(Amount, function)]);
            var definition = NativeChart.Definition(ChartTypes.Find("Bar")!, labels, 1, true);
            if (drawingOption is int option)
            {
                // Skip the two style ordinals, captions, faces and axis settings.
                int at = 2;
                for (int i = 0; i < 16; i++)
                    at += 4 + System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(definition.AsSpan(at));
                at += 12 + 48 + 9 + 12;
                Assert.Equal(0, definition[at + option]);
                definition[at + option] = 1; // series colour, data labels or viewing angle
            }
            // Source group zero, one pool-2 reference to the inner group's summary.
            int slot = records.Where(r => r.Tag == 127).ToList().FindIndex(r => r.Data is [.., 0, 1, 0, 2]);
            Assert.True(slot >= 0);
            return ContentsCodec.Encode([..payload[..source.StreamOffset], ..Frame(284, [0, 0, 1, 0, 1]),
                ..Frame(287, [..Int32(0), ..UInt16(1), ..String($"{function} of {Amount}"), 2, ..UInt16(slot), ..Int32(2)]),
                ..Frame(288, []), ..Frame(285, []), ..Frame(289, definition),
                ..payload[(layout.StreamOffset + 8 + layout.Data.Length)..]], envelope);
        });
        var saved = ReportDocument.Open(report).Layout;
        var chart = saved.Sections.SelectMany(s => s.Objects).Single(o => o.Chart != null).Chart!;
        Assert.Equal(function == "Sum" ? Amount : null, chart.NestedSumField);
        var groups = saved.Groups;
        Assert.Equal("ledger.region", groups[0].CaptionField);
        Assert.True(groups[0].Ranking is { Count: 2, Discard: true, Summary.Operation: 0 });
        Assert.Equal(bottom, groups[0].Ranking!.Bottom);
        Assert.Equal("Monthly", groups[1].Interval);
        Assert.Equal("Ascending", groups[1].Order);
        return report;
    }

    // The generated group name formula points at the description column, while ranking uses the ID.
    private static byte[] DescribeOuterGroup(byte[] report)
    {
        const string name = "GroupNameFormula";
        report = TopNPrintTests.Script(report, name, "{ledger.region}");
        return NativeReportFixture.ReplaceContents(report, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            var formula = NativeFormula.Read(payload, records).OfType<NativeFormula>().Single(f => f.Name == name);
            var definition = Frame(113, [..String(name), 11, ..UInt16(40), ..String(""), ..Int32(80)]);
            var body = Frame(118, [..definition, ..UInt16(1), ..formula.Dependencies.Single().Entry,
                ..String("ToText ({ledger.region})"), 9, 0, ..UInt16(1), ..new byte[16]]);
            var marker = String("@Group #1 Order");
            var condition = records.Single(r => r.Tag == 229 && r.Data.AsSpan().IndexOf(marker) >= 0);
            var data = condition.Data;
            int at = data.AsSpan().IndexOf(marker) + marker.Length + 3 + 12;
            data[at + 8 + 2 + 8 + 8] = 1;
            var named = Frame(229, [..data[..at], ..String("@" + name), 1, ..UInt16(formula.Ordinal), ..data[(at + 8)..]]);
            return ContentsCodec.Encode(NativeFieldPool.Splice(payload, [
                (formula.Wrapper.StreamOffset, formula.End, Frame(119, [..body, ..Int32(0)])),
                (condition.StreamOffset, condition.StreamOffset + 8 + data.Length, named)]), envelope);
        });
    }

    // The offline table editor lacks Date. Give posted the eight-byte DateTime type in both native streams.
    private static byte[] Table()
    {
        TableColumn[] fields = [new("id", TableColumnType.Integer), new("region", TableColumnType.Text),
            new("posted", TableColumnType.Number), new("amount", TableColumnType.Number)];
        var table = new NativeTableSession("ledger", fields);
        var original = table.Declarations();
        table.Columns[2] = table.Columns[2] with { Type = 15 };
        var report = NativeReportFixture.ReplaceContents(ReportDocument.CreateFromTable("ledger", fields), "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            int offset = payload.AsSpan().IndexOf(original);
            Assert.True(offset >= 0);
            table.Declarations().CopyTo(payload, offset);
            return ContentsCodec.Encode(payload, envelope);
        });
        using var file = new MemoryStream();
        file.Write(report);
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        using (var query = root.OpenStream("QESession"))
        {
            byte[] header = new byte[38];
            query.ReadExactly(header);
            query.SetLength(0);
            query.Position = 0;
            query.Write(ContentsCodec.EncodeQuerySession(table.Encode(), header));
        }
        return file.ToArray();
    }
}
