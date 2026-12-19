using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class SubreportImportTests
{
    private static byte[] Customers => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt"));
    private static NewControl Placement(byte[] source, string name = "Subreport1") =>
        new("", 0, "Subreport", name, new ObjectBounds(120, 60, 9000, 600)) { Report = source, ReportName = "Customer list.rpt" };

    private static byte[] WithPrompt(byte[] source, string name) =>
        ReportDocument.Open(source).SetParameter(new("", "Create", Definition: new()
        {
            Name = name, Type = "String", PromptText = "Choose a key", DefaultValue = "Demo"
        }));

    private static byte[] KeyReport(string name) =>
        ReportDocument.Open(WithPrompt(ReportDocument.CreateBlank(), name)).InsertControl(
            new("", 0, "Field", "Key", new(0, 0, 3500, 280)) { BindingKind = "Parameter", Binding = "?" + name });

    private static int[] ParameterIds(byte[] report, string scope = "") =>
        ParameterAuthoringTests.Records(report, scope).Where(r => r.Tag == 122)
            .Select(r => (int)r.ReadInt16BE(8 + r.ParseChildren()[0].Data.Length)).ToArray();

    [Fact]
    public void SecondImportedReportKeepsBothLinksEditable()
    {
        var customer = KeyReport("Customer key");
        var city = KeyReport("City key");
        Assert.Equal(ParameterIds(customer), ParameterIds(city));
        var first = ReportDocument.Open(Customers).InsertControl(Placement(customer, "ByName"));
        var parent = ReportDocument.Open(first);
        var name = parent.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "ByName");
        var linked = parent.SetSubreportLink(new(name.Id, "Customer key", "CReport_Models_Customer.CustomerName", "Add"));
        var both = ReportDocument.Open(linked).InsertControl(Placement(city, "ByCity") with
            { ReportName = "City.rpt", Bounds = new(120, 1000, 9000, 600) });
        var doc = ReportDocument.Open(both);
        var controls = doc.Layout.Sections.SelectMany(s => s.Objects).ToArray();
        var second = controls.Single(o => o.Name == "ByCity");
        Assert.Equal("City key", Assert.Single(second.SubreportLinkParameters!).Parameter);
        Assert.True(Assert.Single(controls.Single(o => o.Name == "ByName").SubreportLinks!).CanRemove);
        var paired = doc.SetSubreportLink(new(second.Id, "City key", "CReport_Models_Customer.CustomerCity", "Add"));
        var reopened = ReportDocument.Open(paired);
        var links = reopened.Layout.Sections.SelectMany(s => s.Objects).Where(o => o.Kind == "Subreport")
            .Select(o => Assert.Single(o.SubreportLinks!)).OrderBy(l => l.Parameter).ToList();
        Assert.Equal(["CReport_Models_Customer.CustomerCity", "CReport_Models_Customer.CustomerName"], links.Select(l => l.Source));
        Assert.All(links, l => Assert.True(l.CanRemove));
        Assert.Equal([0], ParameterIds(paired, "Subdocument 1"));
        Assert.Equal([1], ParameterIds(paired, "Subdocument 2"));
        Assert.Equal(NativeReportFixture.StreamBytes(linked, "Subdocument 1"), NativeReportFixture.StreamBytes(paired, "Subdocument 1"));
        Assert.Equal(paired, reopened.SaveDesign(new()));
    }

    [Fact]
    public void OnlyCollidingParameterNumbersChangeWhenImportingIntoAReportWithPrompts()
    {
        var main = WithPrompt(ReportDocument.CreateBlank(), "Parent");
        var child = WithPrompt(KeyReport("First"), "Second");
        var expected = ParameterAuthoringTests.Parameters(child);
        Assert.Equal([0, 1], ParameterIds(child));
        var saved = ReportDocument.Open(main).InsertControl(Placement(child));
        Assert.Equal([0], ParameterIds(saved));
        Assert.Equal([2, 1], ParameterIds(saved, "Subdocument 1"));
        var actual = ParameterAuthoringTests.Parameters(saved, "Subdocument 1");
        int index = 8 + BinaryPrimitives.ReadInt32BigEndian(expected[0].AsSpan(4));
        expected[0][index + 1] = 2;
        Assert.Equal(expected, actual);
        Assert.Equal([0, 1], ParameterIds(child));
        var doc = ReportDocument.Open(saved);
        var imported = Assert.Single(doc.Layout.Subreports).Layout;
        Assert.Equal(["Demo", "Demo"], imported.ParameterDefinitions!.Select(p => p.Definition.DefaultValue));
        var added = doc.SetParameter(new("", "Create", Definition: new() { Name = "Third", Type = "String" }));
        Assert.Equal([0, 3], ParameterIds(added));
    }

    [Fact]
    public void TwoImportsOfTheSameFileHaveIndependentParameterNumbers()
    {
        var template = KeyReport("Item");
        var first = ReportDocument.Open(Customers).InsertControl(Placement(template));
        var firstLink = Assert.Single(ReportDocument.Open(first).Layout.Sections.SelectMany(s => s.Objects),
            o => o.Kind == "Subreport").SubreportLinkParameters;
        var both = ReportDocument.Open(first).InsertControl(Placement(template, "Other") with { ReportName = "Other.rpt" });
        var all = ReportDocument.Open(both).Layout.Sections.SelectMany(s => s.Objects)
            .Where(o => o.Kind == "Subreport").ToList();
        Assert.Equal(2, all.Count);
        Assert.Equal(0, Assert.Single(firstLink!).EngineId);
        Assert.Equal([0, 1], all.Select(o => Assert.Single(o.SubreportLinkParameters!).EngineId).Order());
        Assert.Equal([0], ParameterIds(template));
    }

    [Fact]
    public void AmbiguousNumbersWithinASingleSourceRemainUntouched()
    {
        var source = WithPrompt(KeyReport("First"), "Second");
        var duplicate = NativeReportFixture.ReplaceContents(source, "", envelope =>
        {
            var data = ContentsCodec.Decode(envelope);
            var second = TslvReader.ReadAll(data).Last(r => r.Tag == 122);
            int low = second.StreamOffset + 8 + 8 + second.ParseChildren()[0].Data.Length + 1;
            data[low] ^= 1; // Change the second parameter number from 1 to 0.
            return ContentsCodec.Encode(data, envelope);
        });
        Assert.Equal([0, 0], ParameterIds(duplicate));
        var parent = ReportDocument.Open(WithPrompt(Customers, "Parent"));
        var result = parent.InsertControl(Placement(duplicate));
        Assert.Equal(ParameterAuthoringTests.Parameters(duplicate), ParameterAuthoringTests.Parameters(result, "Subdocument 1"));
        var child = Assert.Single(ReportDocument.Open(result).Layout.Sections.SelectMany(s => s.Objects), o => o.Kind == "Subreport");
        Assert.Null(child.SubreportLinkParameters);
    }

    private const string SavedParameters = "ReportParametersStream 0l";

    internal static byte[] WithSavedCity(byte[] source, int id)
    {
        // One discrete selection, using the two string lengths in SavedStringsUseSeparateUtf16AndUtf8Lengths.
        var data = Convert.FromHexString("000000000B0000000100000005000000054C494D4100000000000001000000000000");
        BinaryPrimitives.WriteInt32BigEndian(data, id);
        var value = NativeFieldPool.Frame(49, 0x702, data);
        var contents = ContentsCodec.Encode(value, NativeReportFixture.StreamBytes(source));
        using var file = new MemoryStream();
        file.Write(source);
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        using (var stream = root.CreateStream(SavedParameters)) stream.Write(contents);
        return file.ToArray();
    }

    [Fact]
    public void ExistingSavedNumbersAreReservedEvenAfterRemovingTheirDefinitions()
    {
        var main = WithSavedCity(WithPrompt(ReportDocument.CreateBlank(), "Main"), 7);
        var result = ReportDocument.Open(main).InsertControl(Placement(KeyReport("New")));
        Assert.Equal([8], ParameterIds(result, "Subdocument 1"));
        Assert.Equal(NativeReportFixture.StreamBytes(main, "", SavedParameters),
            NativeReportFixture.StreamBytes(result, "", SavedParameters));
    }

    [Fact]
    public void AnImportedSavedSelectionStaysWithItsDefinition()
    {
        var source = WithSavedCity(KeyReport("City"), 0);
        var saved = NativeReportFixture.StreamBytes(source, "", SavedParameters);
        var record = Assert.Single(TslvReader.ReadAll(ContentsCodec.Decode(saved)));
        var prompt = new NativeParameterPrompt(0, "City", 11, false, true, false, false);
        Assert.Equal("LIMA", NativeParameterSelection.Read(record, prompt)!.Values.GetString());
        var main = ReportDocument.Open(WithPrompt(ReportDocument.CreateBlank(), "Parent"));
        var result = main.InsertControl(Placement(source));
        Assert.Equal(ParameterAuthoringTests.Parameters(source), ParameterAuthoringTests.Parameters(result, "Subdocument 1"));
        Assert.Equal(saved, NativeReportFixture.StreamBytes(result, "Subdocument 1", SavedParameters));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinksUseTheCurrentRowAfterTwoIndependentImports(bool reverse)
    {
        var doc = ReportDocument.Open(Customers);
        int detail = doc.Layout.Sections.Select((s, i) => (s, i)).Single(p => p.s.Name == "Details").i;
        byte[] saved = [];
        foreach (var (key, field, top) in new[] { ("ByName", "CustomerName", 600), ("ByCity", "CustomerCity", 1900) })
        {
            var withChild = doc.InsertControl(Placement(KeyReport(key), key) with
                { ReportName = key + ".rpt", Section = detail, Bounds = new(0, top, 7500, 900) });
            var parent = ReportDocument.Open(withChild);
            var target = parent.Layout.Sections[detail].Objects.Single(o => o.Name == key);
            saved = parent.SetSubreportLink(new(target.Id, key, "CReport_Models_Customer." + field, "Add"));
            doc = ReportDocument.Open(saved);
        }
        var rows = new[] { new { CustomerID = 1, CustomerName = "Alder", CustomerCity = "Northport" },
            new { CustomerID = 2, CustomerName = "Beech", CustomerCity = "Southport" } };
        if (reverse) Array.Reverse(rows);
        var input = JsonSerializer.SerializeToElement(new
        {
            rows, subreports = new { ByName = new[] { new { } }, ByCity = new[] { new { } } }
        });
        var print = await PrintedReport.RenderAsync(saved, input);
        Assert.Empty(print.Warnings);
        var page = PrintedReport.ReadPage(print.Pdf, 1);
        Assert.Equal(1, page.Count);
        var names = rows.SelectMany(row => new[] { row.CustomerName, row.CustomerCity }).ToArray();
        var lines = page.Text.Split('\n', StringSplitOptions.TrimEntries);
        Assert.Equal(names, lines.Where(names.Contains));
        Assert.DoesNotContain("Demo", page.Text);
    }

    [Fact]
    public async Task ImportsTheNamedDesignConvertsBothPageBandsAndPrintsItsOwnRows()
    {
        var blank = ReportDocument.Open(ReportDocument.CreateBlank());
        var source = Customers;
        var imported = new NativeEdit(blank.Layout.Revision!, Insert: Placement(source)).Apply(blank);
        var doc = ReportDocument.Open(imported);
        var child = Assert.Single(doc.Layout.Subreports);
        Assert.Equal(("/1", "Customer list.rpt"), (child.Id, child.Name));
        var placement = Assert.Single(doc.Layout.Sections[0].Objects);
        Assert.Equal(("Subreport1", child.Id, new ObjectBounds(120, 60, 9000, 600)), (placement.Name, placement.SubreportId, placement.Bounds));
        Assert.Equal(["Report header", "Report header", "Details", "Report footer", "Report footer"], child.Layout.Sections.Select(s => s.Name));
        var sourceLayout = ReportDocument.Open(source).Layout;
        Assert.Equal(sourceLayout.Sections.Select(s => (s.HeightTwips, s.Objects.Count)), child.Layout.Sections.Select(s => (s.HeightTwips, s.Objects.Count)));
        static IEnumerable<(string, string, string, ObjectBounds)> Objects(ReportLayout l) =>
            l.Sections.SelectMany(s => s.Objects).Select(o => (o.Kind, o.Name, o.Text, o.Bounds));
        Assert.Equal(Objects(sourceLayout), Objects(child.Layout));
        Assert.Equal(imported, doc.SaveDesign(new()));
        Assert.Equal(source, Customers);

        var input = JsonSerializer.Deserialize<JsonElement>("""
            {"rows":[{}],"subreports":{"Customer list.rpt":[
              {"CustomerID":3,"CustomerName":"Alder Cycles","CustomerCity":"Northport"},
              {"CustomerID":5,"CustomerName":"Beech Sports","CustomerCity":"Southport"}]}}
            """);
        var printed = await PrintedReport.RenderAsync(imported, input);
        var page = PrintedReport.ReadPage(printed.Pdf, 1);
        Assert.Equal(1, page.Count);
        foreach (string text in new[] { "Customers List", "Customer ID", "Customer Name", "Alder Cycles", "Beech Sports" })
            Assert.Contains(text, page.Text);
    }

    [Fact]
    public void TwoIndependentDefinitionsAreRegisteredAndDeletingOnePreservesTheOther()
    {
        var parent = ReportDocument.Open(ReportDocument.CreateBlank());
        byte[] first = parent.InsertControl(Placement(Customers));
        byte[] both = ReportDocument.Open(first).InsertControl(Placement(Customers, "Second") with { ReportName = "Second.rpt" });
        static int[] DirectoryOf(byte[] file) =>
            NativeSubreportDirectory.Read(TslvReader.ReadAll(NativeReportFixture.Payload(file))[0])!.Slots.ToArray();

        Assert.Equal([1], DirectoryOf(first));
        Assert.Equal([1, 2], DirectoryOf(both));
        var doc = ReportDocument.Open(both);
        var placed = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Subreport1");
        var after = doc.DeleteControl(placed.Id);
        Assert.Equal([2], DirectoryOf(after));
        Assert.Equal("Second.rpt", Assert.Single(ReportDocument.Open(after).Layout.Subreports).Name);
        Assert.Equal(NativeReportFixture.StreamBytes(both, "Subdocument 2"), NativeReportFixture.StreamBytes(after, "Subdocument 2"));
    }

    [Fact]
    public void EditingAnEarlierEmbeddedChildRepairsItsParentAndKeepsAnUnmodifiedSaveByteExact()
    {
        var blank = ReportDocument.CreateBlank();
        var parent = ReportDocument.Open(blank);
        var inserted = parent.InsertControl(Placement(Customers));
        // Earlier versions kept the original report header and wrote no font before the link table.
        var previous = NativeReportFixture.ReplaceContents(inserted, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            int start = records.FindIndex(r => r.Tag == 163);
            int font = records.FindIndex(start, r => r.Tag == 257), links = records.FindIndex(font, r => r.Tag == 260);
            var empty = NativeReportFixture.Payload(blank);
            int headerEnd = TslvReader.ReadAll(empty)[1].StreamOffset;
            return ContentsCodec.Encode([..empty.AsSpan(0, headerEnd), ..payload.AsSpan(records[1].StreamOffset, records[font].StreamOffset - records[1].StreamOffset),
                ..payload.AsSpan(records[links].StreamOffset)], envelope);
        });
        var doc = ReportDocument.Open(previous);
        Assert.Equal(previous, doc.SaveDesign(new()));
        var updated = doc.InsertControl(new("/1", 0, "Text", "NewLabel", new(0, 0, 1440, 300), "New child label"));
        var revised = TslvReader.ReadAll(NativeReportFixture.Payload(updated));
        Assert.Equal([1], NativeSubreportDirectory.Read(revised[0])!.Slots);
        int at = revised.FindIndex(r => r.Tag == 163);
        Assert.Equal(new[] { 163, 190, 253, 237, 257, 8, 258, 260, 261, 164 }, revised.Skip(at).Take(10).Select(r => r.Tag));
        Assert.Contains(ReportDocument.Open(updated).Layout.Subreports.Single().Layout.Sections[0].Objects, o => o.Text == "New child label");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void KeepsDifferentPageBreakAndNumberResetOnTheLastBandOfTheirOriginalArea(bool pageBreakInPageFooter)
    {
        var original = NativeReportFixture.ReplaceContents(Customers, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            foreach (var record in TslvReader.ReadAll(payload).Where(r => r.Tag == 255))
            {
                var format = record.ParseChildren().First();
                if (format.Data[0] is not (1 or 2) || format.ReadInt16BE(1) != 0) continue;
                bool area = format.ReadInt16BE(3) == 0;
                bool page = format.Data[0] == 1;
                // Set the two footer areas and clear the individual sections' checkboxes.
                Set(12, area && page == pageBreakInPageFooter);
                Set(18, area && page != pageBreakInPageFooter);
                void Set(int at, bool enabled) =>
                    payload[record.StreamOffset + 16 + at] ^= (byte)(format.Data[at] ^ (enabled ? 1 : 0));
            }
            return ContentsCodec.Encode(payload, envelope);
        });
        var child = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(Placement(original));
        var records = TslvReader.ReadAll(ContentsCodec.Decode(NativeReportFixture.StreamBytes(child, "Subdocument 1")));
        var footers = records.Where(r => r.Tag == 255).Select(r => r.ParseChildren().First())
            .Where(r => r.Data[0] is 1 or 2 && r.ReadInt16BE(1) == 0).ToArray();
        var areaFormat = Assert.Single(footers, r => r.ReadInt16BE(3) == 0);
        Assert.Equal((0, 0), (areaFormat.ReadInt16BE(11), areaFormat.ReadInt16BE(17)));
        Assert.Equal(new[] { (!pageBreakInPageFooter, pageBreakInPageFooter), (pageBreakInPageFooter, !pageBreakInPageFooter) },
            footers.Where(r => r.ReadInt16BE(3) != 0).Select(r => (r.ReadInt16BE(11) != 0, r.ReadInt16BE(17) != 0)));
    }

    [Fact]
    public void KeepsHiddenAreasWithPermanentlySuppressedPageBandsAndRejectsConflictingDrillDown()
    {
        var parent = ReportDocument.Open(ReportDocument.CreateBlank());
        byte[] Source(bool suppressPageHeader) => NativeReportFixture.ReplaceContents(Customers, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            foreach (var record in TslvReader.ReadAll(payload).Where(r => r.Tag == 255))
            {
                var f = record.ParseChildren().First();
                if (f.Data[0] is not (1 or 2) || f.ReadInt16BE(1) == 0) continue;
                bool area = f.ReadInt16BE(3) == 0;
                if (area || f.Data[0] == 1)
                {
                    int at = area ? 8 : 6;
                    bool show = area ? f.Data[0] == 1 : !suppressPageHeader;
                    payload[record.StreamOffset + 16 + at] ^= (byte)(f.Data[at] ^ (show ? 1 : 0));
                }
            }
            return ContentsCodec.Encode(payload, envelope);
        });
        var child = parent.InsertControl(Placement(Source(true)));
        var records = TslvReader.ReadAll(ContentsCodec.Decode(NativeReportFixture.StreamBytes(child, "Subdocument 1")));
        var header = records.Where(r => r.Tag == 255).Select(r => r.ParseChildren().First())
            .Where(f => f.Data[0] is 1 or 2 && f.ReadInt16BE(1) != 0).ToArray();
        Assert.Equal(0, Assert.Single(header, f => f.ReadInt16BE(3) == 0).ReadInt16BE(7));
        Assert.Equal(0, Assert.Single(header, f => f.Data[0] == 1 && f.ReadInt16BE(3) != 0).ReadInt16BE(5));
        Assert.Contains("Hide (Drill-Down OK)", Assert.Throws<ArgumentException>(() => parent.InsertControl(Placement(Source(false)))).Message);
    }

    [Fact]
    public void PreservesEveryCompanionStreamIncludingPicturesAndUnknownStorage()
    {
        var blank = ReportDocument.Open(ReportDocument.CreateBlank());
        var picture = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PictureMark.png"));
        var source = WithStorage(ReportDocument.Open(Customers).InsertControl(
            new("", 0, "Picture", "Mark", new ObjectBounds(100, 100, 0, 0)) { Image = picture }), root =>
        {
            var opaque = root.CreateStorage("Other metadata");
            opaque.CLSID = new Guid("79fb9248-5078-42de-bf50-5a9ad1221ee8");
            opaque.StateBits = 17;
            opaque.CreationTime = new DateTime(2010, 2, 4, 6, 8, 10, DateTimeKind.Utc);
            opaque.ModifiedTime = new DateTime(2020, 2, 4, 6, 8, 10, DateTimeKind.Utc);
            using var stream = opaque.CreateStream("Identity");
            stream.Write("child identity"u8);
        });
        var imported = blank.InsertControl(Placement(source));
        using var original = RootStorage.Open(new MemoryStream(source));
        using var parent = RootStorage.Open(new MemoryStream(imported));
        var child = parent.OpenStorage("Subdocument 1");
        Assert.Equal(Guid.Empty, child.CLSID);
        var metadata = original.OpenStorage("Other metadata");
        var copy = child.OpenStorage("Other metadata");
        Assert.Equal((metadata.CLSID, metadata.StateBits, metadata.CreationTime, metadata.ModifiedTime),
            (copy.CLSID, copy.StateBits, copy.CreationTime, copy.ModifiedTime));
        Assert.Equal(original.OpenStorage("Embedding 1").CLSID, child.OpenStorage("Embedding 1").CLSID);
        var expected = Streams(original);
        var actual = Streams(child);
        Assert.NotEqual(expected["Contents"], actual["Contents"]);
        expected.Remove("Contents"); actual.Remove("Contents");
        Assert.Equal(expected, actual);
        Assert.True(actual.ContainsKey("Other metadata/Identity"));
        Assert.True(actual.ContainsKey("Embedding 1/CONTENTS"));
    }

    [Fact]
    public void TheEmbeddedCopyDetachesAnyEarlierAutomaticReimportPath()
    {
        var original = NativeReportFixture.ReplaceContents(Customers, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            int index = records.FindIndex(r => r.Tag == 322);
            var record = records[index];
            record.ReadMutf8String(0, out int size);
            // Re-import When Opening on (0), with the source file and its timestamp.
            byte[] data = [..NativeControlWriter.String("Previous source.rpt"), ..record.Data.AsSpan(size, 8),
                0, ..NativeControlWriter.Int32(2456220), ..NativeControlWriter.Int32(34093)];
            return ContentsCodec.Encode([..payload.AsSpan(0, record.StreamOffset), ..NativeControlWriter.Frame(322, data),
                ..payload.AsSpan(records[index + 1].StreamOffset)], envelope);
        });
        var embedded = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(Placement(original));
        var contents = NativeReportFixture.StreamBytes(embedded, "Subdocument 1");
        var source = TslvReader.ReadAll(NativeReportFixture.Payload(original)).Single(r => r.Tag == 322);
        var copy = TslvReader.ReadAll(ContentsCodec.Decode(contents)).Single(r => r.Tag == 322);
        Assert.Equal("Previous source.rpt", source.ReadMutf8String(0, out int size));
        Assert.Equal("", copy.ReadMutf8String(0, out int emptySize));
        Assert.Equal(source.Data.AsSpan(size, 8).ToArray(), copy.Data.AsSpan(emptySize, 8).ToArray());
        // Crystal reads 1 as Re-import When Opening off. No source timestamp follows.
        Assert.Equal(new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0 }, copy.Data[(emptySize + 8)..]);
    }

    [Fact]
    public void InsertsAPlacementThatCanGrowAsCrystalDoes()
    {
        var inserted = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(Placement(Customers));
        var records = TslvReader.ReadAll(NativeReportFixture.Payload(inserted));
        var format = records.SkipWhile(r => r.Tag != 163).TakeWhile(r => r.Tag != 164).Single(r => r.Tag == 253);
        // Full 66-byte 252 block that SAP writes for the subreport it inserts
        // (evidence/R-003/sap/subreport.rpt): byte 2 is Horizontal_Alignment = 1 (Left),
        // bytes 8..9 hold Can Grow = 1, and bytes 45..65 hold the Display Method trailer
        // (version 1, mode 1, "Fit to box").
        byte[] crystal = [0, 1, 1, 6, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0,
            0, 0, 0, 1, 0, 6, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 1, 0, 0, 0, 1, 0, 0, 0, 11, (byte)'F', (byte)'i', (byte)'t', (byte)' ', (byte)'t', (byte)'o', (byte)' ', (byte)'b', (byte)'o', (byte)'x', 0];
        Assert.Equal(crystal, format.ParseChildren().Single(r => r.Tag == 252).Data);
        // After its 252 block, SAP's 253 record holds 14 empty condition-hook slots of 8 bytes each
        // (evidence/R-003/sap/subreport.rpt, decoded in review-139-5264b2a/verify-L2/sap-r003-253-dump.txt).
        byte[] hooks = [..Enumerable.Range(0, 14).SelectMany(_ => new byte[] { 0, 0, 0, 1, 0, 0, 255, 255 })];
        Assert.Equal(hooks, format.Data[(8 + crystal.Length)..]);
        var placement = Assert.Single(ReportDocument.Open(inserted).Layout.Sections[0].Objects);
        Assert.True(placement.SubreportFormat!.CanGrow);
    }

    [Fact]
    public void LeavesUnresolvedReferencesAndUnknownSiblingStorageAlone()
    {
        var parent = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(Placement(Customers));
        parent = WithStorage(parent, root =>
        {
            root.Delete("Subdocument 1"); // Existing placement still owns slot 1.
            using var orphan = root.CreateStream("Subdocument 2");
            orphan.Write("preserve this entry"u8);
        });
        var revised = ReportDocument.Open(parent).InsertControl(Placement(Customers, "Subreport2"));
        using var compound = RootStorage.Open(new MemoryStream(revised));
        Assert.False(compound.ContainsEntry("Subdocument 1"));
        Assert.Equal("preserve this entry"u8.ToArray(), NativeReportFixture.StreamBytes(revised, "", "Subdocument 2"));
        Assert.Equal("/3", Assert.Single(ReportDocument.Open(revised).Layout.Subreports).Id);
    }

    [Fact]
    public void RejectsNestingOrADifferentPageAreaConditionWithoutChangingTheParent()
    {
        var source = Customers;
        var parent = ReportDocument.Open(ReportDocument.CreateBlank());
        var embedded = parent.InsertControl(Placement(source));
        Assert.Contains("cannot contain", Assert.Throws<ArgumentException>(() => parent.InsertControl(Placement(embedded))).Message);
        var doc = ReportDocument.Open(embedded);
        Assert.Throws<ArgumentException>(() => doc.InsertControl(Placement(source) with { Scope = "/1" }));
        Assert.Throws<ArgumentException>(() => parent.InsertControl(Placement(source) with { ReportName = @"C:\private\report.rpt" }));
        Assert.Throws<InvalidDataException>(() => parent.InsertControl(Placement([1, 2, 3])));
        var hiddenPage = NativeReportFixture.ReplaceContents(source, "", envelope =>
        {
            byte[] payload = ContentsCodec.Decode(envelope);
            var r = TslvReader.ReadAll(payload);
            int start = r.FindIndex(x => x.Tag == 132);
            var format = r.Skip(start).First(x => x.Tag == 255);
            payload[format.StreamOffset + 8 + 8 + 6] ^= 1; // Visibility of the whole page area.
            return ContentsCodec.Encode(payload, envelope);
        });
        Assert.Contains("page-area formatting", Assert.Throws<ArgumentException>(() => parent.InsertControl(Placement(hiddenPage))).Message);
        Assert.Equal(ReportDocument.CreateBlank(), parent.SaveDesign(new()));
        Assert.Equal(embedded, doc.SaveDesign(new()));
    }

    private static byte[] WithStorage(byte[] source, Action<RootStorage> change)
    {
        using var file = new MemoryStream();
        file.Write(source);
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen)) change(root);
        return file.ToArray();
    }

    private static SortedDictionary<string, string> Streams(Storage root)
    {
        var digests = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void Visit(Storage parent, string prefix)
        {
            foreach (var entry in parent.EnumerateEntries())
            {
                if (parent.TryOpenStorage(entry.Name, out var child)) Visit(child, prefix + entry.Name + "/");
                else
                {
                    using var stream = parent.OpenStream(entry.Name);
                    digests.Add(prefix + entry.Name, Convert.ToHexString(SHA256.HashData(stream)));
                }
            }
        }
        Visit(root, "");
        return digests;
    }
}
