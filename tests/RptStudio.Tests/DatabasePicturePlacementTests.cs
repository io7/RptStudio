using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class DatabasePicturePlacementTests
{
    private static byte[] Catalog => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt"));
    private static NewControl Place(ReportLayout layout, string source = "supplier.logo", string scope = "", string name = "DatabasePicture1") =>
        new(scope, layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Field", name, new(9250, 0, 495, 300)) {
            Binding = source, BindingKind = "Database picture" };

    private static (NativeDatabasePicture Field, TslvRecord Scale) Read(byte[] file, string name, string scope = "")
    {
        var payload = ContentsCodec.Decode(StreamBytes(file, scope));
        var records = TslvReader.ReadAll(payload);
        var obj = ControlRecord.Read(payload, records, "").Single(o => o.Kind == "BLOB field" && o.Name == name);
        return (obj.DatabasePicture!, records.Skip(obj.Start + 1).Take(obj.End - obj.Start - 1).Single(r => r.Tag == 9));
    }

    [Fact]
    public async Task InsertsAPreviouslyUnplacedSupplierLogoAndPrintsItBesideTheRightProduct()
    {
        var original = Catalog;
        var doc = ReportDocument.Open(original);
        Assert.Equal(["product.image", "supplier.logo"], doc.Layout.ReportFields.Where(f => f.Kind == "Database picture").Select(f => f.Source));
        Assert.DoesNotContain("supplier.logo", doc.Layout.DatabaseFields);
        var request = Place(doc.Layout);
        byte[] saved = new NativeEdit(doc.Layout.Revision!, Insert: request).Apply(doc);
        var obj = ReportDocument.Open(saved).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == request.Name);
        Assert.Equal(("BLOB field", request.Binding, request.Bounds), (obj.Kind, obj.Binding, obj.Bounds));
        var (field, scale) = Read(saved, request.Name);
        Assert.Equal(new NativeDatabasePicture("supplier.logo", 13, 1440, 1440, 1, 1), field);
        Assert.Equal((344, 208), (scale.ReadInt32BE(8), scale.ReadInt32BE(12)));
        Assert.Equal(Read(original, "image1").Field, Read(saved, "image1").Field);
        using var before = RootStorage.Open(new MemoryStream(original));
        using var after = RootStorage.Open(new MemoryStream(saved));
        var entries = before.EnumerateEntries().Select(e => e.Name).Order().ToArray();
        Assert.Equal(entries, after.EnumerateEntries().Select(e => e.Name).Order());
        foreach (var entry in before.EnumerateEntries().Where(e => e.Type == EntryType.Stream && e.Name != "Contents"))
            Assert.Equal(StreamBytes(original, name: entry.Name), StreamBytes(saved, name: entry.Name));

        var data = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedProducts.json")));
        var result = await PrintedReport.RenderAsync(saved, data);
        var page = PrintedReport.ReadPage(result.Pdf, 1);
        Assert.Contains("Birch Works", page.Text);
        Assert.Contains("Cedar Supply", page.Text);
        using var image = SKBitmap.Decode(page.Image);
        var red = new SKColor(213,31,69); var green = new SKColor(7,154,115);
        SKColor At(double x, double y) => image.GetPixel((int)(x * image.Width), (int)(y * image.Width));
        Assert.Equal([red, green, green, red], new[] {At(.089,.253), At(.855,.253), At(.089,.279), At(.855,.279)});
        Assert.Equal(original, Catalog);
    }

    [Fact]
    public void ReusesTheDeclaredSlotAndReservesIndependentCacheOrdinalsIncludingOrphanedStreams()
    {
        using var mem = new MemoryStream();
        mem.Write(Catalog); mem.Position = 0;
        using (var root = RootStorage.Open(mem, StorageModeFlags.LeaveOpen))
        {
            using var one = root.CreateStream("BLOB 1l"); one.Write("owned data"u8);
            using var two = root.CreateStream("zlibBLOB 2l"); two.Write("separate cached data"u8);
        }
        var doc = ReportDocument.Open(mem.ToArray());
        var request = Place(doc.Layout, "product.image");
        var first = doc.InsertControl(request);
        var second = ReportDocument.Open(first).InsertControl(request with { Name = "DatabasePicture2" });
        Assert.Equal((11, 3u), (Read(first, request.Name).Field.Slot, Read(first, request.Name).Field.Cache));
        Assert.Equal((11, 4u), (Read(second, "DatabasePicture2").Field.Slot, Read(second, "DatabasePicture2").Field.Cache));
        Assert.Equal("owned data"u8.ToArray(), StreamBytes(second, name: "BLOB 1l"));
        Assert.Equal("separate cached data"u8.ToArray(), StreamBytes(second, name: "zlibBLOB 2l"));
        Assert.Equal(StreamBytes(Catalog, name: "zlibBLOB 273l"), StreamBytes(second, name: "zlibBLOB 273l"));
    }

    [Fact]
    public async Task PrintingTwoPicturesWithTheSameSourceAtTheSamePointRetainsBothPlacements()
    {
        var doc = ReportDocument.Open(Catalog);
        var original = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "image1");
        var request = Place(doc.Layout, "product.image") with { Bounds = original.Bounds };
        var file = doc.InsertControl(request);
        var input = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedProducts.json")));
        var printed = await PrintedReport.RenderAsync(file, input);
        Assert.Contains("Fir Desk", PrintedReport.ReadPage(printed.Pdf, 1).Text);
        Assert.Equal("product.image", Read(file, request.Name).Field.Source);
        Assert.Equal("product.image", Read(file, original.Name).Field.Source);
    }

    [Fact]
    public void ResizingOriginalAndNewPicturesUpdatesOnlyTheUncroppedAxesAndMovingLeavesTheCacheAlone()
    {
        var doc = ReportDocument.Open(Catalog);
        var file = doc.InsertControl(Place(doc.Layout));
        doc = ReportDocument.Open(file);
        var items = doc.Layout.Sections.SelectMany(s => s.Objects).Where(o => o.Kind == "BLOB field").ToList();
        var changes = new DesignChanges();
        foreach (var o in items) changes.Bounds.Add(o.Id, o.Bounds with { Left = o.Bounds.Left + 5, Width = 990, Height = 600 });
        var moved = doc.SaveDesign(changes);
        var original = Read(moved, "image1").Scale;
        Assert.Equal((16500, 10000), (original.ReadInt32BE(8), original.ReadInt32BE(12)));
        var inserted = Read(moved, "DatabasePicture1").Scale;
        Assert.Equal((688, 417), (inserted.ReadInt32BE(8), inserted.ReadInt32BE(12)));
        Assert.Equal(StreamBytes(file, name: "zlibBLOB 273l"), StreamBytes(moved, name: "zlibBLOB 273l"));
        var reopened = ReportDocument.Open(moved);
        var added = reopened.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DatabasePicture1");
        Assert.DoesNotContain(ReportDocument.Open(reopened.DeleteControl(added.Id)).Layout.Sections.SelectMany(s => s.Objects), o => o.Name == added.Name);
    }

    [Fact]
    public void AnUnavailableSavedSchemaAllowsOnlyTheVerifiedPlacedPictureSource()
    {
        using var mem = new MemoryStream(); mem.Write(Catalog); mem.Position = 0;
        using (var root = RootStorage.Open(mem, StorageModeFlags.LeaveOpen))
        using (var query = root.OpenStream("QESession")) query.SetLength(12);
        var doc = ReportDocument.Open(mem.ToArray());
        var choice = Assert.Single(doc.Layout.ReportFields, f => f.Kind == "Database picture");
        Assert.Equal("product.image", choice.Source);
        Assert.Throws<ArgumentException>(() => doc.InsertControl(Place(doc.Layout)));
        var saved = doc.InsertControl(Place(doc.Layout, "product.image"));
        Assert.Equal(11, Read(saved, "DatabasePicture1").Field.Slot);
    }

    [Fact]
    public void ChildUsesItsOwnFieldManagerAndUnknownSourcesCannotBePlacedAsPictures()
    {
        var blank = ReportDocument.Open(ReportDocument.CreateBlank());
        var imported = blank.InsertControl(new("", 0, "Subreport", "Products", new(0, 0, 10000, 1500)) { ReportName = "Catalog.rpt", Report = Catalog });
        var parent = ReportDocument.Open(imported);
        var child = Assert.Single(parent.Layout.Subreports);
        var request = Place(child.Layout, scope: child.Id);
        var saved = parent.InsertControl(request);
        Assert.Equal(StreamBytes(imported), StreamBytes(saved));
        Assert.Equal(("supplier.logo",13), (Read(saved, request.Name, "Subdocument 1").Field.Source, Read(saved, request.Name, "Subdocument 1").Field.Slot));
        Assert.Throws<ArgumentException>(() => parent.InsertControl(request with { Scope = "", Section = 0 }));
        foreach (string value in new[] { "logo", "supplier.name", "missing.picture", "@Missing" })
            Assert.Throws<ArgumentException>(() => parent.InsertControl(request with { Binding = value }));
    }
}
