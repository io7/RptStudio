using System.Text.Json;
using RptStudio.Core;
using RptStudio.Core.Legacy85;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests.Legacy85;

public sealed class RecordNumberPrintTests
{
    private static byte[] Orders(bool grouped = false)
    {
        var archive = new LegacyArchiveWriter(grouped: grouped, groupOrder: grouped) { RecordNumber = true }.Report();
        return LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade).Bytes;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetailsNumberTheSelectedRowsInPrintOrderAcrossGroups(bool grouped)
    {
        var data = JsonSerializer.SerializeToElement(new[]
        {
            new { Customer = 42, Amount = 88 },
            new { Customer = 0, Amount = 999 },
            new { Customer = 10, Amount = 55 },
            new { Customer = 10, Amount = 77 }
        });
        var print = await PrintedReport.RenderAsync(Orders(grouped), data);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.DoesNotContain("999", text);
        var lines = text.Split('\n', StringSplitOptions.TrimEntries);
        Assert.Contains("10 55 1", lines);
        Assert.Contains("10 77 2", lines);
        Assert.Contains("42 88 3", lines);
    }

    [Fact]
    public async Task NumberingContinuesOnLaterPages()
    {
        var data = JsonSerializer.SerializeToElement(Enumerable.Range(1, 120).Select(i => new { Customer = 10, Amount = i + 30 }));
        var print = await PrintedReport.RenderAsync(Orders(), data);
        var first = PrintedReport.ReadPage(print.Pdf, 1);
        Assert.True(first.Count > 1);
        var lines = Enumerable.Range(1, first.Count)
            .SelectMany(page => PrintedReport.ReadPage(print.Pdf, page).Text.Split('\n', StringSplitOptions.TrimEntries))
            .Where(line => line.StartsWith("10 ", StringComparison.Ordinal));
        Assert.Equal(Enumerable.Range(1, 120).Select(i => $"10 {i + 30} {i}"), lines);
    }

    [Fact]
    public async Task SuppressedCounterStaysHiddenAfterSavingAndReopening()
    {
        var doc = ReportDocument.Open(Orders());
        var counter = Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.Binding == "Record Number");
        var saved = doc.SetObjectFormat(new(new("", counter.FormatIndex!.Value), [new("Suppress", "true")]));
        var print = await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(new[] { new { Customer = 10, Amount = 55 } }));
        Assert.Contains("10 55", PrintedReport.ReadPage(print.Pdf, 1).Text.Split('\n', StringSplitOptions.TrimEntries));
    }
}
