using System.Globalization;
using System.Text.Json;
using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

/// <summary>
/// Running totals whose condition formula compares a formula field with its value on the record
/// before. The report and its rows are invented, and the values are worked out by hand. No Crystal
/// print of these conditions exists. The neighbors follow the rules that the format formulas use.
/// </summary>
public sealed class RunningTotalNeighborConditionTests
{
    // The amounts are powers of two in most tests, so that a sum names the records it adds.
    private static readonly int[] Slots = [1, 1, 2, 2, 1], Powers = [1, 2, 4, 8, 16];

    private static ReportDocument Report(params (string Name, string Type, string Text)[] formulas)
    {
        var doc = Open(ReportDocument.CreateFromTable("shift", [new("slot", TableColumnType.Number), new("amount", TableColumnType.Number)]));
        foreach (var (name, type, text) in formulas) doc = Open(doc.SetScript(new("", name, "Crystal", type, text)));
        return doc;
    }

    private static ReportDocument Total(ReportDocument doc, string function, RunningTotalWhen? reset = null, RunningTotalWhen? evaluate = null) =>
        Place(Open(doc.InsertRunningTotal(new("", "Total", "shift.amount", function, Evaluate: evaluate, Reset: reset))), "Details", "TotalField", "#Total", "Running total", 0);

    private static Task<(string Values, IReadOnlyList<string> Warnings)> Print(ReportDocument doc, int[] slots, int[] amounts, bool child = false) =>
        PrintSlots(doc, slots.Select(slot => (int?)slot), amounts, child);

