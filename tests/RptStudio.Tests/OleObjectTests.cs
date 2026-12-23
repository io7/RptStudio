using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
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
        using var root = RootStorage.Open(new MemoryStream(saved));
        Assert.False(root.ContainsEntry("Embedding 1"));
        // Nothing of it stays in the freed part of the file. The other embedded object has the same content.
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
        if (format != 17 && OperatingSystem.IsWindows()) problem = "has a damaged stored picture";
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

    public static TheoryData<string, byte[], string> DamagedPictures()
    {
        byte[] Changed(int at, int value)
        {
            byte[] dib = Dib(40, 20, (1, 2, 3));
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(at), value);
            return Presentation(8, dib);
        }
        byte[] good = Presentation(8, Dib(40, 20, (1, 2, 3)));
        byte[] length = (byte[])good.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(length.AsSpan(36), int.MaxValue);
        byte[] device = (byte[])good.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(device.AsSpan(8), int.MinValue);
        // One bit a pixel: 100 million pixels in a file of 12 MiB.
        byte[] wide = new byte[40 + 8 + 12_500_000];
        I32(40).CopyTo(wide, 0); I32(10_000).CopyTo(wide, 4); I32(9_900).CopyTo(wide, 8);
        wide[12] = wide[14] = 1;
        return new()
        {
            { "no data", good[..40], "has a damaged stored picture" }, { "cut off", good[..^1], "has a damaged stored picture" },
            { "cut header", good[..20], "has a damaged stored picture" }, { "length", length, "has a damaged stored picture" },
            { "device", device, "has a damaged stored picture" }, { "huge claim", Changed(4, 60_000), "has a damaged stored picture" },
            { "negative", Changed(4, -40), "has a damaged stored picture" }, { "header", Changed(0, int.MaxValue), "has a damaged stored picture" },
            { "colors", Changed(32, int.MaxValue), "has a damaged stored picture" }, { "too many pixels", Presentation(8, wide), "has a stored picture that is too large to draw" }
        };
    }

    [Theory, MemberData(nameof(DamagedPictures))]
    public async Task ADamagedOrOversizedPictureLeavesAnEmptyFrame(string name, byte[] presentation, string problem)
    {
        byte[] report = Create((name, s => Embedded(s, "Invented worksheet", presentation)));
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
        byte[] ansi = FileMoniker(@"C:\Bøker.xls", unicode: false), relative = FileMoniker("Budget.xls");
        relative[16] = 2;
        byte[] item = [..new Guid("00000304-0000-0000-c000-000000000046").ToByteArray(), ..I32(2), .."!\0"u8, ..I32(12), .."Sheet1!R1C1\0"u8];
        byte[] range = [..new Guid("00000309-0000-0000-c000-000000000046").ToByteArray(), ..I32(2), ..ansi, ..item];
        byte[] Stream(byte[] first, byte[] second) => [..I32(0x02000001), ..I32(1), ..new byte[8], ..I32(0),
            ..I32(first.Length == 0 ? 0 : first.Length + 4), ..first, ..I32(second.Length == 0 ? 0 : second.Length + 4), ..second];
        Assert.Equal(@"C:\Bøker.xls!Sheet1!R1C1", Source(Stream(relative, range)));
        Assert.Equal(@"..\..\Budget.xls", Source(Stream(relative, [])));
        Assert.Null(Source(Stream([], [])));
    }

    private static string? Source(byte[] link)
    {
        using var memory = new MemoryStream();
        using var root = RootStorage.Create(memory);
        Add(root, "\u0001Ole", link);
        var ole = NativeOleObject.Read(root);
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
        }));
        var doc = ReportDocument.Open(report);
        byte[] saved = doc.SaveDesign(new() { Bounds = { [Find(doc, "Deep").Id] = new(0, 0, 1440, 1440) } });
        Assert.Equal(Snapshot(report, "Embedding 1"), Snapshot(saved, "Embedding 1"));
        Assert.Empty((await PrintedReport.RenderAsync(saved, Rows)).Warnings);
        // Importing copies the whole storage, so it has to stop somewhere.
        var error = Assert.Throws<InvalidDataException>(() => ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
            new("", 0, "Subreport", "Child", new(0, 0, 3000, 600)) { Report = report, ReportName = "Child" }));
        Assert.Contains("nested too deeply", error.Message);
        // The user can still remove it. Only the unreferenced data stays, since it cannot be walked to its end.
        Assert.DoesNotContain(ReportDocument.Open(doc.DeleteControl(Find(doc, "Deep").Id)).Layout.Sections.SelectMany(s => s.Objects),
            o => o.Kind == "OLE object");
    }
}
