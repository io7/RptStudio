using System.Text.Json;
using System.Xml.Linq;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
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

    // The two headers occupy 544.1 points below the half-inch margin. The masthead
    // belongs at the top of that space. The column headings follow both sections.
    [Theory, InvariantCulture]
    [InlineData("CarrierScorecard.rpt")]
    [InlineData("ConditionalFormatDialects.rpt")]
    public async Task OmittingRadarAndGaugeKeepsTheMastheadAndBothNativeHeaderHeights(string fixture)
    {
        var file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, fixture));
        var layout = ReportDocument.Open(file).Layout;
        var headers = layout.Sections.Where(s => s.Name == "Report header").ToArray();
        Assert.Equal(new[] { 7682, 3200 }, headers.Select(h => h.HeightTwips));
        double columnTop = 36 + headers.Sum(s => s.HeightTwips) / 20d;
        double firstGroup = columnTop + layout.Sections.Single(s => s.Name == "Page header").HeightTwips / 20d;
        var rows = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CarrierScorecard.json")));
        var result = await PrintedReport.RenderAsync(file, rows);
        Assert.Equal(ScorecardWarnings.Order(), result.Warnings.Order());
        using var pdf = PdfDocument.Open(result.Pdf);
        var page = Assert.Single(pdf.GetPages());
        Assert.Single(page.GetImages()); // The logo, without two substitute column charts.
        var words = page.GetWords().ToArray();
        double Top(string text) => (double)page.Height - words.Single(w => w.Text == text).BoundingBox.Top;
        Assert.InRange(Top("MERIDIAN"), 36, 45);
        Assert.InRange(Top("Period"), columnTop - 1, columnTop + 7);
        Assert.InRange(Top("Apex"), firstGroup - 1, firstGroup + 8);
        Assert.InRange(Top("Beacon") - Top("Apex"), 43, 45);
    }

    [Theory]
    [InlineData(SectionType.GroupHeader)]
    [InlineData(SectionType.Details)]
    [InlineData(SectionType.GroupFooter)]
    public void AnUnsupportedChartHasNoSubstituteEvenInTheEmptyReportBand(SectionType band)
    {
        var bytes = ChartReport(true, false);
        var report = RptParser.Parse(new MemoryStream(bytes)).Report!;
        var header = report.Sections.Single(s => s.Type == SectionType.ReportHeader && s.Objects.OfType<ChartObject>().Any());
        var chart = header.Objects.OfType<ChartObject>().Single();
        header.Objects.Remove(chart);
        report.Sections.First(s => s.Type == band).Objects.Add(chart);
        // The desktop tool inserts in a report header or footer. Move the parsed chart
        // to exercise both copies that conversion makes for a repeating section.
        var (rdl, _) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(report, omitConnections: true,
            keyedDescriptions: true, rowSentinel: true));
        var original = XDocument.Parse(rdl);
        var ns = original.Root!.Name.Namespace;
        var plots = original.Descendants(ns + "Chart").ToArray();
        Assert.Single(plots, c => !PrintTextElements.IsForEmptyResult(c));
        Assert.Single(plots, PrintTextElements.IsForEmptyResult);
        var result = XDocument.Parse(PrintChartText.Apply(ReportDocument.Open(bytes).Layout, rdl));
        Assert.Empty(result.Descendants(ns + "Chart"));
    }

    [Fact]
    public void OnlyOneVerifiedMonthlySeriesSuppliesTheQualifiedSumField()
    {
        var bytes = ChartReport(false, true);
        using var source = RootStorage.Open(new MemoryStream(bytes));
        using var projection = RootStorage.Create(new MemoryStream(), OpenMcdf.Version.V3);
        int expanded = 0, parts = 0, schema = ReportDocument.MaxFileSize, pictures = ReportDocument.MaxFileSize;
        var part = ReportDefinitionPart.Read(source, projection, "", 0, bytes.Length, ref expanded, ref parts, ref schema, ref pictures);
        var chart = part.Controls.Single(c => c.Chart != null);

        // Supply the parsed group conditions independently of the chart's stored series.
        string? Read(GroupCondition interval)
        {
            var report = new ReportDefinition { Groups = [new() { Level = 0 }, new() { Level = 1, Condition = interval }] };
            var definition = NativeReportFields.Read(part, report).Chart(chart)!;
            Assert.True(definition.NestedSeries);
            return definition.NestedSumField;
        }

        Assert.Equal("Sales.Planned", Read(GroupCondition.Monthly));
        Assert.Null(Read(GroupCondition.Quarterly));
        var series = part.Records.Single(r => r.Tag == 287);
        int end = part.Records.FindIndex(r => r.Tag == 288);
        var saved = part.Records[end];
        part.Records[end] = series;
        Assert.Null(Read(GroupCondition.Monthly));
        part.Records[end] = saved;
        series.Data[6 + 4] = (byte)'X'; // Stale caption, same summary slot.
        Assert.Null(Read(GroupCondition.Monthly));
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
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Empty(pdf.GetPages().SelectMany(p => p.GetImages()));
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
    [InlineData(true, true, "Gauge")]
    [InlineData(false, true, "group levels")]
    [InlineData(false, false, null)]
    public async Task NameUnsupportedChartsAndKeepTheReportBody(bool gauge, bool nested, string? problem)
    {
        var result = await PrintedReport.RenderAsync(ChartReport(gauge, nested), Rows);
        if (problem == null) Assert.Empty(result.Warnings);
        else if (gauge) Assert.Equal("RptStudio cannot print the Gauge chart \"SalesChart\".", Assert.Single(result.Warnings));
        else Assert.Contains(result.Warnings, w => w.Contains("SalesChart") && w.Contains(problem));
        using var pdf = PdfDocument.Open(result.Pdf);
        var page = pdf.GetPage(1);
        // These grouped charts use the engine's raster plot. A gauge must not leave a column plot behind.
        if (gauge) Assert.Empty(page.GetImages());
        else Assert.Single(page.GetImages());
        Assert.Contains("East", page.Text);
        Assert.Contains("West", page.Text);
    }
}
