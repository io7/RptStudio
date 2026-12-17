using static RptStudio.Tests.NativeReportFixture;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using RptStudio.VisualStudio;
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
        Assert.Equal([new LayoutRecordSort("Database", "invoice.amount_net", "Descending") { Id = ":s0", CanEditDirection = true }], list.Keys);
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
        Assert.Equal(new LayoutRecordSort("Database", "tracking_event.event_time", "Ascending") { Id = ":s0", CanEditDirection = true }, keys[^1]);
        Assert.Equal(manifest.Groups.Count + 1, keys.Count);
    }

    [Fact]
    public void EachScopeListsOnlyItsOwnSorts()
    {
        var layout = ReportDocument.Open(Fixture("CustomerStatement.rpt")).Layout;
        Assert.Null(layout.RecordSorts);
        var child = layout.Subreports.Single(s => s.Layout.RecordSorts != null);
        Assert.Equal("OpenInvoicesSub", child.Name);
        Assert.Equal([new LayoutRecordSort("Database", "invoice.due_date", "Ascending") { Id = child.Id + ":s0", CanEditDirection = true }], child.Layout.RecordSorts!.Keys);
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

    [Fact]
    public async Task TogglingADatabaseRecordSortChangesOneByteIsReversibleAndReversesPrintOrder()
    {
        var original = Fixture("InvoiceAgingRecordSort.rpt");
        var doc = ReportDocument.Open(original);
        var key = Assert.Single(doc.Layout.RecordSorts!.Keys);
        Assert.True(key.CanEditDirection);
        Assert.Equal(":s0", key.Id);

        // No-op edit returns byte-identical report.
        Assert.Equal(original, doc.SaveDesign(new() { RecordSortOrders = { [key.Id!] = "Descending" } }));

        var flipped = doc.SaveDesign(new() { RecordSortOrders = { [key.Id!] = "Ascending" } });
        var before = Payload(original);
        var after = Payload(flipped);
        Assert.Equal(before.Length, after.Length);
        Assert.Equal(1, before.Zip(after).Count(p => p.First != p.Second));

        var reopened = ReportDocument.Open(flipped);
        var updated = Assert.Single(reopened.Layout.RecordSorts!.Keys);
        Assert.Equal("Ascending", updated.Direction);
        Assert.True(updated.CanEditDirection);

        // Flipping back restores the original bytes byte-for-byte.
        var restored = reopened.SaveDesign(new() { RecordSortOrders = { [key.Id!] = "Descending" } });
        Assert.Equal(before, Payload(restored));

        // Print order reverses on the synthetic grouped ledger's existing database record sort.
        var ledger = Fixture("ledger/Ledger.rpt");
        var ledgerDoc = ReportDocument.Open(ledger);
        var entrySort = ledgerDoc.Layout.RecordSorts!.Keys.Last(k => k.Kind == "Database");
        Assert.True(entrySort.CanEditDirection);
        string reversed = entrySort.Direction == "Descending" ? "Ascending" : "Descending";
        var flippedLedger = ledgerDoc.SaveDesign(new() { RecordSortOrders = { [entrySort.Id!] = reversed } });
        Assert.Equal(1, Payload(ledger).Zip(Payload(flippedLedger)).Count(p => p.First != p.Second));

        var rows = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ledger", "LedgerRows.json")));
        var originalLines = RunningTotalPrintTests.Lines((await PrintedReport.RenderAsync(ledger, rows)).Pdf);
        var flippedLines = RunningTotalPrintTests.Lines((await PrintedReport.RenderAsync(flippedLedger, rows)).Pdf);
        int origRow4 = Array.FindIndex(originalLines, l => l.Contains(" 4 East apple ", StringComparison.Ordinal));
        int origRow6 = Array.FindIndex(originalLines, l => l.Contains(" 6 East Date ", StringComparison.Ordinal));
        int flipRow4 = Array.FindIndex(flippedLines, l => l.Contains(" 4 East apple ", StringComparison.Ordinal));
        int flipRow6 = Array.FindIndex(flippedLines, l => l.Contains(" 6 East Date ", StringComparison.Ordinal));
        Assert.True(origRow4 >= 0 && origRow6 > origRow4, "Original ascending ledger prints EntryId 4 before 6.");
        Assert.True(flipRow6 >= 0 && flipRow4 > flipRow6, "Flipped descending ledger prints EntryId 6 before 4.");
    }

    [Fact]
    public void TogglingASubreportRecordSortChangesOneByteAndLeavesParentUntouched()
    {
        var original = Fixture("CustomerStatement.rpt");
        var doc = ReportDocument.Open(original);
        var child = doc.Layout.Subreports.Single(s => s.Name == "OpenInvoicesSub");
        var key = Assert.Single(child.Layout.RecordSorts!.Keys);
        Assert.True(key.CanEditDirection);

        var flipped = doc.SaveDesign(new() { RecordSortOrders = { [key.Id!] = "Descending" } });
        Assert.Equal(StreamBytes(original), StreamBytes(flipped));
        string subStorage = "Subdocument " + child.Id.TrimStart('/');
        var beforeChild = ContentsCodec.Decode(StreamBytes(original, subStorage));
        var afterChild = ContentsCodec.Decode(StreamBytes(flipped, subStorage));
        Assert.Equal(beforeChild.Length, afterChild.Length);
        Assert.Equal(1, beforeChild.Zip(afterChild).Count(p => p.First != p.Second));

        var reopenedChild = ReportDocument.Open(flipped).Layout.Subreports.Single(s => s.Name == "OpenInvoicesSub");
        Assert.Equal("Descending", Assert.Single(reopenedChild.Layout.RecordSorts!.Keys).Direction);
    }

    [Fact]
    public void TogglingARecordSortLeavesGroupOrdersUnchangedAndSurvivesVisualStudioSerialization()
    {
        var original = Fixture("OperationalManifest.rpt");
        var doc = ReportDocument.Open(original);
        var groupOrdersBefore = doc.Layout.Groups.Select(g => g.Order).ToArray();
        var sort = doc.Layout.RecordSorts!.Keys[^1];
        Assert.True(sort.CanEditDirection);

        var vsChanges = new TemplateChanges { Revision = doc.Layout.Revision!, WriteVersion = NativeEdit.Version };
        vsChanges.RecordSortOrders[sort.Id!] = "Descending";
        var copy = vsChanges.Copy();
        Assert.Equal(1, copy.Count);
        var write = new TemplateWrite { Revision = doc.Layout.Revision!, Changes = copy };
        var edit = JsonSerializer.Deserialize<NativeEdit>(EngineJson.Serialize(write), NativeEdit.JsonOptions(true))!;
        var flipped = edit.Apply(doc);
        var reopened = ReportDocument.Open(flipped);
        Assert.Equal(groupOrdersBefore, reopened.Layout.Groups.Select(g => g.Order).ToArray());
        Assert.Equal("Descending", reopened.Layout.RecordSorts!.Keys[^1].Direction);
        Assert.Equal(1, Payload(original).Zip(Payload(flipped)).Count(p => p.First != p.Second));
    }

    [Fact]
    public void IneligibleRecordSortsStayReadOnlyAndRejectEdits()
    {
        // Formula sort is read-only.
        var formulaDoc = ReportDocument.Open(Fixture("RecordFormulaConsumers.rpt"));
        var formulaKey = formulaDoc.Layout.RecordSorts!.Keys.Single(k => k.Kind == "Formula");
        Assert.False(formulaKey.CanEditDirection);
        Assert.Null(formulaKey.Id);
        Assert.Throws<ArgumentException>(() => formulaDoc.SaveDesign(new() { RecordSortOrders = { [":s0"] = "Descending" } }));

        // Duplicate tag-41 on the same field is read-only.
        var duplicate = ReplaceContents(Fixture("InvoiceAgingRecordSort.rpt"), "", stored =>
            ContentsCodec.Encode([..ContentsCodec.Decode(stored), ..SortFrame(0, "invoice.amount_net", 1)], stored));
        var dupDoc = ReportDocument.Open(duplicate);
        Assert.All(dupDoc.Layout.RecordSorts!.Keys, k => Assert.False(k.CanEditDirection));
        Assert.Throws<ArgumentException>(() => dupDoc.SaveDesign(new() { RecordSortOrders = { [":s0"] = "Ascending" } }));

        // Ambiguous unqualified column (bare or braced) makes the qualified sort read-only.
        var ambiguous = ReplaceContents(Fixture("InvoiceAgingRecordSort.rpt"), "", stored =>
            ContentsCodec.Encode([..ContentsCodec.Decode(stored), ..SortFrame(0, "amount_net", 0)], stored));
        var ambDoc = ReportDocument.Open(ambiguous);
        Assert.All(ambDoc.Layout.RecordSorts!.Keys, k => Assert.False(k.CanEditDirection));
        var bracedAmbiguous = ReplaceContents(Fixture("InvoiceAgingRecordSort.rpt"), "", stored =>
            ContentsCodec.Encode([..ContentsCodec.Decode(stored), ..SortFrame(0, "{amount_net}", 0)], stored));
        var bracedAmbDoc = ReportDocument.Open(bracedAmbiguous);
        Assert.All(bracedAmbDoc.Layout.RecordSorts!.Keys, k => Assert.False(k.CanEditDirection));

        // Braced database sort is read-only.
        var braced = ReplaceContents(Fixture("InvoiceAgingRecordSort.rpt"), "", stored =>
            ContentsCodec.Encode([..ContentsCodec.Decode(stored), ..SortFrame(0, "{invoice.customer_id}", 0)], stored));
        var bracedDoc = ReportDocument.Open(braced);
        Assert.False(bracedDoc.Layout.RecordSorts!.Keys[^1].CanEditDirection);

        // Unreadable tag-41 disables editing in that scope.
        var unreadable = ReplaceContents(Fixture("InvoiceAgingRecordSort.rpt"), "", stored =>
            ContentsCodec.Encode([..ContentsCodec.Decode(stored), ..SortFrame(7, "invoice.total", 0)], stored));
        var unreadableDoc = ReportDocument.Open(unreadable);
        Assert.All(unreadableDoc.Layout.RecordSorts!.Keys, k => Assert.False(k.CanEditDirection));

        // Invalid direction value throws.
        var doc = ReportDocument.Open(Fixture("InvoiceAgingRecordSort.rpt"));
        Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() { RecordSortOrders = { [":s0"] = "Specified" } }));

        // Saved-data report disables record sort direction edits.
        var saved = ReplaceContents(Fixture("ProductCatalog.rpt"), "", stored =>
            ContentsCodec.Encode([..ContentsCodec.Decode(stored), ..SortFrame(0, "product.unit_price", 0)], stored));
        var savedDoc = ReportDocument.Open(saved);
        Assert.All(savedDoc.Layout.RecordSorts!.Keys, k => Assert.False(k.CanEditDirection));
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
