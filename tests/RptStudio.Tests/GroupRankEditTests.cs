using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;
using static RptStudio.Tests.TopNPrintTests;
using Order = RptStudio.Tests.GroupOrderPrintTests;

namespace RptStudio.Tests;

public sealed class GroupRankEditTests
{
    // Printing can read even a trailing sort. Editing also requires it to belong
    // to the sort block counted by the page setup, before the first section.
    private static byte[] Rank(byte[] report, int count, bool bottom = false, string? others = null,
        int level = 0, string? caption = null, bool sorted = true)
    {
        var ranked = TopNPrintTests.Rank(report, count, bottom, others, level, caption: caption, sorted: sorted);
        if (!sorted) return ranked;
        return ReplaceContents(ranked, "", stored =>
        {
            var payload = ContentsCodec.Decode(stored);
            var records = TslvReader.ReadAll(payload);
            int setup = records.Single(r => r.Tag == 102).StreamOffset + 8;
            payload[setup + 40] = (byte)(records.Count(r => r.Tag == 41) ^ 102);
            int first = records.Single(r => r.Tag == 132).StreamOffset;
            int sort = records.Last(r => r.Tag == 41).StreamOffset;
            return ContentsCodec.Encode([.. payload[..first], .. payload[sort..], .. payload[first..sort]], stored);
        });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void ACaptionAndItsSourceStayIntactWhenTheLimitChanges(bool enabled, bool wrongSlot)
    {
        var original = Rank(GroupCaptionTests.Described(enabled, wrongSlot), 3);
        var doc = ReportDocument.Open(original);
        if (!enabled || wrongSlot)
        {
            AssertRankRefused(original);
            return;
        }
        Assert.Equal(3, Assert.Single(doc.Layout.Groups).EditableRankCount);
        var saved = Order.SetOrder(original, "Bottom", new() { RankCount = 2 });
        Assert.Equal(Payload(Rank(GroupCaptionTests.Described(), 2, bottom: true)), Payload(saved));
        Assert.Equal("ledger.region", Assert.Single(ReportDocument.Open(saved).Layout.Groups).CaptionField);
    }

    // The compact caption record has a flag instead of the later field
    // references. Neither its caption nor the Currency sum is being rewritten.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AStoredCurrencySumAndCompactCaptionKeepTheirDefinitions(bool unknownOption, bool wrongType)
    {
        TableColumn[] fields = [new("id", TableColumnType.Integer), new("region", TableColumnType.Text), new("amount", TableColumnType.Number)];
        var table = ReportDocument.CreateFromTable("ledger", fields);
        var design = StatisticCurrencyTests.AsCurrency(GroupCaptionTests.Described(table: table), "ledger", fields, 2);
        byte[] Example(int n, bool bottom) => ReplaceContents(Rank(design, n, bottom), "", stored =>
        {
            var payload = ContentsCodec.Decode(stored);
            var records = TslvReader.ReadAll(payload);
            var condition = records.Single(r => r.Tag == 229);
            int caption = condition.Data.AsSpan().IndexOf(NativeControlWriter.String("@GroupNameFormula"));
            Assert.True(caption > 0);
            int flag = caption + NativeControlWriter.String("@GroupNameFormula").Length + 3 + 2 + 8 + 8;
            Assert.Equal(1, condition.Data[flag]);
            var options = new byte[21];
            options[0] = 1;
            options[10] = (byte)(unknownOption ? 2 : 1);
            var shortForm = NativeControlWriter.Frame(229, [.. condition.Data[..flag], .. options]);
            var summary = records.Single(r => r.Tag == 127);
            // Type in the unnamed value descriptor inside the summary.
            int result = summary.StreamOffset + 8 + 8 + 8 + NativeControlWriter.String("").Length;
            Assert.Equal(6 ^ 127 ^ 126 ^ 113, payload[result]);
            payload[result] = (byte)((wrongType ? 6 : 7) ^ 127 ^ 126 ^ 113);
            return ContentsCodec.Encode(NativeFieldPool.Splice(payload,
                [(condition.StreamOffset, condition.StreamOffset + 8 + condition.Data.Length, shortForm)]), stored);
        });
        byte[] before = Example(5, false);
        if (wrongType || unknownOption) AssertRankRefused(before);
        else
        {
            var saved = Order.SetOrder(before, "Bottom", new() { RankCount = 3 });
            Assert.Equal(Payload(Example(3, true)), Payload(saved));
            Assert.Equal("Bottom 3", Assert.Single(ReportDocument.Open(saved).Layout.Groups).Order);
        }
    }

    private static void AssertRank(byte[] report, string direction, int count)
    {
        var layout = ReportDocument.Open(report).Layout;
        var group = Assert.Single(layout.Groups);
        Assert.Equal($"{direction} {count}", group.Order);
        Assert.Equal(count, group.EditableRankCount);
        Assert.False(group.CanSetOrder);
        Assert.False(group.CanEditOrder);
        var key = Assert.Single(layout.RecordSorts!.Keys);
        Assert.Equal(("Summary", "ledger.region", group.Order, "Sum of ledger.amount"),
            (key.Kind, key.Field, key.Direction, key.RankedBy));
    }

    // Center and North tie at 70. The other totals are East 40, West 30 and South 10.
    [Theory]
    [InlineData("Top", 2, "Bottom", 2, "The rest", "South 10.00 West 30.00 The rest 180.00")]
    [InlineData("Bottom", 2, "Top", 2, null, "Center 70.00 North 70.00")]
    [InlineData("Top", 2, "Top", 3, null, "Center 70.00 North 70.00 East 40.00")]
    [InlineData("Bottom", 3, "Top", 1, "The rest", "Center 70.00 The rest 150.00")]
    public async Task EditingAnExistingRankChangesOnlyItsDirectionAndCount(string from, int before, string to, int after,
        string? others, string expected)
    {
        var design = Report(false);
        var original = Rank(design, before, from == "Bottom", others);
        AssertRank(original, from, before);
        var saved = Order.SetOrder(original, to, new() { RankCount = after });
        AssertRank(saved, to, after);

        // Build the expected native records independently from the same unranked design.
        var wanted = Rank(design, after, to == "Bottom", others);
        Assert.Equal(Payload(wanted), Payload(saved));
        Assert.Equal(expected, string.Join(" ", await Lines(saved)));
        Assert.Equal(saved, Order.SetOrder(saved, to, new() { RankCount = after }));
    }

    [Fact]
    public void TheLargestCountRoundTripsThroughTheEditorContractAndKeepsDescendingFieldOrder()
    {
        var design = Report(false, order: "Descending");
        var original = Rank(design, 1, bottom: true);
        var doc = ReportDocument.Open(original);
        var group = Assert.Single(doc.Layout.Groups);
        var options = NativeEdit.JsonOptions(true);
        Assert.Equal(1, JsonSerializer.SerializeToElement(group, options).GetProperty("editableRankCount").GetInt32());
        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            revision = doc.Layout.Revision,
            setGroupOrder = new { scope = "", group = group.Id, order = "Top", details = new { rankCount = 32767 } }
        });
        var saved = JsonSerializer.Deserialize<NativeEdit>(json, options)!.Apply(doc);
        AssertRank(saved, "Top", 32767);
        Assert.Equal(Payload(Rank(design, 32767)), Payload(saved));
        var restored = Order.SetOrder(saved, "Bottom", new() { RankCount = 1 });
        Assert.Equal(Payload(original), Payload(restored));
    }

    [Fact]
    public async Task AnInnerRankUsesItsOwnSummaryAndRestartsForEachOuterGroup()
    {
        var design = ReportDocument.Open(Report(false)).InsertGroup(new("", "ledger.id", "Ascending", "ledger.amount"));
        var saved = Order.SetOrder(Rank(design, 2, level: 1), "Bottom", new() { RankCount = 1 }, level: 1);
        var groups = ReportDocument.Open(saved).Layout.Groups;
        Assert.Null(groups[0].EditableRankCount);
        Assert.Equal("Ascending", groups[0].Order);
        Assert.Equal(1, groups[1].EditableRankCount);
        Assert.Equal("Bottom 1", groups[1].Order);
        Assert.Equal(Payload(Rank(design, 1, bottom: true, level: 1)), Payload(saved));
        var rows = Rows([("North", 1, 10m), ("North", 2, 20m), ("South", 3, 25m), ("South", 4, 15m), ("South", 4, 11m)]);
        Assert.Equal("North 1 10.00 30.00 South 3 25.00 51.00", string.Join(" ", await Lines(saved, rows)));
    }

    [Fact]
    public void AnOuterCountCannotBorrowTheInnerGroupsSummarySort()
    {
        var design = ReportDocument.Open(Report(false)).InsertGroup(new("", "ledger.id", "Ascending", "ledger.amount"));
        // Both summaries have the same caption. Only the inner one has a sort.
        var report = Rank(Rank(design, 1, level: 1), 2, sorted: false);
        var outer = ReportDocument.Open(report).Layout.Groups[0];
        Assert.Null(outer.EditableRankCount);
        Assert.ThrowsAny<ArgumentException>(() => Order.SetOrder(report, "Bottom", new() { RankCount = 3 }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(32768)]
    [InlineData(65537)]
    public void ACountIsRequiredAndCannotWrapOrRemoveTheLimit(int? count)
    {
        var report = Rank(Report(false), 2);
        Assert.ThrowsAny<ArgumentException>(() => Order.SetOrder(report, "Top", new() { RankCount = count }));
    }

    [Fact]
    public void ARequestCannotReplaceTheRankOrChangeOtherOptions()
    {
        var report = Rank(Report(false), 2, others: "The rest");
        var doc = ReportDocument.Open(report);
        var group = Assert.Single(doc.Layout.Groups);
        void Refused(string order, GroupOrderDetails? details = null) =>
            Assert.ThrowsAny<ArgumentException>(() => doc.SetGroupOrder(new("", group.Id, order, details)));

        Refused("Bottom");
        Refused("Bottom 1", new() { RankCount = 1 });
        Refused("Ascending");
        Refused("Formula", new() { Formula = "crDescendingOrder" });
        Refused("Specified", Order.Named("Separate", Order.Group("North", "Equal", "North")));
        Refused("Bottom", new() { RankCount = 1, Formula = "crAscendingOrder" });
        Refused("Bottom", new() { RankCount = 1, Others = "Discard" });
        Refused("Top", new() { RankCount = 2, OthersName = "Changed" });
        Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() { GroupOrders = { [group.Id] = "Descending" } }));
    }

    [Fact]
    public void APlainGroupCanAcquireALimitButAnExistingSortOfAllGroupsCannot()
    {
        var design = Report(false);
        var ranked = Order.SetOrder(design, "Bottom", new() { RankCount = 1 });
        Assert.Equal(Payload(Rank(design, 1, bottom: true)), Payload(ranked));
        AssertRankRefused(Rank(design, 0));
        AssertRankRefused(Rank(design, 0, bottom: true, others: "The rest"));
    }

    [Fact]
    public void AnUnpairedOrAmbiguousRankIsReadOnly()
    {
        var design = Report(false);
        AssertRankRefused(TopNPrintTests.Rank(design, 2));
        AssertRankRefused(Rank(design, 2, sorted: false));
        AssertRankRefused(Rank(design, 2, caption: "Sum of ledger.id"));
        AssertRankRefused(Rank(Rank(design, 2), 2, bottom: true));
        AssertRankRefused(Rank(design, 32768));
    }

    [Theory]
    [InlineData(1, 4)] // Unknown direction
    [InlineData(2, 1)] // Missing summary slot
    public void AReadableCaptionAloneCannotAuthorizeAnEdit(int fromEnd, int value)
    {
        var report = Rank(Report(false), 2);
        var payload = Payload(report);
        var sort = Assert.Single(TslvReader.ReadAll(payload), r => r.Tag == 41);
        payload[sort.StreamOffset + 8 + sort.Data.Length - fromEnd] = (byte)(41 ^ value);
        AssertRankRefused(ReplaceContents(report, "", stored => ContentsCodec.Encode(payload, stored)));
    }

    [Fact]
    public void ASecondOwnerBeforeTheFooterPreventsRankChanges()
    {
        var design = Rank(Report(false), 3);
        var file = ReplaceContents(design, "", stored =>
        {
            var payload = ContentsCodec.Decode(stored);
            var records = TslvReader.ReadAll(payload);
            int pair = records.FindIndex(r => r.Tag == 136);
            int footer = records.FindIndex(pair, r => r.Tag == 153);
            int start = records.FindLastIndex(footer, r => r.Tag == 138);
            // A second area-pair code assigns the footer to a nonexistent group.
            var owner = NativeControlWriter.Frame(155, [3, 0, 1]);
            int at = records[start].StreamOffset;
            return ContentsCodec.Encode([.. payload[..at], .. owner, .. payload[at..]], stored);
        });

        var doc = ReportDocument.Open(file);
        Assert.Contains(doc.Layout.Sections, s => s.Name == "Group header 0");
        Assert.Contains(doc.Layout.Sections, s => s.Name == "Group footer 1");
        AssertRankRefused(file);
        Assert.Equal(file, doc.SaveDesign(new()));
    }

    private static void AssertRankRefused(byte[] report)
    {
        var doc = ReportDocument.Open(report);
        var group = Assert.Single(doc.Layout.Groups);
        Assert.Null(group.EditableRankCount);
        Assert.ThrowsAny<ArgumentException>(() => doc.SetGroupOrder(new("", group.Id, "Bottom", new() { RankCount = 1 })));
    }
}
