using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.EditorHost;
using RptStudio.VisualStudio;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;
using static RptStudio.Tests.TopNPrintTests;
using Order = RptStudio.Tests.GroupOrderPrintTests;

namespace RptStudio.Tests;

public sealed class GroupRankAuthoringTests
{
    // As in GroupRankEditTests and RecordSortAuthoringTests, move the print fixture's
    // trailing summary sort after any detail keys and count it separately in page setup.
    private static byte[] Counted(byte[] design, int count, bool bottom = false, int level = 0, string? others = null) =>
        ReplaceContents(Rank(design, count, bottom, others, level), "", stored =>
        {
            var payload = ContentsCodec.Decode(stored);
            var records = TslvReader.ReadAll(payload);
            var setup = records.Single(r => r.Tag == 102);
            Assert.Equal(new byte[] { 0, 0 }, setup.Data[39..41]);
            payload[setup.StreamOffset + 8 + 40] = 1 ^ 102;
            int band = records.Single(r => r.Tag == 132).StreamOffset;
            int sort = records.Last(r => r.Tag == 41).StreamOffset;
            return ContentsCodec.Encode([.. payload[..band], .. payload[sort..], .. payload[band..sort]], stored);
        });

    [Theory]
    [InlineData("Ascending", "Top", 1)]
    [InlineData("Descending", "Bottom", 32767)]
    public void AnInsertedGroupKeepsItsFieldOrderThroughCreationEditAndRemoval(string order, string direction, int count)
    {
        var design = Report(false, order: order);
        var plain = Assert.Single(ReportDocument.Open(design).Layout.Groups);
        Assert.Equal("ledger.amount", plain.RankField);
        Assert.True(plain.CanEditOrder);
        Assert.True(plain.CanSetOrder);
        Assert.False(plain.CanRemoveRank);
        Assert.Null(plain.EditableRankCount);

        var ranked = Order.SetOrder(design, direction, new() { RankCount = count });
        Assert.Equal(Payload(Counted(design, count, direction == "Bottom")), Payload(ranked));
        var layout = ReportDocument.Open(ranked).Layout;
        var group = Assert.Single(layout.Groups);
        Assert.Equal($"{direction} {count}", group.Order);
        Assert.Equal(count, group.EditableRankCount);
        Assert.True(group.CanRemoveRank);
        Assert.Null(group.RankField);
        Assert.False(group.CanEditOrder);
        Assert.False(group.CanSetOrder);
        var key = Assert.Single(layout.RecordSorts!.Keys);
        Assert.Equal(("Summary", plain.Field, group.Order, "Sum of ledger.amount"),
            (key.Kind, key.Field, key.Direction, key.RankedBy));

        string opposite = direction == "Top" ? "Bottom" : "Top";
        var edited = Order.SetOrder(ranked, opposite, new() { RankCount = 257 });
        Assert.Equal(Payload(Counted(design, 257, opposite == "Bottom")), Payload(edited));
        Assert.Equal(edited, Order.SetOrder(edited, opposite, new() { RankCount = 257 }));
        var restored = Order.SetOrder(edited, "Unranked");
        Assert.Equal(Payload(design), Payload(restored));
        var reopened = ReportDocument.Open(restored).Layout;
        Assert.Null(reopened.RecordSorts);
        Assert.Equal(order, Assert.Single(reopened.Groups).Order);
        Assert.Equal(plain.RankField, reopened.Groups[0].RankField);
        Assert.True(reopened.Groups[0].CanEditOrder);
        Assert.True(reopened.Groups[0].CanSetOrder);
    }

