using System.Text.Json;
using System.Text.Json.Nodes;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Microsoft.Data.Sqlite;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using Xunit;

namespace RptStudio.Tests;

public sealed class DatabasePictureTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, name);
    private static byte[] Catalog => File.ReadAllBytes(Fixture("ProductCatalog.rpt"));
    private static readonly SKColor Red = new(213, 31, 69), Green = new(7, 154, 115);
    private static byte[] Swatch(SKColor color, int size = 24)
    {
        using var image = new SKBitmap(size, size);
        image.Erase(color);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    public async Task ReadsOnlyPlacedBlobColumnsAndExportsTheCorrectPictureBesideEachProduct()
    {
        var path = Fixture("ProductPictures.sqlite");
        var db = File.ReadAllBytes(path);
        var original = Catalog;
        var previous = JsonSerializer.SerializeToElement(new { reportDate = "2026-01-02" });
        var result = await PrintedReport.RenderAsync(original, previous, sqlitePath: path);
        var data = JsonNode.Parse(result.RefreshedData!)!;
        var products = data["tables"]!["product"]!;
        Assert.Null(products[2]!["image"]);
        Assert.False(data["tables"]!["supplier"]![0]!.AsObject().ContainsKey("logo"));
        Assert.Equal("2026-01-02", data["reportDate"]!.GetValue<string>());
        void Check(PrintedReport print, SKColor first, SKColor second)
        {
            var page = PrintedReport.ReadPage(print.Pdf, 1);
            Assert.Equal(1, page.Count);
            Assert.Contains("Fir Desk", page.Text);
            Assert.Contains("Linen Chair", page.Text);
            Assert.DoesNotContain("Unmatched Stool", page.Text);
            using var image = SKBitmap.Decode(page.Image);
            SKColor At(double y) => image.GetPixel((int)(image.Width * .089), (int)(image.Width * y));
            Assert.Equal(first, At(.253));
            Assert.Equal(second, At(.279));
        }
        Check(result, Red, Green);
        var same = await PrintedReport.RenderAsync(original, JsonSerializer.SerializeToElement(data));
        Check(same, Red, Green);
        products[0]!["image"] = products[1]!["image"]!.DeepClone();
        products[1]!["image"] = null;
        Check(await PrintedReport.RenderAsync(original, JsonSerializer.SerializeToElement(data)), Green, SKColors.White);
        products[0]!["name"] = "Z - Fir Desk";
        Check(await PrintedReport.RenderAsync(original, JsonSerializer.SerializeToElement(data)), new SKColor(242, 245, 248), Green);
        Assert.Equal(original, Catalog);
        Assert.Equal(db, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("JPEG")]
    [InlineData("BMP")]
    public async Task PrintsOtherSupportedRasterFormatsFromTheirOriginalBytes(string format)
    {
        byte[] bytes = Swatch(Red);
        if (format == "BMP") bytes = NativePicture.FromImage(bytes).Bitmap;
        else
        {
            using var bitmap = SKBitmap.Decode(bytes);
            using var jpeg = bitmap.Encode(SKEncodedImageFormat.Jpeg, 95);
            bytes = jpeg.ToArray();
        }
        var data = JsonNode.Parse(File.ReadAllText(Fixture("LinkedProducts.json")))!;
        data["tables"]!["product"]![0]!["image"] = Convert.ToBase64String(bytes);
        var result = await PrintedReport.RenderAsync(Catalog, JsonSerializer.SerializeToElement(data));
        using var page = SKBitmap.Decode(PrintedReport.ReadPage(result.Pdf, 1).Image);
        var pixel = page.GetPixel((int)(page.Width * .089), (int)(page.Width * .253));
        Assert.InRange(Math.Abs(pixel.Red - Red.Red), 0, 3);
        Assert.InRange(Math.Abs(pixel.Green - Red.Green), 0, 3);
        Assert.InRange(Math.Abs(pixel.Blue - Red.Blue), 0, 3);
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("aGVsbG8=")]
    [InlineData(12)]
    public async Task InvalidSuppliedPictureNamesItsQualifiedField(object value)
    {
        var row = new Dictionary<string, object> { ["product.image"] = value };
        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            PrintedReport.RenderAsync(Catalog, JsonSerializer.SerializeToElement(new[] { row })));
        Assert.Contains("product.image", error.Message);
    }

    [Fact]
    public async Task EmbeddedCatalogUsesItsOwnDataset()
    {
        var blank = ReportDocument.Open(ReportDocument.CreateBlank());
        var imported = blank.InsertControl(new("", 0, "Subreport", "Items", new(120, 60, 10500, 900)) {
            Report = Catalog, ReportName = "Catalog.rpt" });
        var tables = JsonNode.Parse(File.ReadAllText(Fixture("LinkedProducts.json")))!;
        tables["tables"]!["product"]![0]!["image"] = Convert.ToBase64String(Swatch(Green));
        var row = new Dictionary<string, object> { ["product.image"] = "main scope is unrelated" };
        var input = JsonSerializer.SerializeToElement(new { rows = new[] { row }, subreports = new Dictionary<string, JsonNode> { ["/1"] = tables } });
        var result = await PrintedReport.RenderAsync(imported, input);
        var page = PrintedReport.ReadPage(result.Pdf, 1);
        Assert.Contains("Fir Desk", page.Text);
        using var image = SKBitmap.Decode(page.Image);
        Assert.Contains(Green, image.Pixels);
    }

    private static (ReportDefinition Report, ReportLayout Layout) TwoSources(bool coincident = false)
    {
        var sample = ReportDocument.Open(Catalog).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Kind == "BLOB field");
        var left = sample with { Name = "First", Binding = "A.Photo", Bounds = new(0, 0, 400, 300) };
        var right = left with { Name = "Second", Binding = "B.Photo", Bounds = new(coincident ? 0 : 410, 0, 600, 350) };
        ImageObject Parsed(LayoutObject item) => new() {
            Source = ImageSourceKind.Database, FieldName = "Photo", Bounds = item.Bounds with { Width = 0, Height = 0 } };
        DatabaseField Field(string table) => new() { Name = "Photo", TableName = table, ColumnName = "Photo", DataType = "String" };
        var report = new ReportDefinition { Fields = [Field("A"), Field("B")],
            Sections = [new Section { Objects = [Parsed(left), Parsed(right)] }] };
        var layout = new ReportLayout(10000, [new LayoutSection("Details", 600, false, [left, right])]);
        return (report, layout);
    }

    [Fact]
    public void QualifiedSourcesKeepTheirOwnPicturesSizesAndScalarColumns()
    {
        var (report, layout) = TwoSources();
        var red = Swatch(Red); var green = Swatch(Green);
        var row = new Dictionary<string, object> { ["A.Photo"] = Convert.ToBase64String(red),
            ["B.Photo"] = Convert.ToBase64String(green), ["RptStudioPicture1"] = "existing field" };
        var data = PrintData.Read(JsonSerializer.SerializeToElement(new[] { row }), report);
        DatabasePictures.Apply(report, layout, data);
        var pictures = report.Sections[0].Objects.Cast<ImageObject>().ToArray();
        var printed = data.Data!.Rows[0];
        Assert.Equal("existing field", printed["RptStudioPicture1"]);
        Assert.Equal(row["A.Photo"], printed["A.Photo"]);
        Assert.Equal(red, (byte[])printed[pictures[0].FieldName]);
        Assert.Equal(green, (byte[])printed[pictures[1].FieldName]);
        Assert.Equal(layout.Sections[0].Objects.Select(o => o.Bounds), pictures.Select(o => o.Bounds));
        Assert.Equal(["First", "Second"], pictures.Select(o => o.Name));
    }

    [Fact]
    public void AmbiguousFieldsAndCoincidentUnidentifiedPlacementsNameTheAffectedField()
    {
        var (report, layout) = TwoSources();
        var data = PrintData.Read(JsonSerializer.SerializeToElement(new[] { new { Photo = "unqualified" } }), report);
        Assert.Contains("Qualify", Assert.Throws<ArgumentException>(() => DatabasePictures.Apply(report, layout, data)).Message);
        (report, layout) = TwoSources(coincident: true);
        var row = new Dictionary<string, object> { ["A.Photo"] = Convert.ToBase64String(Swatch(Red)) };
        data = PrintData.Read(JsonSerializer.SerializeToElement(new[] { row }), report);
        Assert.Contains("A.Photo", Assert.Throws<InvalidDataException>(() => DatabasePictures.Apply(report, layout, data)).Message);
        data = PrintData.Read(JsonSerializer.SerializeToElement(new[] { new { Photo = (string?)null } }), report);
        DatabasePictures.Apply(report, layout, data);
        Assert.Equal(2, report.Fields.Count);
    }

    [Fact]
    public void AnUnlinkedTableUsedOnlyByAPictureIsOptionalUntilItSuppliesPixels()
    {
        var (report, layout) = TwoSources();
        report.Fields.Add(new DatabaseField { Name = "Caption", TableName = "A", ColumnName = "Caption", DataType = "String" });
        report.Sections[0].Objects.Add(new FieldObject { FieldName = "Caption" });
        Assert.False(report.ReadsTable("B"));
        var sources = DatabasePictures.Sources(report, layout);
        var folder = Directory.CreateTempSubdirectory("rptstudio-picture-table-");
        string path = Path.Combine(folder.FullName, "Optional.sqlite");
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TABLE A(Caption TEXT,Photo BLOB); INSERT INTO A VALUES('Shelf',NULL)";
            cmd.ExecuteNonQuery();
            var empty = JsonSerializer.SerializeToElement(new { });
            using var first = SqlitePreviewData.Read(path, report, empty, sources);
            Assert.False(first.RootElement.GetProperty("tables").TryGetProperty("B", out _));
            Assert.Single(PrintData.Read(first.RootElement, report, pictureFields: sources).Data!.Rows.Cast<System.Data.DataRow>());
            cmd.CommandText = "CREATE TABLE B(Photo BLOB); INSERT INTO B VALUES($green)";
            var green = Swatch(Green);
            cmd.Parameters.AddWithValue("$green", green);
            cmd.ExecuteNonQuery();
            using var next = SqlitePreviewData.Read(path, report, empty, sources);
            var data = PrintData.Read(next.RootElement, report, pictureFields: sources);
            DatabasePictures.Apply(report, layout, data);
            var pic = (ImageObject)report.Sections[0].Objects[1];
            Assert.Equal(green, (byte[])data.Data!.Rows[0][pic.FieldName]);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void PixelBudgetIncludesRepeatedOutputRows()
    {
        var (report, layout) = TwoSources();
        var row = new Dictionary<string, object> { ["A.Photo"] = Convert.ToBase64String(Swatch(Red, 1024)) };
        var data = PrintData.Read(JsonSerializer.SerializeToElement(Enumerable.Repeat(row, 33)), report);
        Assert.Contains("picture pixels", Assert.Throws<ArgumentException>(() => DatabasePictures.Apply(report, layout, data)).Message);
    }
}
