using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;
using static RptStudio.Tests.TopNPrintTests;

namespace RptStudio.Tests;

public sealed class NativeRankOwnershipTests
{
    private static byte[] RankedGroups()
    {
        var nested = ReportDocument.Open(Report(false)).InsertGroup(new("", "ledger.id", "Ascending", "ledger.amount"));
        var printed = ReportDocument.Open(nested).SetScript(new("", "Printed", "Crystal", "Number", "WhilePrintingRecords; PageNumber"));
        var report = ReportDocument.Open(printed).SetScript(new("", "NextPage", "Crystal", "Number", "{@Printed} + 1"));
        // Both groups rank by the same field. Move the two appended sorts into the counted block.
        return ReplaceContents(Rank(Rank(report, 2), 3, bottom: true, level: 1), "", stored =>
        {
            var payload = ContentsCodec.Decode(stored);
            var records = TslvReader.ReadAll(payload);
            payload[records.Single(r => r.Tag == 102).StreamOffset + 8 + 40] = 2 ^ 102;
            int band = records.First(r => r.Tag == 132).StreamOffset;
            int sorts = records.First(r => r.Tag == 41).StreamOffset;
            return ContentsCodec.Encode([.. payload[..band], .. payload[sorts..], .. payload[band..sorts]], stored);
        });
    }

    [Theory]
    [InlineData(0, 0)] // Outer group
    [InlineData(3, 1)] // Chart
    public void ACaptionWithTheWrongOwnerProtectsBothRankings(int kind, int level)
    {
        var broken = ReplaceContents(RankedGroups(), "", stored =>
        {
            var payload = ContentsCodec.Decode(stored);
            var inner = TslvReader.ReadAll(payload).Last(r => r.Tag == 121);
            Assert.Equal(new byte[] { 0, 0, 1 }, inner.Data[^8..^5]);
            int owner = inner.StreamOffset + 8 + inner.Data.Length - 8;
            payload[owner] = (byte)(kind ^ 121);
            payload[owner + 2] = (byte)(level ^ 121);
            return ContentsCodec.Encode(payload, stored);
        });
        var doc = ReportDocument.Open(broken);
        Assert.Equal(["Top 2", "Bottom 3"], doc.Layout.Groups.Select(g => g.Order));
        Assert.All(doc.Layout.Groups, group =>
        {
            Assert.Null(group.EditableRankCount);
            Assert.Throws<ArgumentException>(() => doc.SetGroupOrder(new("", group.Id, "Top", new() { RankCount = 4 })));
        });
        Assert.Equal(broken, doc.SaveDesign(new()));
    }

    [Fact]
    public void InnerRankChangesOnlyItsCountAndSummaryDirectionWithASavedPrintFormula()
    {
        var original = RankedGroups();
        var doc = ReportDocument.Open(original);
        var change = new GroupOrderChange("", doc.Layout.Groups[1].Id, "Top", new() { RankCount = 32767 });
        var saved = doc.SetGroupOrder(change);
        var reopened = ReportDocument.Open(saved);
        Assert.Equal(["Top 2", "Top 32767"], reopened.Layout.Groups.Select(g => g.Order));
        Assert.Equal(32767, reopened.Layout.Groups[1].EditableRankCount);
        Assert.Equal(saved, reopened.SetGroupOrder(change));

        var expected = Payload(original);
        var records = TslvReader.ReadAll(expected);
        var inner = records.Last(r => r.Tag == 229);
        inner.ReadMutf8String(0, out int name);
        inner.ReadMutf8String(name + 6, out int others);
        int count = inner.StreamOffset + 8 + name + 6 + others;
        expected[count] = 0x7f ^ 229;
        expected[count + 1] = 0xff ^ 229;
        var sort = records.Last(r => r.Tag == 41);
        expected[sort.StreamOffset + 8 + sort.Data.Length - 1] = 1 ^ 41;
        Assert.Equal(expected, Payload(saved));
    }
}
