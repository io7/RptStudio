using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class PrintPreviewTests
{
    [Fact]
    public async Task DirectPrintAndChildTabsCountTheOriginalUtf8InputOnce()
    {
        byte[] blank = ReportDocument.CreateBlank();
        var parent = ReportDocument.Open(ReportDocument.Open(blank).InsertControl(
            new("", 0, "Subreport", "Child", new(0, 0, 8800, 900)) { Report = blank, ReportName = "Details.rpt" }));
        var placement = Assert.Single(parent.Layout.Sections.SelectMany(s => s.Objects), o => o.Kind == "Subreport");
        var file = parent.SetObjectFormat(new(new("", placement.FormatIndex!.Value), [new("OnDemand", "true")]));
        var main = await PrintedReport.RenderAsync(file, JsonSerializer.Deserialize<JsonElement>("[{}]"));
        var target = Assert.Single(main.Links).Target;

        // The two-byte character must not count as one UTF-16 code unit or six re-escaped characters.
        const string prefix = "{\"rows\":[{}],\"subreports\":{\"Child\":[{\"Memo\":\"";
        const string suffix = "\"}]}}";
        var data = prefix + "ø" + new string('x', PrintData.MaxJsonBytes - prefix.Length - suffix.Length - 2) + suffix;
        using (var exact = JsonDocument.Parse(data))
        {
            Assert.NotEmpty((await PrintedReport.RenderAsync(file, exact.RootElement)).Pdf);
            Assert.NotEmpty((await SubreportPreview.RenderAsync(file, exact.RootElement, [target])).Pdf);
        }
        using var large = JsonDocument.Parse(data.Insert(prefix.Length, "x"));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(file, large.RootElement));
        Assert.Contains("8 MiB", error.Message);
        var drill = await Assert.ThrowsAsync<ArgumentException>(() => SubreportPreview.RenderAsync(file, large.RootElement, [target]));
        Assert.Equal(error.Message, drill.Message);
    }

    [Fact]
    public async Task OversizedReportIsRejectedBeforeParsingItsContents()
    {
        var bytes = new byte[ReportDocument.MaxFileSize + 1];
        var main = await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(bytes, default));
        Assert.Contains("16 MiB", main.Message);
        var child = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SubreportPreview.RenderAsync(bytes, default, [new(0, 0, new())]));
        Assert.Equal(main.Message, child.Message);
    }

    [Fact]
    public async Task PrintedSnapshotPaginatesChildRowsAndKeepsTheNativeParentEdit()
    {
        byte[] original = ControlTests.Fixture();
        var design = ReportDocument.Open(original);
        var title = design.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Text1");
        var changes = new DesignChanges { Labels = { [title.Id] = "Preview dispatch" } };
        var template = design.SaveDesign(changes);
        using var data = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PrintPreview.json")));
        var printed = await PrintedReport.RenderAsync(template, data.RootElement);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Empty(printed.Warnings);
        Assert.True(pdf.NumberOfPages >= 2);
        var first = PrintedReport.ReadPage(printed.Pdf, 1);
        var last = PrintedReport.ReadPage(printed.Pdf, pdf.NumberOfPages);
        Assert.Equal(pdf.NumberOfPages, first.Count);
        Assert.Equal(pdf.NumberOfPages, last.Number);
        Assert.Contains("1,001", first.Text);
        Assert.Contains("($84)", first.Text);
        Assert.DoesNotContain("1,075", first.Text);
        Assert.Contains("1,075", last.Text);
        Assert.Contains("Mainville", last.Text);
        Assert.Matches(@"kr\s*-42", last.Text);
        Assert.Contains("Preview dispatch", string.Join(" ",pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text)));
        Assert.DoesNotContain("Preview dispatch", design.Layout.Sections.SelectMany(s => s.Objects).Select(o => o.Text));
        using var picture = SKBitmap.Decode(first.Image);
        Assert.NotNull(picture);
        Assert.InRange(picture.Width, 600, 1800);
        Assert.InRange(picture.Height, 600, 1800);
        Assert.Contains(picture.Pixels, p => p.Red < 100 && p.Green < 100 && p.Blue < 100);
        Assert.Equal(SKColors.White, picture.GetPixel(0, 0));
        Assert.Throws<ArgumentException>(() => PrintedReport.ReadPage(printed.Pdf, 0));
        Assert.Throws<ArgumentException>(() => PrintedReport.ReadPage(printed.Pdf, last.Count + 1));
    }

    [Fact]
    public void BothCrystalNamesResolveToTheSameEmbeddedReport()
    {
        var report = new ReportDefinition { Sections = [new Section { Objects = [
            new SubreportObject { SubreportName = "Subreport1", ReportName = "Orders.rpt", Report = new ReportDefinition() }] }] };
        foreach (var name in new[] { "orders.RPT", "Subreport1" })
        {
            using var data = JsonDocument.Parse($$$"""{"subreports":{"{{{name}}}":[{"Code":"001","Amount":1.25}]}}""");
            var table = PrintData.Read(data.RootElement, report).SubreportData[name];
            Assert.Equal("001", table.Rows[0]["Code"]);
            Assert.Equal(1.25m, table.Rows[0]["Amount"]);
        }
        using var both = JsonDocument.Parse("""{"subreports":{"Orders.rpt":[],"Subreport1":[]}}""");
        Assert.Throws<ArgumentException>(() => PrintData.Read(both.RootElement, report));
    }

    [Fact]
    public void NativeDateColumnsDistinguishIsoDatesFromTextAndHandleSparseRows()
    {
        var report = new ReportDefinition { DataSources = [new() { Tables = [new() { Name = "Orders", Columns = [
            new() { Name = "Date", DataType = "DateTime" }, new() { Name = "Part", DataType = "String" }] }] }] };
        using var data = JsonDocument.Parse("""[{"Part":"2026-12-03","Orders.Date":null},{"Orders.Date":"2026-12-03","Optional":true}]""");
        var table = PrintData.Read(data.RootElement, report).Data!;
        Assert.Equal("2026-12-03", table.Rows[0]["Part"]);
        Assert.Equal(DBNull.Value, table.Rows[0]["Orders.Date"]);
        Assert.Equal(new DateTime(2026,12,3), table.Rows[1]["Orders.Date"]);
        Assert.Equal(true, table.Rows[1]["Optional"]);
    }

    [Fact]
    public void SparseMainAndChildRowsShareOnePreviewLimit()
    {
        var child = new SubreportObject { SubreportName = "Child", Report = new ReportDefinition() };
        var report = new ReportDefinition { Sections = [new Section { Objects = [child] }] };
        // Each individual dataset fits. Its 1,001 rows and 1,000 columns reserve over a million cells.
        var rows = new Dictionary<string, bool>[1001];
        rows[0] = Enumerable.Range(0, 1000).ToDictionary(i => $"Field{i}", _ => true);
        Array.Fill(rows, new Dictionary<string, bool>(), 1, rows.Length - 1);
        var input = JsonSerializer.SerializeToElement(new { rows, subreports = new { Child = rows } });
        var error = Assert.Throws<ArgumentException>(() => PrintData.Read(input, report));
        Assert.Contains("across all datasets", error.Message);
    }

    [Theory]
    [InlineData("""{"subreports":{"Missing":[]}}""")]
    [InlineData("""[{"Amount":true},{"Amount":1}]""")]
    [InlineData("""[{"Amount":1,"amount":2}]""")]
    [InlineData("""[{"Name":{"Value":1}}]""")]
    [InlineData("""{"rows":{},"unused":[]}""")]
    public void InvalidPreviewInputsAreReported(string input)
    {
        using var data = JsonDocument.Parse(input);
        Assert.Throws<ArgumentException>(() => PrintData.Read(data.RootElement, new ReportDefinition()));
    }
}
