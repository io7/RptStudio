using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public class SubreportNameTests
{
    private static byte[] Sample => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SubreportNames.rpt"));
    private static JsonElement Data => JsonSerializer.Deserialize<JsonElement>(
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json")));

    [Fact]
    public void NativeFixtureRetainsBothLinksAndWidthsAfterEditingTheSharedChildAndOnePlacement()
    {
        byte[] sample = Sample;
        Assert.Equal(ControlTests.CreateLinkedSubreportSample("By-Map", "By_Map", 1800), sample);
        byte[] edited = Edit(sample, "By_Map");
        using var stream = new MemoryStream(edited);
        var placements = RptParser.Parse(stream).Report!.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().ToArray();
        Assert.Equal(new[] { "By-Map", "By_Map" }, placements.Select(p => p.SubreportName));
        Assert.Equal(new[] { 6500, 1800 }, placements.Select(p => p.Bounds.Width));
        Assert.Equal(new[] { 0, 60 }, placements.Select(p => p.Bounds.Left));
        Assert.Equal(new[] { "CustomerName", "CustomerCity" }, placements.Select(p => p.Links["Child key"].Split('.').Last()));
        Assert.All(placements, p => { Assert.Equal("OrderLines.rpt", p.ReportName); Assert.Equal(7, p.SubdocumentIndex); });
        var layout = ReportDocument.Open(edited).Layout;
        Assert.Equal("Customers List", layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Text1").Text);
        var child = Assert.Single(layout.Subreports).Layout;
        Assert.Equal("VS lines", child.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Text1").Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedChildPrintsThroughBothLinksAtTheirOwnWidths(bool supplyChildRows)
    {
        JsonElement data = supplyChildRows ? Data : JsonSerializer.SerializeToElement(new { rows = Data.GetProperty("rows") });
        var collision = await PrintedReport.RenderAsync(Edit(Sample, "By_Map"), data);
        var control = ControlTests.CreateLinkedSubreportSample("ByName", "ByCity", 1800);
        var reference = await PrintedReport.RenderAsync(Edit(control, "ByCity"), data);
        var page = PrintedReport.ReadPage(collision.Pdf, 1);
        Assert.Equal(1, page.Count);
        Assert.Equal(ExpectedPage(supplyChildRows), page.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        using var actual = PdfDocument.Open(collision.Pdf);
        using var expected = PdfDocument.Open(reference.Pdf);
        Assert.Equal(expected.GetPage(1).Letters.Select(l => (l.Value, l.StartBaseLine, l.EndBaseLine)),
            actual.GetPage(1).Letters.Select(l => (l.Value, l.StartBaseLine, l.EndBaseLine)));
    }

    [Fact]
    public async Task PlacementSpecificRowsUseTheNativeNamesEvenWhenTheCompanionNamesCollide()
    {
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = Data.GetProperty("rows"),
            subreports = new Dictionary<string, object>
            {
                ["By-Map"] = new[] { new { CustomerID = 19, CustomerName = "WideRow", CustomerCity = "ParentB" } },
                ["By_Map"] = new[] { new { CustomerID = 27, CustomerName = "NarrowRow", CustomerCity = "CityA" } }
            }
        });
        var result = await PrintedReport.RenderAsync(Edit(Sample, "By_Map"), data);
        var page = PrintedReport.ReadPage(result.Pdf, 1);
        var lines = page.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(new[] { "Customers List", "Customer ID Customer Name Customer Email Country City", "1 ParentA CityA",
            "VS lines", "Customer ID Customer Name Customer Email Country", "0", "Customer ID", "27", "1",
            "2 ParentB CityB", "VS lines", "Customer ID Customer Name Customer Email Country", "19 WideRow", "1",
            "Customer ID", "0" }, lines);
    }

    [Fact]
    public void FlattenedNestedNamesKeepThreeCompanionsWhenConvertingTheModelTwice()
    {
        static SubreportObject Sub(string name, ReportDefinition child) =>
            new() { Name = name, SubreportName = name, Report = child };
        static ReportDefinition Report(params SubreportObject[] objects) =>
            new() { Sections = [new Section { Type = SectionType.Details, HeightTwips = 300, Objects = [.. objects] }] };
        var leaf = Sub("A", Report());
        var parent = Sub("P", Report(leaf));
        var sibling = Sub("P_A", Report());
        var original = Report(sibling, parent);
        for (int i = 0; i < 2; i++)
        {
            var plan = Assert.IsType<SubreportCompanions>(SubreportCompanions.Resolve(original));
            var (_, companions) = RenderPrep.ConvertWithSubreports(plan.Report, omitConnections: true, keyedDescriptions: true, rowSentinel: true);
            Assert.Equal(3, companions.Count);
            Assert.Equal(new[] { "P_A", "P", "A" }, new[] { sibling.SubreportName, parent.SubreportName, leaf.SubreportName });
        }
    }

    private static byte[] Edit(byte[] sample, string narrowName)
    {
        var native = ReportDocument.Open(sample);
        var heading = Assert.Single(native.Layout.Subreports).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Text1");
        var narrow = native.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == narrowName);
        return native.SaveDesign(new DesignChanges
        {
            Labels = { [heading.Id] = "VS lines" }, Bounds = { [narrow.Id] = narrow.Bounds with { Left = 60 } }
        });
    }

    private static string[] ExpectedPage(bool childRows)
    {
        return ["Customers List", "Customer ID Customer Name Customer Email Country City", "1 ParentA CityA", "VS lines",
            "Customer ID Customer Name Customer Email Country", ..(childRows ? new[] { "11 LineOne", "12 LineTwo", "2" } : ["0"]),
            "Customer ID", ..(childRows ? new[] { "13", "1" } : ["0"]), "2 ParentB CityB", "VS lines",
            "Customer ID Customer Name Customer Email Country", "0", "Customer ID", "0"];
    }
}
