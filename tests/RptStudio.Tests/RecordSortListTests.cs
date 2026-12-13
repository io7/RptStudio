using static RptStudio.Tests.NativeReportFixture;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed class RecordSortListTests
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    [Fact]
    public void ADescendingDatabaseSortIsListedWithItsSavedDirectionAndInspectionChangesNothing()
    {
        var original = Fixture("InvoiceAgingRecordSort.rpt");
        var doc = ReportDocument.Open(original);
        var list = Assert.IsType<RecordSortList>(doc.Layout.RecordSorts);
        Assert.Equal([new LayoutRecordSort("Database", "invoice.amount_net", "Descending")], list.Keys);
        Assert.Equal(0, list.Unreadable);
        Assert.Equal(original, doc.SaveDesign(new()));
        Assert.Equal(list.Keys, ReportDocument.Open(original).Layout.RecordSorts!.Keys);
    }

    [Fact]
    public void GroupsComeFirstByLevelThenRecordSortsAndFormulaSortsAreDistinguished()
    {
        var formula = ReportDocument.Open(Fixture("RecordFormulaConsumers.rpt")).Layout.RecordSorts!;
        Assert.Equal([new LayoutRecordSort("Group", "@GroupDigit", "Ascending"), new("Formula", "@SortDigit", "Ascending")], formula.Keys);

        var manifest = ReportDocument.Open(Fixture("OperationalManifest.rpt")).Layout;
        var keys = manifest.RecordSorts!.Keys;
        Assert.Equal(manifest.Groups.Select(g => g.Field), keys.Take(manifest.Groups.Count).Select(k => k.Field));
        Assert.All(keys.Take(manifest.Groups.Count), k => Assert.Equal("Group", k.Kind));
        Assert.Equal(new LayoutRecordSort("Database", "tracking_event.event_time", "Ascending"), keys[^1]);
        Assert.Equal(manifest.Groups.Count + 1, keys.Count);
    }

    [Fact]
    public void EachScopeListsOnlyItsOwnSorts()
    {
        var layout = ReportDocument.Open(Fixture("CustomerStatement.rpt")).Layout;
        Assert.Null(layout.RecordSorts);
        var child = layout.Subreports.Single(s => s.Layout.RecordSorts != null);
        Assert.Equal("OpenInvoicesSub", child.Name);
        Assert.Equal([new LayoutRecordSort("Database", "invoice.due_date", "Ascending")], child.Layout.RecordSorts!.Keys);
    }

    [Fact]
    public void AReportWithGroupsButNoRecordSortHasNoSortList()
    {
        var layout = ReportDocument.Open(Fixture("TransitTime.rpt")).Layout;
        Assert.NotEmpty(layout.Groups);
        Assert.Null(layout.RecordSorts);
        Assert.DoesNotContain("RecordSorts", JsonSerializer.Serialize(layout));
    }

    [Fact]
    public void AnUnsupportedDirectionIsNotShownAsAscendingAndAnUnknownKindIsCountedNotListed()
    {
        var original = ReplaceContents(Fixture("InvoiceAgingRecordSort.rpt"), "", stored =>
            ContentsCodec.Encode([..ContentsCodec.Decode(stored), ..SortFrame(0, "invoice.customer_id", 5), ..SortFrame(7, "invoice.total", 0)], stored));
        var doc = ReportDocument.Open(original);
        var list = doc.Layout.RecordSorts!;
        Assert.Equal([new LayoutRecordSort("Database", "invoice.amount_net", "Descending"), new("Database", "invoice.customer_id", null)], list.Keys);
        Assert.Equal(1, list.Unreadable);
        Assert.Equal(original, doc.SaveDesign(new()));
    }

    [Theory]
    [InlineData(1, "Top 5")]
    [InlineData(0, "Bottom 5")]
    [InlineData(4, null)]
    public void ASummarySortIsListedAsTheRankedGroupOnlyWithASupportedDirection(int rankDirection, string? expected)
    {
        var original = ReplaceContents(Fixture("TransitTime.rpt"), "", stored =>
        {
            var b = ContentsCodec.Decode(stored);
            var rec = TslvReader.ReadAll(b).Single(r => r.Tag == 229 && r.Data.AsSpan().IndexOf("@Group #1 Order"u8) >= 0);
            rec.ReadMutf8String(0, out int fieldSize);
            rec.ReadMutf8String(fieldSize + 6, out int othersSize);
            b[rec.StreamOffset + 8 + fieldSize + 6 + othersSize + 1] = 5 ^ 229;
            return ContentsCodec.Encode([..b, ..SortFrame(2, "Sum of shipment.freight_cost", rankDirection)], stored);
        });
        var doc = ReportDocument.Open(original);
        var key = Assert.Single(doc.Layout.RecordSorts!.Keys);
        Assert.Equal(("Summary", "@TransitDays", expected), (key.Kind, key.Field, key.Direction));
        Assert.Equal("Sum of shipment.freight_cost", key.RankedBy);
        Assert.Equal(original, doc.SaveDesign(new()));
    }

    [Fact]
    public void AnOrphanSummaryCannotBecomeARankOnAnOrdinaryGroup()
    {
        var original = ReplaceContents(Fixture("TransitTime.rpt"), "", stored =>
            ContentsCodec.Encode([..ContentsCodec.Decode(stored), ..SortFrame(2, "Sum of shipment.freight_cost", 1)], stored));
        var doc = ReportDocument.Open(original);
        var list = Assert.IsType<RecordSortList>(doc.Layout.RecordSorts);
        Assert.Equal(1, list.Unreadable);
        Assert.All(list.Keys, k => Assert.Null(k.RankedBy));
        Assert.DoesNotContain("RankedBy", JsonSerializer.Serialize(list));
        Assert.Equal(original, doc.SaveDesign(new()));
    }

    // A tag-41 sort record as the existing group order tests build it.
    private static byte[] SortFrame(int kind, string field, int order)
    {
        var name = Encoding.UTF8.GetBytes(field);
        byte[] frame = [0xf8, 41, 7, 1, 0, 0, 0, 0, 0, 0, 0, 0, ..name, 0, (byte)kind, 0, 0, (byte)order];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), frame.Length - 8);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(8), name.Length + 1);
        for (int i = 8; i < frame.Length; i++) frame[i] ^= 41;
        return frame;
    }
}
