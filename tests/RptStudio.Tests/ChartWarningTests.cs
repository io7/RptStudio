using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Core.NativeControlWriter;
using static RptStudio.Tests.ChartAuthoringTests;

namespace RptStudio.Tests;

public sealed class ChartWarningTests
{
    internal static string[] TransitWarnings =>
        ["RptStudio cannot print the Scatter chart \"ScatterChart\".", "RptStudio cannot print the Bubble chart \"BubbleChart\"."];
    internal static string[] ScorecardWarnings =>
        ["RptStudio cannot print the Radar chart \"RadarChart\".", "RptStudio cannot print the Gauge chart \"GaugeChart\"."];

    private static readonly JsonElement Rows = JsonSerializer.SerializeToElement(new[]
    {
        new { Region = "East", Quarter = "Spring", Planned = 8 },
        new { Region = "West", Quarter = "Fall", Planned = 12 }
    });

    private static byte[] ChartReport(bool gauge, bool nested)
    {
        var doc = ReportDocument.Open(Sales().InsertGroup(new("", "Sales.Region", "Ascending", "Sales.Planned")));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "Sales.Quarter", "Ascending", "Sales.Planned")));
        var report = doc.InsertControl(Chart(doc, "Bar", "Sales.Planned"));
        return NativeReportFixture.ReplaceContents(report, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            var source = records.Single(r => r.Tag == 284);
            var layout = records.Single(r => r.Tag == 289);
            var labels = NativeChart.Strings(layout);
            labels[5] = "Region";
            var type = gauge ? new ChartType("Gauge", 12, 120) : ChartTypes.Find("Bar")!;
            int level = nested ? 2 : 1;
            int summary = records.Where(r => r.Tag == 127).ToList().FindIndex(r => r.Data[^1] == level);
            Assert.True(summary >= 0);
            return ContentsCodec.Encode([..payload[..source.StreamOffset], ..Frame(284, [0, 0, 1, 0, 1]),
                ..Frame(287, [..Int32(0), ..UInt16(1), ..String("Sum of Sales.Planned"), 2, ..UInt16(summary), ..Int32(level)]),
                ..Frame(288, []), ..Frame(285, []), ..Frame(289, NativeChart.Definition(type, labels, 1, false)),
                ..payload[(layout.StreamOffset + 8 + layout.Data.Length)..]], envelope);
        });
    }

    [Fact]
    public void ChartExpertShowsTheLimitsOfTheStoredSeries()
    {
        string Printing(bool gauge, bool nested)
        {
            var doc = ReportDocument.Open(ChartReport(gauge, nested));
            return doc.InspectFormat(Expert(doc)).Properties.Single(p => p.Key == "ChartPrinting").Value!;
        }
        Assert.Equal("Group levels may be missing from the print", Printing(false, true));
        Assert.Equal("Printed by the report engine", Printing(false, false));
        Assert.Equal("Not printed yet", Printing(true, true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WarnForAnEmbeddedChartOnlyWhenItsSubreportPrints(bool onDemand)
    {
        var parent = Sales();
        var doc = ReportDocument.Open(parent.InsertControl(new("", Section(parent, "Report header"), "Subreport", "Child", new(0, 0, 9000, 5000))
            { Report = ChartReport(true, false) }));
        var site = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.SubreportId != null);
        var bytes = onDemand ? doc.SetObjectFormat(new(new("", site.FormatIndex!.Value), [new("OnDemand", "true")])) : doc.SaveDesign(new());
        var data = JsonSerializer.SerializeToElement(new { rows = Rows, subreports = new { Child = Rows } });
        var printed = await PrintedReport.RenderAsync(bytes, data);
        if (onDemand) Assert.Empty(printed.Warnings);
        else Assert.Contains("SalesChart", Assert.Single(printed.Warnings));
    }

    [Fact]
    public async Task SuppressedChartDoesNotWarn()
    {
        var doc = ReportDocument.Open(ChartReport(true, false));
        var target = new FormatTarget("", Placed(doc).FormatIndex!.Value);
        byte[] hidden = doc.SetObjectFormat(new(target, [new("Suppress", "true")]));
        Assert.Empty((await PrintedReport.RenderAsync(hidden, Rows)).Warnings);
    }

    [Theory]
    [InlineData(true, false, "Gauge")]
    [InlineData(false, true, "group levels")]
    [InlineData(false, false, null)]
    public async Task NameUnsupportedChartsAndKeepTheReportBody(bool gauge, bool nested, string? problem)
    {
        var result = await PrintedReport.RenderAsync(ChartReport(gauge, nested), Rows);
        if (problem == null) Assert.Empty(result.Warnings);
        else Assert.Contains(result.Warnings, w => w.Contains("SalesChart") && w.Contains(problem));
        Assert.Contains("East", PrintedReport.ReadPage(result.Pdf, 1).Text);
    }
}
