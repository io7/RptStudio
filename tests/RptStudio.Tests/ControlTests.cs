using System.Buffers.Binary;
using System.Text;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ControlTests
{
    [Fact]
    public void ParentAndChildWithIdenticalNamesSaveIndependentlyAndKeepTheOtherStreams()
    {
        var original = Fixture();
        var d = ReportDocument.Open(original);
        var child = Assert.Single(d.Layout.Subreports);
        var place = All(d.Layout).Single(o => o.Kind == "Subreport");
        Assert.Equal(child.Id, place.SubreportId);
        var a = All(d.Layout).Single(o => o.Name == "Text1");
        var b = All(child.Layout).Single(o => o.Name == "Text1");
        var heading = All(d.Layout).Single(o => o.Kind == "Field heading" && o.Name == "HoursHeading");
        Assert.Equal("HoursField", heading.Binding);
        var changes = new DesignChanges();
        changes.Labels.Add(a.Id, "Parent");
        changes.Labels.Add(b.Id, "Child");
        changes.Labels.Add(heading.Id, "Hours worked");
        foreach (var o in All(d.Layout).Where(o => o.GridId == null && o.Kind is ("Line" or "Box" or "Subreport" or "Field")))
            changes.Bounds.Add(o.Id, o.Bounds with { Left = o.Bounds.Left + 2, Width = o.Bounds.Width + 3 });
        byte[] saved = d.SaveDesign(changes);
        var after = ReportDocument.Open(saved);
        var items = All(after.Layout).Concat(All(Assert.Single(after.Layout.Subreports).Layout)).ToDictionary(o => o.Id);
        foreach (var (key, value) in changes.Bounds) Assert.Equal(value, items[key].Bounds);
        foreach (var (key, value) in changes.Labels) Assert.Equal(value, items[key].Text);
        Assert.Equal(original, d.SaveDesign(new()));
        Assert.Equal(saved, after.SaveDesign(changes));
        using var root = RootStorage.Open(new MemoryStream(saved));
        using var opaque = root.OpenStorage("Subdocument 7").OpenStream("Opaque");
        Assert.Equal(123, opaque.ReadByte());
    }

    [Fact]
    public void CrossTabExposesItsCellsAndEvaluatesMonthlyRowsWithIndependentTotals()
    {
        var d = ReportDocument.Open(Fixture());
        var grid = All(d.Layout).Single(o => o.CrossTab != null);
        var cells = All(d.Layout).Where(o => o.GridId == grid.Id).ToArray();
        Assert.Equal(2, cells.Length);
        var caption = cells.Single(o => o.Editable);
        var def = grid.CrossTab!;
        Assert.Equal("Work.Team", Assert.Single(def.Rows).Field);
        Assert.Equal(new CrossTabAxis("Work.Date","Monthly"), Assert.Single(def.Columns));
        Assert.Equal(new CrossTabMeasure("Work.Hours","Sum"), Assert.Single(def.Measures));
        const string data = """[{"Team":"B","Date":"2026-02-17","Hours":6},{"Team":"A","Date":"2026-01-04","Hours":3},{"Team":"A","Date":"2026-02-10","Hours":2},{"Team":"B","Date":"2026-01-20","Hours":1},{"Team":"A","Date":"2026-01-24","Hours":5}]""";
        var preview = d.PreviewCrossTab(grid.Id, data);
        Assert.Equal(new[]{"Work.Team","2026-01","2026-02","Total"}, preview.Headers);
        Assert.Equal(new[]{"A","8","2","10"}, preview.Rows[0]);
        Assert.Equal(new[]{"B","1","6","7"}, preview.Rows[1]);
        Assert.Equal(new[]{"Total","9","8","17"}, preview.Rows[2]);
        var changes = new DesignChanges();
        changes.Labels.Add(caption.Id, "Subtotal");
        changes.Grids.Add(grid.Id, new(false,false,false));
        var after = ReportDocument.Open(d.SaveDesign(changes));
        var result = All(after.Layout).ToDictionary(o => o.Id);
        Assert.Equal("Subtotal", result[caption.Id].Text);
        Assert.Equal(changes.Grids[grid.Id], result[grid.Id].CrossTab!.Options);
        Assert.Equal(2,after.PreviewCrossTab(grid.Id,data).Rows.Count);
        Assert.Equal(3,after.PreviewCrossTab(grid.Id,data).Headers.Count);
        Assert.Throws<ArgumentException>(() => d.PreviewCrossTab(grid.Id, """[{"Team":"A"}]"""));
    }

    [Fact]
    public void DatabaseFieldsCanMoveAndRebindInTheSameSave()
    {
        var report = ReportDocument.Open(Fixture());
        var field = All(report.Layout).Single(o => o.Name == "CustomerCity1");
        var country = All(report.Layout).Single(o => o.Name == "CustomerCountry1");
        var id = All(report.Layout).Single(o => o.Name == "CustomerID1");
        var changes = new DesignChanges();
        changes.Bounds[field.Id] = field.Bounds with { Left = field.Bounds.Left + 15 };
        changes.Bindings[field.Id] = country.Binding!;
        var saved = ReportDocument.Open(report.SaveDesign(changes));
        var moved = All(saved.Layout).Single(o => o.Id == field.Id);
        Assert.Equal(country.Binding, moved.Binding);
        Assert.Equal(changes.Bounds[field.Id], moved.Bounds);
        Assert.Equal(field.Binding, All(saved.Layout.Subreports.Single().Layout).Single(o => o.Name == field.Name).Binding);

        changes.Bindings[field.Id] = id.Binding!;
        Assert.Throws<ArgumentException>(() => report.SaveDesign(changes));
        changes.Bindings.Clear();
        changes.Bounds[field.Id] = field.Bounds with { Left = -1 };
        Assert.Throws<ArgumentException>(() => report.SaveDesign(changes));
        Assert.Throws<ArgumentException>(() => report.SaveDesign(new() { Labels = { ["/missing:0"] = "Edit" } }));
    }

    [Fact]
    public void ShapesSpanningSectionsKeepBothVerticalEndpointsOnHorizontalEdits()
    {
        var report = ReportDocument.Open(Fixture());
        var frame = All(report.Layout).Single(o => o.Name == "Frame");
        Assert.True(frame.VerticalBoundsReadOnly);
        Assert.NotNull(frame.Stroke!.EndSection);
        var move = frame.Bounds with { Width = frame.Bounds.Width + 20, Left = frame.Bounds.Left + 5 };
        var edits = new DesignChanges { Bounds = { [frame.Id] = move } };
        var after = ReportDocument.Open(report.SaveDesign(edits));
        var saved = All(after.Layout).Single(o => o.Id == frame.Id);
        Assert.Equal(move, saved.Bounds);
        Assert.Equal(frame.Stroke, saved.Stroke);
        edits.Bounds[frame.Id] = move with { Top = 0 };
        Assert.Throws<ArgumentException>(() => report.SaveDesign(edits));
        edits.Bounds[frame.Id] = move with { Height = 0 };
        Assert.Throws<ArgumentException>(() => report.SaveDesign(edits));
    }

    [Fact]
    public void AmbiguousNativeMatchesAreVisibleButCannotReceiveEdits()
    {
        var report = ReportDocument.Open(Fixture(duplicateRule: true));
        var lines = All(report.Layout).Where(o => o.Name == "Rule").ToArray();
        Assert.Equal(2, lines.Length);
        Assert.All(lines, line =>
        {
            Assert.Empty(line.Id);
            Assert.False(line.CanSetBounds);
        });
        Assert.True(All(report.Layout).Single(o => o.Name == "Frame").CanSetBounds);
    }

    [Fact]
    public void ControlIdsUseTheNativeRecordOrderWithinTheirDocument()
    {
        var file = Fixture();
        using var root = RootStorage.Open(new MemoryStream(file));
        using var contents = root.OpenStream("Contents");
        var encoded = new byte[(int)contents.Length];
        contents.ReadExactly(encoded);
        var records = TslvReader.ReadAll(ContentsCodec.Decode(encoded));
        int index = records.FindIndex(r => r.Tag == 185);
        Assert.True(index >= 0);
        var grid = All(ReportDocument.Open(file).Layout).Single(o => o.Kind == "Cross-tab");
        Assert.Equal(":" + index, grid.Id);
    }

    [Fact]
    public void NumericGroupsSortByValueAndStaySeparateFromText()
    {
        var report = ReportDocument.Open(Fixture());
        var grid = All(report.Layout).Single(o => o.CrossTab != null);
        const string rows = """[{"Team":10,"Date":"2026-01","Hours":4},{"Team":"2","Date":"2026-01","Hours":9},{"Team":2,"Date":"2026-01","Hours":3}]""";
        var result = report.PreviewCrossTab(grid.Id, rows);
        Assert.Equal(new[] { "2", "10", "2", "Total" }, result.Rows.Select(row => row[0]));
        Assert.Equal(new[] { "3", "4", "9", "16" }, result.Rows.Select(row => row[1]));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void TheTwoGrandTotalsCanBeToggledSeparately(bool rowTotal, bool columnTotal)
    {
        var report = ReportDocument.Open(Fixture());
        var grid = All(report.Layout).Single(o => o.CrossTab != null);
        var options = new CrossTabOptions(true, rowTotal, columnTotal);
        var copy = ReportDocument.Open(report.SaveDesign(new() { Grids = { [grid.Id] = options } }));
        Assert.Equal(options, All(copy.Layout).Single(o => o.Id == grid.Id).CrossTab!.Options);
        var table = copy.PreviewCrossTab(grid.Id, """[{"Team":"A","Date":"2026-01-08","Hours":2}]""");
        Assert.Equal(rowTotal, table.Headers.Contains("Total"));
        Assert.Equal(columnTotal, table.Rows.Any(r => r[0] == "Total"));
    }

    [Fact]
    public void AnUnrecognizedEmbeddedDesignSurvivesAnEditToTheParent()
    {
        var data = Fixture();
        using (var root = RootStorage.Open(new MemoryStream(data, writable: true)))
        using (var stream = root.OpenStorage("Subdocument 7").OpenStream("Contents"))
            stream.WriteByte(37);
        var report = ReportDocument.Open(data);
        Assert.Empty(report.Layout.Subreports);
        var place = All(report.Layout).Single(o => o.Kind == "Subreport");
        Assert.Null(place.SubreportId);
        Assert.Contains("unavailable", place.Detail);
        var saved = report.SaveCopy(new Dictionary<string, string> { ["Text1"] = "New parent label" });
        static byte[] ChildBytes(byte[] file)
        {
            using var root = RootStorage.Open(new MemoryStream(file));
            using var embedded = root.OpenStorage("Subdocument 7").OpenStream("Contents");
            using var copy = new MemoryStream();
            embedded.CopyTo(copy);
            return copy.ToArray();
        }
        Assert.Equal(ChildBytes(data), ChildBytes(saved));
    }

    private static IEnumerable<LayoutObject> All(ReportLayout layout) => layout.Sections.SelectMany(s => s.Objects);

    // Build the additional design records from scratch around the project's MIT sample.
    // The child deliberately reuses the sample's object names to exercise scoped edits.
    internal static byte[] Fixture(bool duplicateRule = false, bool includeGraphics = false)
    {
        var sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt"));
        using var file = new MemoryStream();
        file.Write(sample); file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        {
            using var contents = root.OpenStream("Contents");
            var envelope = new byte[(int)contents.Length]; contents.ReadExactly(envelope);
            var original = ContentsCodec.Decode(envelope);
            var payload = WithCurrencyFormat(original, "kr ", position: 0, negative: 1);
            var records = TslvReader.ReadAll(payload);
            var section = records.First(r => r.Tag == 141);
            int countAt = section.StreamOffset + 8 + 8 + 6;
            byte mask = 141 ^ 140;
            var count = section.ParseChildren().First(r => r.Tag == 140).ReadInt16BE(6);
            var graphics = includeGraphics ? GraphicRecords(root) : [];
            var length = U16(count + (duplicateRule ? 6 : 5) + graphics.Length);
            payload[countAt] = (byte)(length[0] ^ mask); payload[countAt+1] = (byte)(length[1] ^ mask);
            int at = records.First(r => r.Tag == 142).StreamOffset;
            byte[] place(int x,int y) => Frame(190, [..U16(x), ..U16(y)]);
            byte[] header(string name,int width,int height) => Frame(158, [..I32(width), ..I32(height), ..new byte[8], ..Str(name)]);
            byte[] text(string name) => Frame(165, [..header(name,700,200), ..new byte[16]]);
            byte[] run(string value) => [..Frame(192,new byte[23]), ..Frame(194,[..Str(value),..new byte[4]]), ..Frame(195),..Frame(193)];
            byte[] shape(int kind,string name,int height,int targetSection = 0) => [..Frame(kind,[..Frame(169,[..header(name,700,height),..U16(targetSection),..U16(740),..U16(height+40),..U16(0)]),..U16(0)]),
                ..place(40,40),..Frame(kind+1)];
            byte[] controls = [
                ..Frame(163,[..header("Subreport1",900,220),..I32(7),..U16(1),..U16(0),..new byte[12]]),..place(30,20),..Frame(164),
                ..shape(170,"Rule",0), ..(duplicateRule ? shape(170,"Rule",0) : []), ..shape(172,"Frame",200,1),
                ..text("HoursHeading"),..place(40,260),..run("Hours"),..Frame(358,Str("HoursField")),..Frame(166),
                ..Frame(185,[..Frame(184,[..header("Pivot",1700,600),..U16(1),..new byte[22]]),..new byte[12]]),..place(100,500),
                ..Frame(206),..Frame(229,[..Str("Work.Date"),0,0,1,4]),..Frame(230),..Frame(207),
                ..Frame(210),..Frame(229,[..Str("Work.Team"),0,0,1,0]),..Frame(230),..Frame(211),
                ..Frame(167,text("")),..place(100,700),..run("Total"),..Frame(168),
                ..Frame(161,Frame(159,[..header("",500,200),..Str("Sum of Work.Hours"),..new byte[15]])),..place(800,700),..Frame(162),..Frame(186)];
            byte[] modified = [..payload.AsSpan(0,at),..controls,..graphics.SelectMany(item => item),..payload.AsSpan(at)];
            var encoded = ContentsCodec.Encode(modified,envelope);
            contents.SetLength(encoded.Length); contents.Position=0; contents.Write(encoded);
            var child=root.CreateStorage("Subdocument 7");
            child.CreationTime = child.ModifiedTime = DateTime.FromFileTimeUtc(0);
            using (var childContents=child.CreateStream("Contents"))
                childContents.Write(ContentsCodec.Encode(WithCurrencyFormat(original, "$", position: 1, negative: 3), envelope));
            using var opaque=child.CreateStream("Opaque"); opaque.WriteByte(123);
        }
        return file.ToArray();
    }

    private static byte[] Frame(int tag, byte[]? data = null)
    {
        data ??= [];
        return [(byte)((data.Length == 0 ? 0x38 : 0xf8) | (tag >> 8)), (byte)tag, 7, 0,
            ..(data.Length == 0 ? Array.Empty<byte>() : I32(data.Length)), ..data.Select(b => (byte)(b ^ (byte)tag))];
    }
    private static byte[] I32(int n) { byte[] b = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(b,n); return b; }
    private static byte[] U16(int n) { byte[] b = new byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b,checked((ushort)n)); return b; }
    private static byte[] Str(string value) { var bytes=Encoding.UTF8.GetBytes(value); return [..I32(bytes.Length+1),..bytes,0]; }
}
