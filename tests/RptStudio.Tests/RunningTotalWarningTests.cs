using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;
using DataSource = Majorsilence.Crystal.Model.DataSource;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

/// <summary>
/// The running totals the print pass cannot compute, or computes from text that is not a number,
/// warn with their names, and their printed values stay as they were (follow-ups R-051 and R-049 of
/// the review of PR #137). Every report is made here: RptStudio's blank report, an invented Stock
/// table and invented rows. RptStudio cannot author a running total, so each test declares its
/// totals on the report model and the layout as the native reader gives them. SP40 printed none of
/// these reports.
/// </summary>
public sealed partial class RunningTotalWarningTests
{
    // Stock rows in print order: no group and no record sort. The preview takes one JSON type for
    // a column, so the bins are text, which the pass reads as the numbers the column declares.
    private static readonly (string Item, double Qty, string Bin)[] Stock =
    [
        ("Alder", 3, "1"), ("Birch", 5, "1"), ("Cedar", 2, "3.000,00"), ("Dogwood", 4, "3"), ("Elm", 6, "3")
    ];

    // A Sum of Stock.Qty that every test prints beside the total under test, so a print shows that
    // the pass ran.
    private static readonly MadeTotal QtySum = new("QtySum", 0, "Stock.Qty", AggregateFunction.Sum);

    // A total the plan cannot compute keeps the converter's expression and warns. Its print is the
    // print of the same report whose layout does not hold the total's definition, which main gives
    // every such total (review of PR #137 at 42a0bb1, L-A): the warning is the only change.
    [Theory]
    // The summarized field is a formula that does not check.
    [InlineData("@Broken", "", 0, 0, "{@Broken}, whose type it cannot tell", true)]
    [InlineData("@Broken", "", 0, 0, "{@Broken}, whose type it cannot tell", false)]
    // The summarized field is neither a field nor a formula of the report.
    [InlineData("Stock.Missing", "", 0, 0, "{Stock.Missing}, whose type it cannot tell", true)]
    // The total starts over on a group the report does not have.
    [InlineData("Stock.Qty", "", 0, 1, "group 1, which the report does not have", true)]
    // The second field of a weighted average is a formula that does not check.
    [InlineData("Stock.Qty", "@Broken", 12, 0, "{@Broken}, whose type it cannot tell", true)]
    public async Task ATotalThePlanCannotComputeWarnsAndPrintsAsBefore(string summarized, string secondary, int operation, int resetGroup,
        string problem, bool beside)
    {
        var total = new MadeTotal("Unplanned", operation, summarized, AggregateFunction.Sum, Secondary: secondary,
            Reset: resetGroup > 0 ? new(2, Group: resetGroup) : new(0));
        MadeTotal[] totals = beside ? [QtySum, total] : [total];
        var (lines, warnings) = await Print(totals, Rows(), planned: totals);
        var (before, beforeWarnings) = await Print(totals, Rows(), planned: beside ? [QtySum] : []);
        Assert.Equal(before, lines);
        if (beside) Assert.Contains(lines, line => line.StartsWith("1 Elm 6 20", StringComparison.Ordinal));
        Assert.Empty(beforeWarnings);
        Assert.Equal(new[] { $"#Unplanned: print preview cannot compute this running total from {problem}." }, warnings);
    }

    // A total that nothing prints or reads needs no value, so it does not warn either.
    [Fact]
    public async Task AnUnprintedTotalThePlanCannotComputeDoesNotWarn()
    {
        var total = new MadeTotal("Unplanned", 0, "@Broken", AggregateFunction.Sum, Placed: false);
        var (_, warnings) = await Print([QtySum, total], Rows(), planned: [QtySum, total]);
        Assert.Empty(warnings);
    }

