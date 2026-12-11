using System.Data;
using Majorsilence.Crystal.RptEngine;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class PrintedReportTests
{
    // This prints through the upstream engine's own export, which RptStudio does not use. Its PDF
    // writer breaks in a culture whose minus sign is not "-" (ModelPrinter works around that).
    [Fact, InvariantCulture]
    public async Task NativeEditsPrintTheNewHeadingAndFieldValueOnThePage()
    {
        byte[] original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt"));
        var report = ReportDocument.Open(original);
        byte[] renamed = report.SaveCopy(new Dictionary<string, string> { ["Text1"] = "Dispatch" });
        var placement = new NewControl("", 0, "Field", "HeaderCity", new(200, 120, 1400, 220))
        {
            Binding = "CReport_Models_Customer.CustomerCity"
        };
        byte[] saved = ReportDocument.Open(renamed).InsertControl(placement);

        using var rows = new DataTable();
        rows.Columns.Add("CustomerID", typeof(int));
        foreach (string name in new[] { "CustomerName", "CustomerCity", "CustomerCountry", "CustomerEmail" })
            rows.Columns.Add(name, typeof(string));
        rows.Rows.Add(47, "Fictional", "Ambervale", "Example", "sample@example.invalid");

        ReportEngine.Init();
        var engine = new ReportEngine();
        using var source = new MemoryStream(saved);
        var export = await engine.ExportWithWarningsAsync(source, new RuntimeOverrides { Data = rows }, ExportFormat.Pdf);
        Assert.Empty(export.Warnings);
        using var pdf = PdfDocument.Open(export.Bytes);
        var page = Assert.Single(pdf.GetPages());
        var words = page.GetWords().ToList();
        var title = Assert.Single(words, word => word.Text == "Dispatch");
        var row = Assert.Single(words, word => word.Text == "Fictional");
        var cities = words.Where(word => word.Text == "Ambervale").ToList();

        // PDF coordinates increase from the bottom of the page.
        Assert.Equal(2, cities.Count);
        Assert.Contains(cities, city => city.BoundingBox.Left < title.BoundingBox.Left
            && city.BoundingBox.Bottom > row.BoundingBox.Top);
        Assert.Contains(cities, city => city.BoundingBox.Left > row.BoundingBox.Right
            && city.BoundingBox.Bottom < row.BoundingBox.Top);
    }
}
