using System.Text.Json;
using Majorsilence.Crystal.Model;
using RptStudio.Core;
using RptStudio.Core.Legacy85;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests.Legacy85;

public sealed class RecordNumberPrintTests
{
    private static byte[] Orders(bool grouped = false, SectionType? counter = SectionType.Details)
    {
        var archive = new LegacyArchiveWriter(grouped: grouped, groupOrder: grouped) { RecordNumberSection = counter }.Report();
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

    private static readonly JsonElement Excluded = JsonSerializer.SerializeToElement(new[] { new { Customer = 0, Amount = 999 } });
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(Array.Empty<object>());

    [Fact]
    public async Task EmptyDetailsWithoutACounterStayBlank()
    {
        var print = await PrintedReport.RenderAsync(Orders(counter: null), Excluded);
        Assert.Equal("Open orders\nCustomer Price", PrintedReport.ReadPage(print.Pdf, 1).Text.Trim().ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData(false, SectionType.Details, false)]
    [InlineData(true, SectionType.Details, false)]
    [InlineData(true, SectionType.GroupHeader, false)]
    [InlineData(false, SectionType.Details, true)]
    public async Task EmptySectionsPrintOnlyTheFirstRecordNumber(bool grouped, SectionType counter, bool emptySource)
    {
        var print = await PrintedReport.RenderAsync(Orders(grouped, counter), emptySource ? Empty : Excluded);
        var page = PrintedReport.ReadPage(print.Pdf, 1);
        Assert.Equal(1, page.Count);
        Assert.Equal("Open orders\nCustomer Price\n1" + (grouped ? "\nEnd of customer" : ""), page.Text.Trim().ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEmptyGroupHeaderCounterRespectsThePrompt(bool emptySource)
    {
        var archive = new LegacyArchiveWriter(grouped: true, groupOrder: true)
            { RecordNumberSection = SectionType.GroupHeader, PromptDefault = "West" }.Report();
        var doc = ReportDocument.Open(LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade).Bytes);
        var counter = Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.Binding == "Record Number");
        var saved = doc.SetObjectFormat(new(new("", counter.FormatIndex!.Value), [
            new("BackColor", "#FF0000"),
            new("Suppress", Formula: "{?Region} = \"West\"", Syntax: "Crystal")
        ]));
        foreach (var region in new[] { "West", "East" })
        {
            var rows = JsonSerializer.SerializeToElement(new { rows = emptySource ? Empty : Excluded, parameters = new { Region = region } });
            var print = await PrintedReport.RenderAsync(saved, rows);
            Assert.Empty(print.Warnings);
            var lines = PrintedReport.ReadPage(print.Pdf, 1).Text.Split('\n', StringSplitOptions.TrimEntries);
            Assert.Equal(region == "East", lines.Contains("1"));
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(print.Pdf);
            bool hasFill = pdf.GetPage(1).Paths.Any(p => p.IsFilled && p.FillColor?.ToRGBValues() is (1, 0, 0));
            Assert.Equal(region == "East", hasFill);
        }
    }

    [Fact]
    public async Task PopulatedGroupHeadersKeepTheirOwnRecordNumbers()
    {
        var rows = JsonSerializer.SerializeToElement(new[] { new { Customer = 10, Amount = 55 }, new { Customer = 42, Amount = 88 } });
        var print = await PrintedReport.RenderAsync(Orders(true, SectionType.GroupHeader), rows);
        var lines = PrintedReport.ReadPage(print.Pdf, 1).Text.Split('\n', StringSplitOptions.TrimEntries);
        Assert.Contains("10 1", lines);
        Assert.Contains("42 2", lines);
        Assert.DoesNotContain("1", lines);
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

    [Theory]
    [InlineData(null)]
    [InlineData("True")]
    [InlineData("RecordNumber = 1")]
    [InlineData("PageNumber = 1")]
    public async Task SuppressedCounterStaysHiddenAfterSavingAndReopening(string? formula)
    {
        var doc = ReportDocument.Open(Orders());
        var counter = Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.Binding == "Record Number");
        var saved = doc.SetObjectFormat(new(new("", counter.FormatIndex!.Value), [
            new("Suppress", formula == null ? "true" : "false", Formula: formula, Syntax: formula == null ? null : "Crystal")
        ]));
        var print = await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(new[] { new { Customer = 10, Amount = 55 } }));
        Assert.Contains("10 55", PrintedReport.ReadPage(print.Pdf, 1).Text.Split('\n', StringSplitOptions.TrimEntries));
        foreach (var rows in new[] { Excluded, Empty })
        {
            var filtered = await PrintedReport.RenderAsync(saved, rows);
            Assert.Equal("Open orders\nCustomer Price", PrintedReport.ReadPage(filtered.Pdf, 1).Text.Trim().ReplaceLineEndings("\n"));
        }
    }
}
