using System.Buffers.Binary;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.VisualStudio;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;
using static RptStudio.Tests.TopNPrintTests;

namespace RptStudio.Tests;

public sealed class RecordSortAuthoringTests
{
    private static byte[] Change(byte[] original, string action, string field, string? id = null, string scope = "")
    {
        var doc = ReportDocument.Open(original);
        string json = JsonSerializer.Serialize(new { revision = doc.Layout.Revision, setRecordSort = new { scope, action, field, id } });
        return JsonSerializer.Deserialize<NativeEdit>(json, NativeEdit.JsonOptions(true))!.Apply(doc);
    }

    [Fact]
    public async Task TheSecondKeyBreaksTiesInsideTheGroupAndRemovingItRestoresTheInputOrder()
    {
        byte[] report = Report(true);
        var rows = Rows([("Blue", 3, 10m), ("Red", 4, 2m), ("Blue", 2, 5m), ("Blue", 1, 10m)]);
        async Task<string> Print(byte[] bytes) => string.Join(" ", await Lines(bytes, rows));
        Assert.Equal("Blue 3.00 2.00 1.00 25.00 Red 4.00 2.00", await Print(report));
        byte[] first = Change(report, "Add", "ledger.amount");
        byte[] second = Change(first, "Add", "ledger.id");
        Assert.Equal("Blue 2.00 3.00 1.00 25.00 Red 4.00 2.00", await Print(first));
        Assert.Equal("Blue 2.00 1.00 3.00 25.00 Red 4.00 2.00", await Print(second));
        var reversed = ReportDocument.Open(second).SaveDesign(new() { RecordSortOrders = { [":s1"] = "Descending" } });
        Assert.Equal("Blue 2.00 3.00 1.00 25.00 Red 4.00 2.00", await Print(reversed));
        var removed = Change(reversed, "Remove", "ledger.id", ":s1");
        Assert.Equal(Payload(first), Payload(removed));
        Assert.Equal(Payload(report), Payload(Change(removed, "Remove", "ledger.amount", ":s0")));
    }

    [Fact]
    public async Task MovingAKeyMovesItsDirectionAndSlotAndLeavesGroupOrderAlone()
    {
        byte[] report = Change(Change(Report(true), "Add", "ledger.amount"), "Add", "ledger.id");
        var doc = ReportDocument.Open(report);
        Assert.Empty(doc.Layout.RecordSortFields!);
        var edits = new TemplateChanges { Revision = doc.Layout.Revision!, WriteVersion = NativeEdit.Version };
        edits.RecordSortOrders[":s1"] = "Descending";
        var write = new TemplateWrite
        {
            Revision = edits.Revision!, Changes = edits,
            SetRecordSort = new() { Scope = "", Action = "Up", Field = "ledger.id", Id = ":s1" }
        };
        var request = JsonSerializer.Deserialize<NativeEdit>(EngineJson.Serialize(write), NativeEdit.JsonOptions(true))!;
        var result = request.Apply(doc);
        var reopened = ReportDocument.Open(result);
        Assert.Throws<InvalidDataException>(() => request.Apply(reopened));
        Assert.Equal(["ledger.region", "ledger.id", "ledger.amount"], reopened.Layout.RecordSorts!.Keys.Select(k => k.Field));
        Assert.Equal("Descending", reopened.Layout.RecordSorts.Keys[1].Direction);
        var rows = Rows([("Blue", 1, 5m), ("Red", 4, 2m), ("Blue", 2, 10m)]);
        Assert.Equal("Blue 2.00 1.00 15.00 Red 4.00 2.00", string.Join(" ", await Lines(result, rows)));
        var back = Change(result, "Down", "ledger.id", ":s0");
        Assert.Equal(Payload(doc.SaveDesign(new() { RecordSortOrders = { [":s1"] = "Descending" } })), Payload(back));
    }

