using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Tests.OleObjectFixture;

namespace RptStudio.Tests;

public sealed class OleObjectTests
{
    // The report that the installed editors open: tools/Generate-ComponentGallery.cs writes it to tests/fixtures.
    public static byte[] CreateSample() => Acceptance();

    [Fact]
    public void TheEditorsTestTheSameObjects()
    {
        byte[] sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "OleObjects.rpt"));
        Assert.Equal(ReportDocument.Open(Acceptance()).Layout.Pictures, ReportDocument.Open(sample).Layout.Pictures);
        for (int slot = 1; slot <= 4; slot++)
            Assert.Equal(Snapshot(Acceptance(), "Embedding " + slot), Snapshot(sample, "Embedding " + slot));
    }

    private static JsonElement Rows => JsonSerializer.SerializeToElement(new { rows = new[] { new { } } });
    private static LayoutObject Find(ReportDocument doc, string name) => doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);
    private static FormatTarget Target(ReportDocument doc, string name) => new("", Find(doc, name).FormatIndex!.Value);

    [Fact]
    public void EachObjectShowsItsTypeItsLinkAndWhatIsMissing()
    {
        var doc = ReportDocument.Open(Acceptance());
        Assert.All(doc.Layout.Sections.SelectMany(s => s.Objects), o => Assert.Equal("OLE object", o.Kind));
        Assert.Equal("Embedded object: Invented worksheet", Find(doc, "Budget").Detail);
        Assert.Equal($"Linked object: Invented drawing\nLinked file: {PlanFile}. RptStudio never opens it.", Find(doc, "Plan").Detail);
        Assert.Equal($"Linked object: Invented document\nLinked file: {ContractFile}. RptStudio never opens it.\nIt has no stored picture.", Find(doc, "Contract").Detail);
        Assert.Equal("Embedded object: Invented worksheet\nIt has no stored picture.", Find(doc, "Worksheet").Detail);
        Assert.StartsWith("data:image/bmp;", doc.Layout.Pictures["1"].DataUrl);
        Assert.StartsWith("data:image/bmp;", doc.Layout.Pictures["2"].DataUrl);
        Assert.Null(doc.Layout.Pictures["3"].DataUrl);
        Assert.Null(doc.Layout.Pictures["4"].DataUrl);

        string[] Sheet(string name) => doc.InspectFormat(Target(doc, name)).Properties
            .Where(p => p.Tab == "OLE").Select(p => $"{p.Label}: {p.Value} ({p.Input})").ToArray();
        Assert.Equal(["Stored as: Linked object (readonly)", "Object type: Invented document (readonly)",
            $"Linked file: {ContractFile} (readonly)", "Stored preview: Unavailable (readonly)"], Sheet("Contract"));
        Assert.Equal(["Stored as: Embedded object (readonly)", "Object type: Invented worksheet (readonly)",
            "Stored preview: image/bmp (readonly)"], Sheet("Budget"));
    }

    [Fact]
    public async Task ThePdfHasTheStoredPicturesAndAFrameForEachObjectWithoutOne()
    {
        var result = await PrintedReport.RenderAsync(Acceptance(), Rows);
        Assert.Equal([
            $"The linked OLE object \"Plan\" prints the picture that the report stores. RptStudio never opens the linked file {PlanFile}.",
            $"The linked OLE object \"Contract\" has no stored picture, so its frame prints empty. RptStudio never opens the linked file {ContractFile}.",
            "The embedded OLE object \"Worksheet\" has no stored picture, so its frame prints empty."], result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Equal(4, pdf.GetPage(1).GetImages().Count());
        using var page = SKBitmap.Decode(PrintedReport.ReadPage(result.Pdf, 1).Image);
        // A blank report has 18 pt margins. The page image has 1.75 pixels in a point.
        SKColor At(double twipsX, double twipsY) => page.GetPixel((int)((18 + twipsX / 20) * 1.75), (int)((18 + twipsY / 20) * 1.75));
        Assert.Equal(new SKColor(216, 31, 40), At(360 + 1440, 240 + 720));
        Assert.Equal(new SKColor(24, 151, 64), At(3960 + 1440, 240 + 720));
        foreach (int left in new[] { 360, 3960 })
        {
            Assert.Equal(SKColors.White, At(left + 1440, 2040 + 720));
            // The left edge of the frame, within one pixel.
            Assert.Contains(Enumerable.Range(-1, 3), x => At(left + x * 11, 2040 + 720).Red < 235);
        }
    }

    [Fact]
    public void MovingResizingAndEditingKeepEveryByteOfEveryObject()
    {
        byte[] original = Acceptance();
        var doc = ReportDocument.Open(original);
        byte[] labelled = doc.InsertControl(new("", 0, "Text", "Note", new(360, 4000, 2000, 300), "Beside the objects"));
        var changes = new DesignChanges();
        foreach (var item in doc.Layout.Sections.SelectMany(s => s.Objects))
            changes.Bounds[item.Id] = item.Bounds with { Left = item.Bounds.Left + 45, Width = 1440, Height = 2880 };
        var moved = ReportDocument.Open(ReportDocument.Open(labelled).SaveDesign(changes));
        foreach (var (id, bounds) in changes.Bounds)
            Assert.Equal(bounds, moved.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Id == id).Bounds);
        byte[] saved = moved.SaveDesign(new());
        for (int slot = 1; slot <= 4; slot++)
            Assert.Equal(Snapshot(original, "Embedding " + slot), Snapshot(saved, "Embedding " + slot));
        // Half as wide and twice as high: the stored scale follows.
        static (int, int)[] Scales(byte[] file) => TslvReader.ReadAll(NativeReportFixture.Payload(file)).Where(r => r.Tag == 9)
            .Select(r => (r.ReadInt32BE(8), r.ReadInt32BE(12))).ToArray();
        Assert.Equal(Scales(original).Select(s => (s.Item1 / 2, s.Item2 * 2)), Scales(saved));
        Assert.Equal(doc.Layout.Pictures, moved.Layout.Pictures);
    }

    // The scale is the size in thousandths of the extent of the presentation that is shown. Crystal stores these six:
    // the size, the extent in 0.01 mm and the scale. It cuts some off where it rounds others (1262.65 to 1262).
    [Theory]
    [InlineData(1841, 1200, 2990, 1826, 1086, 1159)]
    [InlineData(5250, 1500, 9260, 2646, 1000, 1000)]
    [InlineData(1425, 1920, 2540, 2143, 990, 1580)]
    [InlineData(1440, 1320, 1893, 1844, 1342, 1262)]
    [InlineData(2880, 1440, 2540, 1270, 2000, 2000)]
    [InlineData(300, 65000, 9000, 9000, 59, 12740)]
    public void AResizeBackToTheFirstSizeRestoresTheStoredScale(int width, int height, int extentWidth, int extentHeight, int scaleWidth, int scaleHeight)
    {
        // The object shows its second presentation, the icon.
        byte[] original = Create(("Object", s =>
        {
            Embedded(s, "Invented worksheet", Presentation(8, Dib(40, 20, (216, 31, 40)), width: 6085, height: 7938));
            Add(s, "\u0002OlePres001", Presentation(8, Dib(16, 16, (0, 0, 255)), aspect: 4, width: extentWidth, height: extentHeight));
        }));
        original = NativeReportFixture.ReplaceContents(Resize(original, width, height), "", contents =>
        {
            byte[] payload = ContentsCodec.Decode(contents);
            var records = TslvReader.ReadAll(payload);
            var scale = records.Single(r => r.Tag == 9);
            foreach (var (at, value) in new[] { (8, scaleWidth), (12, scaleHeight) })
                BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(scale.StreamOffset + 8 + at), value ^ 0x09090909);
            return ContentsCodec.Encode(payload, contents);
        });
        foreach (var (w, h) in new[] { (1000, 1000), (width * 2, height), (7, 9999), (width - 1, height + 1), (1234, 345) })
        {
            byte[] resized = Resize(original, w, h);
            Assert.NotEqual(Contents(original), Contents(resized));
            // One after the other, each with its own save.
            Assert.Equal(Contents(original), Contents(Resize(Resize(resized, 3000, 111), width, height)));
        }

    }

    private static byte[] Resize(byte[] file, int width, int height)
    {
        var doc = ReportDocument.Open(file);
        var changes = new DesignChanges();
        changes.Bounds[Find(doc, "Object").Id] = Find(doc, "Object").Bounds with { Width = width, Height = height };
        return doc.SaveDesign(changes);
    }

    private static string Contents(byte[] file) => Convert.ToHexString(NativeReportFixture.Payload(file));

    // At an eighth of an inch the scale of either presentation is within one unit, 124 and 125.
    [Fact]
    public void AReturnFromASmallSizeFollowsTheNearestPresentation()
    {
        byte[] original = Resize(Create(("Object", s =>
        {
            Embedded(s, "Invented worksheet", Presentation(8, Dib(40, 20, (216, 31, 40)), width: 2558, height: 1270));
            Add(s, "\u0002OlePres001", Presentation(8, Dib(16, 16, (0, 0, 255)), aspect: 4, width: 2540, height: 1270));
        })), 2880, 1440);
        original = NativeReportFixture.ReplaceContents(original, "", contents =>
        {
            byte[] payload = ContentsCodec.Decode(contents);
            var scale = TslvReader.ReadAll(payload).Single(r => r.Tag == 9);
            foreach (int at in new[] { 8, 12 }) BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(scale.StreamOffset + 8 + at), 2000 ^ 0x09090909);
            return ContentsCodec.Encode(payload, contents);
        });
        Assert.Equal(Contents(original), Contents(Resize(Resize(original, 180, 1440), 2880, 1440)));
    }

    // Crystal cut these scales off: 1441 of 1440 twips is 1001. At a small size the same difference would fit another presentation
    // of nearly the same size, and the scales are rounded. One unit is the rounding, and not another presentation.
    [Theory]
    [InlineData(new[] { 2540, 2540, 2558, 2542 }, 1441, 1441, 1000, 160, 111, 1001, 1001, 1001)]
    [InlineData(new[] { 2558, 2542, 2540, 2540 }, 1441, 1441, 1000, 160, 111, 1001, 1001, 1001)]
    [InlineData(new[] { 2558, 2542, 2540, 2540 }, 1441, 1441, 1000, 2000, 1388, 1000, 1000, 1000)]
    [InlineData(new[] { 2558, 2540, 2540, 2540 }, 1440, 1441, 1000, 72, 50, 1000, 1000, 1000)]
    // With one presentation, a new width leaves the height.
    [InlineData(new[] { 381, 2540 }, 216, 1441, 998, 223, 1031, 1000, 999, 1000)]
    [InlineData(new[] { 381, 2540 }, 216, 1441, 998, 7, 31, 1000, 999, 1000)]
    public void ACutOffScaleDoesNotGoToAnotherPresentation(int[] extents, int width, int height, int scale, int next, int nextScale, int nextHeight, int back, int backHeight)
    {
        static int[] Scale(byte[] file) => TslvReader.ReadAll(NativeReportFixture.Payload(file)).Where(r => r.Tag == 9).SelectMany(r => new[] { r.ReadInt32BE(8), r.ReadInt32BE(12) }).ToArray();
        byte[] original = Resize(Create(("Object", s =>
        {
            Embedded(s, "Invented worksheet", Presentation(8, Dib(40, 20, (216, 31, 40)), width: extents[0], height: extents[1]));
            if (extents.Length > 2) Add(s, "\u0002OlePres001", Presentation(8, Dib(16, 16, (0, 0, 255)), aspect: 4, width: extents[2], height: extents[3]));
        })), width, height);
        original = NativeReportFixture.ReplaceContents(original, "", contents =>
        {
            byte[] payload = ContentsCodec.Decode(contents);
            int at = TslvReader.ReadAll(payload).Single(r => r.Tag == 9).StreamOffset + 8;
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(at + 8), scale ^ 0x09090909);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(at + 12), 1000 ^ 0x09090909);
            return ContentsCodec.Encode(payload, contents);
        });
        Assert.Equal([scale, 1000], Scale(original));
        byte[] resized = Resize(original, next, height);
        Assert.Equal([nextScale, nextHeight], Scale(resized));
        Assert.Equal([back, backHeight], Scale(Resize(resized, width, height)));
    }

    // Only a new size reads the presentations that are not shown.
    [Fact]
    public async Task ADamagedPresentationThatIsNotShownLeavesThePicture()
    {
        byte[] good = Create(("Sheet", s =>
        {
            Embedded(s, "Invented worksheet", Presentation(8, Dib(40, 20, (216, 31, 40))));
            Add(s, "\u0002OlePres001", Presentation(8, Dib(60, 60, (1, 2, 3))));
        }));
        byte[] damaged = ChangeEntry(good, "\u0002OlePres001", 0, (file, at) => BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(at + 116), 0x00fffff0));
        var picture = ReportDocument.Open(damaged).Layout.Pictures["1"];
        Assert.Equal((ReportDocument.Open(good).Layout.Pictures["1"].DataUrl, null), (picture.DataUrl, picture.Problem));
        Assert.Empty((await PrintedReport.RenderAsync(damaged, Rows)).Warnings);
    }

    [Fact]
    public void AnObjectWithoutAStoredExtentFollowsItsSizeInProportion()
    {
        var doc = ReportDocument.Open(Acceptance());
        var changes = new DesignChanges();
        changes.Bounds[Find(doc, "Worksheet").Id] = Find(doc, "Worksheet").Bounds with { Width = 1000, Height = 720 };
        var scale = TslvReader.ReadAll(NativeReportFixture.Payload(doc.SaveDesign(changes))).Where(r => r.Tag == 9).ElementAt(3);
        // 2000 x 1000 / 2880 = 694.4, and half of the height.
        Assert.Equal((694, 1000), (scale.ReadInt32BE(8), scale.ReadInt32BE(12)));
    }

    [Fact]
    public void ImportingAReportCopiesItsObjectsWhole()
    {
        byte[] child = Acceptance();
        byte[] parent = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
            new("", 0, "Subreport", "Objects", new(0, 0, 9000, 4000)) { Report = child, ReportName = "Objects" });
        for (int slot = 1; slot <= 4; slot++)
            Assert.Equal(Snapshot(child, "Embedding " + slot), Snapshot(parent, "Subdocument 1/Embedding " + slot));
    }

    [Fact]
    public async Task AWarningNamesTheSubreportAndLeavesHiddenObjectsOut()
    {
        byte[] child = Acceptance();
        var design = ReportDocument.Open(child);
        child = design.DeleteControl(Find(design, "Plan").Id);
        byte[] parent = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
            new("", 0, "Subreport", "Objects", new(0, 0, 9000, 4000)) { Report = child, ReportName = "Objects" });
        var data = JsonSerializer.SerializeToElement(new { rows = new[] { new { } }, subreports = new { Objects = new[] { new { } } } });
        var result = await PrintedReport.RenderAsync(parent, data);
        Assert.Contains("The embedded OLE object \"Worksheet\" in subreport \"Objects\" has no stored picture, so its frame prints empty.", result.Warnings);

        var doc = ReportDocument.Open(Acceptance());
        byte[] hidden = doc.SetObjectFormat(new(Target(doc, "Worksheet"), [new("Suppress", "true")]));
        Assert.DoesNotContain((await PrintedReport.RenderAsync(hidden, Rows)).Warnings, w => w.Contains("Worksheet"));
    }

    [Fact]
    public void DeletingAnObjectRemovesItsDataAndNoOther()
    {
        byte[] original = Acceptance();
        var doc = ReportDocument.Open(original);
        byte[] saved = doc.DeleteControl(Find(doc, "Budget").Id);
        Assert.All(Snapshot(saved, "Embedding 1").Where(e => !e.Value.Contains(' ')), e => Assert.Equal("", e.Value.Trim('0')));
        Assert.DoesNotContain("1", ReportDocument.Open(saved).Layout.Pictures.Keys);
        // The other embedded object has the same content.
        Assert.Equal((2, 1), (Count(original, "Inert test content"u8), Count(saved, "Inert test content"u8)));
        Assert.Equal((2, 1), (Count(original, "Nested inert content"u8), Count(saved, "Nested inert content"u8)));
        static int Count(ReadOnlySpan<byte> file, ReadOnlySpan<byte> text)
        {
            int count = 0;
            for (int at; (at = file.IndexOf(text)) >= 0; file = file[(at + text.Length)..]) count++;
            return count;
        }
        for (int slot = 2; slot <= 4; slot++)
            Assert.Equal(Snapshot(original, "Embedding " + slot), Snapshot(saved, "Embedding " + slot));
    }

    // In a damaged file, two objects can name the same sectors. Removing one must not change the other, also when
    // the sectors are zero already or the removed stream claims to be empty.
    [Theory]
    [InlineData("\u0002OlePres000", null)]
    [InlineData("Zeros", null)]
    [InlineData("Zeros", 0)]
    public void DeletingAnObjectLeavesSharedSectorsAlone(string stream, int? length)
    {
        void Write(Storage storage, byte color)
        {
            Embedded(storage, "Invented worksheet", Presentation(8, Dib(60, 60, (color, 2, 3))));
            Add(storage, "Zeros", new byte[8192]);
        }
        byte[] report = Create(("First", s => Write(s, 1)), ("Second", s => Write(s, 4)));
        int shared = 0;
        ChangeEntry(report, stream, 1, (file, at) => shared = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(at + 116)));
        report = ChangeEntry(report, stream, 0, (file, at) =>
        {
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(at + 116), shared);
            if (length is int claimed) BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(at + 120), claimed);
        });
        var doc = ReportDocument.Open(report);
        foreach (string name in new[] { "First", "Second" })
        {
            string kept = name == "First" ? "Embedding 2" : "Embedding 1";
            byte[] saved = doc.DeleteControl(Find(doc, name).Id);
            Assert.Equal(Snapshot(report, kept), Snapshot(saved, kept));
            var next = ReportDocument.Open(saved);
            Assert.Single(next.Layout.Pictures);
            // The next change can use every sector that is free by now.
            byte[] later = next.InsertControl(new("", 0, "Picture", "Later", new(0, 0, 1440, 1440)) { Image = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PictureMark.png")) });
            Assert.Equal(Snapshot(report, kept), Snapshot(later, kept));
        }
    }

    [Fact]
    public void DeletingAnObjectFindsItsDataWhateverTheCaseOfItsName()
    {
        byte[] original = Create(("Sheet", s => Embedded(s, "Invented worksheet", null)));
        byte[] wanted = System.Text.Encoding.Unicode.GetBytes("Embedding 1");
        System.Text.Encoding.Unicode.GetBytes("EMBEDDING 1").CopyTo(original, original.AsSpan().IndexOf(wanted));
        var doc = ReportDocument.Open(original);
        Assert.Equal(-1, doc.DeleteControl(Find(doc, "Sheet").Id).AsSpan().IndexOf("Inert test content"u8));
    }

    [Theory]
    [InlineData("CONTENTS")]
    [InlineData("\u0002OlePres000")]
    public async Task AStreamThatClaimsTwoGigabytesIsRefusedBeforeItIsRead(string name)
    {
        byte[] report = ChangeEntry(Create(("Sheet", s =>
        {
            s.CLSID = InventedClass;
            Add(s, name, Presentation(8, Dib(60, 60, (1, 2, 3))));
        })), name, 0, (file, at) => BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(at + 120), 0x7fff0000));
        long before = GC.GetTotalAllocatedBytes();
        var result = await PrintedReport.RenderAsync(report, Rows);
        Assert.Contains("so its frame prints empty.", Assert.Single(result.Warnings));
        var doc = ReportDocument.Open(report);
        _ = doc.SaveDesign(new() { Bounds = { [Find(doc, "Sheet").Id] = new(0, 0, 1440, 1440) } });
        Assert.InRange(GC.GetTotalAllocatedBytes() - before, 0, 1_000_000_000);
        Assert.Empty(ReportDocument.Open(doc.DeleteControl(Find(doc, "Sheet").Id)).Layout.Pictures);
        Assert.Throws<InvalidDataException>(() => ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
            new("", 0, "Subreport", "Child", new(0, 0, 3000, 600)) { Report = report, ReportName = "Child" }));
    }

    // The parser loads this stream whatever its size, also when the presentation has a problem of its own.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APictureWithTooManyPixelsIsNotDrawn(bool presentation)
    {
        byte[] dib = WideDib();
        byte[] report = Create(("Sheet", s =>
        {
            Embedded(s, "Invented worksheet", presentation ? Presentation(17, new byte[60]) : null);
            Add(s, "CONTENTS", [.."BM"u8, ..I32(dib.Length + 14), 0, 0, 0, 0, ..I32(62), ..dib]);
        }));
        const string problem = "has a stored picture that is too large to draw";
        Assert.EndsWith($"\nIt {problem}.", Find(ReportDocument.Open(report), "Sheet").Detail);
        Assert.Equal([$"The embedded OLE object \"Sheet\" {problem}, so its frame prints empty."], (await PrintedReport.RenderAsync(report, Rows)).Warnings);
    }

    [Fact]
    public void ObjectsWithOnePictureShareItsBytes()
    {
        var doc = ReportDocument.Open(Create(("Sheet", s => Embedded(s, "Invented worksheet", Presentation(8, Dib(4, 2, (1, 2, 3)))))));
        ImageObject Place() => new() { Source = ImageSourceKind.Embedded, EmbeddingIndex = 1 };
        var (first, second) = (Place(), Place());
        var section = new Section();
        section.Objects.AddRange([first, second]);
        var report = new ReportDefinition();
        report.Sections.Add(section);
        Assert.Empty(PrintStoredPictures.Apply(report, doc.Layout));
        Assert.NotNull(first.ImageData);
        Assert.Same(first.ImageData, second.ImageData);
    }

    // The data that was read for nothing counts too, or many objects could name one large stream.
    [Fact]
    public void AnUnusedStreamCountsAgainstThePictureLimit()
    {
        using var memory = new MemoryStream();
        using var root = RootStorage.Create(memory);
        byte[] damaged = new byte[1 << 20];
        "BM"u8.CopyTo(damaged);
        Add(root, "CONTENTS", damaged);
        Add(root, "\u0002OlePres000", Presentation(8, Dib(4, 2, (1, 2, 3))));
        var found = PictureResource.Read(root, 1 << 24);
        Assert.NotNull(found.DataUrl);
        Assert.InRange(found.BudgetLength, 1 << 20, 1 << 21);
    }

    [Fact]
    public void AShortPresentationThatIsOverTheLimitIsSkipped()
    {
        using var memory = new MemoryStream();
        using var root = RootStorage.Create(memory);
        byte[] small = Presentation(8, Dib(4, 2, (1, 2, 3)));
        Add(root, "\u0002OlePres000", Presentation(8, Dib(10, 10, (1, 2, 3)))); // 400 bytes
        Assert.Equal(("has a stored picture that is too large to draw", 0), (PictureResource.Read(root, 256).Problem, PictureResource.Read(root, 256).BudgetLength));
        Add(root, "\u0002OlePres001", small);
        Assert.Equal(small[40..], PictureResource.Read(root, 256).Bytes![14..]);
    }

    [Fact]
    public void ALinkIsKnownByItsClassWhenItsStreamIsMissing()
    {
        string detail = Find(ReportDocument.Open(Create(("Plan", s => Add(s, "\u0001CompObj", CompObj(LinkClass, "Invented drawing"))))), "Plan").Detail!;
        Assert.Equal("Linked object: Invented drawing\nLinked file: not readable. RptStudio never opens it.\nIt has no stored picture.", detail);
    }

    [Theory]
    [InlineData("Embedded OLE object", "an embedded OLE object")]
    [InlineData("Linked OLE object", "a linked OLE object")]
    public void InsertingIsRefusedByName(string kind, string named)
    {
        var doc = ReportDocument.Open(ReportDocument.CreateBlank());
        var error = Assert.Throws<ArgumentException>(() => doc.InsertControl(new("", 0, kind, "Object", new(0, 0, 1440, 1440))));
        Assert.Contains("RptStudio cannot insert " + named, error.Message);
    }

    // The three ways to reach a linked file or its program would show here: another result, a slow answer from the
    // network, or a read of the file.
    [Fact]
    public async Task TheLinkedFileIsNeverTouched()
    {
        string folder = Directory.CreateTempSubdirectory("rptstudio-ole-").FullName;
        try
        {
            string file = Path.Combine(folder, "Linked.txt");
            byte[] report = Create(("Plan", s => Linked(s, "Invented drawing", file, Presentation(8, Dib(4, 2, (24, 151, 64))))),
                ("Contract", s => Linked(s, "Invented drawing", file, null)));
            var missing = await UseAsync(report);
            File.WriteAllText(file, "Inert linked content");
            using var watch = OperatingSystem.IsLinux() ? new FileOpens(folder) : null;
            // Nobody else can open the file on Windows meanwhile.
            using var locked = OperatingSystem.IsWindows() ? new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None) : null;
            Assert.Equal(missing, await UseAsync(report));
            if (!OperatingSystem.IsLinux() || watch == null) return;
            Assert.Empty(watch.Names());
            _ = File.ReadAllText(file);
            Assert.Contains("Linked.txt", watch.Names());
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData(@"\\rptstudio.invalid\share\Contract.doc")]
    [InlineData(@"\\192.0.2.1\share\Contract.doc")]
    [InlineData(@"http://rptstudio.invalid/Contract.doc")]
    [InlineData(@"C:\Windows\System32\calc.exe")]
    public async Task ANetworkPathOrAProgramIsOnlyText(string path)
    {
        using var network = new NetworkEvents();
        string used = await UseAsync(Create(("Contract", s => Linked(s, "Invented document", path, null))));
        Assert.Contains(path, used);
        Assert.DoesNotContain(network.Seen, e => e.Contains("rptstudio.invalid") || e.Contains("192,0,2,1") || e.Contains("192.0.2.1"));
    }

    // Open, inspect, edit, preview, print and save, as the editors do. Returns what the user sees.
    private static async Task<string> UseAsync(byte[] report)
    {
        var doc = ReportDocument.Open(report);
        var item = doc.Layout.Sections.SelectMany(s => s.Objects).First();
        var sheet = doc.InspectFormat(Target(doc, item.Name));
        var saved = ReportDocument.Open(doc.SaveDesign(new() { Bounds = { [item.Id] = item.Bounds with { Left = 500 } } }));
        _ = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
            new("", 0, "Subreport", "Child", new(0, 0, 3000, 600)) { Report = report, ReportName = "Child" });
        var print = await PrintedReport.RenderAsync(saved.SaveDesign(new()), Rows);
        _ = PrintedReport.ReadPage(print.Pdf, 1);
        return JsonSerializer.Serialize(new { doc.Layout, sheet, print.Warnings, print.Pdf.Length }, Relaxed).Replace(@"\\", @"\");
    }

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // Neither assembly refers to anything that starts a program, activates a class, resolves a link or uses the network.
    [Theory]
    [InlineData(typeof(ReportDocument))]
    [InlineData(typeof(PrintedReport))]
    public void NoCodeHereCanStartAProgramOrActivateAClass(Type type)
    {
        using var file = new PEReader(File.OpenRead(type.Assembly.Location));
        var metadata = file.GetMetadataReader();
        var types = metadata.TypeReferences.Select(metadata.GetTypeReference)
            .Select(t => metadata.GetString(t.Namespace) + "." + metadata.GetString(t.Name)).ToHashSet();
        var members = metadata.MemberReferences.Select(metadata.GetMemberReference).Select(m => metadata.GetString(m.Name)).ToHashSet();
        var libraries = Enumerable.Range(1, metadata.GetTableRowCount(TableIndex.ModuleRef))
            .Select(i => metadata.GetString(metadata.GetModuleReference(MetadataTokens.ModuleReferenceHandle(i)).Name));
        Assert.DoesNotContain(types, t => t is "System.Diagnostics.Process" or "System.Diagnostics.ProcessStartInfo" ||
            t.StartsWith("System.Net.Sockets.", StringComparison.Ordinal) || t.StartsWith("System.Net.Http.", StringComparison.Ordinal));
        Assert.DoesNotContain(members, m => m is "GetTypeFromCLSID" or "GetTypeFromProgID" or "BindToMoniker" or "GetActiveObject");
        Assert.DoesNotContain(libraries, l => l.StartsWith("ole", StringComparison.OrdinalIgnoreCase) || l.StartsWith("shell32", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(3, "stores its picture as a Windows metafile, which RptStudio draws only when it prints on Windows")]
    [InlineData(14, "stores its picture as a Windows metafile, which RptStudio draws only when it prints on Windows")]
    [InlineData(17, "has a stored picture in a format that RptStudio cannot draw")]
    public async Task AFormatThatCannotBeDrawnIsNamed(int format, string problem)
    {
        byte[] report = Create(("Sheet", s => Embedded(s, "Invented worksheet", Presentation(format, new byte[60]))));
        Assert.EndsWith($"\nIt {problem}.", Find(ReportDocument.Open(report), "Sheet").Detail);
        var result = await PrintedReport.RenderAsync(report, Rows);
        // These bytes are no metafile, so Windows cannot draw them either.
        if (format != 17 && OperatingSystem.IsWindows()) problem = "has a stored Windows metafile that RptStudio cannot draw";
        Assert.Equal([$"The embedded OLE object \"Sheet\" {problem}, so its frame prints empty."], result.Warnings);
    }

    [Fact]
    public void ALaterPresentationThatCanBeDrawnIsUsed()
    {
        var doc = ReportDocument.Open(Create(("Sheet", s =>
        {
            Embedded(s, "Invented worksheet", I32(0)); // An empty cache entry
            Add(s, "\u0002OlePres001", Presentation(3, new byte[60]));
            Add(s, "\u0002OlePres002", Presentation(8, Dib(4, 2, (1, 2, 3))));
        })));
        Assert.StartsWith("data:image/bmp;", doc.Layout.Pictures["1"].DataUrl);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMetafileThatOnlyDrawsAPictureIsDrawnOnEverySystem(bool device)
    {
        byte[] dib = Dib(40, 20, (24, 151, 64)), metafile = Metafile(dib, device);
        byte[] report = Create(("Plan", s => Linked(s, "Invented drawing", PlanFile, Presentation(3, metafile), icon: true)));
        Assert.Equal(dib, ReportDocument.Open(report).Layout.Pictures["1"].Bytes![14..]);
        Assert.Contains("prints the picture that the report stores", Assert.Single((await PrintedReport.RenderAsync(report, Rows)).Warnings));

        // The icon does not stand in for a picture that cannot be drawn. It is used when it comes first.
        string? Shown(byte[] changed) => ReportDocument.Open(Create(("Plan", s => Linked(s, "Invented drawing", PlanFile, Presentation(3, changed), icon: true))))
            .Layout.Pictures["1"].DataUrl;
        Assert.NotNull(Shown(metafile));
        int blit = metafile.Length - 6 - dib.Length; // The bitmap is the end of the last record but one.
        foreach (int at in new[] { 23, 24, blit - (device ? 22 : 20), blit - 2, blit - 4, blit - 6, blit - 8, blit - 10, blit - 12, blit - 14, blit - 16, blit + 4, blit + 8 })
        {
            byte[] changed = (byte[])metafile.Clone();
            changed[at]++;
            Assert.Null(Shown(changed));
        }
        for (int length = 0; length < metafile.Length; length += 7) Assert.Null(Shown(metafile[..length]));
        var icon = ReportDocument.Open(Create(("Plan", s => Linked(s, "Invented drawing", PlanFile, null, icon: true))));
        Assert.StartsWith("data:image/bmp;", icon.Layout.Pictures["1"].DataUrl);
        var thumbnail = ReportDocument.Open(Create(("Plan", s =>
        {
            Linked(s, "Invented drawing", PlanFile, null, icon: true);
            Add(s, "\u0002OlePres002", Presentation(3, [], aspect: 2));
            Add(s, "\u0002OlePres003", Presentation(8, Dib(40, 20, (1, 2, 3))));
        })));
        Assert.Equal(icon.Layout.Pictures["1"].DataUrl, thumbnail.Layout.Pictures["1"].DataUrl);
        byte[] content = Presentation(8, Dib(40, 20, (1, 2, 3)));
        var damaged = ReportDocument.Open(Create(("Plan", s =>
        {
            Linked(s, "Invented drawing", PlanFile, Presentation(8, [], aspect: int.MaxValue)[..16]);
            Add(s, "\u0002OlePres001", content);
        })));
        Assert.Equal(content[40..], damaged.Layout.Pictures["1"].Bytes![14..]);

        // A window without a height or a width shows nothing. A mode that is set after the drawing changes nothing.
        foreach (int[] side in new[] { new[] { 32, blit - 8 }, [34, blit - 6] })
        {
            byte[] empty = (byte[])metafile.Clone();
            foreach (int at in side) empty[at] = empty[at + 1] = 0;
            Assert.Null(Shown(empty));
        }
        Assert.NotNull(Shown([..metafile[..^6], ..I32(4), 3, 1, 1, 0, ..metafile[^6..]]));
    }

    // xUnit writes out the arguments of every theory when it looks for tests, so the bytes are made in the test itself.
    private static byte[] DamagedPicture(string name)
    {
        byte[] Changed(int at, int value)
        {
            byte[] dib = Dib(40, 20, (1, 2, 3));
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(at), value);
            return Presentation(8, dib);
        }
        byte[] good = Presentation(8, Dib(40, 20, (1, 2, 3)));
        switch (name)
        {
            case "two bytes": return good[..2];
            case "cut header": return good[..20];
            case "no data": return good[..40];
            case "cut off": return good[..^1];
            case "huge claim": return Changed(4, 60_000);
            case "negative": return Changed(4, -40);
            case "header": return Changed(0, int.MaxValue);
            case "colors": return Changed(32, int.MaxValue);
            case "length": BinaryPrimitives.WriteInt32LittleEndian(good.AsSpan(36), int.MaxValue); return good;
            case "device": BinaryPrimitives.WriteInt32LittleEndian(good.AsSpan(8), int.MinValue); return good;
            default: return Presentation(8, WideDib());
        }
    }

    // One bit a pixel: 99 million pixels in 12 MiB.
    private static byte[] WideDib()
    {
        byte[] wide = new byte[40 + 8 + 12_500_000];
        I32(40).CopyTo(wide, 0); I32(10_000).CopyTo(wide, 4); I32(9_900).CopyTo(wide, 8);
        wide[12] = wide[14] = 1;
        return wide;
    }

    [Theory]
    [InlineData("two bytes"), InlineData("cut header"), InlineData("no data"), InlineData("cut off"), InlineData("huge claim"), InlineData("negative")]
    [InlineData("header"), InlineData("colors"), InlineData("length"), InlineData("device")]
    [InlineData("too many pixels", "has a stored picture that is too large to draw")]
    public async Task ADamagedOrOversizedPictureLeavesAnEmptyFrame(string name, string problem = "has a damaged stored picture")
    {
        byte[] report = Create((name, s => Embedded(s, "Invented worksheet", DamagedPicture(name))));
        var doc = ReportDocument.Open(report);
        Assert.Null(doc.Layout.Pictures["1"].DataUrl);
        var result = await PrintedReport.RenderAsync(report, Rows);
        Assert.Equal([$"The embedded OLE object \"{name}\" {problem}, so its frame prints empty."], result.Warnings);
        byte[] saved = doc.SaveDesign(new() { Bounds = { [Find(doc, name).Id] = new(0, 0, 1440, 1440) } });
        Assert.Equal(Snapshot(report, "Embedding 1"), Snapshot(saved, "Embedding 1"));
    }

    // An ordinary picture gets the same treatment: before, it was left out of the print without a word.
    [Theory]
    [InlineData(400, "has a damaged stored picture. Part of it can be missing.")]
    [InlineData(20, "has a damaged stored picture, so its frame prints empty.")]
    [InlineData(3, "has a damaged stored picture, so its frame prints empty.")]
    [InlineData(0, "has no stored picture, so its frame prints empty.")]
    public async Task APictureThatIsCutOffIsNamed(int length, string problem)
    {
        byte[] dib = Dib(40, 20, (1, 2, 3));
        byte[] bitmap = [.."BM"u8, ..I32(dib.Length + 14), 0, 0, 0, 0, ..I32(54), ..dib];
        byte[] report = Create(("Logo", s =>
        {
            s.CLSID = new("00000316-0000-0000-c000-000000000046");
            Add(s, "CONTENTS", bitmap[..length]);
        }));
        var result = await PrintedReport.RenderAsync(report, Rows);
        Assert.Equal([$"The picture \"Logo\" {problem}"], result.Warnings);
    }

    [Fact]
    public void AnyDamageInsideAnObjectLeavesTheReportReadable()
    {
        byte[] ole = Link(PlanFile), type = CompObj(LinkClass, "Invented drawing"), picture = Presentation(8, Dib(4, 2, (1, 2, 3)));
        var random = new Random(8235);
        for (int i = 0; i < 400; i++)
        {
            byte[] Damage(byte[] source)
            {
                byte[] copy = source[..random.Next(source.Length + 1)];
                for (int n = random.Next(4); n > 0 && copy.Length > 0; n--) copy[random.Next(copy.Length)] = (byte)random.Next(256);
                return copy;
            }
            using var memory = new MemoryStream();
            using var root = RootStorage.Create(memory);
            Add(root, "\u0001Ole", Damage(ole));
            Add(root, "\u0001CompObj", Damage(type));
            Add(root, "\u0002OlePres000", Damage(picture));
            var found = PictureResource.Read(root, 1 << 20);
            Assert.NotEqual(found.DataUrl == null, found.Problem == null);
            Assert.InRange(found.Ole?.Source?.Length ?? 0, 0, 262);
        }
    }

    [Theory]
    [InlineData("C:\\Invented\\\u202Etxt.exe", @"C:\Invented\txt.exe")]
    [InlineData("C:\\Line\r\nbreak\t.txt", @"C:\Linebreak.txt")]
    public void APathCannotDisguiseItself(string path, string shown) => Assert.Equal(shown, Source(Link(path)));

    [Fact]
    public void ALinkToARangeAnAnsiPathAndARelativePathAreReadable()
    {
        Assert.Equal(new string('x', 260) + "…", Source(Link(new string('x', 30_000))));
        // Crystal's reports have the number of parent folders. The published format has them in the path as well.
        byte[] ansi = FileMoniker(@"C:\Bøker.xls", unicode: false), relative = FileMoniker("Budget.xls"), whole = FileMoniker(@"..\..\Budget.xls");
        relative[16] = whole[16] = 2;
        byte[] item = [..new Guid("00000304-0000-0000-c000-000000000046").ToByteArray(), ..I32(2), .."!\0"u8, ..I32(12), .."Sheet1!R1C1\0"u8];
        byte[] range = [..new Guid("00000309-0000-0000-c000-000000000046").ToByteArray(), ..I32(2), ..ansi, ..item];
        byte[] Stream(byte[] first, byte[] second) => [..I32(0x02000001), ..I32(1), ..new byte[8], ..I32(0),
            ..I32(first.Length == 0 ? 0 : first.Length + 4), ..first, ..I32(second.Length == 0 ? 0 : second.Length + 4), ..second];
        Assert.Equal(@"C:\Bøker.xls!Sheet1!R1C1", Source(Stream(relative, range)));
        Assert.Equal(@"..\..\Budget.xls", Source(Stream(relative, [])));
        Assert.Equal(@"..\..\Budget.xls", Source(Stream(whole, [])));
        ansi[16] = 1;
        Assert.Equal(@"C:\Bøker.xls", Source(Stream(ansi, [])));
        relative[17] = 0xff;
        Assert.Equal(string.Concat(Enumerable.Repeat(@"..\", 87))[..260] + "…", Source(Stream(relative, [])));
        Assert.Null(Source(Stream([], [])));
        // A path that ends early keeps what came first, and other data after it is no path.
        Assert.Equal(@"C:\Bøker.xls", Source(Stream(ansi[..^4], [])));
        byte[] other = FileMoniker(@"C:\Budget.xls");
        other[^(2 * @"C:\Budget.xls".Length + 2)] = 4;
        Assert.Equal(@"C:\Budget.xls", Source(Stream(other, [])));
        other[^1] = 0x21;
        Assert.Equal(@"C:\Budget.xls", Source(Stream(other, [])));
    }

    private static string? Source(byte[] link)
    {
        using var memory = new MemoryStream();
        using var root = RootStorage.Create(memory);
        Add(root, "\u0001Ole", link);
        int read = 0;
        var ole = NativeOleObject.Read(root, LinkClass, ref read);
        Assert.Equal(link.Length, read);
        Assert.True(ole.Linked);
        return ole.Source;
    }

    [Fact]
    public async Task AnObjectWithEndlessNestingIsNotFollowed()
    {
        byte[] report = Create(("Deep", s =>
        {
            Embedded(s, "Invented worksheet", Presentation(8, Dib(4, 2, (1, 2, 3))));
            for (int i = 0; i < 100; i++) s = s.CreateStorage("A");
            Add(s, "Bottom", "The deepest inert content"u8.ToArray());
        }));
        var doc = ReportDocument.Open(report);
        byte[] saved = doc.SaveDesign(new() { Bounds = { [Find(doc, "Deep").Id] = new(0, 0, 1440, 1440) } });
        Assert.Equal(Snapshot(report, "Embedding 1"), Snapshot(saved, "Embedding 1"));
        Assert.Empty((await PrintedReport.RenderAsync(saved, Rows)).Warnings);
        // Importing copies the whole storage, so it has to stop somewhere.
        var error = Assert.Throws<InvalidDataException>(() => ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
            new("", 0, "Subreport", "Child", new(0, 0, 3000, 600)) { Report = report, ReportName = "Child" }));
        Assert.Contains("nested too deeply", error.Message);
        // The user can still remove its content.
        byte[] removed = doc.DeleteControl(Find(doc, "Deep").Id);
        Assert.Empty(ReportDocument.Open(removed).Layout.Pictures);
        Assert.True(report.AsSpan().IndexOf("The deepest inert content"u8) > 0);
        Assert.Equal(-1, removed.AsSpan().IndexOf("The deepest inert content"u8));
    }
}
