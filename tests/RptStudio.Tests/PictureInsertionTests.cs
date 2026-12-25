using System.Buffers.Binary;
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

public sealed class PictureInsertionTests
{
    private static byte[] Mark => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PictureMark.png"));
    private static NewControl Placement(string scope = "") => new(scope, 0, "Picture", "Logo1", new ObjectBounds(240, 120, 0, 0)) { Image = Mark };
    private static LayoutObject Picture(ReportLayout layout) => layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Logo1");

    [Theory]
    [InlineData(null, "https://example.invalid/logo")]
    [InlineData("\"https://example.invalid/logo/rule\"", "https://example.invalid/logo/rule")]
    [InlineData("WhilePrintingRecords; \"https://example.invalid/page/\" & ToText(PageNumber,0)", "https://example.invalid/page/1")]
    public async Task ThePrintedPictureRetainsItsClickableArea(string? formula, string expected)
    {
        var file = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(Placement());
        var doc = ReportDocument.Open(file);
        var changed = doc.SetObjectFormat(new(new("", Picture(doc.Layout).FormatIndex!.Value), [
            new("HyperlinkType", "0"), new("Hyperlink", "https://example.invalid/logo", formula)]));
        using var data = JsonDocument.Parse("""{"rows":[{}]}""");
        var result = await PrintedReport.RenderAsync(changed, data.RootElement);
        Assert.Empty(result.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(result.Pdf);
        var page = pdf.GetPage(1);
        var image = Assert.Single(page.GetImages());
        var link = Assert.Single(page.GetHyperlinks());
        Assert.Equal(expected, link.Uri);
        Assert.InRange(Math.Abs(image.BoundingBox.Width - link.Bounds.Width), 0, 1);
        Assert.InRange(Math.Abs(image.BoundingBox.Height - link.Bounds.Height), 0, 1);
    }

    [Fact]
    public async Task InsertedPngReopensAtNaturalSizeAndPrintsItsFourColorsInPosition()
    {
        var blank = ReportDocument.Open(ReportDocument.CreateBlank());
        byte[] file = new NativeEdit(blank.Layout.Revision!, Insert: Placement()).Apply(blank);
        var doc = ReportDocument.Open(file);
        var logo = Picture(doc.Layout);
        Assert.Equal(("Picture", "1", new ObjectBounds(240, 120, 1440, 720)), (logo.Kind, logo.PictureId, logo.Bounds));
        Assert.Equal(file, doc.SaveDesign(new()));
        Assert.False(doc.Layout.Pictures["1"].IsOle);
        byte[] bmp = StreamBytes(file, "Embedding 1", "CONTENTS");
        Assert.Equal("BM"u8.ToArray(), bmp[..2]);
        Assert.Equal((short)24, BinaryPrimitives.ReadInt16LittleEndian(bmp.AsSpan(28)));
        using var root = RootStorage.Open(new MemoryStream(file));
        Assert.Equal(new Guid("00000316-0000-0000-c000-000000000046"), root.OpenStorage("Embedding 1").EntryInfo.CLSID);
        Assert.Equal((1000, 1000), Scales(file));

        var result = await PrintedReport.RenderAsync(file, JsonSerializer.SerializeToElement(new { rows = Array.Empty<object>() }));
        var page = PrintedReport.ReadPage(result.Pdf, 1);
        Assert.Equal(1, page.Count);
        using var image = SKBitmap.Decode(page.Image);
        // The blank report prints with 18-pt margins. The stored placement adds 12 pt left and 6 pt top.
        double scale = image.Width / 612.0;
        SKColor At(double x, double y) => image.GetPixel((int)((30 + x) * scale), (int)((24 + y) * scale));
        Assert.Equal(new SKColor(216,31,40), At(18,9));
        Assert.Equal(new SKColor(24,151,64), At(54,9));
        Assert.Equal(new SKColor(26,83,197), At(18,27));
        Assert.Equal(new SKColor(255,228,142), At(54,27));
        Assert.Equal(SKColors.White, At(74,9));
    }

    [Fact]
    public void MovingAndResizingPreserveTheBitmapAndSynchronizeNativeScale()
    {
        byte[] initial = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(Placement());
        var doc = ReportDocument.Open(initial);
        var logo = Picture(doc.Layout);
        var bounds = logo.Bounds with { Left = 540, Width = 1080, Height = 1440 };
        byte[] saved = doc.SaveDesign(new() { Bounds = { [logo.Id] = bounds } });
        Assert.Equal(bounds, Picture(ReportDocument.Open(saved).Layout).Bounds);
        Assert.Equal((750, 2000), Scales(saved));
        Assert.Equal(StreamBytes(initial,"Embedding 1","CONTENTS"), StreamBytes(saved,"Embedding 1","CONTENTS"));
        byte[] moved = ReportDocument.Open(saved).SaveDesign(new() { Bounds = { [logo.Id] = bounds with { Top = 315 } } });
        Assert.Equal(Scales(saved), Scales(moved));
    }

    [Fact]
    public void AnOriginalMeridianPictureKeepsItsOtherNativeStreamsWhenResized()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt"));
        var doc = ReportDocument.Open(original);
        var logo = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Picture1");
        var saved = doc.SaveDesign(new() { Bounds = { [logo.Id] = logo.Bounds with { Width = 2130, Height = 1980 } } });
        var scale = TslvReader.ReadAll(Payload(saved)).First(r => r.Tag == 9);
        Assert.Equal((277,258), (scale.ReadInt32BE(8), scale.ReadInt32BE(12)));
        foreach (var embedding in new[] { "Embedding 1", "Embedding 2" })
            Assert.Equal(StreamBytes(original,embedding,"CONTENTS"), StreamBytes(saved,embedding,"CONTENTS"));
        Assert.Equal(StreamBytes(original,name:"QESession"), StreamBytes(saved,name:"QESession"));
    }

