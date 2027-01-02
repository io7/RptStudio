using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using Microsoft.Data.Sqlite;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Tests.ChartAuthoringTests;

namespace RptStudio.Tests;

public sealed class UnprintedChartDataTests
{
    private static byte[] UnlinkedReport()
    {
        var bytes = DataSetReportTests.CreateTwoTableReport(TableJoinType.Inner, withGroupAndTotals: false);
        // Keep the fixture's source and both table declarations. Replace its one link
        // with the empty link list written by NativeTableSession.Encode.
        var envelope = NativeReportFixture.StreamBytes(bytes, name: "QESession");
        int budget = ContentsCodec.MaxPayloadSize;
        var payload = ContentsCodec.DecodeQuerySession(envelope, ref budget);
        var graph = TslvReader.ReadAll(payload).First();
        Assert.Equal(1, graph.Tag);
        const int sourceStart = 8; // Graph ID and source count.
        var source = TslvReader.ReadAll(graph.Data[sourceStart..]).First();
        Assert.Equal(2, source.Tag);
        int sourceEnd = sourceStart + 8 + source.Data.Length;
        Assert.Equal(1, graph.ReadInt32BE(sourceEnd));
        var unlinked = NativeFieldPool.Frame(graph.Tag, graph.Schema, [..graph.Data[..sourceEnd], ..new byte[12]]);
        var query = ContentsCodec.EncodeQuerySession([..unlinked, ..payload[(8 + graph.Data.Length)..]], envelope);
        using var file = new MemoryStream();
        file.Write(bytes);
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        using (var stream = root.OpenStream("QESession"))
        {
            stream.SetLength(0);
            stream.Position = 0;
            stream.Write(query);
        }

        var doc = ReportDocument.Open(file.ToArray());
        int details = Section(doc, "Details");
        while (doc.Layout.Sections[details].Objects.FirstOrDefault(o => o.Binding is "Buyers.Code" or "Buyers.Name" or "Lines.Name") is { } field)
            doc = ReportDocument.Open(doc.DeleteControl(field.Id));
        Assert.Equal("Lines.Amount", Assert.Single(doc.Layout.Sections[details].Objects).Binding);
        doc = ReportDocument.Open(doc.InsertControl(new("", details, "Text", "Marker", new(0, 0, 1500, 240)) { Text = "Item" }));
        doc = ReportDocument.Open(doc.SetScript(new("", "Grand", "Crystal", "String", "\"Total=\" & ToText(Sum({Lines.Amount}), 0)")));
        return doc.InsertControl(new("", Section(doc, "Report footer"), "Field", "GrandTotal", new(0, 0, 3000, 240))
            { Binding = "@Grand", BindingKind = "Formula" });
    }

    private static byte[] WithChart(byte[] report, bool gauge)
    {
        var doc = ReportDocument.Open(report);
        var bar = doc.InsertControl(new("", Section(doc, "Report header"), "Chart", "RegionalSales", new(0, 0, 7200, 4320))
            { Chart = new("Bar", "Buyers.Region", [new("Lines.Amount")]) });
        if (!gauge) return bar;

        var chart = Placed(ReportDocument.Open(bar)).Chart!;
        return NativeReportFixture.ReplaceContents(bar, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var layout = TslvReader.ReadAll(payload).Single(r => r.Tag == 289);
            // Same Gauge style and subtype as ChartWarningTests. Only the type changes.
            var replacement = NativeChart.Retype(layout, chart, new("Gauge", 12, 120));
            return ContentsCodec.Encode([..payload[..layout.StreamOffset], ..replacement,
                ..payload[(layout.StreamOffset + 8 + layout.Data.Length)..]], envelope);
        });
    }

    private static readonly JsonElement Tables = JsonSerializer.SerializeToElement(new
    {
        tables = new
        {
            Lines = new[] { new { Amount = 7 }, new { Amount = 13 } },
            Buyers = new[] { new { Region = "East" }, new { Region = "West" }, new { Region = "South" } }
        }
    });

    [Fact]
    public async Task WithoutTheChartOnlyLinesContributeToTheReport()
    {
        var report = UnlinkedReport();
        var model = RptParser.Parse(new MemoryStream(report)).Report!;
        Assert.Empty(model.TableLinks);
        Assert.False(model.ReadsTable("Buyers"));
        var result = await PrintedReport.RenderAsync(report, Tables);
        Assert.Empty(result.Warnings);
        AssertBody(result, 2, "Total=20");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JsonKeepsTheTableReadOnlyByTheChart(bool gauge)
    {
        var result = await PrintedReport.RenderAsync(WithChart(UnlinkedReport(), gauge), Tables);
        AssertChartReport(result, gauge);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SqliteRefreshKeepsTheTableReadOnlyByTheChart(bool gauge)
    {
        var folder = Directory.CreateTempSubdirectory("rptstudio-chart-data-");
        try
        {
            string path = Path.Combine(folder.FullName, "Sales.sqlite");
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    CREATE TABLE Lines(LineId INTEGER, BuyerId INTEGER, Name TEXT, Amount NUMERIC);
                    INSERT INTO Lines(Amount) VALUES (7), (13);
                    CREATE TABLE Buyers(BuyerId INTEGER, Code TEXT, Name TEXT, Region TEXT);
                    INSERT INTO Buyers(Region) VALUES ('East'), ('West'), ('South');
                    """;
                command.ExecuteNonQuery();
            }
            var result = await PrintedReport.RenderAsync(WithChart(UnlinkedReport(), gauge), default, sqlitePath: path);
            using var refreshed = JsonDocument.Parse(result.RefreshedData!);
            var tables = refreshed.RootElement.GetProperty("tables");
            Assert.Equal(2, tables.GetProperty("Lines").GetArrayLength());
            Assert.Equal(3, tables.GetProperty("Buyers").GetArrayLength());
            AssertChartReport(result, gauge);
        }
        finally { folder.Delete(true); }
    }

    private static void AssertChartReport(PrintedReport result, bool gauge)
    {
        if (gauge) Assert.Equal("RptStudio cannot print the Gauge chart \"RegionalSales\".", Assert.Single(result.Warnings));
        else Assert.Empty(result.Warnings);
        // Each of the three regions pairs with both lines, giving 3 * (7 + 13).
        var words = AssertBody(result, 6, "Total=60");
        foreach (string region in new[] { "East", "West", "South" })
            if (gauge) Assert.DoesNotContain(region, words);
            else Assert.Contains(region, words);
    }

    private static string[] AssertBody(PrintedReport result, int count, string total)
    {
        using var pdf = PdfDocument.Open(result.Pdf);
        var pages = pdf.GetPages().ToArray();
        Assert.Empty(pages.SelectMany(p => p.GetImages()));
        var words = pages.SelectMany(p => p.GetWords()).Select(w => w.Text).ToArray();
        Assert.Equal(count, words.Count(w => w == "Item"));
        Assert.Contains(total, words);
        return words;
    }
}