    // A change-of-field condition on a number field compares the field's text as it is where the
    // text does not read as a number, and warns (review of PR #137 at 42a0bb1, L-B). The counts are
    // the ones the pass computed before this warning.
    [Theory]
    // Cedar's bin is "3.000,00": the count starts over at Cedar, where the text differs from Birch's
    // 1, and again at Dogwood, where 3 differs from the text.
    [InlineData("Number", "Reset", "1", "3.000,00", "1 2 1 1 2")]
    [InlineData("Currency", "Reset", "1", "3.000,00", "1 2 1 1 2")]
    // Only the first record's bin is text: the count starts over at Birch, whose 1 differs from it.
    [InlineData("Number", "Reset", "1.000,00", "3", "1 1 1 2 3")]
    // Counted on a change of bin: Cedar's text differs from Birch's 1, and Dogwood's 3 from the text.
    [InlineData("Number", "Evaluate", "1", "3.000,00", "1 1 2 3 3")]
    public async Task ATextValueInANumberFieldThatChangesWarnsAndKeepsTheComputedValues(string type, string condition, string alderBin, string cedarBin,
        string counts)
    {
        RunningTotalTrigger change = new(1, Field: "Stock.Bin");
        var count = condition == "Reset" ? new MadeTotal("BinCount", 6, "Stock.Item", AggregateFunction.Count, Reset: change)
            : new MadeTotal("BinCount", 6, "Stock.Item", AggregateFunction.Count, Evaluate: change);
        var (lines, warnings) = await Print([QtySum, count], Rows(alderBin: alderBin, cedarBin: cedarBin), bin: type);
        string[] sums = ["3 3", "5 8", "2 10", "4 14", "6 20"];
        Assert.Equal(Stock.Zip(sums, counts.Split(' ')).Select(p => $"1 {p.First.Item} {p.Second} {p.Third}"), Details(lines));
        Assert.Equal(new[] { "#BinCount: print preview tells when {Stock.Bin} changes by comparing text that does not read as a number." }, warnings);
    }

    // Text that reads as a number is compared as that number, without a warning: Cedar's "3"
    // equals Dogwood's 3, so the count starts over only at Cedar.
    [Fact]
    public async Task ANumberFieldThatHoldsReadableTextDoesNotWarn()
    {
        var count = new MadeTotal("BinCount", 6, "Stock.Item", AggregateFunction.Count, Reset: new(1, Field: "Stock.Bin"));
        var (lines, warnings) = await Print([QtySum, count], Rows(cedarBin: "3"));
        Assert.Empty(warnings);
        Assert.Equal(new[] { "1 Alder 3 3 1", "1 Birch 5 8 2", "1 Cedar 2 10 1", "1 Dogwood 4 14 2", "1 Elm 6 20 3" }, Details(lines));
    }

    // A definition whose change-of-field condition names a formula field is read and computed: @Doubled
    // is 2 for the first two records and 6 for the others. The editors do not write such a definition.
    [Theory]
    [InlineData("Reset", "1 2 1 2 3")]
    [InlineData("Evaluate", "1 1 2 2 2")]
    public async Task AStoredChangeOfAFormulaFieldIsComputed(string condition, string counts)
    {
        RunningTotalTrigger change = new(1, Field: "@Doubled");
        var count = condition == "Reset" ? new MadeTotal("DoubledCount", 6, "Stock.Item", AggregateFunction.Count, Reset: change)
            : new MadeTotal("DoubledCount", 6, "Stock.Item", AggregateFunction.Count, Evaluate: change);
        var (lines, warnings) = await Print([QtySum, count], Rows(cedarBin: "3"));
        Assert.Empty(warnings);
        string[] sums = ["3 3", "5 8", "2 10", "4 14", "6 20"];
        Assert.Equal(Stock.Zip(sums, counts.Split(' ')).Select(p => $"1 {p.First.Item} {p.Second} {p.Third}"), Details(lines));
    }

    // A change-of-field condition on a formula that fails on a record keeps the converter's
    // expression and warns (review of PR #137 at 42a0bb1, L-B: the mutation CF-error-silent, which
    // drops this check, survived every test). @Doubled = {Stock.Bin} * 2 fails on Cedar's text.
    [Fact]
    public async Task AChangeOfFieldConditionThatFailsWarnsAndPrintsAsBefore()
    {
        var count = new MadeTotal("DoubledCount", 6, "Stock.Item", AggregateFunction.Count, Reset: new(1, Field: "@Doubled"));
        var (lines, warnings) = await Print([QtySum, count], Rows());
        var (before, beforeWarnings) = await Print([QtySum, count], Rows(), planned: [QtySum]);
        Assert.Equal(before, lines);
        Assert.Empty(beforeWarnings);
        Assert.Equal(new[] { "#DoubledCount: print preview cannot compute this running total from a value it cannot read or a formula that fails." }, warnings);
    }