    [Fact]
    public void NewPictureInAChildUsesChildStorageAndLeavesTheParentAndExistingOleObjectIntact()
    {
        byte[] original = ControlTests.CreateGallery();
        var parent = ReportDocument.Open(original);
        var child = Assert.Single(parent.Layout.Subreports);
        byte[] saved = parent.InsertControl(Placement(child.Id));
        var result = ReportDocument.Open(saved);
        var inserted = Picture(Assert.Single(result.Layout.Subreports).Layout);
        Assert.Equal("1", inserted.PictureId);
        Assert.Equal(StreamBytes(original), StreamBytes(saved));
        Assert.Equal(StreamBytes(original,"Embedding 9","CONTENTS"), StreamBytes(saved,"Embedding 9","CONTENTS"));
        Assert.Equal(StreamBytes(original,"Subdocument 7","Opaque"), StreamBytes(saved,"Subdocument 7","Opaque"));
        using var root = RootStorage.Open(new MemoryStream(saved));
        Assert.False(root.ContainsEntry("Embedding 1"));
        Assert.True(root.OpenStorage("Subdocument 7").ContainsEntry("Embedding 1"));
        var deleted = result.DeleteControl(inserted.Id);
        using var other = RootStorage.Open(new MemoryStream(deleted));
        Assert.False(other.OpenStorage("Subdocument 7").ContainsEntry("Embedding 1"));
        Assert.Equal(StreamBytes(original), StreamBytes(deleted));
    }

