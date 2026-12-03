using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class NativeGroupOrderTests
{
    private static byte[] Fixture(string name = "TransitTime.rpt") => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static byte[] Set(ReportDocument doc, LayoutGroup group, string order) =>
        doc.SaveDesign(new() { GroupOrders = { [group.Id] = order } });

    [Fact]
    public async Task ReversingTheNativeGroupChangesOnlyItsOrderAndPrintsTheSubtotalsInThatOrder()
    {
        var original = Fixture();
        var doc = ReportDocument.Open(original);
        var group = Assert.Single(doc.Layout.Groups);
        Assert.Equal(("@TransitDays", "Ascending", true), (group.Field, group.Order, group.CanEditOrder));
        Assert.StartsWith("Group header", doc.Layout.Sections[group.HeaderSection].Name);
        Assert.Equal(original, Set(doc, group, "Ascending"));
        var saved = Set(doc, group, "Descending");
        var reopened = ReportDocument.Open(saved);
        Assert.Equal(group with { Order = "Descending" }, Assert.Single(reopened.Layout.Groups));
        var before = Payload(original);
        var after = Payload(saved);
        Assert.Equal(before.Length, after.Length);
        Assert.Equal(2, before.Zip(after).Count(p => p.First != p.Second));
        Assert.Equal(before, Payload(Set(reopened, group, "Ascending")));
        var rows = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TransitShipments.json")));
        var print = await PrintedReport.RenderAsync(saved, rows);
        var parts = Regex.Split(PrintedReport.ReadPage(print.Pdf, 1).Text, @"Transit days:\s*");
        Assert.Equal(3, parts.Length);
        Assert.StartsWith("5.00", parts[1]);
        Assert.Contains("Cost: 13.00", parts[1]);
        Assert.StartsWith("2.00", parts[2]);
        Assert.Contains("Cost: 15.00", parts[2]);
    }

    [Fact]
    public void ThreeDatabaseGroupsWithTheSameColumnNameKeepIndependentOrders()
    {
        var original = Fixture("ProductCatalog.rpt");
        var doc = ReportDocument.Open(original);
        Assert.Equal(new[] { "cat_division.name", "cat_group.name", "cat_class.name" }, doc.Layout.Groups.Select(g => g.Field));
        var saved = Set(doc, doc.Layout.Groups[1], "Descending");
        var reopened = ReportDocument.Open(saved);
        Assert.Equal(new[] { "Ascending", "Descending", "Ascending" }, reopened.Layout.Groups.Select(g => g.Order));
        Assert.Equal(2, Payload(original).Zip(Payload(saved)).Count(p => p.First != p.Second));
    }

    [Fact]
    public void EditingAnEmbeddedGroupLeavesAnIdenticallyNamedParentGroupAndOpaqueStreamsUntouched()
    {
        var freight = Fixture();
        var frame = GroupFrame(Payload(freight));
        var root = ReplaceContents(ControlTests.Fixture(), "", b => ContentsCodec.Encode([..ContentsCodec.Decode(b), ..frame], b));
        var original = ReplaceContents(root, "Subdocument 7", _ => StreamBytes(freight));
        var doc = ReportDocument.Open(original);
        var parentGroup = Assert.Single(doc.Layout.Groups);
        var childGroup = Assert.Single(Assert.Single(doc.Layout.Subreports).Layout.Groups);
        Assert.Equal(parentGroup.Field, childGroup.Field);
        Assert.NotEqual(parentGroup.Id, childGroup.Id);
        var saved = Set(doc, childGroup, "Descending");
        var changed = ReportDocument.Open(saved);
        Assert.Equal(parentGroup, Assert.Single(changed.Layout.Groups));
        Assert.Equal(childGroup with { Order = "Descending" }, Assert.Single(Assert.Single(changed.Layout.Subreports).Layout.Groups));
        Assert.Equal(StreamBytes(original), StreamBytes(saved));
        Assert.Equal(StreamBytes(original, "Subdocument 7", "Opaque"), StreamBytes(saved, "Subdocument 7", "Opaque"));
    }

    [Theory]
    [InlineData(0, "shipment.freight_cost", 2)]
    [InlineData(1, "TransitDays", 3)]
    [InlineData(1, "@transitdays", 3)]
    public void OnlyARecordSortOnTheGroupFieldChangesWithTheGroup(int kind, string field, int changedBytes)
    {
        var original = WithSorts(SortFrame(kind, field, 0));
        var doc = ReportDocument.Open(original);
        var group = Assert.Single(doc.Layout.Groups);
        var saved = Set(doc, group, "Descending");
        Assert.Equal(changedBytes, Payload(original).Zip(Payload(saved)).Count(p => p.First != p.Second));
        Assert.Equal("Descending", Assert.Single(ReportDocument.Open(saved).Layout.Groups).Order);
    }

    [Theory]
    [InlineData("{@TransitDays}", false)]
    [InlineData("{@Unrelated}", true)]
    public void BracedFormulaSortsRestrictOnlyTheGroupTheyCouldName(string field, bool editable)
    {
        var doc = ReportDocument.Open(WithSorts(SortFrame(1, field, 0)));
        var group = Assert.Single(doc.Layout.Groups);
        Assert.Equal(editable, group.CanEditOrder);
        if (!editable) Assert.Throws<ArgumentException>(() => Set(doc, group, "Descending"));
    }

    [Theory]
    [InlineData("name", false, false, false)]
    [InlineData("{cat_group.name}", true, false, true)]
    [InlineData("product_code", true, true, true)]
    public void AmbiguousDatabaseSortsLeaveOtherGroupsEditable(string field, bool division, bool category, bool productClass)
    {
        var original = ReplaceContents(Fixture("ProductCatalog.rpt"), "", stored =>
            ContentsCodec.Encode([..ContentsCodec.Decode(stored), ..SortFrame(0, field, 0)], stored));
        var doc = ReportDocument.Open(original);
        Assert.Equal(new[] { division, category, productClass }, doc.Layout.Groups.Select(g => g.CanEditOrder));
        Assert.Equal(original, doc.SaveDesign(new()));
    }

    [Theory]
    [InlineData(1, 0, "Top 5")]
    [InlineData(0, 1, "Bottom 5")]
    public void RankedGroupsShowTheSummaryRankingAndPreserveItsSeparateFieldOrder(int rankDirection, int fieldDirection, string expected)
    {
        var original = ReplaceContents(Fixture(), "", stored =>
        {
            var b = ContentsCodec.Decode(stored);
            var rec = NativeGroup(b);
            rec.ReadMutf8String(0, out int fieldSize);
            rec.ReadMutf8String(fieldSize + 6, out int othersSize);
            int start = rec.StreamOffset + 8;
            b[start + fieldSize + 4] = b[start + fieldSize + 5] = (byte)(fieldDirection ^ 229);
            b[start + fieldSize + 6 + othersSize + 1] = 5 ^ 229;
            var rank = SortFrame(2, "Sum of shipment.freight_cost", rankDirection);
            var fieldSort = SortFrame(1, "TransitDays", fieldDirection);
            return ContentsCodec.Encode([..b, ..fieldSort, ..rank], stored);
        });
        var doc = ReportDocument.Open(original);
        var group = Assert.Single(doc.Layout.Groups);
        Assert.Equal(expected, group.Order);
        AssertReadOnly(original);
        var heading = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "GroupDayVal");
        var unrelated = doc.SaveDesign(new() { Fonts = { [heading.Id] = heading.Font! with { Bold = !heading.Font!.Bold } } });
        Assert.Equal(group, Assert.Single(ReportDocument.Open(unrelated).Layout.Groups));
        static IEnumerable<string> GroupAndSortBytes(byte[] file) => TslvReader.ReadAll(Payload(file))
            .Where(r => r.Tag is 41 or 229).Select(r => Convert.ToHexString(r.Data));
        Assert.Equal(GroupAndSortBytes(original), GroupAndSortBytes(unrelated));
    }

    [Fact]
    public void DuplicateOrDisagreeingSortsCannotBeOverwritten()
    {
        var sort = SortFrame(1, "@TransitDays", 0);
        foreach (var original in new[] { WithSorts([..sort, ..sort]), WithSorts(SortFrame(1, "@TransitDays", 1)) })
            AssertReadOnly(original);
    }

    [Theory]
    [InlineData(0, 1, false)]
    [InlineData(2, 2, false)]
    [InlineData(3, 3, false)]
    [InlineData(7, 7, false)]
    [InlineData(0, 0, true)]
    public void InconsistentOriginalSpecifiedUnknownAndFormulaSortsAreReadOnly(int first, int second, bool hasFormula)
    {
        var original = ReplaceContents(Fixture(), "", stored =>
        {
            var b = ContentsCodec.Decode(stored);
            var record = NativeGroup(b);
            record.ReadMutf8String(0, out int used);
            int start = record.StreamOffset + 8;
            b[start + used + 4] = (byte)(229 ^ first);
            b[start + used + 5] = (byte)(229 ^ second);
            if (hasFormula)
            {
                byte[] hook = "@Group Sort Order Formula\0"u8.ToArray();
                for (int i = 0; i < hook.Length; i++) b[start + record.Data.Length - 32 + i] = (byte)(hook[i] ^ 229);
            }
            return ContentsCodec.Encode(b, stored);
        });
        AssertReadOnly(original);
    }

    [Fact]
    public void InvalidOrderAndStaleGroupIdAreRejected()
    {
        var doc = ReportDocument.Open(Fixture());
        var group = Assert.Single(doc.Layout.Groups);
        Assert.Throws<ArgumentException>(() => Set(doc, group, "0"));
        Assert.Throws<ArgumentException>(() => Set(doc, group with { Id = "/99:g0" }, "Descending"));
        Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() { GroupOrders = null! }));
    }

    private static void AssertReadOnly(byte[] original)
    {
        var doc = ReportDocument.Open(original);
        var group = Assert.Single(doc.Layout.Groups);
        Assert.False(group.CanEditOrder);
        Assert.Throws<ArgumentException>(() => Set(doc, group, "Descending"));
        Assert.Equal(original, doc.SaveDesign(new()));
    }

    private static byte[] WithSorts(byte[] frames) => ReplaceContents(Fixture(), "", stored =>
        ContentsCodec.Encode([..ContentsCodec.Decode(stored), ..frames], stored));

    private static byte[] SortFrame(int kind, string field, int order)
    {
        var name = Encoding.UTF8.GetBytes(field);
        byte[] frame = [0xf8, 41, 7, 1, 0, 0, 0, 0, 0, 0, 0, 0, ..name, 0, (byte)kind, 0, 0, (byte)order];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), frame.Length - 8);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(8), name.Length + 1);
        for (int i = 8; i < frame.Length; i++) frame[i] ^= 41;
        return frame;
    }

    private static TslvRecord NativeGroup(byte[] payload) =>
        TslvReader.ReadAll(payload).Single(r => r.Tag == 229 && r.Data.AsSpan().IndexOf("@Group #1 Order"u8) >= 0);
    private static byte[] GroupFrame(byte[] payload)
    {
        var rec = NativeGroup(payload);
        return payload.AsSpan(rec.StreamOffset, 8 + rec.Data.Length).ToArray();
    }

    private static byte[] Payload(byte[] file) => ContentsCodec.Decode(StreamBytes(file));
    private static byte[] StreamBytes(byte[] bytes, string scope = "", string name = "Contents")
    {
        using var root = RootStorage.Open(new MemoryStream(bytes));
        using var stream = (scope.Length == 0 ? (Storage)root : root.OpenStorage(scope)).OpenStream(name);
        byte[] contents = new byte[stream.Length];
        stream.ReadExactly(contents);
        return contents;
    }

    private static byte[] ReplaceContents(byte[] bytes, string scope, Func<byte[], byte[]> replace)
    {
        using var file = new MemoryStream();
        file.Write(bytes); file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        using (var stream = (scope.Length == 0 ? (Storage)root : root.OpenStorage(scope)).OpenStream("Contents"))
        {
            byte[] contents = new byte[stream.Length];
            stream.ReadExactly(contents);
            byte[] next = replace(contents);
            stream.SetLength(next.Length); stream.Position = 0; stream.Write(next);
        }
        return file.ToArray();
    }
}
