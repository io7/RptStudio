using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.TopNPrintTests;

namespace RptStudio.Tests;

/// <summary>What a report counts when a group selection or a top N leaves groups out. A total counts them too, as SAP Knowledge
/// Base article 1212705 says: "the records for those groups are still included with the report data". A running total and a
/// chart on the groups themselves have only the groups that print. The expected numbers come from a calculation by hand.</summary>
public sealed class GroupTotalsPrintTests
{
    private const string Amount = "ledger.amount";

    // Region has North 75, South 53 and West 7, together 135. The ids have 10, 25, 40, 50, 3 and 7.
    private static readonly (string? Region, int Id, decimal Amount)[] Ledger =
        [("North", 1, 10m), ("North", 2, 20m), ("North", 2, 5m), ("North", 3, 40m), ("South", 4, 50m), ("South", 5, 3m), ("West", 6, 7m)];

    // Leaves the ids 1, 5 and 6 out, and West with the last one.
    private const string Large = "Sum({ledger.amount}, {ledger.id}) >= 25";

    private static byte[] Selected(byte[] report, string selection = Large) => Select(report, "Group selection", selection);

    // Groups on region and id. Each region and the report have the functions.
    private static byte[] Summaries(params string[] functions)
    {
        byte[] report = ReportDocument.Open(ReportDocument.Open(Table()).InsertGroup(new("", "ledger.region", "Ascending"))).InsertGroup(new("", "ledger.id", "Ascending", Amount));
        foreach (string function in functions)
        {
            report = ReportDocument.Open(report).InsertGroupSummary(new(":g0", Amount, function));
            report = ReportDocument.Open(report).InsertGroupSummary(new(":g0", Amount, function, WholeReport: true));
        }
        return report;
    }

    private static byte[] NorthOnly(string function) => NorthOnly(Summaries(function));