    [Fact]
    public void SharedReferencedAndOpaqueStorageSurvivesPictureOperations()
    {
        var original = ReportDocument.CreateBlank();
        using var memory = new MemoryStream();
        memory.Write(original); memory.Position = 0;
        using (var root = RootStorage.Open(memory, StorageModeFlags.LeaveOpen))
        using (var opaque = root.CreateStream("Embedding 1")) opaque.Write("Reserved storage name"u8);
        byte[] first = ReportDocument.Open(memory.ToArray()).InsertControl(Placement());
        Assert.Equal("2", Picture(ReportDocument.Open(first).Layout).PictureId);
        byte[] second = ReportDocument.Open(first).InsertControl(Placement() with { Name = "Logo2" });
        // Copy a report whose two placements both reference the first picture, as permitted by the container.
        var shared = ReplaceContents(second, "", encoded =>
        {
            var payload = ContentsCodec.Decode(encoded);
            var last = TslvReader.ReadAll(payload).Last(r => r.Tag == 189);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(last.StreamOffset + 8), 2 ^ unchecked((int)0xbdbdbdbd));
            return ContentsCodec.Encode(payload, encoded);
        });
        var doc = ReportDocument.Open(shared);
        byte[] deleted = doc.DeleteControl(Picture(doc.Layout).Id);
        var remaining = ReportDocument.Open(deleted).Layout.Sections[0].Objects.Single();
        Assert.Equal(("Logo2", "2"), (remaining.Name, remaining.PictureId));
        Assert.Equal(StreamBytes(shared,"Embedding 2","CONTENTS"), StreamBytes(deleted,"Embedding 2","CONTENTS"));
        Assert.Equal("Reserved storage name"u8.ToArray(), StreamBytes(deleted,name:"Embedding 1"));
        Assert.Equal(StreamBytes(shared,"Embedding 3","CONTENTS"), StreamBytes(deleted,"Embedding 3","CONTENTS"));
    }

    [Fact]
    public void RemovingAPlacementPreservesAResourceWithAnUnknownPresentation()
    {
        byte[] first = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(Placement());
        using var file = new MemoryStream();
        file.Write(first); file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        using (var stream = root.OpenStorage("Embedding 1").OpenStream("CONTENTS"))
        {
            stream.SetLength(0);
            stream.Write("opaque presentation"u8);
        }
        var doc = ReportDocument.Open(file.ToArray());
        byte[] saved = doc.DeleteControl(Picture(doc.Layout).Id);
        Assert.Equal("opaque presentation"u8.ToArray(), StreamBytes(saved,"Embedding 1","CONTENTS"));
    }

    // Crystal stores a bitmap or a metafile with a description of its type and a list of its links.
    [Theory]
    [InlineData("CustomerStatement.rpt", "Picture1", null)]
    [InlineData("ComponentGallery.rpt", "Logo", null)]
    [InlineData("CustomerStatement.rpt", "Picture1", "00000315-0000-0000-c000-000000000046")]
    public void ADeletedPictureLeavesTheFile(string fixture, string name, string? type)
    {
        byte[] original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, fixture));
        string storage = "Embedding " + ReportDocument.Open(original).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).PictureId;
        if (type != null) original = Edit(original, root => root.OpenStorage(storage).CLSID = new Guid(type));
        var doc = ReportDocument.Open(original);
        var logo = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);
        // A part of the bitmap with the most colors. A white part is like the free places of the file.
        byte[] bitmap = StreamBytes(original, storage, "CONTENTS");
        int size = Math.Min(48, bitmap.Length);
        byte[] piece = Enumerable.Range(0, bitmap.Length / size).Select(i => bitmap[(i * size)..((i + 1) * size)]).MaxBy(b => b.Distinct().Count())!;
        static int Found(byte[] data, byte[] text)
        {
            int count = 0;
            for (int from = 0, at; (at = data.AsSpan(from).IndexOf(text)) >= 0; from += at + 1) count++;
            return count;
        }
        int kept = ReportDocument.Open(original).Layout.Pictures.Keys.Select(id => "Embedding " + id).Where(s => s != storage)
            .Sum(s => Found(StreamBytes(original, s, "CONTENTS"), piece));
        Assert.True(Found(original, piece) > kept);

        byte[] saved = doc.DeleteControl(logo.Id);

        Assert.Equal(kept, Found(saved, piece));
        using var before = RootStorage.Open(new MemoryStream(original));
        using var after = RootStorage.Open(new MemoryStream(saved));
        Assert.Equal(before.EnumerateEntries().Select(e => e.Name).Where(n => n != storage).Order(), after.EnumerateEntries().Select(e => e.Name).Order());
        // Every other picture and stream is as before.
        foreach (string other in after.EnumerateEntries().Where(e => e.Name.StartsWith("Embedding ", StringComparison.Ordinal)).Select(e => e.Name))
            Assert.Equal(OleObjectFixture.Snapshot(original, other), OleObjectFixture.Snapshot(saved, other));
        foreach (string other in after.EnumerateEntries().Where(e => e.Type == EntryType.Stream && e.Name != "Contents").Select(e => e.Name))
            Assert.Equal(StreamBytes(original, name: other), StreamBytes(saved, name: other));
    }

    [Fact]
    public void ADeletedPictureStaysWhenItsStorageHoldsMoreThanAPicture()
    {
        byte[] file = Edit(ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(Placement()), root =>
        {
            using var stream = root.OpenStorage("Embedding 1").CreateStream("Notes");
            stream.Write("Data of another program"u8);
        });
        var doc = ReportDocument.Open(file);
        byte[] saved = doc.DeleteControl(Picture(doc.Layout).Id);
        Assert.Equal(OleObjectFixture.Snapshot(file, "Embedding 1"), OleObjectFixture.Snapshot(saved, "Embedding 1"));
    }

    // In a damaged file two pictures can name the same sectors, also sectors that hold only zeros.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADeletedPictureLeavesTheSectorsOfAnotherAlone(bool zeros)
    {
        byte[] black = zeros ? BlackPicture() : Mark;
        byte[] file = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(Placement() with { Image = black });
        file = ReportDocument.Open(file).InsertControl(Placement() with { Name = "Logo2", Image = black });
        int shared = 0;
        OleObjectFixture.ChangeEntry(file, "CONTENTS", 1, (bytes, at) => shared = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at + 116)));
        file = OleObjectFixture.ChangeEntry(file, "CONTENTS", 0, (bytes, at) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at + 116), shared));
        var doc = ReportDocument.Open(file);
        byte[] saved = doc.DeleteControl(Picture(doc.Layout).Id);
        // The next change can use every sector that is free by now.
        byte[] later = ReportDocument.Open(saved).InsertControl(Placement() with { Name = "Later" });
        Assert.Equal(OleObjectFixture.Snapshot(file, "Embedding 2"), OleObjectFixture.Snapshot(later, "Embedding 2"));
    }

    private static byte[] BlackPicture()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(200, 200, SKColorType.Bgra8888, SKAlphaType.Opaque));
        bitmap.Erase(SKColors.Black);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private static byte[] Edit(byte[] report, Action<RootStorage> edit)
    {
        using var file = new MemoryStream();
        file.Write(report); file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen)) edit(root);
        return file.ToArray();
    }

    [Fact]
    public void JpegExifOrientationAndBmpInputsAreBakedIntoPortableRgbPixels()
    {
        using var image = SKBitmap.Decode(Mark);
        byte[] jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 95).ToArray();
        // EXIF orientation 6 stores landscape scanlines for a clockwise portrait image.
        byte[] oriented = [..jpeg[..2], 0xff,0xe1,0x00,0x22, .."Exif\0\0"u8.ToArray(),
            0x4d,0x4d,0,42,0,0,0,8,0,1,1,0x12,0,3,0,0,0,1,0,6,0,0,0,0,0,0, ..jpeg[2..]];
        var picture = NativePicture.FromImage(oriented);
        Assert.Equal((48,96), (picture.Width,picture.Height));
        using var actual = SKBitmap.Decode(picture.Bitmap);
        var topRight = actual.GetPixel(36,24);
        Assert.True(topRight.Red > 180 && topRight.Green < 65 && topRight.Blue < 65);
        Assert.Equal(picture.Bitmap, NativePicture.FromImage(picture.Bitmap).Bitmap);
    }

    [Fact]
    public void InvalidInputsLeaveTheNativeOriginalUntouched()
    {
        var source = ReportDocument.CreateBlank();
        var doc = ReportDocument.Open(source);
        foreach (var request in new[] { Placement() with { Image = [] }, Placement() with { Kind = "Text" },
            Placement() with { Image = "GIF89a"u8.ToArray() }, Placement() with { Image = new byte[4*1024*1024+1] },
            Placement() with { Binding = "customer.photo" }, Placement() with { Bounds = new(0,0,0,240) } })
            Assert.Throws<ArgumentException>(() => doc.InsertControl(request));
        Assert.Equal(source, doc.SaveDesign(new()));
    }

    private static (int, int) Scales(byte[] saved)
    {
        var record = TslvReader.ReadAll(Payload(saved)).Single(r => r.Tag == 9);
        return (record.ReadInt32BE(8), record.ReadInt32BE(12));
    }
}
