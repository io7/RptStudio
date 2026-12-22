using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.EditorHost;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;
using Host = RptStudio.VisualStudio;

namespace RptStudio.Tests;

[InvariantCulture]
public sealed class SpecialFieldPlacementTests
{
    private static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static readonly string[] Added = ["Record Number", "Report Comments", "Total Page Count"];

    private static IEnumerable<string> Specials(ReportLayout layout) =>
        layout.ReportFields.Where(f => f.Kind == "Special").Select(f => f.Source);

    private static int Section(ReportLayout layout, string name) =>
        layout.Sections.Select((s, i) => (s.Name, Index: i)).First(s => s.Name == name).Index;

    private static byte[] Place(byte[] report, string scope, string section, string source, ObjectBounds bounds, string? name = null)
    {
        var document = ReportDocument.Open(report);
        var layout = scope.Length == 0 ? document.Layout : document.Layout.Subreports.Single(s => s.Id == scope).Layout;
        return document.InsertControl(new(scope, Section(layout, section), "Field", name ?? source.Replace(" ", ""), bounds)
            { BindingKind = "Special", Binding = source });
    }

    // Crystal keeps the report comments in the file's summary information, as property 6.
    private static byte[] WithComments(byte[] report, string comments)
    {
        byte[] text = Encoding.Unicode.GetBytes(comments + "\0");
        byte[] set = new byte[48 + 24 + text.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(set, 0xfffe);
        BinaryPrimitives.WriteUInt32LittleEndian(set.AsSpan(24), 1);
        new Guid("f29f85e0-4ff9-1068-ab91-08002b27b3d9").TryWriteBytes(set.AsSpan(28));
        BinaryPrimitives.WriteUInt32LittleEndian(set.AsSpan(44), 48);
        var body = set.AsSpan(48);
        foreach (var (at, value) in new[] { (0, 24 + text.Length), (4, 1), (8, 6), (12, 16), (16, 0x1f), (20, comments.Length + 1) })
            BinaryPrimitives.WriteInt32LittleEndian(body[at..], value);
        text.CopyTo(body[24..]);
        using var file = new MemoryStream();
        file.Write(report); file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        {
            using var stream = root.TryOpenStream("\u0005SummaryInformation", out var existing) ? existing : root.CreateStream("\u0005SummaryInformation");
            stream.SetLength(set.Length); stream.Position = 0; stream.Write(set);
        }
        return file.ToArray();
    }

    // The placement's name, pool and two copies of the slot, checked against the declaration in that slot.
    private static void AssertNativePlacement(byte[] report, string scope, string name, string source, byte code)
    {
        var records = TslvReader.ReadAll(ContentsCodec.Decode(StreamBytes(report, scope)));
        var placed = Assert.Single(records, r => r.Tag == 159 && r.ParseChildren()[0].ReadMutf8String(16, out _) == name);
        int at = 8 + placed.ParseChildren()[0].Data.Length;
        Assert.Equal(source, placed.ReadMutf8String(at, out int used));
        byte[] tail = placed.Data[(at + used)..];
        byte slot = tail[2];
        Assert.Equal(new byte[] { 3, 0, slot, 0, 0, 0, 0, 0, 0, 0, slot, 3 }, tail);
        var declared = records.SkipWhile(r => r.Tag != 111).TakeWhile(r => r.Tag != 112).Where(r => r.Tag == 120).ToArray();
        Assert.Equal(code, declared[slot].Data[^1]);
    }

    [Fact]
    public void OffersEachAddedFieldWhereItsValueIsRight()
    {
        var stored = ReportDocument.Open(Sample("CustomerStatement.rpt")).Layout;
        var blank = ReportDocument.Open(ReportDocument.CreateBlank()).Layout;
        foreach (var main in new[] { stored, blank }) Assert.Superset(Added.ToHashSet(), Specials(main).ToHashSet());

        var child = Specials(Assert.Single(stored.Subreports).Layout).ToArray();
        Assert.Contains("Record Number", child);
        Assert.DoesNotContain("Total Page Count", child);
        Assert.DoesNotContain("Report Comments", child);

        // Crystal declares these too. RptStudio has no right value, or no stored name, for them yet.
        foreach (var source in new[] { "Data Date", "Data Time", "Group Number", "Record Selection Formula",
            "Group Selection Formula", "File Path and Name", "File Author", "File Creation Date" })
            Assert.DoesNotContain(source, Specials(stored));
    }

    [Fact]
    public void RecordNumberGoesOnlyWherePrintingNumbersTheRecords()
    {
        var original = Sample("CustomerStatement.rpt");
        var bounds = new ObjectBounds(0, 0, 900, 240);
        foreach (string section in new[] { "Report header", "Page header", "Group footer 1", "Report footer", "Page footer" })
        {
            var names = ReportDocument.Open(original).Layout.Sections.Select(s => s.Name).ToArray();
            if (!names.Contains(section)) continue;
            Assert.Contains("Details", Assert.Throws<ArgumentException>(() =>
                Place(original, "", section, "Record Number", bounds)).Message);
        }
        Assert.Throws<ArgumentException>(() => Place(original, "/1", "Report header", "Record Number", bounds));
    }

    [Fact]
    public void RecordNumberKeepsItsPlacesWhenTheNameIsSpelledInAnotherCase()
    {
        var original = Sample("CustomerStatement.rpt");
        var bounds = new ObjectBounds(0, 0, 900, 240);
        Assert.Contains("Details", Assert.Throws<ArgumentException>(() =>
            Place(original, "", "Page footer", "record number", bounds)).Message);
        Assert.Contains("Details", Assert.Throws<ArgumentException>(() =>
            Place(original, "/1", "Report header", "RECORD NUMBER", bounds)).Message);
        AssertNativePlacement(Place(original, "", "Details", "record number", bounds, "Lower"), "", "Lower", "Record Number", 6);
    }

    private static byte[] WithParameter(byte[] report, string scope, string name) =>
        ReportDocument.Open(report).SetParameter(new(scope, "Create", Definition: new ParameterDefinition { Name = name, Type = "String" }));

    [Theory]
    [InlineData("Page Number")]
    [InlineData("Total Page Count")]
    [InlineData("Page N of M")]
    [InlineData("Report Title")]
    [InlineData("Report Comments")]
    [InlineData("Record Number")]
    public void AParameterOfTheSameNameRefusesTheSpecialField(string name)
    {
        byte[] report = WithParameter(ReportDocument.CreateBlank(), "", name.ToUpperInvariant());
        var bounds = new ObjectBounds(0, 0, 900, 240);
        Assert.Contains($"parameter named {name}", Assert.Throws<ArgumentException>(() =>
            Place(report, "", "Details", name, bounds)).Message);
    }

    [Fact]
    public void AFormulaOfTheSameNameRefusesTheSpecialField()
    {
        byte[] report = ReportDocument.Open(ReportDocument.CreateBlank())
            .SetScript(new("", "Total Page Count", "Crystal", "Number", "7"));
        Assert.Contains("formula named Total Page Count", Assert.Throws<ArgumentException>(() =>
            Place(report, "", "Details", "Total Page Count", new(0, 0, 900, 240))).Message);
    }

    [Fact]
    public void ASubreportsParameterRefusesOnlyItsOwnSpecialField()
    {
        byte[] report = WithParameter(Sample("CustomerStatement.rpt"), "/1", "Record Number");
        var bounds = new ObjectBounds(0, 0, 900, 240);
        Assert.Throws<ArgumentException>(() => Place(report, "/1", "Details", "Record Number", bounds));
        AssertNativePlacement(Place(report, "", "Details", "Record Number", bounds), "", "RecordNumber", "Record Number", 6);
    }

    [Fact]
    public async Task ADateFieldPrintsItsDateBesideAParameterOfItsName()
    {
        byte[] report = Place(WithParameter(ReportDocument.CreateBlank(), "", "Print Date"), "", "Page footer",
            "Print Date", new(0, 0, 4000, 240));
        using var rows = JsonDocument.Parse("""{"rows":[],"reportDate":"2025-10-31","parameters":{"Print Date":"typed answer"}}""");
        string text = PrintedReport.ReadPage((await PrintedReport.RenderAsync(report, rows.RootElement)).Pdf, 1).Text;
        Assert.Contains("10/31/2025", text);
        Assert.DoesNotContain("typed answer", text);
    }

    [Fact]
    public async Task EditorsPlaceMoveAndReopenTheAddedFields()
    {
        static async Task<byte[]> Run(string command, byte[] file, byte[]? request = null)
        {
            using var input = new MemoryStream();
            await Host.EngineTransport.WriteInputAsync(input, file, request, null);
            input.Position = 0;
            using var output = new MemoryStream();
            using var error = new StringWriter();
            Assert.True(await EditorWorker.Run([command], input, output, error) == 0, error.ToString());
            return output.ToArray();
        }
        static async Task<Host.TemplateLayout> Inspect(byte[] file) =>
            Host.EngineJson.Deserialize<Host.TemplateLayout>(await Run("inspect", file));

        var fields = new (string Source, string Section, byte Code)[] {
            ("Record Number", "Details", 6), ("Total Page Count", "Page footer", 9), ("Report Comments", "Report header", 11) };
        foreach (var original in new[] { Sample("CustomerStatement.rpt"), ReportDocument.CreateBlank() })
        {
            byte[] current = original;
            for (int i = 0; i < fields.Length; i++)
            {
                var (source, section, _) = fields[i];
                var layout = await Inspect(current);
                Assert.Contains(layout.ReportFields!, f => f.Kind == "Special" && f.Source == source);
                current = await Run("edit-v1", current, Host.EngineJson.Serialize(new Host.TemplateWrite
                {
                    Revision = layout.Revision!,
                    Changes = new() { Revision = layout.Revision, WriteVersion = layout.WriteVersion },
                    Insert = new Host.TemplateInsertion { Section = Array.FindIndex(layout.Sections, s => s.Name == section),
                        Kind = "Field", Name = "Added" + i, Binding = source, BindingKind = "Special", Bounds = new() { Width = 900, Height = 240 } }
                }));
                layout = await Inspect(current);
                var placed = layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Added" + i);
                var changes = new Host.TemplateChanges { Revision = layout.Revision, WriteVersion = layout.WriteVersion };
                changes.Bounds[placed.Id] = new() { Left = 1500, Top = 15, Width = 1800, Height = 225 };
                current = await Run("edit-v1", current, Host.EngineJson.Serialize(new Host.TemplateWrite { Revision = layout.Revision!, Changes = changes }));
            }
            var reopened = ReportDocument.Open(current).Layout;
            for (int i = 0; i < fields.Length; i++)
            {
                var (source, section, code) = fields[i];
                var placed = reopened.Sections[Section(reopened, section)].Objects.Single(o => o.Name == "Added" + i);
                Assert.Equal((source, new ObjectBounds(1500, 15, 1800, 225)), (placed.Binding, placed.Bounds));
                AssertNativePlacement(current, "", "Added" + i, source, code);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordNumberIsStoredInItsOwnSubreport(bool newDocument)
    {
        byte[] original = Sample("CustomerStatement.rpt");
        if (newDocument)
            original = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
                new("", 0, "Subreport", "NewChild", new(0, 0, 3600, 720)) { CreateSubreport = true, ReportName = "Child" });
        var child = Assert.Single(ReportDocument.Open(original).Layout.Subreports);
        byte[] saved = Place(original, child.Id, "Details", "Record Number", new(0, 0, 900, 240));

        var document = ReportDocument.Open(saved);
        var layout = Assert.Single(document.Layout.Subreports).Layout;
        var placed = layout.Sections[Section(layout, "Details")].Objects.Single(o => o.Name == "RecordNumber");
        var changes = new DesignChanges();
        changes.Bounds[placed.Id] = new(1500, 15, 900, 225);
        byte[] moved = document.SaveDesign(changes);

        layout = Assert.Single(ReportDocument.Open(moved).Layout.Subreports).Layout;
        placed = layout.Sections[Section(layout, "Details")].Objects.Single(o => o.Name == "RecordNumber");
        Assert.Equal(("Record Number", new ObjectBounds(1500, 15, 900, 225)), (placed.Binding, placed.Bounds));
        AssertNativePlacement(moved, "Subdocument " + child.Id.TrimStart('/'), "RecordNumber", "Record Number", 6);
        Assert.DoesNotContain(ReportDocument.Open(moved).Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "RecordNumber");
    }

    [Fact]
    public async Task EveryPagePrintsItsCountCommentsAndTheRecordNumbersOfEachReport()
    {
        byte[] current = WithComments(Sample("CustomerStatement.rpt"), "Draft \"B\" for review");
        current = Place(current, "", "Page footer", "Total Page Count", new(0, 0, 900, 240));
        current = Place(current, "", "Page footer", "Report Comments", new(1200, 0, 4000, 240));
        // Existing fields beside them keep their own values.
        current = Place(current, "", "Page footer", "Print Date", new(5600, 0, 2000, 240));
        current = Place(current, "", "Page footer", "Page Number", new(8000, 0, 900, 240));
        current = Place(current, "", "Details", "Record Number", new(0, 480, 900, 240));
        current = Place(current, "/1", "Details", "Record Number", new(0, 260, 900, 240), "ChildRecord");

        var data = System.Text.Json.Nodes.JsonNode.Parse(Sample("StatementFields.json"))!;
        var childRows = new System.Text.Json.Nodes.JsonArray();
        foreach (int id in new[] { 71, 72, 73 })
            childRows.Add(new System.Text.Json.Nodes.JsonObject
            {
                ["invoice.customer_id"] = 417, ["payment_status.code"] = "OPEN",
                ["invoice.invoice_id"] = id, ["invoice.invoice_date"] = "2025-10-10", ["invoice.due_date"] = "2025-11-20",
                ["invoice.currency_code"] = "EUR", ["payment_status.name"] = "Open", ["invoice.amount_gross"] = id + 0.5
            });
        data["subreports"] = new System.Text.Json.Nodes.JsonObject { ["/1"] = childRows };
        using var rows = JsonDocument.Parse(data.ToJsonString());
        var print = await PrintedReport.RenderAsync(current, rows.RootElement);

        int count = PrintedReport.ReadPage(print.Pdf, 1).Count;
        Assert.True(count >= 2);
        var pages = Enumerable.Range(1, count).Select(n => PrintedReport.ReadPage(print.Pdf, n).Text.ReplaceLineEndings("\n")).ToArray();
        for (int i = 0; i < count; i++)
            Assert.Contains($"{count} Draft \"B\" for review 10/31/2025 {i + 1}", pages[i]);
        string text = string.Join("\n", pages);
        // Two statement rows in the main report and three in its subreport, each numbered from one.
        Assert.Matches(@"81\.25 0\.00 81\.25\n1\n", text);
        Assert.Matches(@"93\.50 0\.00 93\.50\n2\n", text);
        Assert.Matches(@"71\.50\n1\n", text);
        Assert.Matches(@"72\.50\n2\n", text);
        Assert.Matches(@"73\.50\n3\n", text);
    }

    [Fact]
    public async Task ANewReportPrintsItsOwnCountAndComments()
    {
        byte[] current = WithComments(ReportDocument.CreateBlank(), "New draft");
        current = Place(current, "", "Page footer", "Total Page Count", new(0, 0, 900, 240));
        current = Place(current, "", "Page footer", "Report Comments", new(1200, 0, 4000, 240));
        using var rows = JsonDocument.Parse("""{"rows":[],"reportDate":"2025-10-31"}""");
        var page = PrintedReport.ReadPage((await PrintedReport.RenderAsync(current, rows.RootElement)).Pdf, 1);
        Assert.Contains($"{page.Count} New draft", page.Text);
    }
}