    private static async Task<(string Values, IReadOnlyList<string> Warnings)> PrintSlots(ReportDocument doc, IEnumerable<int?> slots, int[] amounts, bool child)
    {
        var rows = slots.Zip(amounts, (slot, amount) => new Dictionary<string, object?> { ["shift.slot"] = slot, ["shift.amount"] = amount }).ToArray();
        if (child)
        {
            var main = Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Number)]));
            doc = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 11000, 6000)) { ReportName = "Lines.rpt", Report = doc.SaveDesign(new()) }));
        }
        var (text, warnings) = await PrintAsync(doc.SaveDesign(new()), child
            ? JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = rows } })
            : JsonSerializer.SerializeToElement(new { rows }));
        return (string.Join(" ", text.Split('\n')), warnings);
    }

    // The mark changes on the third record and on the fifth. The sum starts over there, before it adds the record.
    [Theory]
    [InlineData("Number", "{shift.slot} * 10")]
    [InlineData("Currency", "CCur({shift.slot})")]
    [InlineData("String", "ToText({shift.slot}, 0)")]
    [InlineData("Date", "Date(2026, 3, {shift.slot})")]
    [InlineData("Time", "Time({shift.slot}, 0, 0)")]
    [InlineData("DateTime", "DateTime(2026, 3, {shift.slot}, 8, 30, 0)")]
    public async Task ATotalStartsOverWhenAFormulaOfAnyTypeChanges(string type, string mark)
    {
        foreach (var reset in new RunningTotalWhen[]
            { new() { Formula = "{@Mark} <> Previous({@Mark})", Syntax = "Crystal" }, new() { Formula = "formula = {@Mark} <> PreviousValue({@Mark})", Syntax = "Basic" } })
        {
            var doc = Total(Report(("Mark", type, mark)), "Sum", reset: reset);
            foreach (bool child in new[] { false, true })
            {
                var (values, warnings) = await Print(doc, Slots, Powers, child);
                Assert.Empty(warnings);
                Assert.Equal("1.00 3.00 4.00 12.00 16.00", values);
            }
        }
    }

    // The amount falls on the second record and on the last one, so the direction is 0 1 0 0 1. Its formula reads a neighbor of its own.
    [Fact]
    public async Task ANeighborCanBeAFormulaThatReadsANeighbor()
    {
        var doc = Total(Report(("Falls", "Number", "If PreviousIsNull({shift.amount}) Then 0 Else If {shift.amount} < Previous({shift.amount}) Then 1 Else 0")), "Sum",
            reset: new() { Formula = "{@Falls} <> Previous({@Falls})", Syntax = "Crystal" });
        var (values, warnings) = await Print(doc, Slots, [5, 3, 4, 6, 2]);
        Assert.Empty(warnings);
        Assert.Equal("5.00 3.00 4.00 10.00 2.00", values);
    }

    // The first record has none before it. It starts a run, as do the third and the fifth.
    [Fact]
    public async Task ATotalCountsTheRunsOfAFormula()
    {
        var doc = Total(Report(("Mark", "Date", "Date(2026, 3, {shift.slot})"), ("Starts", "Boolean", "PreviousIsNull({@Mark}) Or {@Mark} <> Previous({@Mark})")), "Count",
            evaluate: new() { Formula = "{@Starts}", Syntax = "Crystal" });
        var (values, warnings) = await Print(doc, Slots, Powers);
        Assert.Empty(warnings);
        Assert.Equal("1 1 2 2 3", values);
    }

    // The slots are 1, 1, none and 2. A report that converts database nulls reads the third as 0, on its own record and beside another.
    // The first record still has none before it, and the last one none after it. A reset is not asked on the first record.
    [Theory]
    [InlineData("{shift.slot} <> Previous({shift.slot})", true, "1.00 3.00 7.00 15.00", "1.00 3.00 4.00 8.00")]
    [InlineData("PreviousIsNull({shift.slot})", false, "1.00 1.00 1.00 9.00", "1.00 1.00 1.00 1.00")]
    [InlineData("{shift.amount} = 1 Or NextIsNull({shift.slot})", false, "1.00 3.00 3.00 11.00", "1.00 1.00 1.00 9.00")]
    // The formula field reads the slot before. It is 0 on the last record only with the conversion, which the third record then adds.
    [InlineData("{shift.amount} = 1 Or Next({@Back}) = 0", false, "1.00 1.00 1.00 1.00", "1.00 1.00 5.00 5.00")]
    public async Task ANullOnTheRecordBesideFollowsTheReportsConversion(string condition, bool reset, string stored, string converted)
    {
        var when = new RunningTotalWhen { Formula = condition, Syntax = "Crystal" };
        var doc = Total(Report(("Back", "Number", "If PreviousIsNull({shift.slot}) Then 9 Else Previous({shift.slot})")), "Sum",
            reset: reset ? when : null, evaluate: reset ? null : when);
        foreach (var (report, expected) in new[] { (doc, stored), (Open(GroupOrderPrintTests.ConvertNulls(doc.SaveDesign(new()))), converted) })
            foreach (bool child in new[] { false, true })
            {
                var (values, warnings) = await PrintSlots(report, [1, 1, null, 2], [1, 2, 4, 8], child);
                Assert.Empty(warnings);
                Assert.Equal(expected, values);
            }
    }

    // The formula engine has a limit for one request. The loop stays under it on one record, and sixty records reach it together.
    [Theory]
    [InlineData("{@Slow} <> Previous({@Slow})", 30)]
    // No record takes the branch that reads the formula.
    [InlineData("If {shift.amount} = 9 Then Previous({@Slow}) = 1 Else False", 60)]
    public async Task ManyRecordsWithAHeavyNeighborAreEvaluatedInParts(string condition, int run)
    {
        var doc = Total(Report(("Slow", "Number", "Local NumberVar i := 0; While i < 5000 Do i := i + 1; {shift.slot}")), "Sum",
            reset: new() { Formula = condition, Syntax = "Crystal" });
        int[] slots = [.. Enumerable.Range(0, 60).Select(i => i < 30 ? 1 : 2)];
        var requested = slots.Select(slot => JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["shift.slot"] = slot })).ToArray();
        var limit = Assert.ThrowsAny<Exception>(() => FormulaEngine.EvaluateRows(requested, doc.Layout.Formulas, [new("slow", new("{@Slow}"))], PrintClock.Read(), false));
        Assert.True(FormulaEngine.ReachedLimit(limit));

        var (values, warnings) = await Print(doc, slots, [.. slots.Select(_ => 1)]);
        Assert.Empty(warnings);
        Assert.Equal(string.Join(" ", slots.Select((_, i) => (i % run + 1).ToString("0.00", CultureInfo.InvariantCulture))), values);
    }

    // Subscripts start at one. Only the following record reads the invalid zeroth character.
    [Fact]
    public async Task AFormulaThatFailsOnTheRecordBeforeWarns()
    {
        var doc = Total(Report(("Letter", "String", "\"ab\"[{shift.slot}]")), "Sum", reset: new() { Formula = "Previous({@Letter}) = \"b\"", Syntax = "Crystal" });
        var (values, warnings) = await Print(doc, [1, 2, 1, 1, 0], Powers);
        Assert.Empty(warnings);
        Assert.Equal("1.00 3.00 4.00 12.00 28.00", values);

        (_, warnings) = await Print(doc, [1, 2, 1, 0, 1], Powers);
        Assert.Equal(["#Total: print preview cannot compute this running total from a value it cannot read or a formula that fails."], warnings);
    }
}
