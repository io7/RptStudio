using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class SavedRowsTests
{
    private static byte[] Report(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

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

    [SavedOrdersTest]
    public async Task ReopensThirtyNativeSavedRowsOfflineAndExportsThreePairsOfMonths()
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
        for (int page = 1; page <= 3; page++)
        {
            var printed = PrintedReport.ReadPage(result.Pdf, page);
            Assert.Equal(3, printed.Count);
            Assert.Contains($"2024-{2 * page - 1:00}", printed.Text);
            Assert.Contains($"2024-{2 * page:00}", printed.Text);
            Assert.Equal(printed.Text, PrintedReport.ReadPage(replay.Pdf, page).Text);
        }
        Assert.Equal(original, ReportDocument.Open(original).SaveCopy(new Dictionary<string,string>()));
    }
}

// The public synthetic upstream report is a test input. CI stages it from its pinned digest.
public sealed class SavedOrdersTestAttribute : FactAttribute
{
    public SavedOrdersTestAttribute()
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "SavedOrders.rpt")))
            Skip = "Run node tools/get-saved-rows-fixture.cjs once, then rebuild the tests.";
    }
}
