using System.Text.Json;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Tests.ChartAuthoringTests;

namespace RptStudio.Tests;

// A report header with Suppress Blank Section holds a text field and a chart. The chart makes the section more than blank,
// also when RptStudio cannot print its type. The regions in Details stand below the header and show its printed height.
// No Crystal print of this case is on record: a Bar chart in the same place gives the expected height.
public sealed class UnprintedChartBandTests
{
    private const string Header = "Report header";
    private const int HeaderTwips = 4320;

    private static ReportDocument Field(ReportDocument doc, string section, string name, string binding, string? kind, int left, int top) =>
        ReportDocument.Open(doc.InsertControl(new("", Section(doc, section), "Field", name, new(left, top, 1900, 240)) { Binding = binding, BindingKind = kind }));

    // The field ends at the bottom of the chart's frame, so the header has one height with and without the chart.
    private static ReportDocument Report(string? chart, bool formula = false, bool suppressBlank = true)
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("Sales", [new("Region", TableColumnType.Text), new("Quarter", TableColumnType.Text),
            new("Planned", TableColumnType.Decimal), new("Note", TableColumnType.Text)]));
        doc = Field(doc, "Details", "RegionField", "Sales.Region", null, 0, 0);
        if (formula)
            doc = ReportDocument.Open(doc.SetScript(new("", "Remark", "Crystal", "String", "If {Sales.Planned} < 0 Then \"Late\" Else \"\"")));
        doc = Field(doc, Header, "NoteField", formula ? "@Remark" : "Sales.Note", formula ? "Formula" : null, 7600, HeaderTwips - 240);
        if (suppressBlank)
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: Section(doc, Header)), [new("SuppressBlankSection", "true")])));
        if (chart != null) doc = ReportDocument.Open(doc.InsertControl(Chart(doc, "Bar", "Sales.Planned")));
        if (chart == "Gauge") doc = ReportDocument.Open(AsGauge(doc));
        Assert.Equal(HeaderTwips, doc.Layout.Sections[Section(doc, Header)].HeightTwips);
        return doc;
    }

    // Only the stored type changes. The chart keeps its fields, so the parser still reads it as a column chart.
    private static byte[] AsGauge(ReportDocument doc)
    {
        var chart = Placed(doc).Chart!;
        byte[] file = NativeReportFixture.ReplaceContents(doc.SaveDesign(new()), "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var definition = TslvReader.ReadAll(payload).Single(r => r.Tag == 289);
            return ContentsCodec.Encode([..payload[..definition.StreamOffset], ..NativeChart.Retype(definition, chart, new("Gauge", 12, 120)),
                ..payload[(definition.StreamOffset + 8 + definition.Data.Length)..]], envelope);
        });
        Assert.Equal("Gauge", Placed(ReportDocument.Open(file)).Chart!.Family);
        using var input = new MemoryStream(file);
        Assert.Single(RptParser.Parse(input).Report!.Sections.SelectMany(s => s.Objects).OfType<ChartObject>());
        return file;
    }

    private static ReportDocument HideChart(ReportDocument doc) =>
        ReportDocument.Open(doc.SetObjectFormat(new(new("", Placed(doc).FormatIndex!.Value), [new("Suppress", "true")])));

    private sealed record Printed(string[] Words, double Marker, int Images, IReadOnlyList<string> Warnings);

    private static async Task<Printed> Print(ReportDocument doc, string? note = null)
    {
        var rows = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { ("East", "Spring", 8), ("West", "Fall", 12) }.Select(r => new Dictionary<string, object?>
            {
                ["Sales.Region"] = r.Item1, ["Sales.Quarter"] = r.Item2, ["Sales.Planned"] = r.Item3, ["Sales.Note"] = note
            })
        });
        var result = await PrintedReport.RenderAsync(doc.SaveDesign(new()), rows);
        using var pdf = PdfDocument.Open(result.Pdf);
        var page = Assert.Single(pdf.GetPages());
        var words = page.GetWords().OrderByDescending(w => w.Letters[0].StartBaseLine.Y).ToArray();
        return new(words.Select(w => w.Text).ToArray(), words.Single(w => w.Text == "East").Letters[0].StartBaseLine.Y,
            page.GetImages().Count(), result.Warnings);
    }

    private static void At(double expected, double actual) => Assert.InRange(actual, expected - 0.5, expected + 0.5);

    [Theory]
    [InlineData(false, null, true)]
    [InlineData(false, "", true)]
    [InlineData(true, null, true)]
    [InlineData(false, "Checked", true)]
    [InlineData(false, null, false)]
    public async Task AGaugeKeepsTheHeightThatABarChartGivesItsSection(bool formula, string? note, bool suppressBlank)
    {
        var bar = await Print(Report("Bar", formula, suppressBlank), note);
        Assert.Empty(bar.Warnings);
        Assert.Contains("Spring", bar.Words);

        var gauge = await Print(Report("Gauge", formula, suppressBlank), note);
        Assert.Equal("RptStudio cannot print the Gauge chart \"SalesChart\".", Assert.Single(gauge.Warnings));
        // Neither the engine's raster columns nor the labels of a drawn chart take the gauge's place.
        Assert.Equal(0, gauge.Images);
        Assert.Equal(string.IsNullOrEmpty(note) ? ["East", "West"] : [note, "East", "West"], gauge.Words);
        At(bar.Marker, gauge.Marker);
    }

    // A chart that the design suppresses does not hold the section open, whatever its type.
    [Theory]
    [InlineData(null)]
    [InlineData("Bar")]
    [InlineData("Gauge")]
    public async Task ABlankSectionWithoutAVisibleChartStillCloses(string? chart)
    {
        var open = await Print(Report(null, suppressBlank: false));
        var doc = Report(chart);
        var closed = await Print(chart == null ? doc : HideChart(doc));
        Assert.Empty(closed.Warnings);
        Assert.Equal(["East", "West"], closed.Words);
        At(open.Marker + HeaderTwips / 20d, closed.Marker);
    }
}
