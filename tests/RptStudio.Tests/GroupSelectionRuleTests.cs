using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.TopNPrintTests;

namespace RptStudio.Tests;

// Which groups a group selection takes, and how it adds amounts.
public class GroupSelectionRuleTests
{
    private const string Amount = "ledger.amount";

    private static JsonElement Ledger(params (string? Region, int Id, decimal Amount)[] rows) => Rows(rows);

    // A group on the region and one on the id in it, with the selection.
    private static byte[] Nested(string selection) => Select(ReportDocument.Open(Report(false)).InsertGroup(new("", "ledger.id", "Ascending", Amount)), "Group selection", selection);

    // East has the ids 1 and 2, West 3 and 4. The selection decides about each id, and the total of a region counts both.
    [Theory]
    [InlineData("{ledger.id} = 1", "East 1 10.00 30.00")]
    [InlineData("{ledger.id} = 2", "East 2 20.00 30.00")]
    [InlineData("{ledger.id} <> 1", "East 2 20.00 30.00 West 3 40.00 4 80.00 120.00")]
    [InlineData("{ledger.region} = \"East\" And {ledger.id} = 2", "East 2 20.00 30.00")]
    [InlineData("{ledger.region} = \"West\"", "West 3 40.00 4 80.00 120.00")]
    [InlineData("{@Second}", "East 2 20.00 30.00")]
    [InlineData("{@Again} And {ledger.region} = \"East\"", "East 2 20.00 30.00")]
    [InlineData("{ledger.id} = 2 Or Sum({ledger.amount}, {ledger.region}) > 100", "East 2 20.00 30.00 West 3 40.00 4 80.00 120.00")]
    public async Task ASelectionOnTheFieldOfAnInnerGroupDecidesAboutThatGroup(string selection, string expected)
    {
        byte[] report = Script(Script(Nested("True"), "Second", "{ledger.id} = 2"), "Again", "{@Second}");
        Assert.Equal(expected, string.Join(" ", await Lines(Select(report, "Group selection", selection), Ledger(("East", 1, 10m), ("East", 2, 20m), ("West", 3, 40m), ("West", 4, 80m)))));
    }

    // A formula with a summary has a value for each group, also behind another formula.
    [Theory]
    [InlineData("{@Total} >= 100", "West 120.00")]
    [InlineData("{@Double} < 100", "East 30.00")]
    [InlineData("{@Share} > 0.5", "West 120.00")]
    [InlineData("{@Total} >= 100 And Count({ledger.id}, {ledger.region}) = 2", "West 120.00")]
    [InlineData("\"Sum({ledger.amount}, {ledger.region})\" <> \"\" And {@Total} >= 100 // Sum({ledger.amount}, {ledger.region})", "West 120.00")]
    [InlineData("{@Owner's} And Sum({ledger.amount}, {ledger.region}) >= 100", "West 120.00")]
    public async Task ASelectionReadsAFormulaWithASummary(string selection, string expected)
    {
        byte[] report = Script(Report(false), "Owner's", "True");
        report = Script(Script(Script(report, "Total", "Sum({ledger.amount}, {ledger.region})"), "Double", "{@Total} * 2"), "Share", "{@Total} / Sum({ledger.amount})");
        Assert.Equal(expected, string.Join(" ", await Lines(Select(report, "Group selection", selection), Ledger(("East", 1, 10m), ("East", 2, 20m), ("West", 3, 40m), ("West", 4, 80m)))));
    }

    // The group of each id has a name of its own.
    [Fact]
    public async Task ASelectionReadsAFormulaWithTheTotalOfANamedGroup()
    {
        byte[] report = GroupOrderPrintTests.SetOrder(Select(Script(Nested("True"), "Total", "Sum({ledger.amount}, {ledger.id})"), "Group selection", "{@Total} >= 20"), "Specified",
            GroupOrderPrintTests.Named("Separate", GroupOrderPrintTests.Group("Ten", "Equal", "1"), GroupOrderPrintTests.Group("Twenty", "Equal", "2")), 1);
        Assert.Equal("East Twenty 20.00 30.00", string.Join(" ", await Lines(report, Ledger(("East", 1, 10m), ("East", 2, 20m)))));
    }

    // The rows leave out a column that has no value in any record.
    [Fact]
    public async Task ASelectionReadsAGroupWithoutAColumn()
    {
        var rows = JsonSerializer.SerializeToElement(new { parameters = new { }, rows = new[] { ("East", 10m), ("West", 20m) }
            .Select(r => new Dictionary<string, object?> { ["ledger.region"] = r.Item1, ["ledger.amount"] = r.Item2 }) });
        var print = await PrintedReport.RenderAsync(Nested("IsNull({ledger.id}) And {ledger.region} = 'West'"), rows);
        Assert.StartsWith("The rows have no column for ledger.id.", Assert.Single(print.Warnings));
        string text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Contains("West", text);
        Assert.DoesNotContain("East", text);
    }

