using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public class BlankReportTests
{
    [Fact]
    public void StartsWithFiveEmptyWritableBandsAndAnEmptyNativeDatabase()
    {
        var bytes = ReportDocument.CreateBlank();
        var report = ReportDocument.Open(bytes);
        Assert.Equal(new[] {"Report header", "Page header", "Details", "Report footer", "Page footer"},
            report.Layout.Sections.Select(section => section.Name));
        Assert.All(report.Layout.Sections, section =>
        {
            Assert.Empty(section.Objects);
            Assert.True(section.CanInsert);
            Assert.False(section.Suppressed);
        });
        Assert.Empty(report.Layout.DatabaseFields);
        Assert.Empty(report.Layout.Parameters);
        Assert.Empty(report.Layout.Groups);
        Assert.Empty(report.Layout.Subreports);
        Assert.Equal(bytes, report.SaveDesign(new()));

        using var root = RootStorage.Open(new MemoryStream(bytes));
        Assert.Equal(new[] {"Contents", "CrystalReportDesignerStream", "QESession", "ReportInfo"},
            root.EnumerateEntries().Select(entry => entry.Name).Order(StringComparer.Ordinal));
        using var schema = root.OpenStream("QESession");
        byte[] envelope = new byte[schema.Length];
        schema.ReadExactly(envelope);
        int budget = ContentsCodec.MaxPayloadSize;
        var records = TslvReader.ReadAll(ContentsCodec.DecodeQuerySession(envelope, ref budget));
        Assert.Equal(new[] {1, 30}, records.Select(r => r.Tag));
        Assert.All(records.SelectMany(r => r.Data), value => Assert.Equal((byte)0, value));
    }

    [Fact]
    public async Task PrintsOneEmptyPageAndReopensAnInsertedHeadingAndPageNumber()
    {
        byte[] blank = ReportDocument.CreateBlank();
        using var data = JsonDocument.Parse("{}");
        async Task<PrintedPage> FirstPage(byte[] bytes)
        {
            var printed = await PrintedReport.RenderAsync(bytes, data.RootElement);
            Assert.Empty(printed.Warnings);
            var page = PrintedReport.ReadPage(printed.Pdf, 1);
            Assert.Equal(1, page.Count);
            return page;
        }

        Assert.Equal("", (await FirstPage(blank)).Text);
        var report = ReportDocument.Open(blank);
        byte[] updated = report.InsertControl(new("", 0, "Text", "Heading", new(120, 24, 2700, 300), "Quarterly totals"));
        updated = ReportDocument.Open(updated).InsertControl(new("", 4, "Field", "Page", new(120, 24, 2700, 300))
            { BindingKind = "Special", Binding = "Page N of M" });
        var reopened = ReportDocument.Open(updated);
        Assert.Equal("Quarterly totals", Assert.Single(reopened.Layout.Sections[0].Objects).Text);
        Assert.Equal("Page N of M", Assert.Single(reopened.Layout.Sections[4].Objects).Binding);
        string text = (await FirstPage(updated)).Text;
        Assert.Contains("Quarterly totals", text);
        Assert.Contains("Page 1 of 1", text);
        Assert.Equal(blank, ReportDocument.CreateBlank());
    }
}
