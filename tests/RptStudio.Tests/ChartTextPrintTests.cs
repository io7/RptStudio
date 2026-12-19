using System.Data;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class ChartTextPrintTests
{
    // The exported column chart has six category fills, repeated in its legend.
    // Read the PDF pixels as well as its text. The chart is embedded as a JPEG.
    [SavedOrdersTest]
    public async Task MonthlyColumnsAndTheirLegendFollowTheStoredColors()
    {
        var saved = await PrintedReport.RenderAsync(Orders(), JsonSerializer.SerializeToElement(new { }), useSavedRows: true);
        AssertMonthlyColumns(saved, 15, 40, 65, 90, 115, 140);
        using var data = JsonDocument.Parse(saved.RefreshedData!);
        var reversed = data.RootElement.GetProperty("rows").EnumerateArray().Reverse().ToArray();
        var replay = await PrintedReport.RenderAsync(Orders(), JsonSerializer.SerializeToElement(new { rows = reversed }));
        AssertMonthlyColumns(replay, 15, 40, 65, 90, 115, 140);
    }

    [SavedOrdersTest]
    public async Task MonthlyPaletteFollowsDistinctPeriodsAcrossYears()
    {
        static Dictionary<string, object> Row(int id, string date) => new()
            { ["orders.id"] = id, ["orders.created_at"] = date };
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { Row(40, "2025-04-01"), Row(35, "2024-04-02"), Row(20, "2024-09-30"), Row(25, "2024-04-02") }
        });
        var printed = await PrintedReport.RenderAsync(Orders(), data);
        AssertMonthlyColumns(printed, 60, 20, 40);
    }

    [SavedOrdersTest]
    public void MissingDatesAndUnmatchedScopesKeepTheOriginalSeries()
    {
        var report = RptParser.Parse(new MemoryStream(Orders())).Report!;
        var chart = Assert.Single(report.Sections.SelectMany(s => s.Objects).OfType<ChartObject>());
        var (rdl, _) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(report, omitConnections: true,
            keyedDescriptions: true, rowSentinel: true));
        var rows = new DataTable();
        rows.Columns.Add("orders.created_at", typeof(DateTime));
        rows.Columns.Add("orders.id", typeof(decimal));
        string Apply() => PrintChartPalette.Apply(report, rdl, rows);

        Assert.Equal(rdl, Apply());
        var first = rows.Rows.Add(DBNull.Value, 1m);
        Assert.Equal(rdl, Apply());
        first[0] = new DateTime(2024, 1, 10);
        rows.Rows.Add(new DateTime(2024, 2, 28), 2m);
        chart.Palette = ["#A1450B"];
        Assert.Equal(rdl, Apply());
        chart.Palette.Add("#B0C7DD");
        Assert.NotEqual(rdl, Apply());
        report.RecordSelectionFormula = "{orders.id} > 1";
        Assert.Equal(rdl, Apply());
        report.RecordSelectionFormula = null;
        chart.ColorByCategory = false;
        Assert.Equal(rdl, Apply());
        chart.ColorByCategory = true;
        chart.CategoryConditions[0] = GroupCondition.EachValue;
        Assert.Equal(rdl, Apply());
    }

    private static void AssertMonthlyColumns(PrintedReport printed, params int[] totals)
    {
        Assert.Empty(printed.Warnings);
        using var page = SKBitmap.Decode(PrintedReport.ReadPage(printed.Pdf, 1).Image);
        SKColor[] palette = [new(58, 101, 152), new(239, 162, 82), new(0, 148, 112),
            new(221, 88, 31), new(162, 45, 98), new(254, 206, 96)];
        var pixels = page.Pixels;
        var bars = new List<(int X, int Right, int Height, int LastInk)>();
        foreach (var color in palette.Take(totals.Length))
        {
            int left = page.Width, right = -1, height = 0, last = -1;
            for (int y = 0; y < page.Height / 2; y++)
            {
                int run = 0;
                bool column = false;
                for (int x = 0; x < page.Width; x++)
                {
                    var pixel = pixels[y * page.Width + x];
                    if (Math.Abs(pixel.Red - color.Red) > 18 || Math.Abs(pixel.Green - color.Green) > 18 ||
                        Math.Abs(pixel.Blue - color.Blue) > 18) { run = 0; continue; }
                    last = Math.Max(last, x);
                    if (++run < 20) continue;
                    column = true;
                    left = Math.Min(left, x - run + 1);
                    right = Math.Max(right, x);
                }
                if (column) height++;
            }
            Assert.True(height > 0, $"Missing bar for {color}");
            bars.Add((left, right, height, last));
        }
        for (int i = 0; i < bars.Count; i++)
        {
            if (i > 0) Assert.True(bars[i].X > bars[i - 1].Right);
            // The legend is to the right of the last column.
            Assert.True(bars[i].LastInk > bars[^1].Right);
            double expected = (double)totals[i] / totals.Max();
            double measured = (double)bars[i].Height / bars.Max(b => b.Height);
            Assert.InRange(measured, expected - 0.04, expected + 0.04);
        }
    }

    private static byte[] Orders() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SavedOrders.rpt"));
    private static FormatTarget Chart(ReportLayout layout, string scope = "") =>
        new(scope, layout.Sections.SelectMany(s => s.Objects).Single(o => o.Chart != null).FormatIndex!.Value) { ChartExpert = true };

    [SavedOrdersTest]
    public async Task TitlesFrameTheSavedPlotAndClearWithoutMovingTheFollowingGroups()
    {
        var doc = ReportDocument.Open(Orders());
        var target = Chart(doc.Layout);
        PropertyEdit[] captions = [new("Caption", "OrdersHeading"), new("Subtitle", "=June ledger"),
            new("Footnote", "RegisterSource"), new("CategoryAxis", "Months"), new("ValueAxis", "Orders")];
        var saved = doc.SetObjectFormat(new(target, captions));
        var data = JsonSerializer.SerializeToElement(new { });
        var printed = await PrintedReport.RenderAsync(saved, data, useSavedRows: true);
        Assert.Equal(30, printed.SavedRowCount);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(6, pdf.NumberOfPages);
        var first = pdf.GetPage(1);
        var plot = Assert.Single(first.GetImages());
        var words = first.GetWords().ToArray();
        var title = Assert.Single(words, w => w.Text == "OrdersHeading");
        var subtitle = Assert.Single(words, w => w.Text == "=June");
        var footnote = Assert.Single(words, w => w.Text == "RegisterSource");
        Assert.True(title.BoundingBox.Bottom > subtitle.BoundingBox.Top);
        Assert.True(subtitle.BoundingBox.Bottom > plot.BoundingBox.Top);
        Assert.True(footnote.BoundingBox.Top < plot.BoundingBox.Bottom);
        Assert.Contains("Bold", footnote.Letters.First().FontName, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(pdf.GetPages().Skip(1), page => page.Text.Contains("RegisterSource"));

        var cleared = ReportDocument.Open(saved).SetObjectFormat(new(target, [new("Subtitle", ""), new("Footnote", "")]));
        var normal = await PrintedReport.RenderAsync(cleared, data, useSavedRows: true);
        using var restored = PdfDocument.Open(normal.Pdf);
        var oldPlot = Assert.Single(restored.GetPage(1).GetImages());
        Assert.Equal(oldPlot.BoundingBox.Left, plot.BoundingBox.Left, 2);
        Assert.Equal(oldPlot.BoundingBox.Width, plot.BoundingBox.Width, 2);
        Assert.True(oldPlot.BoundingBox.Height > plot.BoundingBox.Height);
        foreach (int number in Enumerable.Range(1, pdf.NumberOfPages))
        {
            static (string Text, double Y)[] Months(UglyToad.PdfPig.Content.Page page) =>
                page.GetWords().Where(w => w.Text.StartsWith("2024-", StringComparison.Ordinal))
                    .Select(w => (w.Text, w.BoundingBox.Bottom)).ToArray();
            Assert.Equal(Months(restored.GetPage(number)), Months(pdf.GetPage(number)));
        }
    }

    [SavedOrdersTest]
    public async Task EmbeddedChartKeepsItsOwnCaptionsWhenTheParentHasTheSameChartName()
    {
        var source = Orders();
        var report = ReportDocument.Open(ControlTests.CreateSavedSubreport(source, source));
        var child = Assert.Single(report.Layout.Subreports);
        var parentEdit = report.SetObjectFormat(new(Chart(report.Layout), [new("Footnote", "ParentRegister")]));
        var edited = ReportDocument.Open(parentEdit).SetObjectFormat(new(Chart(child.Layout, child.Id),
            [new("Subtitle", "ChildSeries"), new("Footnote", "ChildRegister")]));
        var result = await PrintedReport.RenderAsync(edited, JsonSerializer.SerializeToElement(new { }), useSavedRows: true);
        Assert.Equal(30, result.SavedRowCount);
        Assert.Equal(30, result.SavedSubreports?.Rows);
        using var pdf = PdfDocument.Open(result.Pdf);
        string text = string.Join("\n", pdf.GetPages().SelectMany(page => page.GetWords()).Select(word => word.Text));
        Assert.Contains("ParentRegister", text);
        Assert.Contains("ChildSeries", text);
        Assert.Contains("ChildRegister", text);
    }
}
