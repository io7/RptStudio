using System.Data;
using System.Text.Json;
using System.Xml.Linq;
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
    // Read the PDF pixels as well as its text and shapes.
    [SavedOrdersTest, InvariantCulture]
    public async Task MonthlyChartPrintsSearchableAxesAndLegendAboveTheFirstGroup()
    {
        var result = await PrintedReport.RenderAsync(Orders(), default, useSavedRows: true);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Equal(6, pdf.NumberOfPages);
        var page = pdf.GetPage(1);
        Assert.Empty(page.GetImages());
        var words = page.GetWords().ToArray();
        var bars = page.Paths.Where(p => p.IsFilled).Select(p => p.GetBoundingRectangle()!.Value)
            .Where(r => r.Width is > 30 and < 40).OrderBy(r => r.Left).ToArray();
        Assert.Equal(6, bars.Length);
        // Rasterizing the result must not put the grid across the bars.
        var paths = page.Paths.ToList();
        int firstBar = paths.FindIndex(p => p.IsFilled && p.GetBoundingRectangle()!.Value.Width is > 30 and < 40);
        int lastRule = paths.FindLastIndex(p => p.IsStroked && p.LineWidth > 0.5);
        Assert.InRange(lastRule, 1, firstBar - 1);
        var title = Assert.Single(words, w => w.Text == "Sum");
        Assert.InRange(page.Height - title.BoundingBox.Bottom, 64, 67);
        Assert.Equal(2, words.Count(w => w.Text == "created_at"));
        for (int tick = 0; tick <= 7; tick++)
        {
            var label = Assert.Single(words, w => w.Text == (tick * 20).ToString() && w.BoundingBox.Left > 130);
            Assert.InRange(Math.Abs(page.Height - label.BoundingBox.Bottom - (233.8 - 22.26 * tick)), 0, 1.4);
        }
        for (int i = 0; i < bars.Length; i++)
        {
            Assert.InRange(Math.Abs(bars[i].Left - (160.35 + 43.85 * i)), 0, 1);
            Assert.InRange(Math.Abs(page.Height - bars[i].Bottom - 232.31), 0, 1);
            Assert.InRange(Math.Abs(bars[i].Height - (15 + i * 25) * 155.84 / 140), 0, 1);
            var dates = words.Where(w => w.Text == $"{i + 1}/2024" && w.BoundingBox.Left > 100)
                .OrderBy(w => w.BoundingBox.Left).ToArray();
            Assert.Equal(2, dates.Length);
            Assert.InRange(dates[0].BoundingBox.Left, bars[i].Left, bars[i].Right);
            Assert.InRange(page.Height - dates[0].BoundingBox.Bottom, 240.5, 243.5);
            Assert.InRange(dates[1].BoundingBox.Left, 439, 443);
            Assert.InRange(Math.Abs(page.Height - dates[1].BoundingBox.Bottom - (132.66 + 9.45 * i)), 0, 1.5);
        }
    }

    [SavedOrdersTest, InvariantCulture]
    public async Task ABoxOutsideTheChartDoesNotMoveItsVerticalAxis()
    {
        var original = await PrintedReport.RenderAsync(Orders(), default, useSavedRows: true);
        using var data = JsonDocument.Parse(original.RefreshedData!);
        var rows = JsonSerializer.SerializeToElement(new { rows = data.RootElement.GetProperty("rows") });
        var doc = ReportDocument.Open(Orders());
        int header = doc.Layout.Sections.ToList().FindIndex(s => s.Objects.Any(o => o.Chart != null));
        byte[] boxed = doc.InsertControl(new("", header, "Box", "Marker", new(0, 40, 600, 160)));
        var before = await PrintedReport.RenderAsync(Orders(), rows);
        var after = await PrintedReport.RenderAsync(boxed, rows);
        Assert.Equal(Axis(before), Axis(after), 2);

        static double Axis(PrintedReport print)
        {
            using var pdf = PdfDocument.Open(print.Pdf);
            var strokes = pdf.GetPage(1).Paths.Where(p => p.IsStroked && p.LineWidth > 0.5)
                .Select(p => p.GetBoundingRectangle()!.Value);
            return Assert.Single(strokes, r => r.Width < 0.01 && r.Height is > 150 and < 160).Left;
        }
    }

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

    [SavedOrdersTest, InvariantCulture]
    public async Task AddingTheModificationDateToTheSameHeaderKeepsTheMonthlyChart()
    {
        var data = await PrintedReport.RenderAsync(Orders(), default, useSavedRows: true);
        var document = ReportDocument.Open(Orders());
        int header = document.Layout.Sections.ToList().FindIndex(s => s.Objects.Any(o => o.Chart != null));
        var dated = document.InsertControl(new("", header, "Field", "AsOf", new(0, 0, 2000, 270))
            { BindingKind = "Special", Binding = "Modification Date" });
        var edited = ReportDocument.Open(dated).Layout.Sections.Single(s => s.Objects.Any(o => o.Chart != null));
        Assert.Contains(edited.Objects, o => o.Binding == "Modification Date");
        int day = new DateOnly(2002, 3, 4).DayNumber + 1_721_425;
        dated = ModificationFormulaTests.WithClock(dated, "", day, 11_045);
        using var input = JsonDocument.Parse(data.RefreshedData!);
        var rows = input.RootElement.GetProperty("rows");
        var result = await PrintedReport.RenderAsync(dated, JsonSerializer.SerializeToElement(new { rows, reportDate = "2026-07-28" }));
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Equal(6, pdf.NumberOfPages);
        var page = pdf.GetPage(1);
        Assert.Contains("3/4/2002", PrintedReport.ReadPage(result.Pdf, 1).Text);
        Assert.Empty(page.GetImages());
        var labels = page.GetWords().Where(w => w.BoundingBox.Left > 100 && w.Text.EndsWith("/2024", StringComparison.Ordinal));
        Assert.Equal(12, labels.Count());
        AssertMonthlyColumns(result, 15, 40, 65, 90, 115, 140);
    }

    [SavedOrdersTest, InvariantCulture]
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
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = pdf.GetPage(1);
        var labels = page.GetWords().Where(w => w.Text.Contains('/') && w.Text.Length > 1 && w.BoundingBox.Left > 100)
            .OrderBy(w => w.BoundingBox.Left).ThenByDescending(w => w.BoundingBox.Bottom).Select(w => w.Text);
        Assert.Equal(["4/2024", "9/2024", "4/2025", "4/2024", "9/2024", "4/2025"], labels);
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

    [SavedOrdersTest, InvariantCulture]
    public void AFilteredGroupedOrRepeatedHeaderIsNotAWholeReportPlot()
    {
        var report = RptParser.Parse(new MemoryStream(Orders())).Report!;
        var (rdl, _) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(report, omitConnections: true,
            keyedDescriptions: true, rowSentinel: true));
        var rows = new DataTable();
        rows.Columns.Add("orders.created_at", typeof(DateTime));
        rows.Columns.Add("orders.id", typeof(decimal));
        rows.Rows.Add(new DateTime(2024, 1, 1), 1m);
        rows.Rows.Add(new DateTime(2024, 2, 1), 2m);
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var chart = doc.Descendants(ns + "Chart").Single();
        var repeat = new XElement(ns + "RepeatOnNewPage", "false");
        var source = new XElement(chart.Element(ns + "DataSetName")!);
        var table = new XElement(ns + "Table", new XAttribute("Name", "TableReportHeader"), source,
            new XElement(ns + "Header", repeat, new XElement(ns + "TableRows", new XElement(ns + "TableRow",
                new XElement(ns + "TableCells", new XElement(ns + "TableCell", new XElement(ns + "ReportItems", chart)))))),
            new XElement(ns + "Details"));
        chart.ReplaceWith(table);
        string Original() => doc.ToString(SaveOptions.DisableFormatting);
        string Apply() => PrintChartPalette.Apply(report, Original(), rows);
        Assert.NotEqual(Original(), Apply());
        repeat.Value = "true";
        Assert.Equal(Original(), Apply());
        repeat.Value = "false";
        foreach (var unsafeChild in new[] { "TableGroups", "Filters" })
        {
            var child = new XElement(ns + unsafeChild);
            table.Add(child);
            Assert.Equal(Original(), Apply());
            child.Remove();
        }
        source.Value = "AnotherDataSet";
        Assert.Equal(Original(), Apply());
    }

    [SavedOrdersTest, InvariantCulture]
    public void ExceptionalDataAndCrowdedMonthsKeepTheEngineSeries()
    {
        var report = RptParser.Parse(new MemoryStream(Orders())).Report!;
        var (rdl, _) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(report, omitConnections: true,
            keyedDescriptions: true, rowSentinel: true));
        var rows = new DataTable();
        rows.Columns.Add("orders.created_at", typeof(DateTime));
        rows.Columns.Add("orders.id", typeof(decimal));
        var first = rows.Rows.Add(new DateTime(2024, 1, 1), 0m);
        rows.Rows.Add(new DateTime(2024, 2, 1), 0m);
        bool UsesEngine()
        {
            var document = XDocument.Parse(PrintChartPalette.Apply(report, rdl, rows));
            return document.Descendants(document.Root!.Name.Namespace + "Chart").Any();
        }

        Assert.True(UsesEngine());
        first[1] = 1m;
        Assert.False(UsesEngine());
        foreach (var invalid in new object[] { -1m, 1.25m, decimal.MaxValue, DBNull.Value })
        {
            first[1] = invalid;
            Assert.True(UsesEngine());
        }
        first[1] = int.MaxValue;
        rows.Rows.Add(new DateTime(2024, 1, 2), 1m);
        Assert.True(UsesEngine());
        first[1] = 15m;
        for (int month = 3; month <= 12; month++)
            rows.Rows.Add(new DateTime(2024, month, 1), month);
        Assert.True(UsesEngine());
    }

    [SavedOrdersTest, InvariantCulture]
    public async Task MonthlyCaptionsRemainLiteralAndZeroIsStillInTheLegend()
    {
        var report = ReportDocument.Open(Orders());
        var saved = report.SetObjectFormat(new(Chart(report.Layout),
            [new("Caption", "=1+2"), new("CategoryAxis", "=Month"), new("ValueAxis", "Units")]));
        var data = JsonSerializer.Deserialize<JsonElement>("""
            {"rows":[{"orders.id":0,"orders.created_at":"2024-11-06"},
                     {"orders.id":27,"orders.created_at":"2025-01-10"}]}
            """);
        var result = await PrintedReport.RenderAsync(saved, data);
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var page = pdf.GetPage(1);
        var words = page.GetWords().ToArray();
        Assert.Contains(words, w => w.Text == "=1+2");
        Assert.Contains(words, w => w.Text == "=Month");
        Assert.Equal(2, words.Count(w => w.Text == "11/2024" && w.BoundingBox.Left > 100));
        Assert.Equal(2, words.Count(w => w.Text == "1/2025" && w.BoundingBox.Left > 100));
        // With one zero, only one of the two colored columns has area.
        Assert.Single(page.Paths, p => p.IsFilled && p.GetBoundingRectangle()!.Value.Width is > 50 and < 150);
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

    [SavedOrdersTest, InvariantCulture]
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
        var full = restored.GetPage(1);
        Assert.Empty(full.GetImages());
        var oldPlot = full.Paths.Where(p => p.IsFilled).Select(p => p.GetBoundingRectangle()!.Value).MaxBy(r => r.Width);
        Assert.Equal(oldPlot.Left, plot.BoundingBox.Left, 2);
        Assert.Equal(oldPlot.Width, plot.BoundingBox.Width, 2);
        Assert.True(oldPlot.Height > plot.BoundingBox.Height);
        Assert.Contains(full.GetWords(), w => w.Text == "OrdersHeading");
        Assert.Contains(full.GetWords(), w => w.Text == "Months");
        foreach (int number in Enumerable.Range(1, pdf.NumberOfPages))
        {
            double Group(UglyToad.PdfPig.Content.Page page) =>
                Assert.Single(page.GetWords(), w => w.Text == $"{number}/2024" && w.BoundingBox.Left < plot.BoundingBox.Left)
                    .BoundingBox.Bottom;
            Assert.Equal(Group(restored.GetPage(number)), Group(pdf.GetPage(number)));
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
