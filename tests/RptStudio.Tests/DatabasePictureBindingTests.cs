using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class DatabasePictureBindingTests
{
    private static byte[] Catalog => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt"));
    private static LayoutObject Photo(ReportLayout layout) => layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "image1");
    private static DatabasePictureBinding Supplier(string scope = "") => new(scope, 0, "supplier.logo");
    private static TslvRecord Wrapper(List<TslvRecord> records) => records.Single(r => r.Tag == 177);

    [Fact]
    public async Task ExistingPhotoKeepsItsFormattingAndPrintsTheTwoSuppliersInItsOriginalColumn()
    {
        var original = Catalog;
        var doc = ReportDocument.Open(original);
        var photo = Photo(doc.Layout);
        Assert.Equal(0, photo.DatabasePictureIndex);
        Assert.Equal(original, doc.SetDatabasePictureField(Supplier() with { Source = "PRODUCT.IMAGE" }));
        var bytes = new NativeEdit(doc.Layout.Revision!, SetDatabasePictureField: Supplier()).Apply(doc);
        var reopened = ReportDocument.Open(bytes);
        var updated = Photo(reopened.Layout);
        Assert.Equal((photo.Bounds, photo.DatabasePictureIndex, "supplier.logo"), (updated.Bounds, updated.DatabasePictureIndex, updated.Binding));
        Assert.Equal(bytes, reopened.SetDatabasePictureField(Supplier()));

        var before = TslvReader.ReadAll(Payload(original));
        var after = TslvReader.ReadAll(Payload(bytes));
        var previous = NativeDatabasePicture.Read(Wrapper(before))!;
        var field = NativeDatabasePicture.Read(Wrapper(after))!;
        Assert.Equal(previous with { Source = "supplier.logo", Slot = 13, Cache = 1, CompressedCache = 1 }, field);
        Assert.Equal(Wrapper(before).ParseChildren()[0].Data, Wrapper(after).ParseChildren()[0].Data);
        // Only the field-manager count, new declaration and picture wrapper may differ.
        int newSlot = before.FindIndex(r => r.Tag == 115) + field.Slot;
        Assert.Equal(115, after[newSlot].Tag);
        after.RemoveAt(newSlot);
        Assert.Equal(before.Count, after.Count);
        for (int i = 0; i < before.Count; i++)
        {
            Assert.Equal(before[i].Tag, after[i].Tag);
            if (before[i].Tag is not (111 or 177)) Assert.Equal(before[i].Data, after[i].Data);
        }
        Assert.Equal(StreamBytes(original, name: "zlibBLOB 273l"), StreamBytes(bytes, name: "zlibBLOB 273l"));

        var data = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedProducts.json")));
        var page = PrintedReport.ReadPage((await PrintedReport.RenderAsync(bytes, data)).Pdf, 1);
        using var image = SKBitmap.Decode(page.Image);
        Assert.Equal(new SKColor(7,154,115), image.GetPixel((int)(.089 * image.Width), (int)(.253 * image.Width)));
        Assert.Equal(new SKColor(213,31,69), image.GetPixel((int)(.089 * image.Width), (int)(.279 * image.Width)));
    }

    [Fact]
    public void RebindUsesTheChildFieldManagerAndKeepsPendingGeometryAndTheParentPicture()
    {
        var doc = ReportDocument.Open(Catalog);
        var imported = doc.InsertControl(new("", 0, "Subreport", "Products", new(0, 0, 10000, 1500)) { ReportName = "Catalog.rpt", Report = Catalog });
        var parent = ReportDocument.Open(imported);
        var child = Assert.Single(parent.Layout.Subreports);
        var photo = Photo(child.Layout);
        var bounds = photo.Bounds with { Top = 20, Width = 880 };
        var pending = new DesignChanges { Bounds = { [photo.Id] = bounds } };
        var saved = new NativeEdit(parent.Layout.Revision!, pending, SetDatabasePictureField: Supplier(child.Id)).Apply(parent);
        Assert.Equal(StreamBytes(imported), StreamBytes(saved));
        var reopened = ReportDocument.Open(saved);
        var edited = Photo(Assert.Single(reopened.Layout.Subreports).Layout);
        Assert.Equal((bounds, "supplier.logo"), (edited.Bounds, edited.Binding));
        var restored = reopened.SetDatabasePictureField(Supplier(child.Id) with { Source = "product.image" });
        var childRecords = TslvReader.ReadAll(ContentsCodec.Decode(StreamBytes(restored, "Subdocument 1")));
        Assert.Equal(11, NativeDatabasePicture.Read(Wrapper(childRecords))!.Slot);
        Assert.Equal(bounds, Photo(Assert.Single(ReportDocument.Open(restored).Layout.Subreports).Layout).Bounds);
    }

    [Fact]
    public void OnlyTheSelectedPlacementChangesWhenTwoPicturesShareAFieldAndBounds()
    {
        var doc = ReportDocument.Open(Catalog);
        var photo = Photo(doc.Layout);
        var section = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var two = doc.InsertControl(new("", section, "Field", "SecondPhoto", photo.Bounds) {
            BindingKind = "Database picture", Binding = photo.Binding });
        var changed = ReportDocument.Open(two).SetDatabasePictureField(Supplier() with { PictureIndex = 1 });
        var fields = TslvReader.ReadAll(Payload(changed)).Where(r => r.Tag == 177).Select(r => NativeDatabasePicture.Read(r)!).ToArray();
        Assert.Equal((photo.Binding, 11, 273u), (fields[0].Source, fields[0].Slot, fields[0].Cache));
        Assert.Equal(("supplier.logo", 13, 2u), (fields[1].Source, fields[1].Slot, fields[1].Cache));
    }

    [Fact]
    public void RejectsScalarUnknownAndOutOfScopeTargetsAndUnverifiedSourceHandles()
    {
        var doc = ReportDocument.Open(Catalog);
        foreach (var invalid in new[] { Supplier("/1"), Supplier() with { PictureIndex = 1 },
            Supplier() with { Source = "supplier.name" }, Supplier() with { Source = "logo" } })
            Assert.Throws<ArgumentException>(() => doc.SetDatabasePictureField(invalid));
        var mismatched = ReplaceContents(Catalog, "", envelope => {
            var payload = ContentsCodec.Decode(envelope);
            var wrapper = Wrapper(TslvReader.ReadAll(payload));
            int nameAt = 8 + wrapper.ReadInt32BE(4);
            wrapper.ReadMutf8String(nameAt, out int size);
            payload[wrapper.StreamOffset + 8 + nameAt + size + 2] = 177 ^ 10;
            return ContentsCodec.Encode(payload, envelope);
        });
        doc = ReportDocument.Open(mismatched);
        Assert.Null(Photo(doc.Layout).DatabasePictureIndex);
        Assert.Throws<ArgumentException>(() => doc.SetDatabasePictureField(Supplier()));
    }
}
