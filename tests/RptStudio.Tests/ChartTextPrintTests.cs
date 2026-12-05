using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class ChartTextPrintTests
{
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
        Assert.Equal(3, pdf.NumberOfPages);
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
