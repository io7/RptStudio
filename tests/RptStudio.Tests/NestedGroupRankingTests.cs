using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;
using Order = RptStudio.Tests.GroupOrderPrintTests;

namespace RptStudio.Tests;

/// <summary>Creates and removes the rankings of two nested groups. Region ranks by its sum of amount and branch by its sum
/// of tax, and the two fields give different winners. The expected numbers come from a calculation by hand, not from Crystal.</summary>
public sealed class NestedGroupRankingTests
{
    private const int Outer = 0, Inner = 1;

    // Region: amount North 50, South 81, West 35, and tax 16, 15, 57.
    // Branch tax: Ash 3, Birch 9, Cedar 4, Dune 6, Elm 1, Fir 8, Gale 27, Ivy 30.
    private static readonly (string Region, string Branch, int Id, int Amount, int Tax)[] Records =
    [
        ("North", "Ash", 12, 10, 1), ("South", "Dune", 5, 60, 2), ("West", "Gale", 9, 10, 7), ("North", "Birch", 2, 5, 9),
        ("South", "Elm", 7, 10, 1), ("North", "Ash", 1, 30, 2), ("West", "Ivy", 11, 5, 30), ("South", "Fir", 10, 1, 8),
        ("North", "Cedar", 6, 5, 4), ("South", "Dune", 4, 10, 4), ("West", "Gale", 8, 20, 20)
    ];

    private static async Task<string> Print(byte[] report) => string.Join(" ", await Order.Lines(report, JsonSerializer.SerializeToElement(new
    {
        rows = Records.Select(r => new Dictionary<string, object>
        {
            ["ledger.region"] = r.Region, ["ledger.branch"] = r.Branch, ["ledger.id"] = r.Id, ["ledger.amount"] = r.Amount, ["ledger.tax"] = r.Tax
        }),
        parameters = new { }
    })));

    private static byte[] Table() => ReportDocument.CreateFromTable("ledger",
        [new("id", TableColumnType.Integer), new("region", TableColumnType.Text), new("branch", TableColumnType.Text),
            new("amount", TableColumnType.Number), new("tax", TableColumnType.Number)]);

    private static byte[] Group(byte[] report, string field, string? sum) => ReportDocument.Open(report).InsertGroup(new("", field, "Ascending", sum));

    private static byte[] Sort(byte[] report, string field) => ReportDocument.Open(report).SetRecordSort(new("", "Add", field));

    // The pool has the sums in the order in which they were added. With innerFirst, that is the reverse of the group order.
    private static byte[] Design(bool innerFirst = false)
    {
        byte[] report = Group(Group(Table(), "ledger.region", innerFirst ? null : "ledger.amount"), "ledger.branch", "ledger.tax");
        if (innerFirst) report = ReportDocument.Open(report).InsertGroupSummary(new(":g0", "ledger.amount", "Sum"));
        report = ReportDocument.Open(report).InsertGroupSummary(new(":g0", "ledger.amount", "Sum", WholeReport: true));
        return TopNPrintTests.Place(report);
    }

    private static byte[] Rank(byte[] report, int level, string direction, int count) => Order.SetOrder(report, direction, new() { RankCount = count }, level);

    private static byte[] Unrank(byte[] report, int level) => Order.SetOrder(report, "Unranked", level: level);

    // Each stored sort: its name, its kind (0 a field, 2 a summary), its slot and its direction.
    private static string[] Sorts(byte[] report) => TslvReader.ReadAll(Payload(report)).Where(r => r.Tag == 41).Select(r =>
    {
        string? name = r.ReadMutf8String(0, out int at);
        return $"{name} {r.Data[at]} {r.ReadInt16BE(at + 1)} {r.Data[at + 3]}";
    }).ToArray();

    // The numbers of detail sorts and of summary sorts in the page setup.
    private static int[] SortCounts(byte[] report)
    {
        var setup = TslvReader.ReadAll(Payload(report)).Single(r => r.Tag == 102);
        return [setup.ReadInt16BE(37), setup.ReadInt16BE(39)];
    }