    [Fact]
    public async Task RankingUsesTheGroupSumAndPreservesDetailOrderAndTheReportTotal()
    {
        var doc = ReportDocument.Open(Table());
        var grouped = doc.InsertGroup(new("", "ledger.region", "Descending"));
        // The group sum is slot 1. The report sum in slot 0 includes even the omitted groups.
        var total = ReportDocument.Open(grouped).InsertGroupSummary(new(":g0", "ledger.amount", "Sum", WholeReport: true));
        var subtotal = ReportDocument.Open(total).InsertGroupSummary(new(":g0", "ledger.amount", "Sum"));
        var design = ReportDocument.Open(Place(subtotal)).SetRecordSort(new("", "Add", "ledger.id"));
        var rows = Rows([("Blue", 3, 6m), ("Red", 4, 11m), ("Gold", 2, 4m), ("Blue", 1, 8m)]);
        async Task<string> Print(byte[] file) => string.Join(" ", await Lines(file, rows));

        var top = Order.SetOrder(design, "Top", new() { RankCount = 2 });
        Assert.Equal(Payload(Counted(design, 2)), Payload(top));
        Assert.Equal("Blue 1.00 3.00 14.00 Red 4.00 11.00 29.00", await Print(top));
        var bottom = Order.SetOrder(top, "Bottom", new() { RankCount = 1 });
        Assert.Equal("Gold 2.00 4.00 29.00", await Print(bottom));
        var restored = Order.SetOrder(bottom, "Unranked");
        Assert.Equal(Payload(design), Payload(restored));
        Assert.Equal("Red 4.00 11.00 Gold 2.00 4.00 Blue 1.00 3.00 14.00 29.00", await Print(restored));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothEditorsInspectCreateAndRemoveARankThroughTheWorker(bool web)
    {
        async Task<byte[]> Worker(byte[] file, byte[]? request = null)
        {
            string command = request == null ? "inspect" : "edit-v1";
            using var input = new MemoryStream();
            await EngineTransport.WriteInputAsync(input, file, request, null);
            input.Position = 0;
            using var output = new MemoryStream();
            using var error = new StringWriter();
            int exit = await EditorWorker.Run(web ? [command, "--web"] : [command], input, output, error);
            Assert.True(exit == 0, error.ToString());
            return output.ToArray();
        }

        async Task<byte[]> Change(byte[] file, bool remove)
        {
            var json = await Worker(file);
            string order = remove ? "Unranked" : "Top";
            if (web)
            {
                using var layout = JsonDocument.Parse(json);
                var revision = layout.RootElement.GetProperty("revision").GetString();
                var item = Assert.Single(layout.RootElement.GetProperty("groups").EnumerateArray());
                var group = item.GetProperty("id").GetString();
                if (remove)
                {
                    Assert.False(item.TryGetProperty("rankField", out _));
                    Assert.True(item.GetProperty("canRemoveRank").GetBoolean());
                    Assert.Equal(5, item.GetProperty("editableRankCount").GetInt32());
                }
                else
                {
                    Assert.Equal("ledger.amount", item.GetProperty("rankField").GetString());
                    Assert.False(item.TryGetProperty("canRemoveRank", out var canRemove) && canRemove.GetBoolean());
                    Assert.True(item.GetProperty("canSetOrder").GetBoolean());
                    Assert.True(item.GetProperty("canEditOrder").GetBoolean());
                }
                var details = remove ? null : new { rankCount = 5 };
                return await Worker(file, JsonSerializer.SerializeToUtf8Bytes(new { revision, setGroupOrder = new { scope = "", group, order, details } }));
            }

            var desktop = EngineJson.Deserialize<TemplateLayout>(json);
            var current = Assert.Single(desktop.Groups);
            Assert.Equal(remove ? null : "ledger.amount", current.RankField);
            Assert.Equal(remove, current.CanRemoveRank);
            Assert.Equal(!remove, current.CanSetOrder);
            Assert.Equal(!remove, current.CanEditOrder);
            if (remove) Assert.Equal(5, current.EditableRankCount);
            return await Worker(file, EngineJson.Serialize(new TemplateWrite
            {
                Revision = desktop.Revision!,
                SetGroupOrder = new() { Group = current.Id, Order = order, Details = remove ? null : new() { RankCount = 5 } }
            }));
        }

        var design = Report(false);
        var ranked = await Change(design, false);
        Assert.Equal(Payload(Counted(design, 5)), Payload(ranked));
        Assert.Equal(Payload(design), Payload(await Change(ranked, true)));
    }

    [Fact]
    public void OnlyACountInRangeCanCreateARankAndRemovalTakesNoDetails()
    {
        var plain = Report(false);
        foreach (int? count in new int?[] { null, -1, 0, 32768, 65537 })
            Assert.ThrowsAny<ArgumentException>(() => Order.SetOrder(plain, "Top", new() { RankCount = count }));
        Assert.ThrowsAny<ArgumentException>(() => Order.SetOrder(plain, "Bottom"));
        Assert.ThrowsAny<ArgumentException>(() => Order.SetOrder(plain, "Bottom", new() { RankCount = 2, Others = "Discard" }));
        Assert.ThrowsAny<ArgumentException>(() => Order.SetOrder(plain, "Top", new() { RankCount = 2, Formula = "crAscendingOrder" }));
        var ranked = Counted(plain, 2);
        Assert.ThrowsAny<ArgumentException>(() => Order.SetOrder(ranked, "Unranked", new()));
        Assert.ThrowsAny<ArgumentException>(() => Order.SetOrder(ranked, "Unranked", new() { RankCount = 2 }));
        Assert.Equal(Payload(plain), Payload(Order.SetOrder(ranked, "Unranked")));
    }

    private static void AssertReadOnly(byte[] file)
    {
        var doc = ReportDocument.Open(file);
        var group = doc.Layout.Groups[0];
        Assert.Null(group.RankField);
        Assert.Null(group.EditableRankCount);
        Assert.False(group.CanRemoveRank);
        Assert.ThrowsAny<ArgumentException>(() => doc.SetGroupOrder(new("", group.Id, "Top", new() { RankCount = 2 })));
        Assert.ThrowsAny<ArgumentException>(() => doc.SetGroupOrder(new("", group.Id, "Unranked")));
        Assert.Equal(file, doc.SaveDesign(new()));
    }

    [Fact]
    public void NeitherAnotherScopeNorADifferentCalculationSuppliesTheMissingSum()
    {
        var empty = ReportDocument.Open(Table()).InsertGroup(new("", "ledger.region", "Ascending"));
        var doc = ReportDocument.Open(empty);
        AssertReadOnly(empty);
        AssertReadOnly(doc.InsertGroupSummary(new(":g0", "ledger.amount", "Average")));
        AssertReadOnly(doc.InsertGroupSummary(new(":g0", "ledger.amount", "Sum", WholeReport: true)));
        AssertReadOnly(doc.InsertGroupSummary(new(":g0", "ledger.amount", "Sum", PercentageOf: NewGroupSummary.Report)));
        var nested = doc.InsertGroup(new("", "ledger.id", "Ascending", "ledger.amount"));
        AssertReadOnly(nested);
        var inner = Counted(nested, 2, level: 1);
        AssertReadOnly(inner);
        var edited = Order.SetOrder(inner, "Bottom", new() { RankCount = 1 }, level: 1);
        Assert.Equal(Payload(Counted(nested, 1, bottom: true, level: 1)), Payload(edited));
    }

    [Fact]
    public void TwoSumsPreventCreationButAnExistingSortStillIdentifiesItsOwnSum()
    {
        var table = ReportDocument.CreateFromTable("ledger", [new("region", TableColumnType.Text),
            new("amount", TableColumnType.Number), new("tax", TableColumnType.Number)]);
        var tax = ReportDocument.Open(table).InsertGroup(new("", "ledger.region", "Ascending", "ledger.tax"));
        Assert.Equal("ledger.tax", Assert.Single(ReportDocument.Open(tax).Layout.Groups).RankField);
        var ranked = Order.SetOrder(tax, "Bottom", new() { RankCount = 3 });
        Assert.Equal("Sum of ledger.tax", Assert.Single(ReportDocument.Open(ranked).Layout.RecordSorts!.Keys).RankedBy);

        var both = ReportDocument.Open(Report(false, table: table)).InsertGroupSummary(new(":g0", "ledger.tax", "Sum"));
        AssertReadOnly(both);
        var existing = Counted(both, 2, others: "The rest");
        var edited = Order.SetOrder(existing, "Bottom", new() { RankCount = 1 });
        Assert.Equal(Payload(Counted(both, 1, bottom: true, others: "The rest")), Payload(edited));
    }

    [Fact]
    public void SpecialOrdersAndUnpairedSortsCannotBeReplacedOrRemoved()
    {
        var plain = Report(false);
        AssertReadOnly(Order.SetOrder(plain, "Formula", new() { Formula = "crDescendingOrder" }));
        AssertReadOnly(Order.SetOrder(plain, "Specified", Order.Named("Separate", Order.Group("North", "Equal", "North"))));
        AssertReadOnly(Report(false, "@Band", Script(Table(), "Band", "{ledger.amount}")));
        AssertReadOnly(Rank(plain, 2));
        AssertReadOnly(Rank(plain, 2, sorted: false));
        AssertReadOnly(Counted(plain, 0));
    }

    [Fact]
    public void SavedRecordsProtectBothThePlainGroupAndAnExistingCountedSort()
    {
        var plain = Report(false);
        foreach (var design in new[] { plain, Counted(plain, 2) })
        {
            using var file = new MemoryStream();
            file.Write(design);
            file.Position = 0;
            using (var root = OpenMcdf.RootStorage.Open(file, OpenMcdf.StorageModeFlags.LeaveOpen))
            using (root.CreateStream("SavedRecordsStream")) { }
            AssertReadOnly(file.ToArray());
        }
    }
}