    [Fact]
    public async Task VsCodeMovesASortKeyThatVisualStudioSavedAndTheRowsPrintInEachOrder()
    {
        var table = ReportDocument.Open(ReportDocument.CreateFromTable("stock",
            [new("name", TableColumnType.Text), new("code", TableColumnType.Text), new("mark", TableColumnType.Text)]));
        int details = table.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        byte[] report = table.InsertControl(new("", details, "Field", "Mark", new(0, 0, 1500, 240)) { Binding = "stock.mark" });
        // Names and codes both repeat, and no two rows agree on both.
        var rows = JsonSerializer.SerializeToElement(new[] { "Birch B02 A", "Alder B02 B", "Cedar A01 C", "Alder A01 D", "Birch A01 E" }
            .Select(row => row.Split(' ')).Select(row => new Dictionary<string, string>
            { ["stock.name"] = row[0], ["stock.code"] = row[1], ["stock.mark"] = row[2] }));
        async Task<string> Print(byte[] bytes) => string.Join(" ", await Lines(bytes, rows));
        static IEnumerable<string> Keys(byte[] bytes) => ReportDocument.Open(bytes).Layout.RecordSorts!.Keys.Select(k => k.Field + " " + k.Direction);

        byte[] added = VisualStudio(VisualStudio(report, add: "stock.code"), add: "stock.name");
        byte[] first = VisualStudio(added, descending: ":s1");
        Assert.Equal(["stock.code Ascending", "stock.name Descending"], Keys(first));
        byte[] second = Change(first, "Up", "stock.name", ":s1");
        Assert.Equal(["stock.name Descending", "stock.code Ascending"], Keys(second));
        Assert.Equal("A B C D E", await Print(report));
        Assert.Equal("C E D A B", await Print(first));
        Assert.Equal("C E A D B", await Print(second));

        static byte[] VisualStudio(byte[] original, string? add = null, string? descending = null)
        {
            var doc = ReportDocument.Open(original);
            var write = new TemplateWrite { Revision = doc.Layout.Revision! };
            if (add != null) write.SetRecordSort = new() { Scope = "", Action = "Add", Field = add };
            if (descending != null)
            {
                write.Changes = new() { Revision = doc.Layout.Revision!, WriteVersion = NativeEdit.Version };
                write.Changes.RecordSortOrders[descending] = "Descending";
            }
            return JsonSerializer.Deserialize<NativeEdit>(EngineJson.Serialize(write), NativeEdit.JsonOptions(true))!.Apply(doc);
        }
    }

    [Fact]
    public void DatabaseKeysUseTheirDeclarationSlotsInTheSelectionAndBandGap()
    {
        byte[] original = Table();
        var bytes = Change(Change(original, "Add", "ledger.amount"), "Add", "ledger.region");
        var records = TslvReader.ReadAll(Payload(bytes));
        int band = records.FindIndex(r => r.Tag == 132);
        Assert.Equal([119, 119, 41, 41], records.Skip(band - 4).Take(4).Select(r => r.Tag));
        Assert.Equal(2, BinaryPrimitives.ReadUInt16BigEndian(records.Single(r => r.Tag == 102).Data.AsSpan(37)));
        Assert.Equal(new byte[] { 0, 0, 2, 0 }, records[band - 2].Data[^4..]);
        Assert.Equal(new byte[] { 0, 0, 1, 0 }, records[band - 1].Data[^4..]);
        var removed = Change(bytes, "Remove", "ledger.amount", ":s0");
        Assert.Equal(Payload(Change(original, "Add", "ledger.region")), Payload(removed));
    }

    [Theory]
    [InlineData("Add", "ledger.region", null)]
    [InlineData("Add", "ledger.id", null)]
    [InlineData("Add", "ledger.amount", ":s0")]
    [InlineData("Add", "other.amount", null)]
    [InlineData("Remove", "ledger.amount", ":s0")]
    [InlineData("Remove", "ledger.id", "1:s0")]
    [InlineData("Remove", "ledger.id", null)]
    [InlineData("Up", "ledger.id", ":s0")]
    [InlineData("Down", "ledger.id", ":s0")]
    [InlineData("Replace", "ledger.id", ":s0")]
    public void RejectAnInvalidKeyOrAction(string action, string field, string? id)
    {
        var bytes = Change(Report(true), "Add", "ledger.id");
        Assert.Throws<ArgumentException>(() => Change(bytes, action, field, id));
    }