    // Ids below 10 are debits. Books that balance print, and "Open" lacks 0.01.
    [Theory]
    [InlineData("Sum({@Debit}, {ledger.region}) = Sum({@Credit}, {ledger.region})", "Even Tens Thirds")]
    [InlineData("Sum({@Debit}, {ledger.region}) - Sum({@Credit}, {ledger.region}) = 0", "Even Tens Thirds")]
    [InlineData("Sum({@Debit}, {ledger.region}) <> Sum({@Credit}, {ledger.region})", "Open")]
    [InlineData("Sum({ledger.amount}, {ledger.region}) = Sum({@Copy}, {ledger.region})", "Even Open Tens Thirds")]
    [InlineData("Sum({@Debit}, {ledger.region}) = 0.3", "Even Open")]
    [InlineData("Average({@Debit}, {ledger.region}) <= 0.05 And {ledger.region} = \"Tens\"", "Tens")]
    public async Task AmountsAddUpExactly(string selection, string expected)
    {
        byte[] report = Script(Script(Script(Report(false), "Debit", "If {ledger.id} < 10 Then {ledger.amount} Else 0"), "Credit", "If {ledger.id} >= 10 Then {ledger.amount} Else 0"), "Copy", "{ledger.amount}");
        var rows = new List<(string? Region, int Id, decimal Amount)> { ("Even", 1, 0.1m), ("Even", 2, 0.2m), ("Even", 10, 0.3m), ("Open", 1, 0.1m), ("Open", 2, 0.2m), ("Open", 10, 0.29m) };
        rows.AddRange(Enumerable.Repeat(("Tens", 1, 0.1m), 10).Append(("Tens", 10, 1m)).Concat(Enumerable.Repeat(("Tens", 11, 0m), 9)).Select(r => ((string?)r.Item1, r.Item2, r.Item3)));
        rows.AddRange([("Thirds", 1, 33.33m), ("Thirds", 2, 33.33m), ("Thirds", 3, 33.34m), ("Thirds", 10, 100m)]);
        Assert.Equal(expected, string.Join(" ", (await Lines(Select(report, "Group selection", selection), Rows(rows))).Where(l => char.IsLetter(l[0]))));
    }

    [Theory]
    [InlineData(new[] { 0.1, 0.2 }, 0.3)]
    [InlineData(new[] { 0.7, 0.7, 0.7 }, 2.1)]
    [InlineData(new[] { 0.1, 0.2, -0.3 }, 0.0)]
    [InlineData(new[] { 1.0 / 3, 1.0 / 3, 1.0 / 3 }, 1.0)] // As doubles add up
    [InlineData(new[] { -1.0 / 3, 100000000000.01, 1.0 / 3, -100000000000.0 }, 0.01)]
    [InlineData(new[] { 9007199254740992.0, -9007199254740990.0 }, 2.0)]
    [InlineData(new[] { 1e15, -5e14, -5e14, 0.01 }, 0.01)]
    [InlineData(new[] { 1000000000000001.0, -1000000000000000.0, 0.01 }, 1.01)]
    [InlineData(new[] { 1000000000000001.0, -1000000000000000.5, 0.01 }, 0.51)]
    [InlineData(new[] { 1000000000000010000.0, -1000000000000000000.0, -10000.0 }, 0.0)]
    [InlineData(new[] { 1e300, -1e300, 1e-300 }, 1e-300)]
    [InlineData(new[] { 1e-20, 1.0 }, 1.0)]
    public void ASumOfAmountsIsTheNearestDouble(double[] numbers, double expected)
    {
        var sum = new ExactSum();
        foreach (double number in numbers) sum.Add(number);
        Assert.Equal(expected, sum.Total);
    }

    [Theory]
    [InlineData(new[] { 0.7, 0.7, 0.7 }, 0.7)]
    [InlineData(new[] { 7.89, 7.89, 7.89 }, 7.89)]
    [InlineData(new[] { 1e-28, 0.0 }, 5e-29)]
    [InlineData(new[] { 1.0, 0.0, 0.0 }, 1.0 / 3)]
    public void AnAverageIsTheNearestDouble(double[] numbers, double expected)
    {
        var sum = new ExactSum();
        foreach (double number in numbers) sum.Add(number);
        Assert.Equal(expected, sum.Average(numbers.Length));
    }
}
