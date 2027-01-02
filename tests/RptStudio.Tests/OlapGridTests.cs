using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Core.NativeControlWriter;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class OlapGridTests
{
    // Fictional cube dimensions and data. No original SAP binary data is used in the fixture.
    public static byte[] CreateSample()
    {
        byte[] file = ReportDocument.CreateBlank();
        foreach (var (name, top) in new[] { ("Heading", 20), ("Cube", 480), ("Footnote", 1560) })
            file = ReportDocument.Open(file).InsertControl(new("", 0, "Text", name, new(240, top, 2880, 240), name));
        return ReplaceContents(file, "", encoded =>
        {
            byte[] payload = ContentsCodec.Decode(encoded);
            var records = TslvReader.ReadAll(payload);
            var cube = ControlRecord.Read(payload, records, "").Single(c => c.Name == "Cube");
            byte[] name = Frame(158, [..Int32(2880), ..Int32(740), ..new byte[8], ..String("SalesCube")]);
            byte[] levels = [
                ..Axis(208, "Sales region", 2), ..Axis(212, "Fiscal year", 0), ..Axis(212, "Quarter", 1),
                ..Frame(217, Frame(214, new byte[20])), ..Frame(218, []),
                ..Frame(228, [..String("Scenario"), 6, 0, 1, 0, 0, ..String("[Scenario].[Budget]"), ..new byte[14]]),
                ..Frame(326, name), ..Frame(333, [..String("Scenario"), 0, 1, 0, 2]),
                ..Write(new("", 0, "Text", "InternalCaption", new(240, 100, 900, 160), "Budget only")),
                ..Frame(327, [])];
            byte[] grid = [..Frame(353, Frame(184, name)), ..Frame(190, [..UInt16(240), ..UInt16(480)]),
                ..levels, ..Frame(354, [])];
            int start = records[cube.Start].StreamOffset, end = records[cube.End + 1].StreamOffset;
            return ContentsCodec.Encode([..payload.AsSpan(0, start), ..grid, ..payload.AsSpan(end)], encoded);
        });

        static byte[] Axis(int tag, string name, int slot) =>
            [..Frame(tag, Frame(tag == 208 ? 204 : 205, Frame(203, [..new byte[27], ..String(name)]))),
                ..Frame(221, [..String(name), 7, ..UInt16(slot)]), ..Frame(222, []), ..Frame(tag + 1, [])];
    }

    [Fact]
    public void LayoutKeepsTheNativeCubeAndItsDimensionsAtTheOriginalPosition()
    {
        byte[] source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "OlapGrid.rpt"));
        Assert.Equal(Payload(CreateSample()), Payload(source));
        var doc = ReportDocument.Open(source);
        var objects = doc.Layout.Sections[0].Objects;
        Assert.Equal(["Heading", "SalesCube", "Footnote"], objects.Select(o => o.Name));
        var cube = objects[1];
        Assert.Equal("OLAP grid", cube.Kind);
        Assert.Equal(new(240, 480, 2880, 740), cube.Bounds);
        Assert.Equal(["Sales region"], cube.OlapGrid!.Rows);
        Assert.Equal(["Fiscal year", "Quarter"], cube.OlapGrid.Columns);
        Assert.Equal([new OlapGridFilter("Scenario","[Scenario].[Budget]")], cube.OlapGrid.Filters);
        Assert.Equal("Scenario = [Scenario].[Budget]", InspectGrid(doc, "CubeFilters"));
        Assert.Equal(1, cube.OlapGrid.DataCells);
        Assert.False(cube.Editable || cube.CanSetBounds || cube.CanDelete);
        Assert.Throws<ArgumentException>(() => doc.DeleteControl(cube.Id));
        Assert.Throws<ArgumentException>(() => doc.SaveCopy(new Dictionary<string, string> { ["InternalCaption"] = "Changed" }));
        Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() { Bounds = { [cube.Id] = new(0, 0, 1, 1) } }));
        Assert.Equal(source, doc.SaveDesign(new()));
        byte[] saved = doc.SaveCopy(new Dictionary<string, string> { ["Heading"] = "Sales", ["Footnote"] = "End of review" });
        Assert.Equal(GridBytes(source), GridBytes(saved));
        Assert.Equal("End of review", ReportDocument.Open(saved).Layout.Sections[0].Objects[2].Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IncompleteDimensionsKeepInteriorObjectsOutOfTheLayout(bool removeEnd)
    {
        var source = ReplaceContents(CreateSample(), "", encoded =>
        {
            var payload = ContentsCodec.Decode(encoded);
            var records = TslvReader.ReadAll(payload);
            var record = records.First(r => r.Tag == (removeEnd ? 354 : 221));
            if (removeEnd) payload[record.StreamOffset + 1] = 0x7e;
            else payload[record.StreamOffset + 8 + record.Data.Length - 3] ^= 1;
            return ContentsCodec.Encode(payload, encoded);
        });
        var doc = ReportDocument.Open(source);
        var objects = doc.Layout.Sections[0].Objects;
        var cube = objects.Single(o => o.Kind == "OLAP grid");
        Assert.Null(cube.OlapGrid);
        Assert.Equal(cube.Detail, InspectGrid(doc, "CubeLayout"));
        if (removeEnd)
        {
            Assert.Contains("no end marker", cube.Detail);
            Assert.Contains("omits all following objects in this section", cube.Detail);
            Assert.False(cube.CanRename || cube.CanSetBounds || cube.CanDelete || cube.Editable);
            Assert.Contains("no PDF", PrintOlapGrids.Refusal(doc.Layout));
        }
        else Assert.DoesNotContain("end marker", cube.Detail);
        Assert.DoesNotContain(objects, o => o.Name == "InternalCaption");
        Assert.Equal(!removeEnd, objects.Any(o => o.Name == "Footnote"));
        Assert.Equal(5, doc.Layout.Sections.Count);
        Assert.Equal(source, doc.SaveDesign(new()));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AnUnrecognizedOrRepeatedMemberKeepsTheDimensionWithoutAssigningAValue(bool readable, bool? secondReadable)
    {
        var file = ReplaceContents(CreateSample(), "", encoded =>
        {
            var bytes = ContentsCodec.Decode(encoded);
            var records = TslvReader.ReadAll(bytes);
            int index = records.FindIndex(r => r.Tag == 228);
            var r = records[index];
            int next = records[index + 1].StreamOffset;
            byte[] condition = bytes[r.StreamOffset..next];
            byte[] unreadable = condition.ToArray();
            r.ReadMutf8String(0, out int size);
            unreadable[8 + size] ^= 1;
            byte[] first = readable ? condition : unreadable;
            byte[] second = secondReadable switch { true => condition, false => unreadable, null => [] };
            return ContentsCodec.Encode([..bytes.AsSpan(0, r.StreamOffset), ..first, ..second, ..bytes.AsSpan(next)], encoded);
        });
        var doc = ReportDocument.Open(file);
        var cube = doc.Layout.Sections[0].Objects.Single(o => o.Kind == "OLAP grid");
        Assert.Equal(new OlapGridFilter("Scenario", null), Assert.Single(cube.OlapGrid!.Filters));
        var filters = InspectGrid(doc, "CubeFilters");
        Assert.Equal("Scenario (member unavailable or ambiguous)", filters);
        Assert.Contains("Filters · " + filters, cube.Detail);
        Assert.Contains("no PDF", PrintOlapGrids.Refusal(doc.Layout));
        Assert.Equal(file, doc.SaveDesign(new()));
    }

    private static string InspectGrid(ReportDocument doc, string key)
    {
        var sheet = doc.InspectFormat(new("", Section: 0, Placement: 1));
        var property = sheet.Properties.Single(p => p.Key == key);
        Assert.Equal("readonly", property.Input);
        Assert.NotNull(property.Value);
        return property.Value;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnrenderedMainOrChildGridExplainsWhyThereIsNoCompletePdf(bool child)
    {
        byte[] cube = CreateSample();
        byte[] file = child ? ReplaceContents(ControlTests.Fixture(), "Subdocument 7", _ => StreamBytes(cube)) : cube;
        var report = ReportDocument.Open(file);
        var layout = child ? Assert.Single(report.Layout.Subreports).Layout : report.Layout;
        Assert.Single(layout.Sections.SelectMany(s => s.Objects), o => o.OlapGrid != null);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(file, default));
        string where = child ? $" in subreport \"{report.Layout.Subreports[0].Name}\"" : "";
        Assert.Equal($"The OLAP grid \"SalesCube\"{where} was not printed: RptStudio cannot read the cube values for " +
            "its rows Sales region and columns Fiscal year → Quarter. RptStudio made no PDF rather than print a grid without its values.",
            error.Message);
    }

    [Fact]
    public async Task AGridWithAnIncompleteLayoutNamesTheMissingRowsColumnsAndFilters()
    {
        var file = ReplaceContents(CreateSample(), "", encoded =>
        {
            var payload = ContentsCodec.Decode(encoded);
            var record = TslvReader.ReadAll(payload).First(r => r.Tag == 221);
            payload[record.StreamOffset + 8 + record.Data.Length - 3] ^= 1;
            return ContentsCodec.Encode(payload, encoded);
        });
        Assert.Null(ReportDocument.Open(file).Layout.Sections[0].Objects.Single(o => o.Kind == "OLAP grid").OlapGrid);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(file, default));
        Assert.Equal("The OLAP grid \"SalesCube\" was not printed: its stored rows, columns and filters are incomplete. " +
            "RptStudio made no PDF rather than print a grid without its values.", error.Message);
    }

    [Fact]
    public void AGridInAnUnnamedSubreportSaysSo()
    {
        var report = ReportDocument.Open(ReplaceContents(ControlTests.Fixture(), "Subdocument 7", _ => StreamBytes(CreateSample())));
        var child = Assert.Single(report.Layout.Subreports);
        var layout = report.Layout with { Subreports = [child with { Name = "" }] };
        Assert.Equal("The OLAP grid \"SalesCube\" in an unnamed subreport was not printed: RptStudio cannot read the cube values for " +
            "its rows Sales region and columns Fiscal year → Quarter. RptStudio made no PDF rather than print a grid without its values.",
            PrintOlapGrids.Refusal(layout));
    }

    [Fact]
    public void SqlServerPreviewNamesTheGridAndWhatIsMissing()
    {
        var table = new SqlServerObject(77, "Sales West", "Entries", true, [new("Code", "Text", "nvarchar")], 1);
        var selection = new SqlServerSelection(new SqlServerDatabase("example.invalid,1433", "Sample Books"), table, "Code");
        var error = Assert.Throws<InvalidDataException>(() => SqlServerReportSource.VerifyReport(CreateSample(), selection));
        Assert.Equal("The OLAP grid \"SalesCube\" was not printed: RptStudio cannot read the cube values for " +
            "its rows Sales region and columns Fiscal year → Quarter. RptStudio made no PDF rather than print a grid without its values.",
            error.Message);
    }

    private static byte[] GridBytes(byte[] file)
    {
        var payload = Payload(file);
        var records = TslvReader.ReadAll(payload);
        var grid = Assert.Single(NativeOlapGrid.Read(payload, records));
        return payload[records[grid.Start].StreamOffset..records[grid.End].StreamOffset];
    }
}