    [Theory]
    [InlineData("count")]
    [InlineData("areas")]
    [InlineData("slot")]
    [InlineData("schema")]
    public void UncertainRecordListsRemainReadableButCannotBeReshaped(string issue)
    {
        var bytes = Change(Table(), "Add", "ledger.id");
        var broken = ReplaceContents(bytes, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            var key = records.Single(r => r.Tag == 41);
            int index = issue switch
            {
                "count" => records.Single(r => r.Tag == 102).StreamOffset + 8 + 38,
                "areas" => records.Single(r => r.Tag == 102).StreamOffset + 8 + 42,
                "slot" => key.StreamOffset + 8 + key.Data.Length - 2,
                _ => key.StreamOffset + 3
            };
            payload[index] ^= 1;
            return ContentsCodec.Encode(payload, envelope);
        });
        var doc = ReportDocument.Open(broken);
        Assert.Null(doc.Layout.RecordSortFields);
        Assert.Equal(broken, doc.SaveDesign(new()));
        Assert.Throws<ArgumentException>(() => doc.SetRecordSort(new("", "Remove", "ledger.id", ":s0")));
    }

    [Fact]
    public void AShiftedSetupHeaderCannotTurnPaddingIntoTheFirstSortCount()
    {
        var bytes = ReplaceContents(Table(), "", envelope =>
        {
            byte[] payload = ContentsCodec.Decode(envelope);
            int start = TslvReader.ReadAll(payload).Single(r => r.Tag == 102).StreamOffset + 8;
            payload[start] ^= 0x80;
            return ContentsCodec.Encode(payload, envelope);
        });
        var doc = ReportDocument.Open(bytes);
        Assert.Null(doc.Layout.RecordSortFields);
        Assert.Throws<ArgumentException>(() => doc.SetRecordSort(new("", "Add", "ledger.id")));
    }

    [Fact]
    public async Task DetailSortLeavesTheSummaryCountAndTopGroupAlone()
    {
        // Move the test builder's trailing summary sort into the counted sort block.
        var ranked = ReplaceContents(Rank(Report(true), 1), "", stored =>
        {
            var payload = ContentsCodec.Decode(stored);
            var records = TslvReader.ReadAll(payload);
            int setup = records.Single(r => r.Tag == 102).StreamOffset + 8;
            payload[setup + 40] = 1 ^ 102;
            int start = records.Single(r => r.Tag == 132).StreamOffset;
            int summary = records.Single(r => r.Tag == 41).StreamOffset;
            return ContentsCodec.Encode([.. payload[..start], .. payload[summary..], .. payload[start..summary]], stored);
        });
        byte[] result = Change(ranked, "Add", "ledger.id");
        var records = TslvReader.ReadAll(Payload(result));
        Assert.Equal(new byte[] { 0, 1, 0, 1 }, records.Single(r => r.Tag == 102).Data[37..41]);
        var rows = Rows([("Blue", 3, 10m), ("Red", 4, 2m), ("Blue", 2, 5m)]);
        Assert.Equal("Blue 2.00 3.00 15.00", string.Join(" ", await Lines(result, rows)));
        Assert.Equal(Payload(ranked), Payload(Change(result, "Remove", "ledger.id", ":s0")));
    }

    [Fact]
    public void SavedRowsAndFormulaKeysDoNotOfferStructuralSortEdits()
    {
        using var file = new MemoryStream();
        file.Write(Table());
        file.Position = 0;
        using (var root = OpenMcdf.RootStorage.Open(file, OpenMcdf.StorageModeFlags.LeaveOpen))
        using (root.CreateStream("SavedRecordsStream")) { }
        foreach (var bytes in new[] { file.ToArray(), File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "RecordFormulaConsumers.rpt")) })
        {
            var doc = ReportDocument.Open(bytes);
            Assert.Null(doc.Layout.RecordSortFields);
            Assert.Throws<ArgumentException>(() => doc.SetRecordSort(new("", "Add", doc.Layout.DatabaseFields.First())));
            Assert.Equal(bytes, doc.SaveDesign(new()));
        }
    }

    [Fact]
    public void ChildAndParentHaveIndependentKeysAndIds()
    {
        var parent = ReportDocument.Open(Table());
        int band = parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var bytes = parent.InsertControl(new("", band, "Subreport", "Child", new(0, 0, 4000, 300))
            { Report = Table(), ReportName = "Child.rpt" });
        var main = Change(bytes, "Add", "ledger.id");
        string scope = Assert.Single(ReportDocument.Open(main).Layout.Subreports).Id;
        var both = Change(main, "Add", "ledger.amount", scope: scope);
        var layout = ReportDocument.Open(both).Layout;
        Assert.Equal("ledger.id", Assert.Single(layout.RecordSorts!.Keys).Field);
        var key = Assert.Single(Assert.Single(layout.Subreports).Layout.RecordSorts!.Keys);
        Assert.Equal(scope + ":s0", key.Id);
        Assert.Throws<ArgumentException>(() => Change(both, "Remove", key.Field, ":s0", scope));
        var restored = ReportDocument.Open(Change(both, "Remove", key.Field, key.Id, scope));
        Assert.Null(Assert.Single(restored.Layout.Subreports).Layout.RecordSorts);
        Assert.Equal(layout.RecordSorts.Keys, restored.Layout.RecordSorts!.Keys);
    }
}