    // A formula that reaches the formula engine's work limit on one record has no value there. A total
    // whose condition never comes to it is computed, one that reads it warns, and the total beside it is
    // computed in both cases. The layout alone holds the formula, so no other print pass evaluates it.
    [Theory]
    [InlineData("If {Stock.Qty} > 90 Then Previous({@Endless}) = 1 Else False", true)]
    [InlineData("Previous({@Endless}) = 1", false)]
    [InlineData("{@Endless} = 1", false)]
    public async Task AFormulaBeyondTheWorkLimitStopsOnlyATotalThatReadsIt(string reset, bool computed)
    {
        var endless = new ReportFormula("Local NumberVar i := 0; While i < 1000000 Do i := i + 1; i");
        var limit = Assert.ThrowsAny<Exception>(() => FormulaEngine.EvaluateRows([JsonSerializer.SerializeToElement(new { })],
            new Dictionary<string, ReportFormula>(), [new("endless", endless)], PrintClock.Read(), false));
        Assert.True(FormulaEngine.ReachedLimit(limit));

        var total = new MadeTotal("Limited", 0, "Stock.Qty", AggregateFunction.Sum, Reset: new(3, Formula: new(reset)));
        var (lines, warnings) = await Print([QtySum, total], Rows(), endless: endless);
        Assert.Equal(computed ? [] : ["#Limited: print preview cannot compute this running total from a value it cannot read or a formula that fails."], warnings);
        Assert.Equal(new[] { "1 Alder 3 3 3", "1 Birch 5 8 8", "1 Cedar 2 10 10", "1 Dogwood 4 14 14", "1 Elm 6 20 20" }, Details(lines));
    }

    // Blank text in a number column is a value no rule reads, not a null: the total over it keeps
    // the converter's expression and warns, as any other text that is not a number does. A JSON
    // null is skipped, as Crystal skips a null. Neither Crystal's documented null handling nor the
    // SP40 prints on disk show blank text in a number column, so this pins today's rule (review of
    // PR #137 at 42a0bb1, N-b; open question in R-051).
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task BlankTextInANumberColumnIsAValueNoRuleReads(string blank)
    {
        var (lines, warnings) = await Print([QtySum], Rows(cedarQty: blank, textQty: true));
        var (before, _) = await Print([QtySum], Rows(cedarQty: blank, textQty: true), planned: []);
        Assert.Equal(new[] { "#QtySum: print preview cannot compute this running total from a value it cannot read or a formula that fails." }, warnings);
        Assert.Equal(before, lines);

        var (skipped, nullWarnings) = await Print([QtySum], Rows(cedarQty: null));
        Assert.Empty(nullWarnings);
        Assert.Equal(new[] { "1 Alder 3 3", "1 Birch 5 8", "1 Cedar 8", "1 Dogwood 4 12", "1 Elm 6 18" }, Details(skipped).Select(Trim));
    }

    // R-049 (review of PR #137 at a975b24, N-4): a page that prints a page-footer total but no item
    // that marks a record, as a page that only continues a subreport, shows the total's value at
    // the last record printed before it. A page before any record shows the total's initial value,
    // and the last page its final value, because the report footer prints after the last record.
    // No print in the tests reaches the carry-forward, so the pages here are made by hand: page 1
    // and page 3 carry no record mark, page 2 marks records 1 and 2, page 4 marks records 3 to 5.
    [Fact]
    public async Task APageWithoutARecordShowsTheValueAtTheLastRecordBeforeIt()
    {
        var (report, layout) = Make([QtySum with { Section = SectionType.PageFooter }]);
        var data = PrintData.Read(JsonSerializer.SerializeToElement(Rows()), report);
        var clock = PrintClock.Read();
        var (rdl, _) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(report, omitConnections: true, keyedDescriptions: true, rowSentinel: true));
        var plan = Assert.IsType<PrintRunningTotals>(PrintRunningTotals.Plan(report, layout));
        var rows = await PrintGroupSelection.PrepareRowsAsync(report, rdl, TableJoiner.QualifyColumns(report, data.Data!), null, data.Parameters, clock, layout, null);
        var warnings = new List<string>();
        await plan.ApplyAsync(report, rdl, rows, null, data.Parameters, clock, warnings);
        Assert.Empty(warnings);
        string marked = plan.Rewrite(rdl);
        Assert.True(plan.HasPageFooters);
        string prefix = Assert.Single(MarkPrefix().Matches(marked).Select(m => m.Value).Distinct());