    // The N in the condition of each group.
    private static int[] Counts(byte[] report) => TslvReader.ReadAll(Payload(report)).Where(r => r.Tag == 229).Select(r =>
    {
        r.ReadMutf8String(0, out int field);
        r.ReadMutf8String(field + 6, out int others);
        return r.ReadInt16BE(field + 6 + others);
    }).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EachRankingNamesTheSumOfItsOwnGroupAndFollowsTheDetailSort(bool innerFirst)
    {
        byte[] design = Sort(Design(innerFirst), "ledger.id");
        var plain = ReportDocument.Open(design).Layout.Groups;
        Assert.Equal(["ledger.amount", "ledger.tax"], plain.Select(g => g.RankField));
        Assert.Equal(["ledger.id 0 0 0"], Sorts(design));

        // The sort of the outer group goes before the one that is there already.
        byte[] ranked = Rank(Rank(design, Inner, "Bottom", 1), Outer, "Top", 2);
        int outerSlot = innerFirst ? 1 : 0;
        Assert.Equal(["ledger.id 0 0 0", $"Sum of ledger.amount 2 {outerSlot} 1", $"Sum of ledger.tax 2 {1 - outerSlot} 0"], Sorts(ranked));
        Assert.Equal(new[] { 1, 2 }, SortCounts(ranked));
        Assert.Equal(new[] { 2, 1 }, Counts(ranked));

        var layout = ReportDocument.Open(ranked).Layout;
        Assert.All(layout.Groups, g => Assert.True(g.CanRemoveRank));
        Assert.Equal(new int?[] { 2, 1 }, layout.Groups.Select(g => g.EditableRankCount));
        Assert.Equal(["Summary ledger.region Top 2 Sum of ledger.amount", "Summary ledger.branch Bottom 1 Sum of ledger.tax", "Database ledger.id Ascending"],
            layout.RecordSorts!.Keys.Select(k => $"{k.Kind} {k.Field} {k.Direction} {k.RankedBy}".TrimEnd()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheOrderOfTheEditsDoesNotChangeTheFileAndRemovalRestoresEachStep(bool innerFirst)
    {
        byte[] bare = Design(innerFirst), design = Sort(bare, "ledger.id");
        byte[] outer = Rank(design, Outer, "Top", 2), inner = Rank(design, Inner, "Bottom", 1);
        byte[] both = Rank(outer, Inner, "Bottom", 1);
        Assert.Equal(Payload(both), Payload(Rank(inner, Outer, "Top", 2)));
        // The detail sort goes before both rankings, also when it comes last or between them.
        Assert.Equal(Payload(both), Payload(Sort(Rank(Rank(bare, Outer, "Top", 2), Inner, "Bottom", 1), "ledger.id")));
        Assert.Equal(Payload(both), Payload(Rank(Sort(Rank(bare, Inner, "Bottom", 1), "ledger.id"), Outer, "Top", 2)));

        // An edit of one ranking is the same as creating it with that N.
        Assert.Equal(Payload(Rank(outer, Inner, "Top", 257)), Payload(Rank(both, Inner, "Top", 257)));
        Assert.Equal(Payload(Rank(inner, Outer, "Bottom", 32767)), Payload(Rank(both, Outer, "Bottom", 32767)));

        Assert.Equal(Payload(inner), Payload(Unrank(both, Outer)));
        Assert.Equal(Payload(outer), Payload(Unrank(both, Inner)));
        Assert.Equal(Payload(design), Payload(Unrank(Unrank(both, Outer), Inner)));
        Assert.Equal(Payload(design), Payload(Unrank(Unrank(both, Inner), Outer)));
    }

    // The detail sort on the field of the inner group has the direction of that group.
    [Fact]
    public void ADetailSortOnTheInnerFieldKeepsItsDirection()
    {
        byte[] sorted = Sort(Sort(Table(), "ledger.branch"), "ledger.id");
        byte[] design = Group(Group(sorted, "ledger.region", "ledger.amount"), "ledger.branch", "ledger.tax");
        design = Order.SetOrder(design, "Descending", level: Inner);
        string[] details = ["ledger.branch 0 2 1", "ledger.id 0 0 0"];
        Assert.Equal(details, Sorts(design));

        byte[] ranked = Rank(Rank(design, Outer, "Bottom", 3), Inner, "Top", 4);
        Assert.Equal([.. details, "Sum of ledger.amount 2 0 0", "Sum of ledger.tax 2 1 1"], Sorts(ranked));
        Assert.Equal(new[] { 2, 2 }, SortCounts(ranked));
        byte[] restored = Unrank(Unrank(ranked, Outer), Inner);
        Assert.Equal(Payload(design), Payload(restored));
        Assert.Equal(["Ascending", "Descending"], ReportDocument.Open(restored).Layout.Groups.Select(g => g.Order));
    }

    // The total of a region counts the branches that are left out, and the total of the report counts every record.
    [Theory]
    [InlineData("Top", 2, "Bottom", 1, "South Elm 7.00 1.00 81.00 North Ash 1.00 12.00 3.00 50.00 166.00")]
    [InlineData("Bottom", 1, "Top", 1, "West Ivy 11.00 30.00 35.00 166.00")]
    [InlineData("Top", 1, "Top", 2, "South Fir 10.00 8.00 Dune 4.00 5.00 6.00 81.00 166.00")]
    public async Task TheInnerRankingRestartsInEachOuterGroupThatPrints(string outer, int outerCount, string inner, int innerCount, string expected)
    {
        foreach (bool innerFirst in new[] { false, true })
            Assert.Equal(expected, await Print(Rank(Rank(Sort(Design(innerFirst), "ledger.id"), Outer, outer, outerCount), Inner, inner, innerCount)));
    }

    [Fact]
    public async Task RemovingOneRankingPrintsAllItsGroupsAndKeepsTheOther()
    {
        byte[] design = Sort(Design(), "ledger.id");
        byte[] both = Rank(Rank(design, Outer, "Top", 2), Inner, "Bottom", 1);
        Assert.Equal("North Ash 1.00 12.00 3.00 50.00 South Elm 7.00 1.00 81.00 West Gale 8.00 9.00 27.00 35.00 166.00", await Print(Unrank(both, Outer)));
        Assert.Equal("South Dune 4.00 5.00 6.00 Elm 7.00 1.00 Fir 10.00 8.00 81.00 North Ash 1.00 12.00 3.00 Birch 2.00 9.00 Cedar 6.00 4.00 50.00 166.00",
            await Print(Unrank(both, Inner)));
    }

    private static void AssertCannotCreate(byte[] report, int level)
    {
        var doc = ReportDocument.Open(report);
        var group = doc.Layout.Groups[level];
        Assert.Null(group.RankField);
        Assert.Throws<ArgumentException>(() => doc.SetGroupOrder(new("", group.Id, "Top", new() { RankCount = 1 })));
    }

    [Fact]
    public void TwoGroupsOnOneFieldCannotGetARanking()
    {
        byte[] single = Group(Table(), "ledger.region", "ledger.amount");
        Assert.Equal("ledger.amount", Assert.Single(ReportDocument.Open(single).Layout.Groups).RankField);
        byte[] repeated = Group(single, "ledger.region", "ledger.tax");
        AssertCannotCreate(repeated, Outer);
        AssertCannotCreate(repeated, Inner);
    }

    [Fact]
    public void AFormulaOrderOfTheInnerGroupLocksTheOuterRankingUntilItIsRemoved()
    {
        var formula = new GroupOrderDetails { Formula = "crDescendingOrder" };
        byte[] design = Design();
        AssertCannotCreate(Order.SetOrder(design, "Formula", formula, Inner), Outer);

        byte[] locked = Order.SetOrder(Rank(design, Outer, "Top", 2), "Formula", formula, Inner);
        Assert.False(ReportDocument.Open(locked).Layout.Groups[Outer].CanRemoveRank);
        Assert.Throws<ArgumentException>(() => Unrank(locked, Outer));
        byte[] restored = Unrank(Order.SetOrder(locked, "Ascending", level: Inner), Outer);
        Assert.Equal(["Ascending", "Ascending"], ReportDocument.Open(restored).Layout.Groups.Select(g => g.Order));
        Assert.Empty(Sorts(restored));
    }

    [Fact]
    public void AGroupCanBeInsertedOnlyWhileNoGroupHasARanking()
    {
        byte[] ranked = Rank(Design(), Outer, "Top", 2);
        Assert.Throws<ArgumentException>(() => Group(ranked, "ledger.id", null));
        Assert.Equal(3, ReportDocument.Open(Group(Unrank(ranked, Outer), "ledger.id", null)).Layout.Groups.Count);
    }
}