    [Theory, InvariantCulture]
    [InlineData("{ledger.amount}")]
    [InlineData("Local NumberVar x := {ledger.amount}; x")]
    public async Task AFormulaMedianIncludesRecordsDiscardedByASpecifiedOrder(string expression)
    {
        byte[] formula = ReportDocument.Open(Summaries()).SetScript(new("", "Value", "Crystal", "Number", expression));
        byte[] report = GroupPercentageTests.Stored(formula, 0, true, "Median of @Value", 13, Amount,
            summarized: GroupPercentageTests.LastFormula(formula, "@Value"));
        // North alone has a median of 15. All seven records have a median of 10.
        report = NorthOnly(report);
        Assert.EndsWith(" 10.00", await Text(report));
        var child = ReportDocument.Open(report).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }));
        Assert.EndsWith(" 10.00", await Text(Linked(child), LinkedRows([90], Ledger)));
    }

    private static byte[] NorthOnly(byte[] report) => GroupOrderAuthoringTests.WithOthers(
        GroupOrderPrintTests.SetOrder(report, "Specified",
            GroupOrderPrintTests.Named("Separate", GroupOrderPrintTests.Group("North", "Equal", "North"))), 1);

    [Theory]
    [InlineData("Sum", "135.00")]
    [InlineData("Count", "7.00")]
    [InlineData("Average", "19.29")]
    public async Task ReportTotalsIncludeRecordsDiscardedByASpecifiedOrder(string function, string expected)
    {
        byte[] report = Whole(NorthOnly(function), "Report footer", $"{function}({{ledger.amount}})");
        Assert.EndsWith($" {expected} {expected}", await Text(report));
    }

    [Theory]
    [InlineData("Number", "{ledger.amount}", "75.00")]
    [InlineData("String", "Left({ledger.region}, 1)", "NNNN")]
    [InlineData("Number", "{ledger.amount}", "210.00", "x + Sum({ledger.amount})")]
    [InlineData("Number", "{ledger.amount}; ToText(x, 2)", "75.00")]
    [InlineData("Number", "{ledger.amount}; ToText(x, 2)", "210.00", "x + Sum({ledger.amount})")]
    public async Task VariablesExcludeRecordsDiscardedByASpecifiedOrder(string type, string piece, string expected, string show = "x")
    {
        string variable = $"WhilePrintingRecords; {type}Var x; ";
        byte[] report = Whole(NorthOnly("Sum"), "Details", variable + "x := x + " + piece, "Add");
        report = Whole(report, "Report footer", variable + show, "Show");
        Assert.EndsWith(" 135.00 " + expected, await Text(report));
        var child = ReportDocument.Open(report).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }));
        Assert.EndsWith(" 135.00 " + expected, await Text(Linked(child), LinkedRows([90], Ledger)));
    }

    [Theory]
    [InlineData("", "x", "75.00")]
    [InlineData("; ToText(x, 2)", "x", "75.00")]
    [InlineData("", "x + Sum({ledger.amount})", "210.00")]
    [InlineData("; ToText(x, 2)", "x + Sum({ledger.amount})", "210.00")]
    [InlineData("", "x", "80.00", true)]
    [InlineData("; ToText(x, 2)", "x", "80.00", true)]
    [InlineData("", "If x > 50 Then x * 2 Else x", "130.00", false, true)]
    [InlineData("", "If x > 50 Then x * 2 Else x", "140.00", true, true)]
    public async Task AVariableAndASummaryKeepTheirScopesWhenTheirBoxNamesCollide(string format, string show, string expected,
        bool opening = false, bool hideDetail = false)
    {
        byte[] report = NorthOnly("Sum");
        var summary = ReportDocument.Open(report).Layout.Sections.Single(s => s.Name == "Report footer").Objects.Single();
        report = NativeReportFixture.ReplaceText(report, summary.Name, "ReportTotal-A");
        const string variable = "WhilePrintingRecords; NumberVar x; ";
        if (opening) report = Whole(report, "Report header", variable + "x := 5; x", "Start");
        report = Whole(report, "Details", variable + "x := x + {ledger.amount}" + format, "Add");
        var doc = ReportDocument.Open(Script(report, "Show", variable + show));
        int at = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        report = doc.InsertControl(new("", at, "Field", "ReportTotal_A", new(6000, 0, 3000, 240)) { Binding = "@Show", BindingKind = "Formula" });
        if (hideDetail)
        {
            // The selected ids in North total 65. Hiding the 20 must not subtract it.
            var selected = ReportDocument.Open(Selected(report));
            int details = selected.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
            report = selected.SetObjectFormat(new(new("", Section: details),
                [new("SectionSuppress", Formula: "{ledger.amount} = 20", Syntax: "Crystal")]));
        }
        Assert.EndsWith(" 135.00 " + expected, await Text(report));
        var child = ReportDocument.Open(report).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }));
        Assert.EndsWith(" 135.00 " + expected, await Text(Linked(child), LinkedRows([90], Ledger)));
    }

    [Theory]
    [InlineData("Median({ledger.amount})", "10.00")]
    [InlineData("Mode({ledger.id})", "2.00")]
    [InlineData("StdDev({ledger.amount})", "18.62")]
    [InlineData("Variance({ledger.amount})", "346.57")]
    [InlineData("NthLargest(2, {ledger.amount})", "40.00")]
    [InlineData("NthSmallest(2, {ledger.amount})", "5.00")]
    [InlineData("Median({ledger.amount}) + NthLargest(2, {ledger.amount})", "50.00")]
    [InlineData("If StdDev({ledger.amount}) > 18 Then 23 Else 17", "23.00")]
    public async Task AReportFormulaCanReadAStatistic(string formula, string expected)
    {
        Assert.EndsWith(" " + expected, await Text(Statistic(formula, "Report footer")));
    }

    [Fact]
    public async Task AStoredStatisticCanUseAnUnqualifiedColumn()
    {
        const string qualified = "Median({ledger.amount})";
        var report = NativeReportFixture.ReplaceText(Statistic(qualified, "Report footer"), qualified, "Median({amount})".PadRight(qualified.Length));
        Assert.EndsWith(" 10.00", await Text(report));
    }

    [Fact]
    public async Task AStatisticCanReadTheSavedAliasOfAPhysicalColumn()
    {
        var report = new ReportDefinition
        {
            DataSources = [new() { Tables = [new() { Name = "Entries", Alias = "ledger", Columns = [new() { Name = "amount", DataType = "Float64" }] }] }],
            Fields = [
                new DatabaseField { Name = "amount", TableName = "Entries", ColumnName = "amount", DataType = "Float64" },
                new FormulaField { Name = "Middle", FormulaText = "Median({ledger.amount})", ResultType = "Number" }],
            Sections = [
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "Id", FieldName = "amount", Bounds = new(0, 0, 1800, 240) }] },
                new Section { Type = SectionType.ReportFooter, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "Value", FieldName = "@Middle", Bounds = new(0, 0, 1800, 240), Format = new() { FormatString = "0" } }] }]
        };
        var rows = JsonSerializer.SerializeToElement(new[] { 25, 10, 40 }.Select(amount => new { amount }));
        var print = await ModelPrinter.RenderAsync(report, PrintData.Read(rows, report), new HashSet<string>());
        Assert.Empty(print.Warnings);
        Assert.EndsWith("25", PrintedReport.ReadPage(print.Pdf, 1).Text.Trim());
    }

    [Theory]
    [InlineData("Median({ledger.amount}, {ledger.region})", "15.00", "26.50", "7.00")]
    [InlineData("PercentOfSum({ledger.amount}, {ledger.region})", "55.56", "39.26", "5.19")]
    public async Task AStatisticInAFormulaCanNameItsGroup(string formula, string north, string south, string west)
    {
        Assert.Equal($"North 1 10.00 2 25.00 3 40.00 {north} South 4 50.00 5 3.00 {south} West 6 7.00 {west}",
            await Text(Statistic(formula, "Group footer 0")));
    }

    [Fact]
    public async Task AShareOfAnOuterGroupUsesBothGroupLevels()
    {
        var report = Statistic("PercentOfSum({ledger.amount}, {ledger.id}, {ledger.region})", "Group footer 1");
        Assert.Equal("North 1 10.00 13.33 2 25.00 33.33 3 40.00 53.33 South 4 50.00 94.34 5 3.00 5.66 West 6 7.00 100.00",
            await Text(report));
    }

    [Fact]
    public async Task AReportMedianIncludesHiddenGroupsAndIgnoresNulls()
    {
        var report = Statistic("Median({ledger.amount})", "Report footer");
        Assert.EndsWith(" 10.00", await Text(Selected(report)));
        var rows = JsonSerializer.SerializeToElement(new[] {
            new { region = "One", id = 1, amount = (decimal?)10 },
            new { region = "One", id = 2, amount = (decimal?)18 },
            new { region = "Two", id = 3, amount = (decimal?)null }
        });
        Assert.EndsWith(" 14.00", await Text(report, rows));
    }

    [Theory]
    [InlineData("StdDev({ledger.amount})", "18.62")]
    [InlineData("Variance({ledger.amount})", "346.57")]
    [InlineData("Median({ledger.amount})", "10.00")]
    public async Task ABasicVariableHoldsAStatistic(string call, string expected)
    {
        var report = Statistic($"Dim t As Number\nt = {call}\nformula = t", "Report footer", "Basic");
        Assert.EndsWith(" " + expected, await Text(report));
        var child = ReportDocument.Open(report).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }));
        Assert.EndsWith(" " + expected, await Text(Linked(child), LinkedRows([90], Ledger)));
    }

    [Theory]
    [InlineData("Median({ledger.amount}, {ledger.amount})")]
    [InlineData("Mode({ledger.region}, {ledger.amount})")]
    [InlineData("Mode({ledger.amount}, {ledger.amount})")]
    [InlineData("NthLargest(2, {ledger.amount}, {ledger.amount})")]
    [InlineData("PercentOfSum({ledger.amount}, {ledger.amount})")]
    [InlineData("PercentOfSum({ledger.amount}, {ledger.id}, {ledger.amount})")]
    public async Task AStatisticReportsAMissingGroup(string call)
    {
        var report = Statistic(call, "Report footer");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Text(report));
        Assert.Contains("this report has no group for " + call, error.Message);
    }

    [Fact]
    public async Task AStatisticOfAFormulaAlsoReportsAMissingGroup()
    {
        const string call = "Median({@Twice}, {ledger.amount})";
        var report = Statistic(call, "Report footer", source: Script(Summaries(), "Twice", "{ledger.amount} * 2"));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Text(report));
        Assert.Contains("this report has no group for " + call, error.Message);
    }

    [Theory]
    [InlineData("StdDev({ledger.amount}) > 18", true, "")]
    [InlineData("StdDev({ledger.amount}) > 20", true, "135.00")]
    [InlineData("Median({ledger.amount}) < 15", true, "")]
    [InlineData("Median({ledger.amount}) > 15", true, "135.00")]
    [InlineData("StdDev({ledger.amount}) > 18", false, "")]
    [InlineData("StdDev({ledger.amount}) > 20", false, "135.00")]
    [InlineData("Median({ledger.amount}) < 15", false, "")]
    [InlineData("Median({ledger.amount}) > 15", false, "135.00")]
    [InlineData("Sum({ledger.amount}) < 15", true, "135.00")]
    [InlineData("Sum({ledger.amount}) < 15", false, "135.00")]
    [InlineData("False", true, "135.00")]
    [InlineData("False", false, "135.00")]
    public async Task AFormattedTotalStillReadsAllRowsWhenNoGroupPrints(string rule, bool rounded, string expected)
    {
        var doc = ReportDocument.Open(Whole(Summaries("Count"), "Report footer", "Sum({ledger.amount})"));
        var field = doc.Layout.Sections.Single(s => s.Name == "Report footer").Objects.Last();
        var report = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("Suppress", Formula: rule),
            new("SystemDefaults", "false"), new("DecimalPlaces", "2", Formula: rounded ? null : "2"), new("Rounding", rounded ? "11" : "9")]));
        Assert.Equal(("7.00 " + expected).TrimEnd(), await Text(Selected(report, "Sum({ledger.amount}, {ledger.region}) > 1000")));
    }

    private static byte[] Statistic(string formula, string section, string syntax = "Crystal", byte[]? source = null)
    {
        var doc = ReportDocument.Open(ReportDocument.Open(source ?? Summaries()).SetScript(new("", "Statistic", syntax, "Number", formula)));
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == section);
        return doc.InsertControl(new("", footer, "Field", "Result", new(3000, 0, 4200, 240)) { Binding = "@Statistic", BindingKind = "Formula" });
    }

    // The report without a rule, with a group selection, with a top N, and with both.
    private static IEnumerable<(string Kind, byte[] Report)> Kinds(byte[] report) =>
        [("all", report), ("selection", Selected(report)), ("top", Rank(report, 1, level: 1)), ("both", Rank(Selected(report), 1, level: 1))];

    private static async Task<string> Text(byte[] report, JsonElement? rows = null, params string[] warnings) => string.Join(' ', await Lines(report, rows ?? Rows(Ledger), warnings));

    [Theory]
    [InlineData("Sum", "75.00", "53.00", "7.00", "135.00")]
    [InlineData("Average", "18.75", "26.50", "7.00", "19.29")]
    [InlineData("Count", "4.00", "2.00", "1.00", "7.00")]
    [InlineData("Minimum", "5.00", "3.00", "7.00", "3.00")]
    [InlineData("Maximum", "40.00", "50.00", "7.00", "50.00")]
    [InlineData("DistinctCount", "4.00", "2.00", "1.00", "7.00")]
    [InlineData("Median", "15.00", "26.50", "7.00", "10.00")]
    [InlineData("StandardDeviation", "15.48", "33.23", "", "18.62")]
    [InlineData("PopulationVariance", "179.69", "552.25", "0.00", "297.06")]
    public async Task ATotalCountsTheGroupsThatDoNotPrint(string function, string north, string south, string west, string report)
    {
        string blank = west.Length == 0 ? "" : " " + west;
        foreach (var (kind, bytes) in Kinds(Summaries(function)))
            Assert.Equal((kind, kind switch
            {
                "all" => $"North 1 10.00 2 25.00 3 40.00 {north} South 4 50.00 5 3.00 {south} West 6 7.00{blank} {report}",
                "selection" => $"North 2 25.00 3 40.00 {north} South 4 50.00 {south} {report}",
                "top" => $"North 3 40.00 {north} South 4 50.00 {south} West 6 7.00{blank} {report}",
                _ => $"North 3 40.00 {north} South 4 50.00 {south} {report}"
            }), (kind, await Text(bytes)));
    }

    // Each total stands in a formula. What a record or the number of a record prints does not change.
    [Theory]
    [InlineData("Page header", "Sum({ledger.amount}, {ledger.region}) / Sum({ledger.amount}) * 100", "55.56 North 2 25.00 3 40.00 South 4 50.00")]
    [InlineData("Group header 0", "Sum({ledger.amount}, {ledger.region}) / Sum({ledger.amount}) * 100", "North 55.56 2 25.00 3 40.00 South 39.26 4 50.00")]
    [InlineData("Group header 1", "Sum({ledger.amount}, {ledger.id}) / Sum({ledger.amount}, {ledger.region}) * 100", "North 2 33.33 25.00 3 53.33 40.00 South 4 94.34 50.00")]
    [InlineData("Details", "{ledger.amount} / Sum({ledger.amount}) * 100", "North 2 14.81 3.70 25.00 3 29.63 40.00 South 4 37.04 50.00")]
    [InlineData("Group footer 1", "Sum({ledger.amount}, {ledger.id}) / Sum({ledger.amount}) * 100", "North 2 25.00 18.52 3 40.00 29.63 South 4 50.00 37.04")]
    [InlineData("Group footer 0", "Sum({ledger.amount}, {ledger.region}) - Average({ledger.amount}, {ledger.region})", "North 2 25.00 3 40.00 56.25 South 4 50.00 26.50")]
    [InlineData("Report footer", "Sum({ledger.amount}) - Maximum({ledger.amount}) + Count({ledger.id})", "North 2 25.00 3 40.00 South 4 50.00 92.00")]
    [InlineData("Page footer", "If Sum({ledger.amount}) = 135 Then 'all' Else 'some'", "North 2 25.00 3 40.00 South 4 50.00 all")]
    // The variable adds the totals of the groups that print.
    [InlineData("Group footer 0", "WhilePrintingRecords; Global NumberVar bal; bal := bal + Sum({ledger.amount}, {ledger.region}); ToText(bal, 0)", "North 2 25.00 3 40.00 75 South 4 50.00 128")]
    [InlineData("Group footer 0", "WhilePrintingRecords; Global NumberVar bal; bal := bal + Sum({ledger.amount}, {ledger.region}); If bal = 0 Then '-' Else ToText(bal, 0)", "North 2 25.00 3 40.00 75 South 4 50.00 128")]
    [InlineData("Group footer 1", "WhilePrintingRecords; Global NumberVar bal; bal := bal + Sum({ledger.amount}, {ledger.id}); ToText(bal, 0)", "North 2 25.00 25 3 40.00 65 South 4 50.00 115")]
    [InlineData("Details", "WhilePrintingRecords; Global NumberVar bal; bal := bal + {ledger.amount}; ToText(bal, 0)", "North 2 20 25 25.00 3 65 40.00 South 4 115 50.00")]
    public async Task ATotalInAFormulaCountsTheGroupsThatDoNotPrint(string section, string formula, string expected) =>
        Assert.Equal(expected, await Text(Selected(Whole(Summaries(), section, formula))));

    // The number of the record that prints. SAP does not say what Crystal counts here.
    [Fact]
    public async Task AJoinedRecordNumberAndCountUseDefaultDecimals()
    {
        var report = Whole(Summaries(), "Group footer 1", "RecordNumber & '/' & Count({ledger.amount})");
        Assert.Equal($"North 2 25.00 {2:N2}/{7:N2} 3 40.00 {3:N2}/{7:N2} South 4 50.00 {4:N2}/{7:N2}", await Text(Selected(report)));
    }

    // The report has its total when no group prints. Without records it is what it is without a group selection.
    [Theory]
    [InlineData("Sum", "135.00")]
    [InlineData("Count", "7.00")]
    public async Task ATotalPrintsWithoutAGroup(string function, string total)
    {
        byte[] report = Summaries(function), none = Selected(report, "Sum({ledger.amount}, {ledger.region}) > 1000");
        Assert.Equal(total, await Text(none));
        Assert.Equal(await Text(report, Rows([])), await Text(none, Rows([])));
        Assert.Equal(await Text(Select(report, "Record selection", "{ledger.amount} > 1000")), await Text(Select(none, "Record selection", "{ledger.amount} > 1000")));
        Assert.Equal(total + " 136.00", await Text(Whole(none, "Report footer", "Sum({ledger.amount}) + 1")));
        // The first instance has the id 3 with 40, and the second has no id with that much.
        byte[] child = Select(ReportDocument.Open(Selected(Summaries("Sum"), "Sum({ledger.amount}, {ledger.id}) >= 40")).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" })), "Record selection", "{ledger.amount} < {?Key}");
        Assert.Equal("North 3 40.00 75.00 85.00 45.00 North 3 40.00 75.00 85.00", await Text(Linked(child), LinkedRows([45, 30, 45], Ledger)));
    }

    // A variable that the details add to has only the records that print.
    [Theory]
    [InlineData("Group header 0", "Group footer 0", "65.00", "50.00")]
    [InlineData("Report header", "Report footer", "115.00", null)]
    public async Task AVariableHasTheRecordsThatPrint(string reset, string show, string first, string? second)
    {
        byte[] report = Summaries("Sum");
        foreach (var (name, section, text) in new[] { ("Reset", reset, "x := 0; ''"), ("Add", "Details", "x := x + {ledger.amount}; ''"), ("Show", show, "x") })
            report = Whole(report, section, "WhilePrintingRecords; Global NumberVar x; " + text, name);
        Assert.Equal(second == null ? $"North 2 25.00 3 40.00 75.00 South 4 50.00 53.00 135.00 {first}"
            : $"North 2 25.00 3 40.00 75.00 {first} South 4 50.00 53.00 {second} 135.00", await Text(Selected(report)));
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, false, 100)]
    [InlineData(false, true, 0)]
    [InlineData(false, true, 100)]
    [InlineData(true, false, 0)]
    [InlineData(true, false, 100)]
    [InlineData(true, true, 0)]
    [InlineData(true, true, 100)]
    // Conditional additions can leave the footer as a sum of all records.
    [InlineData(false, true, null, true)]
    [InlineData(false, false, null, true)]
    [InlineData(false, true, 0, true)]
    [InlineData(false, false, 100, true)]
    [InlineData(true, true, 0, true)]
    [InlineData(true, false, 100, true)]
    // A footer using x more than once needs every occurrence to read the same balance.
    [InlineData(false, true, null, false, true)]
    [InlineData(false, false, 0, false, true)]
    [InlineData(true, true, 0, false, true)]
    [InlineData(true, false, 100, false, true)]
    [InlineData(false, false, null, true, true)]
    [InlineData(true, true, 100, true, true)]
    public async Task APrintedBalanceAndItsFooterHaveTheSameGroups(bool region, bool timed, int? opening,
        bool conditional = false, bool repeated = false)
    {
        string prefix = (timed ? "WhilePrintingRecords; " : "") + "Global NumberVar x";
        byte[] report = Summaries("Sum");
        if (opening != null) report = Whole(report, region ? "Group header 0" : "Report header", $"{prefix} := {opening};", "Start");
        string condition = conditional ? "If {ledger.amount} > 5 Then " : "";
        report = Whole(report, "Details", prefix + "; " + condition + "x := x + {ledger.amount}; x", "Add");
        report = Whole(report, region ? "Group footer 0" : "Report footer", prefix + (repeated ? "; If x > 100 Then x * 2 Else x" : "; x"), "Show");
        int start = opening ?? 0;
        int Show(int amount) => repeated && start + amount > 100 ? (start + amount) * 2 : start + amount;
        foreach (var (kind, bytes) in Kinds(report))
        {
            string text = await Text(bytes);
            var (north, south, west) = kind switch
            {
                "all" => conditional ? (70, 50, 7) : (75, 53, 7),
                "selection" => (conditional ? 60 : 65, 50, 0),
                "top" => (40, 50, 7),
                _ => (40, 50, 0)
            };
            Assert.Contains($"{start + north}.00 40.00 75.00", text);
            if (region)
            {
                Assert.Contains($"75.00 {Show(north)}.00 South", text);
                Assert.Contains($"53.00 {Show(south)}.00", text);
                if (west > 0) Assert.EndsWith($"7.00 {Show(west)}.00 135.00", text);
            }
            else Assert.EndsWith($"135.00 {Show(north + south + west)}.00", text);
        }
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task AFilteredBalanceIncludesSuppressedRowsOfTheSelectedGroups(bool region, bool conditional, bool repeated)
    {
        const string prefix = "WhilePrintingRecords; Global NumberVar x";
        byte[] report = Whole(Summaries("Sum"), region ? "Group header 0" : "Report header", prefix + " := 100;", "Start");
        string condition = conditional ? "If {ledger.amount} > 5 Then " : "";
        report = Whole(report, "Details", prefix + "; " + condition + "x := x + {ledger.amount}; x", "Add");
        report = Whole(report, region ? "Group footer 0" : "Report footer", prefix + (repeated ? "; If x > 100 Then x * 2 Else x" : "; x"), "Show");
        var doc = ReportDocument.Open(Selected(report));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        string text = await Text(doc.SetObjectFormat(new(new("", Section: details),
            [new("SectionSuppress", Formula: "{ledger.amount} = 20", Syntax: "Crystal")])));
        int north = conditional ? 160 : 165;
        int Show(int value) => repeated ? 2 * value : value;
        Assert.Contains($"{north}.00 40.00 75.00", text);
        if (region)
        {
            Assert.Contains($"75.00 {Show(north)}.00 South", text);
            Assert.EndsWith($"53.00 {Show(150)}.00 135.00", text);
        }
        else Assert.EndsWith($"135.00 {Show(north + 50)}.00", text);
    }

    [Fact]
    public async Task AReportOpeningAddsOnlyTheSelectedGroups()
    {
        byte[] report = Whole(Summaries("Sum"), "Report header", "Global NumberVar x := 10;", "Start");
        report = Whole(report, "Details", "Global NumberVar x; x := x + {ledger.amount}; x", "Add");
        report = Whole(report, "Report footer", "Global NumberVar x; x", "Show");
        Assert.EndsWith("South 4 125.00 50.00 53.00 135.00 125.00", await Text(Selected(report)));
    }

    // Each region starts with its maximum, then adds the totals of the ids that print.
    [Fact]
    public async Task AStandaloneBalanceAddsOnlyThePrintedGroupMaxima()
    {
        byte[] report = Whole(Summaries("Sum"), "Group footer 1", "WhilePrintingRecords; Global NumberVar bal; bal := bal + Maximum({ledger.amount}, {ledger.id}); ToText(bal, 0)", "Balance");
        Assert.Equal("North 2 25.00 20 3 40.00 60 75.00 South 4 50.00 110 53.00 135.00", await Text(Selected(report)));
    }

    [Fact]
    public async Task AStandaloneBalanceCanGrowInTheGroupFooter()
    {
        var doc = ReportDocument.Open(Whole(Summaries("Sum"), "Group footer 0",
            "WhilePrintingRecords; Global NumberVar bal; bal := bal + Sum({ledger.amount}, {ledger.region}); ToText(bal, 0)", "Balance"));
        int field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Balance1").FormatIndex!.Value;
        var report = doc.SetObjectFormat(new(new("", field), [new("CanGrow", "true")]));
        Assert.Equal("North 1 10.00 2 25.00 3 40.00 75.00 75 South 4 50.00 5 3.00 53.00 128 West 6 7.00 7.00 135 135.00", await Text(report));
    }

    [Fact]
    public async Task ABalanceCanStartWithAnotherTotal()
    {
        byte[] report = Whole(Summaries("Sum"), "Group header 0", "WhilePrintingRecords; Global NumberVar bal; bal := Maximum({ledger.amount}, {ledger.region}); ''", "Start");
        report = Whole(report, "Group footer 1", "WhilePrintingRecords; Global NumberVar bal; bal := bal + Sum({ledger.amount}, {ledger.id}); ToText(bal, 0)", "Balance");
        const string North = "North 2 25.00 65 3 40.00 105 75.00";
        Assert.Equal($"{North} South 4 50.00 100 53.00 135.00", await Text(Selected(report)));
        Assert.Equal($"{North} The rest 4 50.00 100 53.00 135.00", await Text(Rank(Selected(report), 1, others: "The rest")));
    }

    // The share of a region in the report, and of an id in its region.
    [Theory]
    [InlineData(":g0", NewGroupSummary.Report, "North 2 25.00 3 40.00 55.56% South 4 50.00 39.26%")]
    [InlineData(":g1", ":g0", "North 2 25.00 33.33% 3 40.00 53.33% South 4 50.00 94.34%")]
    [InlineData(":g1", NewGroupSummary.Report, "North 2 25.00 18.52% 3 40.00 29.63% South 4 50.00 37.04%")]
    public async Task APercentageIsOfAllRecords(string group, string whole, string expected) =>
        Assert.Equal(expected, await Text(Selected(ReportDocument.Open(Summaries()).InsertGroupSummary(new(group, Amount, "Sum", PercentageOf: whole)))));

    // North is the first with 75, also when only 15 of it prints. South has 53, and 50 of that prints.
    [Theory]
    [InlineData(1, "North 1 10.00 2 25.00 75.00")]
    [InlineData(0, "North 1 10.00 2 25.00 75.00 South 4 50.00 53.00 West 6 7.00 7.00")]
    public async Task ATopNRanksAGroupByTheTotalThatItPrints(int count, string expected) =>
        Assert.Equal(expected + " 135.00", await Text(Rank(Selected(Summaries("Sum"), "Not ({ledger.id} In [3, 5])"), count)));

    // Crystal adds to a running total while it prints, so it has only the groups that print.
    [Fact]
    public async Task ARunningTotalHasTheRecordsThatPrint()
    {
        byte[] report = ReportDocument.Open(Summaries("Sum")).InsertRunningTotal(new("", "Printed", Amount, "Sum"));
        var doc = ReportDocument.Open(report);
        report = doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0"), "Field", "Printed1", new(9000, 0, 1500, 240)) { Binding = "#Printed", BindingKind = "Running total" });
        Assert.Equal("North 2 25.00 3 40.00 75.00 65.00 South 4 50.00 53.00 115.00 135.00", await Text(Selected(report)));
        Assert.Equal("North 3 40.00 75.00 40.00 South 4 50.00 53.00 90.00 West 6 7.00 7.00 97.00 135.00", await Text(Rank(report, 1, level: 1)));
    }

    // Each subreport has the amounts below its key: 85 and 45 in all, with 75 and 35 in North.
    [Fact]
    public async Task ATotalInALinkedSubreportCountsTheRecordsOfItsLink()
    {
        byte[] child = Select(ReportDocument.Open(Summaries("Sum")).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" })), "Record selection", "{ledger.amount} < {?Key}");
        Assert.Equal("North 2 25.00 3 40.00 75.00 85.00 North 2 25.00 35.00 45.00", await Text(Linked(Selected(child)), LinkedRows([45, 30], Ledger)));
        Assert.Equal("North 3 40.00 75.00 South 5 3.00 3.00 West 6 7.00 7.00 85.00 North 2 25.00 35.00 South 5 3.00 3.00 West 6 7.00 7.00 45.00",
            await Text(Linked(Rank(child, 1, level: 1)), LinkedRows([45, 30], Ledger)));
    }

    // The report has 135 in all and South 53. The groups that print have 115 and 50.
    [Theory]
    [InlineData("Group footer 0", "Sum({ledger.amount}, {ledger.region}) In 52 To 54", false)]
    [InlineData("Report footer", "Sum({ledger.amount}) < 120", true)]
    [InlineData("Report footer", "Sum({ledger.amount}) > 120", false)]
    public async Task ARuleThatHidesAnObjectReadsTheWholeTotal(string section, string rule, bool shown)
    {
        var doc = ReportDocument.Open(Summaries("Sum"));
        doc = ReportDocument.Open(doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == section), "Text", "Note", new(9000, 0, 1500, 240), "Note")));
        byte[] report = doc.SetObjectFormat(new(new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Note").FormatIndex!.Value), [new("Suppress", Formula: rule)]));
        // The first note that prints after the total of South.
        foreach (var (kind, file) in Kinds(report))
        {
            string text = await Text(file);
            Assert.Equal((kind, shown), (kind, text[(text.IndexOf("53.00", StringComparison.Ordinal) + 6)..].Split(' ')[section == "Report footer" ? ^1 : 0] == "Note"));
        }
    }

    // The number of decimals has a formula of its own, so the print reads the rule that hides the field in another way.
    [Theory]
    [InlineData("Report footer", "Sum({ledger.amount}) < 120", " 135.0")]
    [InlineData("Report footer", "Sum({ledger.amount}) > 120", "")]
    [InlineData("Report footer", "Sum({ledger.amount}, {ledger.region}) > 60", " 135.0")] // The last region has less.
    [InlineData("Page footer", "Sum({ledger.amount}) < 120", " 135.0")]
    [InlineData("Page footer", "Sum({ledger.amount}) > 120", "")]
    [InlineData("Report footer", "StdDev({ledger.amount}) > 20", " 135.0")]
    [InlineData("Report footer", "Variance({ledger.amount}) > 400", " 135.0")]
    [InlineData("Report footer", "Median({ledger.amount}) < 15", "")]
    [InlineData("Page footer", "Median({ledger.amount}) > 15", " 135.0")]
    public async Task ARuleThatHidesATotalReadsTheWholeTotal(string section, string rule, string total)
    {
        var doc = ReportDocument.Open(Whole(Summaries(), section, "Sum({ledger.amount})"));
        var field = doc.Layout.Sections.Single(s => s.Name == section).Objects.Last();
        byte[] report = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("Suppress", Formula: rule), new("DecimalPlaces", Formula: "1", Syntax: "Crystal")]));
        Assert.Equal("North 2 25.00 3 40.00 South 4 50.00" + total, await Text(Selected(report)));
        Assert.Equal("North 3 40.00 South 4 50.00 West 6 7.00" + total, await Text(Rank(report, 1, level: 1)));
    }

    [Theory]
    [InlineData("Page footer", "Median({ledger.amount}) > 15", true)]
    [InlineData("Page footer", "Median({ledger.amount}) < 15", false)]
    [InlineData("Report footer", "Variance({ledger.amount}) > 400", true)]
    [InlineData("Report header", "StdDev({ledger.amount}, {ledger.region}) > 16", true)]
    [InlineData("Page header", "StdDev({ledger.amount}, {ledger.region}) < 16", false)]
    public async Task AStatisticCanHideARoundedTotal(string section, string rule, bool shown)
    {
        var doc = ReportDocument.Open(Whole(Summaries(), section, "Sum({ledger.amount})"));
        var field = doc.Layout.Sections.Single(s => s.Name == section).Objects.Last();
        byte[] report = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("Suppress", Formula: rule),
            new("SystemDefaults", "false"), new("DecimalPlaces", "2"), new("Rounding", "11")]));
        Assert.Equal(shown, (await Text(Selected(report))).Split(' ').Contains("135.00"));
    }

    // The rule reads the group of a record there: the first one of the report in its header, and the last one on the page in the page footer.
    // The groups have 75 and 53, and in the specified order 75 and 60.
    [Theory]
    [InlineData("Page footer", "Sum({ledger.amount}, {ledger.region}) = 53", false, true)]
    [InlineData("Page footer", "Sum({ledger.amount}, {ledger.region}) = 60", true, false)]
    [InlineData("Report header", "Sum({ledger.amount}, {ledger.region}) = 53", true, true)]
    [InlineData("Report header", "Sum({ledger.amount}, {ledger.region}) = 75", false, false)]
    [InlineData("Report header", "StdDev({ledger.amount}, {ledger.region}) < 16", false, false)]
    [InlineData("Page footer", "Median({ledger.amount}, {ledger.region}) > 25", false, true)]
    public async Task ARuleThatNamesAGroupPrintsWhereTheEngineHasNone(string section, string rule, bool selected, bool ordered)
    {
        string Expected(string rows, bool shown) => !shown ? rows : section == "Report header" ? "135.0 " + rows : rows + " 135.0";
        var doc = ReportDocument.Open(Whole(Summaries(), section, "Sum({ledger.amount})"));
        var field = doc.Layout.Sections.Single(s => s.Name == section).Objects.Last();
        byte[] report = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("Suppress", Formula: rule), new("DecimalPlaces", Formula: "1", Syntax: "Crystal")]));
        Assert.Equal(Expected("North 2 25.00 3 40.00 South 4 50.00", selected), await Text(Selected(report)));
        // The rule finds a named group in another way.
        report = GroupOrderPrintTests.SetOrder(report, "Specified", GroupOrderPrintTests.Named("Together", GroupOrderPrintTests.Group("North", "Equal", "North")));
        Assert.Equal(Expected("North 1 10.00 2 25.00 3 40.00 The rest 4 50.00 5 3.00 6 7.00", ordered), await Text(report));
    }

    // The total of a group is 75 in North and 53 in South, and the report has 135.
    [Theory]
    [InlineData("Sum({ledger.amount}, {ledger.region}) > 60", " 53.0")]
    [InlineData("Sum({ledger.amount}) > 120", "")]
    public async Task ARuleThatHidesTheTotalOfAGroupReadsTheTotalThatItNames(string rule, string south)
    {
        var doc = ReportDocument.Open(Whole(Summaries(), "Group footer 0", "Sum({ledger.amount}, {ledger.region})"));
        var field = doc.Layout.Sections.Single(s => s.Name == "Group footer 0").Objects.Single();
        byte[] report = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("Suppress", Formula: rule), new("DecimalPlaces", Formula: "1", Syntax: "Crystal")]));
        Assert.Equal("North 2 25.00 3 40.00 South 4 50.00" + south, await Text(Selected(report)));
        Assert.Equal("North 1 10.00 2 25.00 3 40.00 South 4 50.00 5 3.00" + south + " West 6 7.00" + (south == "" ? "" : " 7.0"), await Text(report));
        Assert.Empty((await PrintedReport.RenderAsync(report, Rows([]))).Warnings);
    }

    // The rule of a field in the footer of an id reads the region around it: 75 in North, 53 in South and 7 in West.
    [Fact]
    public async Task ARuleThatHidesATotalReadsTheGroupAroundIts()
    {
        var doc = ReportDocument.Open(Whole(Summaries(), "Group footer 1", "Sum({ledger.amount}, {ledger.id})"));
        var field = doc.Layout.Sections.Single(s => s.Name == "Group footer 1").Objects.Last();
        byte[] report = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("Suppress", Formula: "Sum({ledger.amount}, {ledger.region}) > 60"), new("DecimalPlaces", Formula: "1", Syntax: "Crystal")]));
        Assert.Equal("North 1 10.00 2 25.00 3 40.00 South 4 50.00 50.0 5 3.00 3.0 West 6 7.00 7.0", await Text(report));
        Assert.Equal("North 2 25.00 3 40.00 South 4 50.00 50.0", await Text(Selected(report)));
    }

    // One child in two places. No group prints in either, and the totals below the key are 45 and 85.
    [Fact]
    public async Task ARuleThatHidesATotalReadsTheRecordsOfItsOwnPlace()
    {
        var doc = ReportDocument.Open(Whole(Summaries(), "Report footer", "Sum({ledger.amount})"));
        var field = doc.Layout.Sections.Single(s => s.Name == "Report footer").Objects.Single();
        byte[] child = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("Suppress", Formula: "Sum({ledger.amount}) > 60"), new("DecimalPlaces", Formula: "1", Syntax: "Crystal")]));
        child = Select(ReportDocument.Open(Selected(child, "Sum({ledger.amount}, {ledger.region}) > 1000")).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" })), "Record selection", "{ledger.amount} < {?Key}");
        Assert.Equal("45.0", await Text(Linked(child), LinkedRows([30, 45], Ledger)));
        Assert.Equal("45.0", await Text(Linked(child), LinkedRows([45, 30], Ledger)));
    }

    // The dataset with every record has this name in the print.
    [Fact]
    public async Task ATextCanHaveTheNameOfADataset()
    {
        var doc = ReportDocument.Open(Summaries());
        byte[] child = doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer"), "Text", "Note", new(0, 0, 4000, 240), "RptStudioAllRecords"));
        Assert.EndsWith("RptStudioAllRecords", await Text(Linked(ReportDocument.Open(child).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }))), LinkedRows([1], Ledger)));
    }

    // A cross-tab on region and id in the report header or footer, or in the band of a region.
    private static byte[] Grid(byte[] report, string section, bool field = false, string column = "ledger.id")
    {
        var doc = ReportDocument.Open(report);
        int band = doc.Layout.Sections.ToList().FindIndex(s => s.Name == section);
        if (field) doc = ReportDocument.Open(doc.InsertControl(new("", band, "Field", "Beside", new(9000, 0, 1500, 240)) { Binding = "ledger.region" }));
        return doc.InsertCrossTab(new("", band, "Grid", 0, 0, ["ledger.region"], [column], Amount));
    }

    private static readonly string[] GridRows = ["10.00 25.00 40.00 0.00 0.00 0.00 75.00", "0.00 0.00 0.00 50.00 3.00 0.00 53.00", "0.00 0.00 0.00 0.00 0.00 7.00 7.00", "10.00 25.00 40.00 50.00 3.00 7.00 135.00"];

    // Crystal makes a cross-tab on the fields of the records in its first pass over the data. The groups leave in the second.
    [Theory]
    [InlineData("Report header", false)]
    [InlineData("Report header", true)]
    [InlineData("Report footer", false)]
    [InlineData("Report footer", true)]
    public async Task ACrossTabCountsTheGroupsThatDoNotPrint(string section, bool field)
    {
        foreach (var (kind, report) in Kinds(Grid(Summaries(), section, field: field)))
        {
            string text = await Text(report);
            Assert.All(GridRows, row => Assert.Contains(row, kind + " " + text));
        }
    }

    // The cross-tab has a dataset of its own, and each other band still reads a field and a total from the records that print.
    [Theory]
    [InlineData("Report header")]
    [InlineData("Page header")]
    [InlineData("Group header 0")]
    [InlineData("Details")]
    [InlineData("Page footer")]
    public async Task ACrossTabLeavesTheOtherSectionsAsTheyWere(string section)
    {
        const string Formula = "{ledger.region} & ' ' & ToText(Sum({ledger.amount}), 0) & ' ' & {ledger.id}";
        foreach (var (kind, report) in Kinds(Whole(Summaries(), section, Formula)))
        {
            string text = await Text(report), beside = await Text(Grid(report, "Report footer"));
            foreach (string row in GridRows.Append("1.00 2.00 3.00 4.00 5.00 6.00 Total")) beside = beside.Replace(row, "");
            Assert.Equal((kind, string.Join(' ', $"{text} North South West Total".Split(' ').Order())), (kind, string.Join(' ', beside.Split(' ', StringSplitOptions.RemoveEmptyEntries).Order())));
        }
    }

    // A print of a report with something that RptStudio does not insert.
    private static async Task<(string[] Lines, byte[][] Images)> Print(byte[] report, Func<ReportDefinition, ReportLayout, ReportLayout> change, params string[] warnings)
    {
        var parsed = RptParser.Parse(new MemoryStream(report)).Report!;
        var layout = ReportDocument.Open(report).Layout;
        parsed.GroupSelectionFormula = layout.Selections.Group ?? "";
        layout = change(parsed, layout);
        var (pdf, given) = await RunningTotalPageFooterTests.RenderPipelineAsync(parsed, layout, System.Text.Json.Nodes.JsonNode.Parse(Rows(Ledger).GetRawText())!.AsObject());
        Assert.Equal(warnings, given);
        using var document = UglyToad.PdfPig.PdfDocument.Open(pdf);
        return (RunningTotalPrintTests.Lines(pdf).Select(l => l[(l.IndexOf(' ') + 1)..]).ToArray(), document.GetPages().SelectMany(p => p.GetImages()).Select(i => i.RawBytes.ToArray()).ToArray());
    }

    // Moves the cross-tab or the chart from the report footer to the footer of a group.
    private static Task<(string[] Lines, byte[][] Images)> InGroup(byte[] report, int level = 0) => Print(report, (parsed, layout) =>
    {
        var from = parsed.Sections.Single(s => s.Type == SectionType.ReportFooter);
        var to = parsed.Sections.Single(s => s.Type == SectionType.GroupFooter && s.GroupLevel == level);
        to.Objects.AddRange(from.Objects);
        from.Objects.Clear();
        to.HeightTwips = from.HeightTwips;
        int source = parsed.Sections.IndexOf(from), target = parsed.Sections.IndexOf(to);
        var moved = layout.Sections.Single(s => s.FileIndex == source).Objects;
        return layout with { Sections = [.. layout.Sections.Select(s => s with { Objects = s.FileIndex == target ? [.. s.Objects, .. moved] : s.FileIndex == source ? [] : s.Objects })] };
    });

    // Each region that prints has a grid with all its own records.
    [Fact]
    public async Task ACrossTabInAGroupCountsTheGroupsInItThatDoNotPrint()
    {
        foreach (var (kind, report) in Kinds(Grid(Summaries(), "Report footer")))
        {
            string text = string.Join(' ', (await InGroup(report)).Lines);
            Assert.Contains("10.00 25.00 40.00 75.00", kind + " " + text);
            Assert.Contains("50.00 3.00 53.00", kind + " " + text);
            Assert.Equal((kind, kind is "all" or "top"), (kind, text.Contains("West")));
            Assert.DoesNotContain("135.00", text);
        }
    }

    private static byte[] Chart(byte[] report, string category, string section = "Report footer")
    {
        var doc = ReportDocument.Open(report);
        return doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == section), "Chart", "Bars", new(0, 400, 7200, 4320)) { Chart = new("Bar", category, [new(Amount)]) });
    }

    private static async Task CheckBars(byte[] report, int high, int ticks, int[] values, params int[] ids)
    {
        var print = await PrintedReport.RenderAsync(report, Rows(ids.Length == 0 ? Ledger : Ledger.Where(r => ids.Contains(r.Id))));
        Assert.Empty(print.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(print.Pdf);
        ChartAuthoringPrintTests.AssertPositiveBars(Assert.Single(pdf.GetPages()), high, ticks, values);
    }

    // The expected chart is that of a report where every group prints, on the records with these ids.
    private static byte[] EveryGroup(byte[] report) => Selected(report, "Sum({ledger.amount}, {ledger.region}) > 0");

    [Theory]
    // A chart on a group shows the groups that print, each with all its records. West does not print with the selection.
    [InlineData("ledger.region", "selection", 1, 2, 3, 4, 5)]
    [InlineData("ledger.region", "top", 1, 2, 3, 4, 5, 6)]
    [InlineData("ledger.region", "both", 1, 2, 3, 4, 5)]
    [InlineData("ledger.id", "selection", 2, 3, 4)]
    [InlineData("ledger.id", "top", 3, 4, 6)]
    [InlineData("ledger.id", "both", 3, 4)]
    public async Task AChartOnAGroupShowsTheGroupsThatPrint(string category, string kind, params int[] ids)
    {
        byte[] report = Chart(Summaries(), category);
        bool region = category == "ledger.region";
        var records = Ledger.Where(row => ids.Contains(row.Id));
        int[] expected = region ? records.GroupBy(row => row.Region).Select(g => (int)g.Sum(row => row.Amount)).ToArray()
            : records.GroupBy(row => row.Id).Select(g => (int)g.Sum(row => row.Amount)).ToArray();
        await CheckBars(EveryGroup(report), region ? 80 : 50, region ? 9 : 6, expected, ids);
        await CheckBars(Kinds(report).Single(k => k.Kind == kind).Report, region ? 80 : 50, region ? 9 : 6, expected);
        await CheckBars(EveryGroup(report), 50, 6, [50], 4);
    }

    [Theory]
    [InlineData("Report header")]
    [InlineData("Report footer")]
    public async Task AChartOnAFieldCountsTheGroupsThatDoNotPrint(string section)
    {
        byte[] report = Chart(ReportDocument.Open(Table()).InsertGroup(new("", "ledger.region", "Ascending", Amount)), "ledger.id", section);
        int[] all = [10, 25, 40, 50, 3, 7];
        await CheckBars(EveryGroup(report), 50, 6, all);
        await CheckBars(Selected(report, "Sum({ledger.amount}, {ledger.region}) > 60"), 50, 6, all);
        await CheckBars(Rank(report, 1), 50, 6, all);
        await CheckBars(EveryGroup(report), 40, 9, [10, 25, 40], 1, 2, 3);
    }

    [Theory]
    [InlineData("Report header", false)]
    [InlineData("Report header", true)]
    [InlineData("Report footer", false)]
    [InlineData("Report footer", true)]
    public async Task AStoredColumnPercentageKeepsUnprintedRecordsOnDatabaseAxes(string section, bool field)
    {
        foreach (var (kind, report) in Kinds(CrossTabLevelTests.ColumnPercentage(Grid(Summaries(), section, field: field), target: 1)))
        {
            string text = await Text(report);
            Assert.Contains("100.00 100.00 100.00 100.00 100.00 100.00 100.00", kind + " " + text);
            Assert.Contains("100.00 100.00 100.00 0.00 0.00 0.00 55.56", kind + " " + text);
        }
    }

    // The kind of each amount comes from the print, where the records that do not print have none. RptStudio inserts no such cross-tab.
    private static byte[] PrintTimeGrid() =>
        Script(Grid(Summaries(), "Report footer", field: true), "Size", "WhilePrintingRecords; If {ledger.amount} > 10 Then 'Large' Else 'Small'");

    private const string PrintedGroupsOnly = "The cross-tab beside a field in the report header or footer counts only the groups that print: it reads a value that a report calculates while it prints.";

    private static async Task<string> Sizes(byte[] file, params string[] warnings) =>
        string.Join(' ', (await Print(file, (parsed, layout) =>
        {
            parsed.Sections.SelectMany(s => s.Objects).OfType<CrossTabObject>().Single().ColumnGroupFields[0] = "@Size";
            return layout with { Sections = [.. layout.Sections.Select(s => s with { Objects = [.. s.Objects.Select(o => o.CrossTab is { } grid ? o with { CrossTab = grid with { Columns = [new("@Size", null)] } } : o)] })] };
        }, warnings)).Lines);

    private static byte[] HideRowTotal(byte[] report)
    {
        var doc = ReportDocument.Open(report);
        var grid = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var options = grid.CrossTab!.Options with { RowGrandTotals = false };
        return doc.SaveDesign(new() { Grids = { [grid.Id] = options } });
    }

    [Theory]
    [InlineData("Report header", false, false)]
    [InlineData("Report header", true, false)]
    [InlineData("Report footer", false, false)]
    [InlineData("Report footer", true, false)]
    [InlineData("Report footer", true, true)]
    public async Task AStoredColumnPercentageDoesNotUseDiscardedRowsOnlyInTheDenominator(string section, bool beside, bool selection)
    {
        byte[] report = CrossTabLevelTests.ColumnPercentage(NorthOnly(Grid(Summaries(), section, field: beside)), target: 1);
        if (selection) report = Selected(report);
        var doc = ReportDocument.Open(report);
        string id = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null).Id;
        var preview = doc.PreviewCrossTab(id, Rows(Ledger).GetProperty("rows").GetRawText());
        Assert.Equal(["55.56", "39.26", "5.19", "100.00"], preview.Rows.Select(r => r[^1]));
        string text = await Text(report);
        Assert.Contains("Total 100.00 100.00 100.00 100.00 100.00 100.00 100.00", text);
        Assert.Contains("North 100.00 100.00 100.00 0.00 0.00 0.00 55.56", text);
    }

    [Fact]
    public async Task AStoredColumnPercentageKeepsDiscardedRecordsWhenTheRightTotalIsHidden()
    {
        byte[] report = CrossTabLevelTests.ColumnPercentage(NorthOnly(Grid(Summaries(), "Report footer", field: true)), target: 1);
        string text = await Text(HideRowTotal(report), Rows([("North", 1, 10m), ("South", 1, 30m)]));
        Assert.Contains("North 25.00 South 75.00 Total 100.00", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoredColumnPercentageReadsEachSubreportsOwnFilteredRecords(bool discard)
    {
        byte[] report = CrossTabLevelTests.ColumnPercentage(Grid(Summaries(), "Report footer", field: true), target: 1);
        byte[] child = Select(ReportDocument.Open(report).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" })), "Record selection", "{ledger.amount} < {?Key}");
        string text = await Text(Linked(discard ? NorthOnly(child) : Selected(child)), LinkedRows([45, 30], Ledger));
        Assert.Contains("88.24", text); // 75 of 85 for amounts less than 45
        Assert.Contains("77.78", text); // 35 of 45 for amounts less than 30
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStoredColumnPercentageOnPrintedValuesCannotMixSpecifiedOrderAndAllRows(bool selection)
    {
        byte[] report = CrossTabLevelTests.ColumnPercentage(NorthOnly(PrintTimeGrid()), target: 1);
        if (selection) report = Selected(report);
        Assert.Contains("specified order", (await Assert.ThrowsAsync<InvalidDataException>(() => Sizes(report))).Message);
        Assert.Contains("Total 100.00 100.00", await Sizes(HideRowTotal(report)));
    }

    [Fact]
    public async Task AStoredColumnPercentageOfPrintedValuesCannotMixTopNAndAllRows()
    {
        byte[] report = CrossTabLevelTests.ColumnPercentage(PrintTimeGrid(), target: 1);
        Assert.Contains("100.00 100.00 100.00", await Sizes(Selected(report)));
        foreach (byte[] source in new[] { report, Selected(report) })
            Assert.Contains("Top N", (await Assert.ThrowsAsync<InvalidDataException>(() => Sizes(Rank(source, 1, level: 1)))).Message);

        byte[] withoutTotal = HideRowTotal(report);
        Assert.Contains("Total 100.00 100.00", await Sizes(Rank(withoutTotal, 1, level: 1), PrintedGroupsOnly));
    }

    [Fact]
    public async Task ACrossTabOnAValueFromThePrintCountsTheGroupsThatPrint()
    {
        byte[] report = PrintTimeGrid();
        Assert.Contains("60.00 15.00 75.00", await Sizes(report));
        Assert.Contains("60.00 5.00 65.00", await Sizes(Selected(report)));
        Assert.Contains("90.00 7.00 97.00", await Sizes(Rank(report, 1, level: 1), PrintedGroupsOnly));
    }
}
