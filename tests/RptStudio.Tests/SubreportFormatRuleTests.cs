using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

// A conditional format on an object in a subreport that the parent places twice. The print copies
// the child design for each placement, so each copy must keep the format's inputs.
public sealed class SubreportFormatRuleTests
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    private static (ReportDocument Doc, string Scope, LayoutObject Obj) Child(string kind)
    {
        var doc = ReportDocument.Open(Fixture("LinkedSubreport.rpt"));
        var child = Assert.Single(doc.Layout.Subreports);
        var obj = child.Layout.Sections.SelectMany(s => s.Objects).First(o => o.Kind == kind && o.FormatIndex != null &&
            (kind != "Field" || o.Binding?.EndsWith("CustomerName", StringComparison.OrdinalIgnoreCase) == true));
        return (doc, child.Id, obj);
    }

    private static async Task<string> Text(byte[] report)
    {
        using var data = JsonDocument.Parse(Fixture("LinkedSubreport.json"));
        var printed = await PrintedReport.RenderAsync(report, data.RootElement);
        return string.Concat(Enumerable.Range(1, PrintedReport.ReadPage(printed.Pdf, 1).Count).Select(n => PrintedReport.ReadPage(printed.Pdf, n).Text));
    }

    // The heading reads no record. An occurrence with records hides it; one without records
    // prints it as stored, which no SP40 print on file confirms or rules out (unmeasured).
    [Fact]
    public async Task ASuppressFormulaHidesTheHeadingWhereTheChildHasRecords()
    {
        var (doc, scope, obj) = Child("Text");
        string heading = obj.Text.Trim();
        var edited = doc.SetObjectFormat(new(new FormatTarget(scope, obj.FormatIndex!.Value), [new("Suppress", Formula: "true", Syntax: "Crystal")]));
        string text = await Text(edited);
        string withRecords = text[text.IndexOf("ParentA", StringComparison.Ordinal)..text.IndexOf("ParentB", StringComparison.Ordinal)];
        Assert.Contains("LineOne", withRecords);
        Assert.DoesNotContain(heading, withRecords);
    }

    [Fact]
    public async Task ASuppressFormulaHidesAChildFieldInEachPlacement()
    {
        var (doc, scope, obj) = Child("Field");
        Assert.Contains("LineOne", await Text(Fixture("LinkedSubreport.rpt")));
        var edited = doc.SetObjectFormat(new(new FormatTarget(scope, obj.FormatIndex!.Value), [new("Suppress", Formula: "true", Syntax: "Crystal")]));
        Assert.DoesNotContain("LineOne", await Text(edited));
    }

    // The heading sits outside the child's table, and the child also has the one-row dataset
    // the print gives each subreport. A reference without a dataset there did not compile.
    [Fact]
    public async Task AColorFormulaOnAChildHeadingPrints()
    {
        var (doc, scope, obj) = Child("Text");
        var edited = doc.SetObjectFormat(new(new FormatTarget(scope, obj.FormatIndex!.Value), [new("BackColor", Formula: "255", Syntax: "Crystal")]));
        using var data = JsonDocument.Parse(Fixture("LinkedSubreport.json"));
        var printed = await PrintedReport.RenderAsync(edited, data.RootElement);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        var page = pdf.GetPage(1);
        var red = page.Paths.Where(p => p.IsFilled && p.FillColor?.ToRGBValues() is (1, 0, 0) && p.GetBoundingRectangle() is not null)
            .Select(p => p.GetBoundingRectangle()!.Value).ToArray();
        var headings = page.GetWords().Where(w => w.Text == "Customers").ToArray();
        Assert.Equal(5, headings.Length);
        // The main heading has no format. Two of the four child occurrences have records; the
        // two without print the stored colour (unmeasured, as with Suppress above).
        Assert.Equal(2, headings.Count(w => red.Any(r => r.Left <= w.BoundingBox.Left && r.Right >= w.BoundingBox.Right &&
            r.Bottom <= w.BoundingBox.Bottom + 1 && r.Top >= w.BoundingBox.Top - 1)));
    }

    [Fact]
    public void OnlyAFieldReadOutsideATableAndOutsideAStringNamesItsDataset()
    {
        const string read = "Fields!RptStudioFormatValue1.Value";
        string Rdl(string heading, string literal, string inTable) =>
            "<Report xmlns=\"http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition\"><DataSets>" +
            "<DataSet Name=\"DataSet1\"><Fields><Field Name=\"RptStudioFormatValue1\" /></Fields></DataSet>" +
            "<DataSet Name=\"CrystalSubreportRow\"><Fields><Field Name=\"Row\" /></Fields></DataSet></DataSets><Body><ReportItems>" +
            $"<Textbox Name=\"Heading\"><Value>{heading}</Value></Textbox><Textbox Name=\"Caption\"><Value>{literal}</Value></Textbox>" +
            $"<Table Name=\"Rows\"><Details><Textbox Name=\"Cell\"><Value>{inTable}</Value></Textbox></Details></Table>" +
            "</ReportItems></Body></Report>";
        string scoped = PrintConditionalFormats.ScopeOutsideDataRegions(Rdl($"=\"{read}\" &amp; {read}", read, "=" + read));
        Assert.Equal(Rdl($"=\"{read}\" &amp; First({read}, \"DataSet1\")", read, "=" + read), scoped);
    }
}
