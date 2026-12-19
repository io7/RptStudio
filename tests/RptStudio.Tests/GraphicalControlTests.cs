using System.Text.Json;
using System.Text.Json.Nodes;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ControlTests
{
    private static readonly string[] ChartFamilies = ["Bar", "Line", "Area", "Pie", "Doughnut", "3D riser",
        "3D surface", "Scatter", "Radar", "Bubble", "Stock", "Numeric axis", "Gauge", "Gantt", "Funnel", "Histogram"];

    public static byte[] CreateGallery() => Fixture(includeGraphics: true);

    // The public desktop-test gallery uses the same native records as the focused tests.
    // Each drawing has a distinct placement, including styles whose subtype takes two bytes.
    private static byte[][] GraphicRecords(Storage root)
    {
        var records = new List<byte[]>();
        byte[] GraphicHeader(string name) => Frame(174, [..Frame(158, [..I32(1800), ..I32(640), ..new byte[8], ..Str(name)]), ..new byte[4]]);
        byte[] Position(int index) => Frame(190, [..U16(100 + index % 4 * 2000), ..U16(1100 + index / 4 * 720)]);
        for (int style = 0; style < ChartFamilies.Length; style++)
        {
            int subtype = style * 10;
            byte[] ordinal = subtype < 128 ? [(byte)subtype] : [(byte)(128 | subtype >> 8), (byte)subtype];
            byte[] titles = new[] { ChartFamilies[style] + " example", "", "", "", "", "Category", "Value", "" }.SelectMany(Str).ToArray();
            records.Add([..Frame(180, Frame(179, GraphicHeader("Chart" + style))), ..Position(style),
                ..Frame(289, [(byte)style, ..ordinal, ..titles, ..new byte[40]]), ..Frame(181)]);
        }
        records.Add([..Frame(182, Frame(179, GraphicHeader("RegionMap"))), ..Position(16),
            ..Frame(281, [..Str("Customer.Region"), 0, 0, 0]), ..Frame(283, [0, 0, ..Str("Customers by region"), ..new byte[17]]), ..Frame(183)]);
        records.Add([..Frame(177, [..GraphicHeader("CustomerPhoto"), ..Str("Customer.Photo"), ..new byte[16]]), ..Position(17), ..Frame(178)]);
        // An original 2x1, 24-bit bitmap with one red pixel and one green pixel.
        byte[] bmp = [0x42,0x4d,62,0,0,0,0,0,0,0,54,0,0,0,40,0,0,0,2,0,0,0,1,0,0,0,1,0,24,0,
            0,0,0,0,8,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,255,0,255,0,0,0];
        for (int i = 0; i < 2; i++)
        {
            int number = 8 + i;
            var storage = root.CreateStorage("Embedding " + number);
            storage.CreationTime = storage.ModifiedTime = DateTime.FromFileTimeUtc(0);
            var type = new Guid(i == 0 ? "00000316-0000-0000-c000-000000000046" : "00020820-0000-0000-c000-000000000046");
            if (i == 1) storage.CLSID = type;
            using (var data = storage.CreateStream("CONTENTS")) data.Write(bmp);
            using (var info = storage.CreateStream("\u0001CompObj"))
            {
                info.Write(new byte[12]);
                info.Write((i == 0 ? type : Guid.Empty).ToByteArray());
            }
            string name = i == 0 ? "Logo" : "EmbeddedSheet";
            records.Add([..Frame(175, GraphicHeader(name)), ..Position(18+i), ..Frame(189, I32(number)), ..Frame(176)]);
        }
        using var opaque = root.CreateStream("Uninterpreted");
        opaque.Write("FWS"u8);
        return records.ToArray();
    }

    [Fact]
    public void SavingAnotherControlPreservesOpaqueEmbeddedContent()
    {
        var doc = ReportDocument.Open(CreateGallery());
        var item = All(doc.Layout).Single(o => o.Name == "Text1");
        var saved = doc.SaveDesign(new() { Labels = { [item.Id] = "Edited" } });
        using var compound = RootStorage.Open(new MemoryStream(saved));
        using var stream = compound.OpenStream("Uninterpreted");
        byte[] opaque = new byte[stream.Length];
        stream.ReadExactly(opaque);
        Assert.Equal("FWS"u8.ToArray(), opaque);
    }

    public static TheoryData<int, string> Styles
    {
        get
        {
            var styles = new TheoryData<int, string>();
            for (int i = 0; i < ChartFamilies.Length; i++) styles.Add(i, ChartFamilies[i]);
            return styles;
        }
    }

    [Theory, MemberData(nameof(Styles))]
    public void ChartStyleTitleAndPlacementSurviveIndependentEdits(int code, string family)
    {
        byte[] bytes = Fixture(includeGraphics: true);
        var report = ReportDocument.Open(bytes);
        var chart = All(report.Layout).Single(c => c.Name == "Chart" + code);
        Assert.Equal(family, chart.Chart!.Family);
        Assert.Equal(code * 10, chart.Chart.Subtype);
        Assert.Equal("Category", chart.Chart.CategoryAxis);
        Assert.Equal("Value", chart.Chart.ValueAxis);
        Assert.True(chart.Editable);
        var changes = new DesignChanges();
        changes.Labels[chart.Id] = "Révisé " + code;
        changes.Bounds[chart.Id] = chart.Bounds with { Width = 1950 };
        var copy = ReportDocument.Open(report.SaveDesign(changes));
        var saved = All(copy.Layout).Single(c => c.Id == chart.Id);
        Assert.Equal(chart.Chart with { Title = changes.Labels[chart.Id] }, saved.Chart);
        Assert.Equal(changes.Bounds[chart.Id], saved.Bounds);
        Assert.Equal(bytes, report.SaveDesign(new()));
    }

    [Theory]
    [InlineData("Text")]
    [InlineData("Line")]
    [InlineData("Box")]
    [InlineData("Field")]
    public void InsertAfterMapKeepsTheNewControlAndExistingGraphicsInOrder(string kind)
    {
        var report = ReportDocument.Open(CreateGallery());
        var header = report.Layout.Sections[0];
        string? binding = kind == "Field" ? report.Layout.DatabaseFields.First() : null;
        var bytes = report.InsertControl(new("", 0, kind, "Legend", new(100, 4700, 1100, kind == "Line" ? 0 : 240),
            kind == "Text" ? "Key" : null) { Binding = binding });
        var reopened = ReportDocument.Open(bytes);
        var items = reopened.Layout.Sections[0].Objects;
        var item = Assert.Single(items, o => o.Name == "Legend");
        Assert.Equal(kind, item.Kind);
        Assert.Equal(binding, item.Binding);
        Assert.Equal(4700, item.Bounds.Top);
        Assert.Equal(header.Objects.Select(o => (o.Name, o.Kind, o.Bounds, o.Text)),
            items.Take(items.Count - 1).Select(o => (o.Name, o.Kind, o.Bounds, o.Text)));
        Assert.Equal(bytes, reopened.SaveDesign(new()));
        var cleared = ReportDocument.Open(reopened.DeleteControl(item.Id));
        Assert.Equal(header.Objects.Select(o => (o.Name, o.Kind)), cleared.Layout.Sections[0].Objects.Select(o => (o.Name, o.Kind)));
    }

    [Fact]
    public void AnEmbeddedGalleryKeepsControlsAddedAfterTheMap()
    {
        var original = ReportDocument.Open(CreateGallery());
        var inner = Assert.Single(All(original.Layout), o => o.Kind == "Subreport");
        var source = original.DeleteControl(inner.Id);
        var parent = ReportDocument.Open(ReportDocument.CreateBlank());
        var report = ReportDocument.Open(parent.InsertControl(new("", 0, "Subreport", "ChartBook", new(0, 0, 9000, 5500))
            { Report = source, ReportName = "Gallery" }));
        var child = Assert.Single(report.Layout.Subreports);
        int section = child.Layout.Sections.ToList().FindIndex(s => s.Objects.Any(o => o.Kind == "Map"));
        var copy = report.InsertControl(new(child.Id, section, "Text", "MapKey", new(0, 4700, 1100, 240), "Legend"));
        var updated = ReportDocument.Open(copy);
        var controls = Assert.Single(updated.Layout.Subreports).Layout.Sections[section].Objects;
        Assert.Equal("Legend", Assert.Single(controls, o => o.Name == "MapKey").Text);
        Assert.Single(controls, o => o.Kind == "Map");
        Assert.DoesNotContain(All(updated.Layout), o => o.Name == "MapKey");
    }

    [Fact]
    public async Task ThePrintedHeaderUsesTheReopenedCaptionAfterAMap()
    {
        var report = ReportDocument.Open(CreateGallery());
        byte[] file = report.InsertControl(new("", 0, "Text", "Legend", new(100, 4700, 2100, 280), "LegendAfterMap"));
        var printed = await PrintedReport.RenderAsync(file, JsonSerializer.Deserialize<JsonElement>("""[{"CustomerID":1}]"""));
        Assert.Contains("LegendAfterMap", PrintedReport.ReadPage(printed.Pdf, 1).Text);
    }

    [Theory]
    [InlineData(false, false, 75)]
    [InlineData(true, false, 75)]
    [InlineData(false, true, 75)]
    [InlineData(true, true, 1)]
    public async Task AReportHeaderStaysOnTheFirstPageWhenItsChildContinues(bool photo, bool field, int count)
    {
        var bytes = CreateGallery();
        var sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PrintPreview.json"));
        var input = JsonNode.Parse(sample)!;
        var rows = input["subreports"]!["Subreport1"]!.AsArray();
        while (rows.Count > count) rows.RemoveAt(rows.Count - 1);
        if (photo)
            input["rows"]![0]!["Customer.Photo"] = Convert.ToBase64String(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PictureMark.png")));
        if (field)
        {
            var doc = ReportDocument.Open(bytes);
            bytes = doc.InsertControl(new("", 0, "Field", "MainNumber", new(4500, 4700, 1200, 240))
                { Binding = doc.Layout.DatabaseFields.Single(s => s.EndsWith(".CustomerID", StringComparison.Ordinal)) });
        }
        var printed = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(input));
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        Assert.Equal(count == 1 ? 1 : 3, pdf.NumberOfPages);
        var pages = Enumerable.Range(1, pdf.NumberOfPages).Select(i => PrintedReport.ReadPage(printed.Pdf, i).Text).ToArray();
        Assert.Contains("Customers List", pages[0]);
        Assert.Equal(photo ? 3 : 2, pdf.GetPage(1).GetImages().Count());
        Assert.All(pages.Skip(1), page => Assert.DoesNotContain("Customers List", page));
        Assert.Contains("$1,001", pages[0]);
        if (count > 1) Assert.Contains("$1,075", pages[^1]);
        Assert.Equal(count, pages.Sum(page => page.Count(c => c == '$')));
        Assert.Contains("Main dispatch", pages[^1]);
        var city = Assert.Single(pdf.GetPage(pdf.NumberOfPages).GetWords(), word => word.Text == "Mainville");
        // The engine may emit text commands outside the visible page.
        Assert.InRange(city.BoundingBox.Bottom, 0, (double)pdf.GetPage(pdf.NumberOfPages).Height);
        Assert.InRange(city.BoundingBox.Top, 0, (double)pdf.GetPage(pdf.NumberOfPages).Height);
    }

    [Theory]
    [InlineData("Picture", "Logo")]
    [InlineData("OLE object", "EmbeddedSheet")]
    [InlineData("Map", "RegionMap")]
    [InlineData("BLOB field", "CustomerPhoto")]
    public void DrawingRetainsItsSourceWhenMoved(string kind, string name)
    {
        var report = ReportDocument.Open(Fixture(includeGraphics: true));
        var item = All(report.Layout).Single(o => o.Kind == kind);
        Assert.Equal(name, item.Name);
        var changes = new DesignChanges();
        changes.Bounds[item.Id] = item.Bounds with { Left = 150, Height = 700 };
        if (kind == "Map")
        {
            Assert.Equal("Customer.Region", item.Binding);
            changes.Labels[item.Id] = "Region totals";
        }
        if (kind == "BLOB field") Assert.Equal("Customer.Photo", item.Binding);
        if (item.PictureId is { } picture)
        {
            Assert.StartsWith("data:image/bmp;base64,Qk0", report.Layout.Pictures[picture].DataUrl);
            Assert.Equal(kind == "OLE object", report.Layout.Pictures[picture].IsOle);
        }
        var reopened = ReportDocument.Open(report.SaveDesign(changes));
        var after = All(reopened.Layout).Single(o => o.Id == item.Id);
        Assert.Equal(changes.Bounds[item.Id], after.Bounds);
        Assert.Equal(item.Binding, after.Binding);
        Assert.Equal(kind == "Map" ? "Region totals" : item.Text, after.Text);
        Assert.Equal(report.Layout.Pictures, reopened.Layout.Pictures);
    }
}
