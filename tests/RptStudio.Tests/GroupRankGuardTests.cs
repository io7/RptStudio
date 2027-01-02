using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class GroupRankGuardTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASecondOwnerBeforeTheFooterPreventsRankChanges(bool ranked)
    {
        var plain = ReportDocument.Open(TopNPrintTests.Report(false)).SetRecordSort(new("", "Add", "ledger.id"));
        var design = ranked ? GroupOrderPrintTests.SetOrder(plain, "Top", new() { RankCount = 3 }) : plain;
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
        var group = Assert.Single(doc.Layout.Groups);
        Assert.Contains(doc.Layout.Sections, s => s.Name == "Group header 0");
        Assert.Contains(doc.Layout.Sections, s => s.Name == "Group footer 1");
        Assert.Null(group.RankField);
        Assert.False(group.CanRemoveRank);
        Assert.Null(group.EditableRankCount);
        Assert.ThrowsAny<ArgumentException>(() => doc.SetGroupOrder(new("", group.Id, "Bottom", new() { RankCount = 2 })));
        Assert.ThrowsAny<ArgumentException>(() => doc.SetGroupOrder(new("", group.Id, "Unranked")));
        Assert.Equal(file, doc.SaveDesign(new()));
    }
}