        var pages = new Pages(null);
        var footers = new List<PageText>();
        foreach (int[] records in new[] { Array.Empty<int>(), [1, 2], [], [3, 4, 5] })
        {
            var page = new Page(pages.Count + 1);
            foreach (int record in records) page.AddObject(new PageText("") { Tooltip = prefix + "r|" + record.ToString(CultureInfo.InvariantCulture) });
            var footer = new PageText("") { Tooltip = prefix + "p|0", SI = new StyleInfo { _Format = "#,##0", Language = "en-US" } };
            page.AddObject(footer);
            footers.Add(footer);
            pages.AddPage(page);
        }
        plan.ReadMarks(pages);
        plan.ApplyPages(pages);
        Assert.Equal(new[] { "", "8", "8", "20" }, footers.Select(f => f.Text));
        Assert.All(pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()), item => Assert.Equal("", item.Tooltip));
    }

    [GeneratedRegex(@"RptStudioRunningTotal[0-9a-f]{32}\|")]
    private static partial Regex MarkPrefix();

    [Fact]
    public async Task PrintedSymbolTracksTheRunningValueAcrossAColumnNameCollision()
    {
        static async Task<string[]> PrintSymbol(string name)
        {
            var (model, layout) = Make([QtySum with { Name = name }]);
            var placement = model.Sections.Single(s => s.Type == SectionType.Details).Objects
                .OfType<FieldObject>().Single(f => f.FieldName == "#" + name);
            var format = "\"" + ObjectFormat.CurrencySymbolStandIn + "\"0";
            placement.Format = placement.Format with
            {
                CurrencySymbolType = 2, FormatsBySymbolType = ["0", format, format],
                CurrencySymbolFormula = "If {#" + name + "} > 6 Then \"H\" Else \"L\""
            };
            var input = PrintData.Read(JsonSerializer.SerializeToElement(Rows()), model);
            var printed = await ModelPrinter.RenderAsync(model, input, new HashSet<string>(), layout: layout);
            Assert.Empty(printed.Warnings);
            return Details(RunningTotalPrintTests.Lines(printed.Pdf)).Select(Trim).ToArray();
        }
        var expected = await PrintSymbol("SumOfQty");
        Assert.Contains("1 Birch 5 H8", expected);
        Assert.Contains("1 Alder 3 L3", expected);
        Assert.Equal(expected, await PrintSymbol("Qty"));
    }

    // A running total as the test declares it: its native definition and its model field, placed
    // in the Details beside each record unless the test says otherwise.
    private sealed record MadeTotal(string Name, int Operation, string Summarized, AggregateFunction Function, string Secondary = "",
        RunningTotalTrigger? Reset = null, RunningTotalTrigger? Evaluate = null, bool Placed = true)
    {
        internal SectionType Section { get; init; } = SectionType.Details;
    }

    // RptStudio's blank report with the invented Stock table, the totals, and the Details printing
    // each record's item and quantity. The layout holds the formulas and the definitions of the
    // planned totals (all of them unless the test names some).
    private static (ReportDefinition Report, ReportLayout Layout) Make(IReadOnlyList<MadeTotal> totals, IReadOnlyList<MadeTotal>? planned = null,
        string bin = "Number", ReportFormula? endless = null)
    {
        byte[] blank = ReportDocument.CreateBlank();
        using var input = new MemoryStream(blank, writable: false);
        var report = RptParser.Parse(input).Report!;
        (string Column, string Type, bool Currency)[] columns = [("Item", "String", false), ("Qty", "Double", false), ("Bin", "Double", bin == "Currency")];
        report.DataSources.Add(new DataSource { Name = "Stock", Tables = [new() { Name = "Stock", Columns = columns.Select(c => new ColumnDefinition { Name = c.Column, DataType = c.Type }).ToList() }] });
        foreach (var (column, type, currency) in columns)
            report.Fields.Add(new DatabaseField { Name = column, TableName = "Stock", ColumnName = column, DataType = type, Currency = currency });
        var details = report.Sections.Single(s => s.Type == SectionType.Details);
        details.Objects.Add(Place("ItemField", "Item", 0, null));
        details.Objects.Add(Place("QtyField", "Qty", 1500, "#,##0"));
        int left = 3000;
        foreach (var total in totals)
        {
            report.Fields.Add(new RunningTotalField
            {
                Name = total.Name, DataType = "Float64", SummarizedFieldName = total.Summarized.Split('.')[^1], Function = total.Function,
                ResetOn = (RunningTotalCondition)(total.Reset?.Kind ?? 0), ResetGroup = total.Reset?.Group ?? 0,
                ResetCondition = total.Reset?.Field
            });
            if (!total.Placed) continue;
            report.Sections.Single(s => s.Type == total.Section).Objects.Add(Place(total.Name + "Field", "#" + total.Name, left, "#,##0"));
            left += 1500;
        }
        var types = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["stock.item"] = 7, ["item"] = 7, ["stock.qty"] = 1, ["qty"] = 1,
            ["stock.bin"] = bin == "Currency" ? 2 : 1, ["bin"] = bin == "Currency" ? 2 : 1
        };
        var formulas = new Dictionary<string, ReportFormula>(StringComparer.OrdinalIgnoreCase)
        {
            ["Broken"] = new("{Stock.Qty} +"),
            ["Doubled"] = new("{Stock.Bin} * 2")
        };
        if (endless != null) formulas.Add("Endless", endless);
        var layout = ReportDocument.Open(blank).Layout with
        {
            Formulas = formulas,
            Inputs = new FormulaInputs(report, new FormulaNulls(types, report.ConvertDatabaseNulls)),
            RunningTotalDefinitions = (planned ?? totals).Select(t => new NativeRunningTotal(t.Name, t.Operation, 0, t.Summarized, t.Secondary,
                t.Reset ?? new(0), t.Evaluate ?? new(0))).ToArray()
        };
        return (report, layout);

        static FieldObject Place(string name, string field, int left, string? format) => new()
        {
            Name = name, FieldName = field, Bounds = new ObjectBounds(left, 0, 1400, 220),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = format }
        };
    }

    // The rows, with Alder's or Cedar's bin or Cedar's quantity replaced. A null quantity is a JSON
    // null; with text quantities every quantity is text.
    private static JsonObject Rows(string? alderBin = null, string? cedarBin = null, string? cedarQty = "2", bool textQty = false) => new()
    {
        ["rows"] = new JsonArray(Stock.Select(row =>
        {
            string? qty = row.Item == "Cedar" ? cedarQty : row.Qty.ToString(CultureInfo.InvariantCulture);
            return (JsonNode)new JsonObject
            {
                ["Stock.Item"] = row.Item,
                ["Stock.Qty"] = qty == null ? null : textQty ? JsonValue.Create(qty) : JsonValue.Create(double.Parse(qty, CultureInfo.InvariantCulture)),
                ["Stock.Bin"] = row.Item switch { "Alder" => alderBin ?? row.Bin, "Cedar" => cedarBin ?? row.Bin, _ => row.Bin }
            };
        }).ToArray())
    };

    // Lines that print a record: those that start with one of the invented items.
    private static string[] Details(IEnumerable<string> lines) =>
        lines.Where(line => Stock.Any(row => line.StartsWith("1 " + row.Item + " ", StringComparison.Ordinal))).ToArray();

    private static string Trim(string line) => Regex.Replace(line, " +", " ").Trim();

    // The print of the report in en-US, its lines and warnings.
    private static async Task<(string[] Lines, IReadOnlyList<string> Warnings)> Print(IReadOnlyList<MadeTotal> totals, JsonObject rows,
        IReadOnlyList<MadeTotal>? planned = null, string bin = "Number", ReportFormula? endless = null)
    {
        var (report, layout) = Make(totals, planned, bin, endless);
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            var overrides = PrintData.Read(JsonSerializer.SerializeToElement(rows), report);
            var printed = await ModelPrinter.RenderAsync(report, overrides, new HashSet<string>(), layout: layout);
            return (RunningTotalPrintTests.Lines(printed.Pdf), printed.Warnings);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
