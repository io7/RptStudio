using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class SavedRowsTests
{
    private static byte[] Report(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    [Fact]
    public void SavedRowReaderPreservesItsDiagnosticWhenChildRowsUsedTheBudget()
    {
        int remaining = 1;
        ulong fuel = 500_000_000;
        var blank = ReportDocument.CreateBlank();
        var error = Assert.Throws<InvalidDataException>(() => SavedPreviewData.ReadRows(blank, ref fuel, ref remaining));
        Assert.Contains("no saved rows", error.Message);
        Assert.Equal(1, remaining);
    }

    [SavedOrdersTest(child: true)]
    public void OnlySuccessfulSavedRowArraysConsumeTheSharedByteBudget()
    {
        var child = Report("SavedChildLines.rpt");
        int budget = PrintData.MaxJsonBytes;
        ulong fuel = 500_000_000;
        using var rows = SavedPreviewData.ReadRows(child, ref fuel, ref budget);
        int bytes = System.Text.Encoding.UTF8.GetByteCount(rows.RootElement.GetRawText());
        Assert.Equal(PrintData.MaxJsonBytes - bytes, budget);
        budget = bytes - 1;
        var error = Assert.Throws<InvalidDataException>(() => SavedPreviewData.ReadRows(child, ref fuel, ref budget));
        Assert.Contains("8 MiB", error.Message);
        Assert.Equal(bytes - 1, budget);
        budget = bytes;
        using var exact = SavedPreviewData.ReadRows(child, ref fuel, ref budget);
        Assert.Equal(0, budget);
        Assert.Equal(rows.RootElement.GetRawText(), exact.RootElement.GetRawText());
    }

    [Fact]
    public async Task ReportWithoutRowsAndUnreadableCacheHaveDifferentOutcomes()
    {
        using var data = JsonDocument.Parse("[]");
        var empty = await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(ReportDocument.CreateBlank(), data.RootElement, useSavedRows: true));
        var incomplete = await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(Report("ProductCatalog.rpt"), data.RootElement, useSavedRows: true));
        Assert.Contains("no saved rows", empty.Message);
        Assert.Contains("complete saved row set is unavailable", incomplete.Message);
    }

    [Fact]
    public async Task RefusesAPartialPreviewForDataBoundSubreports()
    {
        using var data = JsonDocument.Parse("[]");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(Report("LinkedSubreport.rpt"), data.RootElement, useSavedRows: true));
        Assert.Contains("data-bound subreports", error.Message);
    }

    [SavedOrdersTest(child: true), InvariantCulture]
    public async Task ParentAndChildReadTheirOwnNativeCachesAndReplayTheSixMonthlyPages()
    {
        var original = ControlTests.CreateSavedSubreport(Report("SavedOrders.rpt"), Report("SavedChildLines.rpt"));
        var previous = JsonSerializer.Deserialize<JsonElement>("""
            {"rows":[{"old":1}],"subreports":{"old":[]},"tables":{"old":[]},"reportDate":"2026-02-10",
             "reportTime":"15:23:11","parameters":{},"subreportParameters":{"/7":{}},"server":"discard"}
            """);
        var result = await PrintedReport.RenderAsync(original, previous, useSavedRows: true);
        Assert.Equal(30, result.SavedRowCount);
        Assert.Equal(new SavedSubreportCounts(1, 3), result.SavedSubreports);
        Assert.Equal("Loaded 30 main rows and 3 rows from 1 subreport.", result.SavedRowsMessage);
        using var data = JsonDocument.Parse(result.RefreshedData!);
        var input = data.RootElement;
        Assert.Equal("2026-02-10", input.GetProperty("reportDate").GetString());
        Assert.Equal(["reportDate", "reportTime", "parameters", "subreportParameters", "subreports", "rows"],
            input.EnumerateObject().Select(p => p.Name));
        Assert.Empty(input.GetProperty("subreportParameters").GetProperty("/7").EnumerateObject());
        Assert.Equal("15:23:11", input.GetProperty("reportTime").GetString());
        Assert.Empty(input.GetProperty("parameters").EnumerateObject());
        Assert.Equal(Enumerable.Range(1,30), input.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("orders.id").GetInt32()));
        var childRows = Assert.Single(input.GetProperty("subreports").EnumerateObject());
        Assert.Equal("/7", childRows.Name);
        Assert.Equal(["R1", "R2", "R3"], childRows.Value.EnumerateArray().Select(row => row.GetProperty("underlay_probe1.row_label").GetString()));
        var replay = await PrintedReport.RenderAsync(original, input);
        for (int i = 1; i <= 6; i++)
        {
            var page = PrintedReport.ReadPage(result.Pdf, i);
            Assert.Equal(6, page.Count);
            Assert.Equal(page.Text, PrintedReport.ReadPage(replay.Pdf, i).Text);
            Assert.Contains($"{i}/2024", page.Text);
            if (i == 6) Assert.Matches(@"(?s)R1.*R2.*R3", page.Text);
        }
        Assert.Equal(original, ReportDocument.Open(original).SaveCopy(new Dictionary<string,string>()));
    }

    [SavedOrdersTest(child: true)]
    public async Task DataFreeParentReadsNestedSavedReportsWithMatchingFieldNames()
    {
        var lines = Report("SavedChildLines.rpt");
        var nested = ControlTests.CreateSavedSubreport(lines, lines, 8);
        var cover = ControlTests.CreateSavedSubreport(ReportDocument.CreateBlank(), nested);
        var print = await PrintedReport.RenderAsync(cover, default, useSavedRows: true);
        Assert.Equal(0, print.SavedRowCount);
        Assert.Equal(new SavedSubreportCounts(2, 6), print.SavedSubreports);
        using var data = JsonDocument.Parse(print.RefreshedData!);
        var children = data.RootElement.GetProperty("subreports");
        Assert.Equal(3, children.GetProperty("/7").GetArrayLength());
        Assert.Equal(3, children.GetProperty("/7/8").GetArrayLength());
    }

    [SavedOrdersTest(child: true)]
    public async Task TwoPlacementsCountOneSavedCacheAndPrintItTwice()
    {
        var file = ControlTests.CreateSavedSubreport(ReportDocument.CreateBlank(), Report("SavedChildLines.rpt"), repeat: true);
        var print = await PrintedReport.RenderAsync(file, default, useSavedRows: true);
        Assert.Equal(new SavedSubreportCounts(1, 3), print.SavedSubreports);
        using var data = JsonDocument.Parse(print.RefreshedData!);
        Assert.Single(data.RootElement.GetProperty("subreports").EnumerateObject());
        var first = PrintedReport.ReadPage(print.Pdf, 1);
        string text = string.Join("\n", Enumerable.Range(1, first.Count).Select(i => PrintedReport.ReadPage(print.Pdf, i).Text));
        Assert.Equal(3, text.Split("REPORTFTR").Length);
        Assert.Equal(3, text.Split("R3").Length);
    }

    [SavedOrdersTest(child: true)]
    public async Task DistinctStoragesWithTheSameReportAndPlacementNamePrintTheirOwnRows()
    {
        var lines = Report("SavedChildLines.rpt");
        var first = ControlTests.CreateSavedSubreport(ReportDocument.CreateBlank(), lines);
        var both = ControlTests.CreateSavedSubreport(first, lines, 8);
        var data = JsonSerializer.Deserialize<JsonElement>("""
            {"rows":[],"subreports":{
              "/7":[{"underlay_probe1.batch":"A","underlay_probe1.row_label":"First"}],
              "/8":[{"underlay_probe1.batch":"B","underlay_probe1.row_label":"Second"}]}}
            """);
        var print = await PrintedReport.RenderAsync(both, data);
        var page = PrintedReport.ReadPage(print.Pdf, 1);
        string text = string.Join("\n", Enumerable.Range(1, page.Count).Select(i => PrintedReport.ReadPage(print.Pdf, i).Text));
        Assert.Equal(2, text.Split("First").Length);
        Assert.Equal(2, text.Split("Second").Length);
    }

    [Fact]
    public async Task UnreadableChildDesignKeepsTheOfflineLoadFromSucceedingPartway()
    {
        var bytes = NativeReportFixture.ReplaceContents(ControlTests.Fixture(), "Subdocument 7", data => { data[0] = 37; return data; });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(bytes, default, useSavedRows: true));
        Assert.Contains("/7", error.Message);
    }

    [SavedOrdersTest, InvariantCulture]
    public async Task ReopensThirtyNativeSavedRowsOfflineAndStartsEachMonthOnItsOwnPage()
    {
        var original = Report("SavedOrders.rpt");
        using var previous = JsonDocument.Parse("""{"reportDate":"2026-01-02","parameters":{},"rows":[]}""");
        var result = await PrintedReport.RenderAsync(original, previous.RootElement, useSavedRows: true);
        Assert.Equal(30, result.SavedRowCount);
        using var data = JsonDocument.Parse(result.RefreshedData!);
        Assert.Equal("2026-01-02", data.RootElement.GetProperty("reportDate").GetString());
        Assert.Equal("{}", data.RootElement.GetProperty("parameters").GetRawText());
        var rows = data.RootElement.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(Enumerable.Range(1,30), rows.Select(row => row.GetProperty("orders.id").GetInt32()));
        Assert.Equal(new DateTime(2024, 1, 3), rows[0].GetProperty("orders.created_at").GetDateTime());
        Assert.Equal(new DateTime(2024, 6, 29), rows[^1].GetProperty("orders.created_at").GetDateTime());
        var replay = await PrintedReport.RenderAsync(original, data.RootElement);
        for (int page = 1; page <= 6; page++)
        {
            var printed = PrintedReport.ReadPage(result.Pdf, page);
            Assert.Equal(6, printed.Count);
            // The first page carries the legend and category labels before the group heading.
            string[] dates = Enumerable.Range(1, 6).Select(n => $"{n}/2024").ToArray();
            string[] expected = page == 1 ? [.. dates, .. dates, dates[0]] : [dates[page - 1]];
            Assert.Equal(expected, Regex.Matches(printed.Text, @"\b\d{1,2}/2024\b").Select(m => m.Value));
            Assert.DoesNotContain($"2024-{page:00}", printed.Text);
            Assert.Equal(printed.Text, PrintedReport.ReadPage(replay.Pdf, page).Text);
        }
        Assert.Equal(original, ReportDocument.Open(original).SaveCopy(new Dictionary<string,string>()));
    }
}

// The public synthetic upstream report is a test input. CI stages it from its pinned digest.
public sealed class SavedOrdersTestAttribute : FactAttribute
{
    public SavedOrdersTestAttribute(bool child = false)
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "SavedOrders.rpt")) ||
            child && !File.Exists(Path.Combine(AppContext.BaseDirectory, "SavedChildLines.rpt")))
            Skip = "Run node tools/get-saved-rows-fixture.cjs --inputs once, then rebuild the tests.";
    }
}
