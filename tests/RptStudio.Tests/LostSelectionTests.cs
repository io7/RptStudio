using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// The converter made a filter only of a selection with a comparison, And or Or in it. It left out the others, and every
// record printed. A function that the report engine does not know made the filter keep no record. Neither gave a warning.
public sealed class LostSelectionTests
{
    private static readonly object[] Sales = [Row("Oslo", 10), Row("Bergen", 200), Row("Oslo", 30)];

    private static object Row(string city, int amount) => new Dictionary<string, object> { ["sales.city"] = city, ["sales.amount"] = amount };

    private static ReportDocument Script(ReportDocument doc, string name, string type, string text) => Open(doc.SetScript(new("", name, "Crystal", type, text)));

    private static readonly Lazy<ReportDocument> Plain = new(() =>
    {
        var doc = Open(ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("amount", TableColumnType.Number)]));
        doc = Script(doc, "Large", "Boolean", "{sales.amount} > 20");
        doc = Script(doc, "Oslo", "Boolean", "{sales.city} = \"Oslo\"");
        doc = Script(doc, "Small", "Boolean", "Not {@Large}");
        doc = Parameter(Parameter(doc, new() { Name = "On", Type = "Boolean" }), new() { Name = "Off", Type = "Boolean" });
        doc = Parameter(doc, new() { Name = "Limit", Type = "Number" });
        doc = Script(doc, "Asks", "Boolean", "{?Off}");
        doc = Open(doc.SetScript(new("", "IsBig", "Crystal", "Auto", "Function (NumberVar n) n > 20") { Kind = "Custom function" }));
        return Place(doc, "Details", "Amount", "sales.amount", null, 1000);
    });

    private static readonly Dictionary<string, object> Answers = new() { ["On"] = true, ["Off"] = false, ["Limit"] = 100 };

    private static async Task<(string Text, IReadOnlyList<string> Warnings)> Print(ReportDocument doc, object data, bool saved = false)
    {
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(data), applySavedSelection: saved);
        using var pdf = PdfDocument.Open(print.Pdf);
        return (string.Join(" ", pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text)).Replace(".00", ""), print.Warnings);
    }

    private static ReportDocument Inside(ReportDocument child, string main = "main", TableColumnType type = TableColumnType.Number)
    {
        var doc = Open(ReportDocument.CreateFromTable(main, [new("id", type)]));
        return Open(doc.InsertControl(new("", Section(doc, "Details"), "Subreport", "Lines", new(0, 0, 9000, 600)) { ReportName = "Lines.rpt", Report = child.SaveDesign(new()) }));
    }

    public static TheoryData<string, string> Lost => new()
    {
        { "Not {@Large}", "10" },
        { "not({@Large}); // the small ones", "10" },
        { "Not {?On}; // nothing", "" },
        { "If {?Off} Then True; // nothing\n// more", "" },
        { "Not {@Small}", "200 30" },
        { "Not Not {@Large}", "200 30" },
        { "False", "" },
        { "No", "" },
        { "Not True", "" },
        { "{@Large} Xor {@Oslo}", "10 200" },
        { "{@Large} Eqv {@Oslo}", "30" },
        { "{@Large} Imp {@Oslo}", "10 30" },
        { "If {@Large} Then True Else False", "200 30" },
        { "If {@Large} Then False Else True", "10" },
        { "If {@Large} Then {@Oslo} Else True", "10 30" },
        { "If {@Large} Then True", "200 30" },
        { "IIf({@Large}, True, False)", "200 30" },
        { "Switch({@Large}, True, True, False)", "200 30" },
        { "Choose(2, {@Large}, False)", "" },
        { "CBool({sales.amount} - 10)", "200 30" },
        { "IsNumeric({sales.city})", "" },
        { "Local BooleanVar b := {@Large}; Not b", "10" },
        { "Global BooleanVar g := {@Large}; g", "200 30" },
        { "WhileReadingRecords; {@Large}", "200 30" },
        { "BeforeReadingRecords; False", "" },
        { "{?Off}", "" },
        { "Not {?On}", "" },
        { "If {?Off} Then True Else {@Large}", "200 30" },
        // The report engine knows none of these functions.
        { "Sqr({sales.amount} * 10) = 10", "10" },
        { "Sgn({sales.amount} - 30) = -1", "10" },
        { "Log({sales.amount}) > 3", "200 30" },
        { "UBound(Split({sales.city}, \"l\")) = 2", "10 30" },
        { "{@Oslo} And Exp(0) = 1", "10 30" },
    };

    [Theory]
    [MemberData(nameof(Lost))]
    public async Task ThePrintAppliesEverySelection(string selection, string amounts)
    {
        var (text, warnings) = await Print(Select(Plain.Value, selection), new { rows = Sales, parameters = Answers });
        Assert.Equal(amounts, text);
        Assert.Empty(warnings);
    }

    [Theory]
    [MemberData(nameof(Lost))]
    public async Task ASubreportAppliesEverySelection(string selection, string amounts)
    {
        var (text, warnings) = await Print(Inside(Select(Plain.Value, selection)), new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } },
            subreports = new { Lines = Sales }, subreportParameters = new { Lines = Answers } });
        Assert.Equal(amounts, text);
        Assert.Empty(warnings);
    }

    // These print every record, and a selection that the report engine applies keeps doing so.
    public static TheoryData<string, string> Applied => new()
    {
        { "True", "10 200 30" },
        { "Not False", "10 200 30" },
        { "{?On}", "10 200 30" },
        { "Not {?Off}", "10 200 30" },
        { "{@Large}", "200 30" },
        { "// {@Large}", "10 200 30" },
        { "\r\n  // nothing selected\r\n// yet;\r\n", "10 200 30" },
        { "{sales.amount} In 10 To 40", "10 30" },
        { "InStr({sales.city}, \"slo\") > 0", "10 30" },
    };

    // The formula engine calculates these for their text, currency or date.
    public static TheoryData<string, string> Calculated => new()
    {
        { "{@Town} = \"oslo\"", "10 30" },
        { "{@Town} <> \"oslo\"", "200" },
        { "Not ({@Town} <> \"oslo\")", "10 30" },
        { "{@Price} > CCur(20)", "200 30" },
        { "{@Day} > Date(2024, 1, 15)", "200 30" },
        { "{@Read}", "200 30" },
        { "Not {@Read}", "10" },
        { "Sgn({@Read2} - {@Least}) = 1", "200 30" },
    };

    // Preview data can hold an answer for one record.
    [Theory]
    [InlineData("Not {?On}", "10")]
    [InlineData("Not {@Asks}", "200")]
    public async Task ASelectionReadsTheAnswerOfItsRecord(string selection, string printed)
    {
        var rows = new[] { (10, false, true), (200, true, false) }.Select(r => new Dictionary<string, object> { ["sales.city"] = "Oslo", ["sales.amount"] = r.Item1, ["?On"] = r.Item2, ["?Off"] = r.Item3 });
        var (text, warnings) = await Print(Select(Plain.Value, selection), new { rows, parameters = Answers });
        Assert.Equal(printed, text);
        Assert.Empty(warnings);
    }

    // The read pass takes the formulas that its own formulas read into columns. In a subreport with a parameter these are
    // empty until it prints.
    private static ReportDocument Shared(bool parameters, string? score)
    {
        var doc = Plain.Value;
        if (!parameters)
        {
            doc = Open(ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("amount", TableColumnType.Number)]));
            doc = Script(Script(Script(doc, "Large", "Boolean", "{sales.amount} > 20"), "Oslo", "Boolean", "{sales.city} = \"Oslo\""), "Small", "Boolean", "Not {@Large}");
            doc = Place(doc, "Details", "Amount", "sales.amount", null, 1000);
        }
        foreach (var (name, type, text) in new[] { ("Town", "String", "{sales.city}"), ("Price", "Currency", "CCur({sales.amount})"), ("Day", "Date", "Date(2024, 1, 1) + {sales.amount}"),
            ("Read", "Boolean", "WhileReadingRecords; {sales.amount} > 20"), ("Read2", "Number", "WhileReadingRecords; {sales.amount} * 1"), ("Least", "Number", "BeforeReadingRecords; 20") })
            doc = Script(doc, name, type, text);
        return score == null ? doc : Place(Script(doc, "Score", "String", "WhileReadingRecords; \"<\" & (" + score + ") & \">\""), "Details", "ScoreField", "@Score", "Formula", 5000);
    }

    private const string Score = "ToText({@Large}) & ToText({@Oslo}) & ToText({@Small}) & Left({@Town}, 1) & ToText({@Price}, 0) & ToText({@Day}, \"dd\") & ToText({@Read}) & ToText({@Read2} - {@Least}, 0)";

    private static async Task<(string Main, string Sub)> PrintBoth(ReportDocument doc, bool parameters)
    {
        static string Without(string text) => System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(text, "<[^>]*>", ""), " +", " ").Trim();
        var rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } };
        var main = await Print(doc, parameters ? new { rows = Sales, parameters = Answers } : new { rows = Sales });
        var sub = await Print(Inside(doc), parameters ? new { rows, subreports = new { Lines = Sales }, subreportParameters = new { Lines = Answers } } : new { rows, subreports = new { Lines = Sales } });
        Assert.Empty(main.Warnings.Concat(sub.Warnings));
        return (Without(main.Text), Without(sub.Text));
    }

    [Theory]
    [MemberData(nameof(Lost))]
    [MemberData(nameof(Applied))]
    [MemberData(nameof(Calculated))]
    public async Task ASelectionCanShareItsFormulasWithTheReadPass(string selection, string amounts)
    {
        foreach (bool parameters in selection.Contains('?') ? new[] { true } : [false, true])
            foreach (string? score in parameters ? new[] { null, Score, Score + " & ToText({?Limit}, 0)" } : [null, Score])
                Assert.Equal((score, (amounts, amounts)), (score, await PrintBoth(Select(Shared(parameters, score), selection), parameters)));
    }

    // What the report prints beside the amounts, from the same formulas.
    [Theory]
    [InlineData("Currency", "{@Price} * 2", "10 $20 200 $400 30 $60")]
    [InlineData("String", "\"p\" & {@Price}", "10 p$10 200 p$200 30 p$30")]
    [InlineData("String", "If {@Town} <> \"OSLO\" Then \"far\" Else \"near\"", "10 near 200 far 30 near")]
    [InlineData("String", "ToText({@Day}, \"dd.MM\")", "10 11.01 200 19.07 30 31.01")]
    [InlineData("Currency", "CCur({@Read2} + {@Least})", "10 $30 200 $220 30 $50")]
    public async Task AFormulaCanShareItsFormulasWithTheReadPass(string type, string text, string printed)
    {
        foreach (bool parameters in new[] { false, true })
            foreach (string? score in new[] { null, Score })
            {
                var doc = Place(Script(Shared(parameters, score), "Shown", type, text), "Details", "ShownField", "@Shown", "Formula", 3000);
                Assert.Equal((score, (printed, printed)), (score, await PrintBoth(doc, parameters)));
            }
    }

    [Fact]
    [InvariantCulture]
    public async Task AGroupCanShareItsFormulaWithTheReadPass()
    {
        foreach (string? score in new[] { null, Score + " & ToText({@Tens}, 0)" })
        {
            var doc = Script(Shared(false, null), "Tens", "Number", "{sales.amount} / 10");
            foreach (var (name, answer) in Answers) doc = Parameter(doc, new() { Name = name, Type = answer is bool ? "Boolean" : "Number" });
            if (score != null) doc = Place(Script(doc, "Score", "String", "WhileReadingRecords; \"<\" & (" + score + ") & \">\""), "Details", "ScoreField", "@Score", "Formula", 5000);
            var (main, sub) = await PrintBoth(Open(doc.InsertGroup(new("", "@Tens", "Ascending"))), true);
            Assert.Equal("1.0 10 3.0 30 20.0 200", main);
            Assert.Equal(main, sub);
        }
    }

    // A counter is known only when the records are read. The print keeps the records that it selects.
    [Theory]
    [InlineData("{@Count} < 3", "10 200")]
    [InlineData("Not {@Few}", "30")]
    [InlineData("If {@Few} Then True Else False", "10 200")]
    [InlineData("CCur({@Count}) < CCur(3)", "10 200")]
    public async Task ASelectionCanReadACounter(string selection, string amounts)
    {
        foreach (bool parameters in new[] { false, true })
            foreach (string? score in new[] { null, Score })
            {
                var doc = Script(Script(Shared(parameters, score), "Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n"), "Few", "Boolean", "{@Count} < 3");
                Assert.Equal((score, (amounts, amounts)), (score, await PrintBoth(Select(doc, selection), parameters)));
            }
    }

    [Theory]
    [MemberData(nameof(Applied))]
    public async Task OtherSelectionsPrintAsBefore(string selection, string amounts)
    {
        var (text, warnings) = await Print(Select(Plain.Value, selection), new { rows = Sales, parameters = Answers });
        Assert.Equal(amounts, text);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("Not {@Large}", "10")]
    [InlineData("If {@Large} Then {@Oslo} Else True", "10 30")]
    [InlineData("False", "")]
    public async Task TheSavedDataSelectionIsAppliedToo(string selection, string amounts)
    {
        var doc = Select(Plain.Value, selection, "Saved data selection");
        object data = new { rows = Sales, parameters = Answers };
        Assert.Equal("10 200 30", (await Print(doc, data)).Text);
        Assert.Equal(amounts, (await Print(doc, data, saved: true)).Text);
        Assert.Equal(amounts.Replace("10", "").Trim(), (await Print(Select(doc, "{sales.amount} > 20; // the large ones"), data, saved: true)).Text);
    }

    [Fact]
    public async Task ACommentInPlaceOfEitherSelectionSelectsNothing()
    {
        object data = new { rows = Sales, parameters = Answers };
        Assert.Equal("200 30", (await Print(Select(Select(Plain.Value, "// none", "Saved data selection"), "Not {@Small}"), data, saved: true)).Text);
        Assert.Equal("200 30", (await Print(Select(Select(Plain.Value, "Not {@Small}", "Saved data selection"), "// none"), data, saved: true)).Text);
    }

    // The report engine reads an answer to a Boolean parameter as text too, and an empty one as False or 0. A formula
    // in the selection reads the same value.
    [Theory]
    [InlineData("Not {?On}", "On", "0", "10 200 30")]
    [InlineData("Not {?On}", "On", "1", "")]
    [InlineData("Not {?On}", "On", 0, "10 200 30")]
    [InlineData("Not {?On}", "On", " True ", "")]
    [InlineData("Not {?On}", "On", "", "10 200 30")]
    [InlineData("{?On}", "On", "1", "10 200 30")]
    [InlineData("{?On}", "On", "0", "")]
    [InlineData("Not ({sales.amount} > {?Limit})", "Limit", "", "")]
    [InlineData("Not ({sales.amount} > {?Limit})", "Limit", "100", "10 30")]
    // An answer of another type counts as an empty one, and a warning names it.
    [InlineData("Not {?On}", "On", "yes", "10 200 30", true)]
    [InlineData("Not ({sales.amount} > {?Limit})", "Limit", "many", "", true)]
    public async Task ASelectionReadsTheAnswerAsThePrintDoes(string selection, string parameter, object answer, string amounts, bool warned = false)
    {
        var answers = new Dictionary<string, object>(Answers) { [parameter] = answer };
        foreach (var doc in new[] { Select(Plain.Value, selection), Select(Script(Plain.Value, "Keep", "Boolean", selection), "{@Keep}") })
        {
            var (text, warnings) = await Print(doc, new { rows = Sales, parameters = answers });
            Assert.Equal(amounts, text);
            if (warned) Assert.Contains($"'{parameter}'", Assert.Single(warnings));
            else Assert.Empty(warnings);
        }
    }

    // In a report that converts nulls, IsNull of a column is False for every record.
    [Theory]
    [InlineData("IsNull({sales.amount})", "30", "")]
    [InlineData("IsNull(({sales.amount})) // none", "30", "")]
    [InlineData("Not IsNull({sales.amount})", "10 200", "10 200 0")]
    [InlineData("IsNull({sales.amount}) Or {sales.amount} = 10", "10 30", "10")]
    [InlineData("If IsNull({sales.amount}) Then False Else True", "10 200", "10 200 0")]
    public async Task ANullIsSelectedAsTheReportReadsIt(string selection, string kept, string converted)
    {
        object[] rows = [Sales[0], Sales[1], new Dictionary<string, object?> { ["sales.city"] = "Oslo", ["sales.amount"] = null }];
        var doc = Select(Plain.Value, selection);
        Assert.Equal(kept.Replace("30", "").Trim(), (await Print(doc, new { rows, parameters = Answers })).Text);
        doc = Open(GroupOrderPrintTests.ConvertNulls(doc.SaveDesign(new())));
        Assert.Equal(converted, (await Print(doc, new { rows, parameters = Answers })).Text);
    }

    // The parser keeps an SQL expression as a formula, which the report engine calculates. The formula engine has no value for it.
    [Theory]
    [InlineData("Left({%Code}, 2) = \"AB\"", false)]
    [InlineData("InStr({%Code}, {@Part}) > 0", false)]
    [InlineData("Not {%Code}", true)]
    public void AnSqlExpressionIsAFieldOfTheReportEngine(string selection, bool lost)
    {
        var report = new Majorsilence.Crystal.Model.ReportDefinition { Fields = [
            new Majorsilence.Crystal.Model.Fields.DatabaseField { Name = "code", ColumnName = "code", TableName = "sales", DataType = "String" },
            new Majorsilence.Crystal.Model.Fields.FormulaField { Name = "%Code", FormulaText = "{sales.code}", ResultType = "String" },
            new Majorsilence.Crystal.Model.Fields.FormulaField { Name = "Part", FormulaText = "Left({%Code}, 1)", ResultType = "String" }] };
        Assert.Equal(lost, ConvertedSelection.Lost(report, selection));
        // The read pass applies the selection to the same field.
        if (!selection.Contains('@')) Assert.Equal(lost, ConvertedSelection.Lost(ReadTimeOrder.From(report, selection, new HashSet<string>(), new Dictionary<string, ReportFormula>())!, selection));
    }

    // Only a comment names the formula, which the report engine cannot read in a selection.
    [Fact]
    public async Task ACommentInTheSelectionOfASubreportNamesNoFormula()
    {
        var child = Select(Script(Plain.Value, "Old", "Number", "GroupNumber"), "{sales.amount} > {?Limit} // formerly {@Old}");
        Assert.Equal("200", (await Print(Inside(child), new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = Sales }, subreportParameters = new { Lines = Answers } })).Text);
    }

    // An optional parameter without a value is an answer too.
    [Theory]
    [InlineData("HasValue({?Least}) Or Sgn({sales.amount} - 100) = 1")]
    [InlineData("HasValue({?Least}) Or {sales.amount} > 100")]
    public async Task TheReadPassAppliesASelectionWithAnOptionalParameter(string selection)
    {
        var doc = Parameter(Plain.Value, new() { Name = "Least", Type = "Number", Optional = true });
        doc = Script(Select(doc, selection), "Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n");
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", "Count", new(5000, 0, 2000, 240)) { Binding = "@Count", BindingKind = "Formula" }));
        Assert.Equal("200 1", (await Print(doc, new { rows = Sales, parameters = Answers })).Text);
    }

    // A column can have the word in its name. The selection is then no other one than before.
    [Fact]
    public async Task ANameIsNoCallOfHasValue()
    {
        var doc = Open(ReportDocument.CreateFromTable("sales", [new("HasValueFlag", TableColumnType.Number), new("amount", TableColumnType.Number)]));
        doc = Script(Select(Place(doc, "Details", "Amount", "sales.amount", null, 0), "{sales.HasValueFlag} > 0 Or {sales.amount} = 1"), "Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n");
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", "Count", new(5000, 0, 2000, 240)) { Binding = "@Count", BindingKind = "Formula" }));
        var rows = new[] { new Dictionary<string, object?> { ["sales.HasValueFlag"] = null, ["sales.amount"] = 1 }, new Dictionary<string, object?> { ["sales.HasValueFlag"] = 1, ["sales.amount"] = 2 } };
        Assert.Equal("1 1 2 2", Regex.Replace((await Print(doc, new { rows })).Text, @"\.00\b", ""));
    }

    // The print of a subreport leaves out what HasValue turns off. The answer of a main report with a parameter of that name turns it on.
    [Theory]
    [InlineData("If HasValue({?Least}) Then Sgn({sales.amount} - {?Least}) = 1 Else {sales.amount} > 20")]
    [InlineData("If HasValue({?Least}) Then {sales.amount} > {?Least} Else {sales.amount} > 20")]
    [InlineData("If HasValue({?Least}) Then Sgn({sales.amount} - {?Least}) = 1 Else {sales.amount} % 100 > 20 Or {sales.amount} = 200")]
    public async Task TheReadPassAppliesTheSamePartAsASubreport(string selection)
    {
        var doc = Script(Select(Parameter(Plain.Value, new() { Name = "Least", Type = "Number", Optional = true }), selection), "Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n");
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", "Count", new(5000, 0, 2000, 240)) { Binding = "@Count", BindingKind = "Formula" }));
        var rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } };
        Assert.Equal("200 1 30 2", (await Print(Inside(doc), new { rows, subreports = new { Lines = Sales }, subreportParameters = new { Lines = Answers } })).Text);
        doc = Select(doc, selection.Replace("Sgn({sales.amount} - {?Least}) = 1", "{sales.amount} > {?Least}", StringComparison.Ordinal));
        var main = Parameter(Inside(doc), new() { Name = "Least", Type = "Number" });
        Assert.Equal("200 1", (await Print(main, new { rows, parameters = new { Least = 100 }, subreports = new { Lines = Sales }, subreportParameters = new { Lines = Answers } })).Text);
    }

    // A link without a value selects no record, so its report footer counts none.
    [Theory]
    [InlineData("{sales.city} = {?Town} And Sgn({sales.amount} - 5) = 1")]
    [InlineData("{sales.city} = {?Town}")]
    public async Task TheReadPassCountsNothingForALinkWithoutAValue(string selection)
    {
        var child = Select(Parameter(Plain.Value, new() { Name = "Town", Type = "String" }), selection);
        child = Script(Script(child, "Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n"), "Total", "String", "WhilePrintingRecords; NumberVar n; \"n\" & ToText(n, 0)");
        child = Open(child.InsertControl(new("", Section(child, "Details"), "Field", "Count", new(5000, 0, 2000, 240)) { Binding = "@Count", BindingKind = "Formula" }));
        int footer = child.Layout.Sections.ToList().FindIndex(x => x.Name.StartsWith("Report Footer", StringComparison.OrdinalIgnoreCase));
        child = Open(child.InsertControl(new("", footer, "Field", "Total", new(0, 0, 2000, 240)) { Binding = "@Total", BindingKind = "Formula" }));
        var doc = Inside(child, "lead", TableColumnType.Text);
        doc = Open(doc.SetSubreportLinks([new(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines").Id, "Town", "lead.id", "Add")]));
        var (text, _) = await Print(doc, new { rows = new[] { "Oslo", null, "", "Bergen" }.Select(c => new Dictionary<string, object?> { ["lead.id"] = c }),
            subreports = new { Lines = Sales.Append(Row("", 50)) }, subreportParameters = new { Lines = Answers } });
        Assert.Equal("10 1 30 2 n2 n0 50 1 n1 200 1 n1", text);
    }

    // HasValue of a link is true for the whole print. The read pass must not leave out a record that prints.
    [Theory]
    [InlineData("HasValue({?Note}) And {sales.city} = {?Town}")]
    [InlineData("{sales.city} = {?Town} And (HasValue({?Note}) Or {sales.amount} > 20)")]
    public async Task ALinkWithoutAValueLosesNoValueOfTheReadPass(string selection)
    {
        var child = Parameter(Parameter(Plain.Value, new() { Name = "Town", Type = "String" }), new() { Name = "Note", Type = "String" });
        child = Script(Select(child, selection), "Score", "Number", "WhileReadingRecords; 100 / ({sales.amount} - 5)");
        child = Open(child.InsertControl(new("", Section(child, "Details"), "Field", "Score", new(5000, 0, 2000, 240)) { Binding = "@Score", BindingKind = "Formula" }));
        var doc = Open(ReportDocument.CreateFromTable("lead", [new("id", TableColumnType.Text), new("note", TableColumnType.Text)]));
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Subreport", "Lines", new(0, 0, 9000, 600)) { ReportName = "Lines.rpt", Report = child.SaveDesign(new()) }));
        string id = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines").Id;
        doc = Open(doc.SetSubreportLinks([new(id, "Town", "lead.id", "Add"), new(id, "Note", "lead.note", "Add")]));
        // The record of Bergen has a zero, and it belongs to another parent.
        var (text, _) = await Print(doc, new { rows = new[] { new Dictionary<string, object?> { ["lead.id"] = "Oslo", ["lead.note"] = null } },
            subreports = new { Lines = new[] { Row("Oslo", 25), Row("Bergen", 5), Row("Oslo", 30) } }, subreportParameters = new { Lines = Answers } });
        Assert.Equal("25 5 30 4", text);
    }

    // Earlier versions linked a parameter that takes only a range. It has the one value of the link in the selection.
    [Theory]
    [InlineData("{sales.city} = {?Town}")]
    [InlineData("{sales.city} = {?Town} And Sgn({sales.amount} - 5) = 1")]
    public async Task AnOlderLinkToARangeSelectsInTheReadPass(string selection)
    {
        var child = Parameter(Plain.Value, new() { Name = "Town", Type = "String", ValueKind = "Range" });
        child = Script(Select(child, selection), "Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n");
        child = Open(child.InsertControl(new("", Section(child, "Details"), "Field", "Count", new(5000, 0, 2000, 240)) { Binding = "@Count", BindingKind = "Formula" }));
        var doc = ControlTests.LinkAsEarlier(Inside(child, "lead", TableColumnType.Text), "Lines", "Town", "lead.id");
        var (text, _) = await Print(doc, new { rows = new[] { new Dictionary<string, object?> { ["lead.id"] = "Oslo" } },
            subreports = new { Lines = new[] { Row("Bergen", 200), Row("Oslo", 10), Row("Oslo", 30) } }, subreportParameters = new { Lines = Answers } });
        Assert.Equal("10 1 30 2", text);
    }

    // It has one value in each opening, also when the parent report links none and gives the answer for the place.
    [Fact]
    public async Task ARangeWithOneValueKeepsItForEachOpening()
    {
        var child = Parameter(Plain.Value, new() { Name = "Town", Type = "String", ValueKind = "Range" });
        child = Script(Select(child, "{sales.city} = {?Town}"), "Read", "String", "WhileReadingRecords; {sales.city}");
        child = Open(child.SetObjectFormat(new(new("", Section: Section(child, "Details")), [new("SectionSuppress", Formula: "If IsNull({@Read}) Then True Else {@Read} > \"P\"", Syntax: "Crystal")])));
        var doc = ControlTests.LinkAsEarlier(Inside(child, "lead", TableColumnType.Text), "Lines", "Town", "lead.id");
        object[] lines = [Row("Bergen", 200), Row("Oslo", 10), Row("Rome", 30)];
        var (text, _) = await Print(doc, new { rows = new[] { "Oslo", "Bergen", "Rome" }.Select(c => new Dictionary<string, object?> { ["lead.id"] = c }), subreports = new { Lines = lines }, subreportParameters = new { Lines = Answers } });
        Assert.Equal("10 200", text);
        child = Script(Select(Parameter(Plain.Value, new() { Name = "Town", Type = "String", ValueKind = "Range" }), "{sales.city} = {?Town}"), "Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n");
        child = Open(child.InsertControl(new("", Section(child, "Details"), "Field", "Count", new(5000, 0, 2000, 240)) { Binding = "@Count", BindingKind = "Formula" }));
        (text, _) = await Print(Inside(child), new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = lines }, subreportParameters = new { Lines = new Dictionary<string, object>(Answers) { ["Town"] = "Oslo" } } });
        Assert.Equal("10 1", text);
    }

    // A parameter that nobody answered must not let in the records of another parent. An empty link has the empty value of its type.
    [Theory]
    [InlineData("{sales.city} = {?Town} And (Not HasValue({?Least}) Or {sales.amount} >= {?Least})", "100 / ({sales.amount} - 5)", "25 5 30 4")]
    [InlineData("{sales.city} = {?Town}", "If HasValue({?Extra}) Then {?Extra} + 1 Else 99", "25 1 30 1")]
    // The link to the empty field has a value, so nothing calculates the division.
    [InlineData("{sales.city} = {?Town} And (If HasValue({?Extra}) Then True Else 100 / ({sales.amount} - 25) > 0)", "1", "25 1 30 1")]
    // Nothing is left of this selection, and the record of the other parent stays out.
    [InlineData("HasValue({?Least}) And {sales.city} = {?Town} And {sales.amount} >= {?Least}", "100 / ({sales.amount} - 5)", "")]
    public async Task AParameterWithoutAnAnswerLetsInNoOtherRecord(string selection, string formula, string printed)
    {
        var child = Parameter(Parameter(Parameter(Plain.Value, new() { Name = "Town", Type = "String" }), new() { Name = "Least", Type = "Number", Optional = true }), new() { Name = "Extra", Type = "Number" });
        child = Script(Select(child, selection), "Score", "Number", "WhileReadingRecords; " + formula);
        child = Open(child.InsertControl(new("", Section(child, "Details"), "Field", "Score", new(5000, 0, 2000, 240)) { Binding = "@Score", BindingKind = "Formula" }));
        var doc = Open(ReportDocument.CreateFromTable("lead", [new("id", TableColumnType.Text), new("extra", TableColumnType.Number)]));
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Subreport", "Lines", new(0, 0, 9000, 600)) { ReportName = "Lines.rpt", Report = child.SaveDesign(new()) }));
        string id = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines").Id;
        doc = Open(doc.SetSubreportLinks([new(id, "Town", "lead.id", "Add")]));
        doc = Open(doc.SetSubreportLink(new(id, "Extra", "lead.extra", "Add") { SelectData = false }));
        var (text, _) = await Print(doc, new { rows = new[] { new Dictionary<string, object?> { ["lead.id"] = "Oslo", ["lead.extra"] = null } },
            subreports = new { Lines = new[] { Row("Oslo", 25), Row("Bergen", 5), Row("Oslo", 30) } }, subreportParameters = new { Lines = Answers } });
        Assert.Equal(printed, text);
    }

    // HasValue is false for a parameter that nobody answered, whatever its type is. The read pass has the records of the print.
    [Theory]
    [InlineData("Number")]
    [InlineData("String")]
    [InlineData("Date")]
    public async Task TheReadPassFollowsHasValueOfAnUnansweredParameter(string type)
    {
        var child = Parameter(Plain.Value, new() { Name = "Least", Type = type, Optional = true });
        child = Script(Select(child, "If HasValue({?Least}) Then {sales.amount} > 100 Else {sales.amount} < 100"), "Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n");
        child = Open(child.InsertControl(new("", Section(child, "Details"), "Field", "Count", new(5000, 0, 2000, 240)) { Binding = "@Count", BindingKind = "Formula" }));
        var (text, _) = await Print(Inside(child), new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = Sales }, subreportParameters = new { Lines = Answers } });
        Assert.Equal("10 1 30 2", text);
    }

    // The read pass has the records in the order of the data, as for every group in specified order.
    [Fact]
    public async Task AnUnansweredParameterKeepsTheOrderOfTheReadPass()
    {
        var child = Place(Open(ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("amount", TableColumnType.Number)])), "Details", "Amount", "sales.amount", null, 1000);
        child = Open(child.InsertGroup(new("", "sales.city", "Ascending", "sales.amount")));
        child = Open(child.SetGroupOrder(new("", child.Layout.Groups[0].Id, "Specified", GroupOrderPrintTests.Named("Separate", GroupOrderPrintTests.Group("B", "Equal", "Oslo"), GroupOrderPrintTests.Group("A", "Equal", "Bergen")))));
        child = Parameter(child, new() { Name = "Least", Type = "Number", Optional = true });
        child = Script(Select(child, "Not HasValue({?Least}) Or {sales.amount} >= {?Least}"), "Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n");
        child = Open(child.InsertControl(new("", Section(child, "Details"), "Field", "Count", new(5000, 0, 2000, 240)) { Binding = "@Count", BindingKind = "Formula" }));
        var (text, _) = await Print(Inside(child), new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = Sales } });
        Assert.Contains("10 1 30 3", text);
        Assert.Contains("200 2", text);
    }

    // An opening without a town decides nothing for the next one.
    [Fact]
    public async Task AnEmptyOlderLinkLeavesTheNextOpeningAlone()
    {
        var child = Parameter(Parameter(Plain.Value, new() { Name = "Town", Type = "String", ValueKind = "Range" }), new() { Name = "Least", Type = "Number", Optional = true });
        child = Script(Select(child, "{sales.city} = {?Town} And (Not HasValue({?Least}) Or {sales.amount} >= {?Least})"), "Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n");
        child = Open(child.InsertControl(new("", Section(child, "Details"), "Field", "Count", new(5000, 0, 2000, 240)) { Binding = "@Count", BindingKind = "Formula" }));
        var doc = ControlTests.LinkAsEarlier(Inside(child, "lead", TableColumnType.Text), "Lines", "Town", "lead.id");
        var (text, _) = await Print(doc, new { rows = new[] { null, "Oslo" }.Select(c => new Dictionary<string, object?> { ["lead.id"] = c }),
            subreports = new { Lines = new[] { Row("Bergen", 200), Row("Oslo", 10), Row("Rome", 30) } }, subreportParameters = new { Lines = Answers } });
        Assert.EndsWith("10 1", text);
    }

    // Crystal's own name of a link says that the parameter has one, also in an older report without the link itself.
    [Fact]
    public async Task ALinkByItsNameIsAnAnswerWhenItsFieldIsEmpty()
    {
        const string name = "Pm-lead.extra";
        var child = Parameter(Plain.Value, new() { Name = name, Type = "Number" });
        child = Script(child, "Has", "String", "WhileReadingRecords; If HasValue({?" + name + "}) Then \"yes\" Else \"no\"");
        child = Open(child.InsertControl(new("", Section(child, "Details"), "Field", "Has", new(5000, 0, 2000, 240)) { Binding = "@Has", BindingKind = "Formula" }));
        var doc = Open(ReportDocument.CreateFromTable("lead", [new("id", TableColumnType.Text), new("extra", TableColumnType.Number)]));
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Subreport", "Lines", new(0, 0, 9000, 600)) { ReportName = "Lines.rpt", Report = child.SaveDesign(new()) }));
        var (text, _) = await Print(doc, new { rows = new[] { new Dictionary<string, object?> { ["lead.id"] = "Oslo", ["lead.extra"] = null } },
            subreports = new { Lines = new[] { Row("Oslo", 25) } }, subreportParameters = new { Lines = Answers } });
        Assert.Equal("25 yes", text);
    }

    // A selection that was saved with the data comes after the read pass, so its link counts the records as before.
    [Fact]
    public async Task ALinkOfTheSavedSelectionLeavesTheCounterAlone()
    {
        var child = Select(Parameter(Plain.Value, new() { Name = "Town", Type = "String" }), "{sales.amount} > 0");
        child = Script(Script(Select(child, "{sales.city} = {?Town}", "Saved data selection"), "Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n"),
            "Total", "String", "WhilePrintingRecords; NumberVar n; \"n\" & ToText(n, 0)");
        int footer = child.Layout.Sections.ToList().FindIndex(x => x.Name.StartsWith("Report Footer", StringComparison.OrdinalIgnoreCase));
        child = Open(child.InsertControl(new("", Section(child, "Details"), "Field", "Count", new(5000, 0, 2000, 240)) { Binding = "@Count", BindingKind = "Formula" }));
        child = Open(child.InsertControl(new("", footer, "Field", "Total", new(0, 0, 2000, 240)) { Binding = "@Total", BindingKind = "Formula" }));
        var doc = Inside(child, "lead", TableColumnType.Text);
        doc = Open(doc.SetSubreportLinks([new(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines").Id, "Town", "lead.id", "Add")]));
        var (text, _) = await Print(doc, new { rows = new[] { new Dictionary<string, object?> { ["lead.id"] = null } }, subreports = new { Lines = Sales }, subreportParameters = new { Lines = Answers } }, saved: true);
        Assert.Equal("n3", text);
    }

    // The selection that was saved with the data can read a formula of the read pass, and that has its value after it.
    [Fact]
    public async Task AParameterWithoutAnAnswerChangesNoSavedSelection()
    {
        var child = Parameter(Parameter(Plain.Value, new() { Name = "Town", Type = "String" }), new() { Name = "Note", Type = "String", Optional = true });
        child = Script(Select(child, "{sales.city} = {?Town}"), "Score", "Number", "WhileReadingRecords; {sales.amount} + 1");
        child = Select(child, "{@Score} = 11", "Saved data selection");
        var doc = Inside(child, "lead", TableColumnType.Text);
        doc = Open(doc.SetSubreportLinks([new(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines").Id, "Town", "lead.id", "Add")]));
        var (text, _) = await Print(doc, new { rows = new[] { "Oslo", "Bergen" }.Select(c => new Dictionary<string, object?> { ["lead.id"] = c }),
            subreports = new { Lines = Sales }, subreportParameters = new { Lines = Answers } }, saved: true);
        Assert.Equal("10", text);
    }

    // These formulas run while the records are read, so only for the records that the selection keeps.
    [Theory]
    [InlineData("Sqr({sales.amount} * 10) = 10 Or Exp({sales.amount} - 30) = 1", "10 1 30 2")]
    [InlineData("Sgn({sales.amount} - {?Limit}) = 1", "200 1")]
    [InlineData("Not ({sales.city} = \"Oslo\")", "200 1")]
    [InlineData("{sales.amount} < 100", "10 1 30 2")]
    public async Task AFormulaOfTheReadPassRunsForTheSelectedRecords(string selection, string printed)
    {
        var doc = Script(Select(Plain.Value, selection), "Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n");
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", "Count", new(5000, 0, 2000, 240)) { Binding = "@Count", BindingKind = "Formula" }));
        var (text, warnings) = await Print(doc, new { rows = Sales, parameters = Answers });
        Assert.Equal(printed, text);
        Assert.Empty(warnings);
        if (selection.Contains('?'))
        {
            // An unanswered parameter lets every record through here too.
            Assert.Equal("10 1 200 2 30 3", (await Print(doc, new { rows = Sales, parameters = Answers.Where(a => a.Key != "Limit").ToDictionary() })).Text);
            return;
        }
        (text, warnings) = await Print(Inside(doc), new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = Sales }, subreportParameters = new { Lines = Answers } });
        Assert.Equal(printed, text);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("{@Net} > 9", "10 1 12 2 20 4", true)]
    [InlineData("{sales.amount} > 9", "10 1 12 2 20 3", false)]
    [InlineData("{@Net} > 0", "10 1 12 2 5 3 20 4", false)]
    [InlineData("{@Count} < 3", "10 1 12 2", false)]
    [InlineData("{@Net} > 9", "10 1 12 2 20 4", true, "Local NumberVar a := {sales.amount}; a")]
    [InlineData("{@Net} > 9", "10 1 12 2 20 4", true, "{sales.amount}", true)]
    public async Task ACounterNamesRecordsReadBeforeAnIndependentFormulaFilter(string selection, string expected, bool warn,
        string net = "{sales.amount}", bool unusedSavedFilter = false)
    {
        var doc = Script(Plain.Value, "Net", "Number", net);
        if (unusedSavedFilter) doc = Select(doc, "False", "Saved data selection");
        doc = Script(doc, "Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n");
        doc = Select(Place(doc, "Details", "Counter", "@Count", "Formula", 5000), selection);
        object[] rows = [Row("A", 10), Row("B", 12), Row("C", 5), Row("D", 20)];
        foreach (var (text, warnings) in new[]
        {
            await Print(doc, new { rows, parameters = Answers }),
            await Print(Inside(doc), new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } },
                subreports = new { Lines = rows }, subreportParameters = new { Lines = Answers } })
        })
        {
            // Keep the existing timing until an independent print establishes the numbering.
            Assert.Equal(expected, text);
            if (warn) Assert.Contains("@Count ran before the record selection left out 1 of 4 records", Assert.Single(warnings));
            else Assert.Empty(warnings);
        }
    }

    [Fact]
    public async Task ALinkedCounterWarnsOnceForDifferentParentRowCounts()
    {
        var child = Parameter(Plain.Value, new() { Name = "Town", Type = "String" });
        child = Script(child, "Net", "Number", "{sales.amount}");
        child = Script(child, "Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n");
        child = Select(Place(child, "Details", "Counter", "@Count", "Formula", 5000), "{sales.city} = {?Town} And {@Net} > 0");
        var doc = Inside(child, "lead", TableColumnType.Text);
        doc = Open(doc.SetSubreportLinks([new(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines").Id, "Town", "lead.id", "Add")]));
        var (_, warnings) = await Print(doc, new { rows = new[] { "Bergen", "Oslo" }.Select(c => new Dictionary<string, object> { ["lead.id"] = c }),
            subreports = new { Lines = Sales }, subreportParameters = new { Lines = Answers } });
        Assert.Contains("@Count ran before the record selection", Assert.Single(warnings));
    }

    // The main report prints a link to it. Its selection matters when someone opens it.
    [Fact]
    public async Task AnOnDemandSubreportStopsNothing()
    {
        var doc = Inside(Select(Plain.Value, "Not IsBig({?Limit})"));
        doc = Open(doc.SetObjectFormat(new(new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines").FormatIndex!.Value), [new("OnDemand", "true")])));
        var (text, _) = await Print(doc, new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = Sales }, subreportParameters = new { Lines = Answers } });
        Assert.Contains("Lines", text);
    }

    // The converter lets every record through while a parameter in the filter has no answer. The print names the parameter.
    [Theory]
    [InlineData("Not {?On}", "On")]
    [InlineData("Not {@Asks} // later", "Off")]
    [InlineData("Local BooleanVar b := {?Off}; Not b", "Off")]
    [InlineData("If {?Off} Then True Else {@Large}", "Off")]
    public async Task AParameterWithoutAnAnswerKeepsEveryRecord(string selection, string parameter)
    {
        var (text, warnings) = await Print(Select(Plain.Value, selection), new { rows = Sales, parameters = Answers.Where(a => a.Key != parameter).ToDictionary() });
        Assert.Equal("10 200 30", text);
        Assert.Contains($"'{parameter}'", Assert.Single(warnings));
    }

    // The link still selects the lines of each town, and the rest of the selection applies to those.
    [Theory]
    [InlineData("{sales.city} = {?Town} And Sgn({sales.amount} - 30) = -1", "10")]
    [InlineData("{sales.city} = {?Town} And Sgn({sales.amount} - 30) <> -1", "200 30")]
    [InlineData("{sales.city} = {?Town} And (If {@Large} Then True Else False)", "200 30")]
    public async Task ALinkedSubreportKeepsItsLink(string selection, string amounts)
    {
        var child = Select(Parameter(Plain.Value, new() { Name = "Town", Type = "String" }), selection);
        var doc = Inside(child, "lead", TableColumnType.Text);
        doc = Open(doc.SetSubreportLinks([new(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines").Id, "Town", "lead.id", "Add")]));
        var (text, warnings) = await Print(doc, new { rows = new[] { "Bergen", "Oslo" }.Select(c => new Dictionary<string, object> { ["lead.id"] = c }),
            subreports = new { Lines = Sales }, subreportParameters = new { Lines = Answers } });
        Assert.Equal(amounts, text);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("{sales.city} = {?Town}", "10 $10 30 $30 200 $200 10 $10 30 $30")]
    [InlineData("{sales.city} = {?Town} And {@Large}", "30 $30 200 $200 30 $30")]
    [InlineData("{sales.city} = {?Town} And Not {@Small}", "30 $30 200 $200 30 $30")]
    [InlineData("{sales.city} = {?Town} And {@Price} > CCur(20)", "30 $30 200 $200 30 $30")]
    public async Task ALinkedSubreportCanShareItsFormulasWithTheReadPass(string selection, string printed)
    {
        foreach (string? score in new[] { null, Score })
        {
            var child = Place(Select(Parameter(Shared(false, score), new() { Name = "Town", Type = "String" }), selection), "Details", "PriceField", "@Price", "Formula", 3000);
            var doc = Inside(child, "lead", TableColumnType.Text);
            doc = Open(doc.SetSubreportLinks([new(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines").Id, "Town", "lead.id", "Add")]));
            var (text, warnings) = await Print(doc, new { rows = new[] { "Oslo", "Bergen", "Oslo" }.Select(c => new Dictionary<string, object> { ["lead.id"] = c }), subreports = new { Lines = Sales } });
            Assert.Equal(printed, System.Text.RegularExpressions.Regex.Replace(text, " *<[^>]*>", ""));
            Assert.Empty(warnings);
        }
    }

    // The print adds a formula of its own for some selections. One of the report can have a similar name.
    [Theory]
    [InlineData("RptStudioLostSelection")]
    [InlineData("RptStudioLostSelectionOld")]
    [InlineData("RptStudioComparedSelection")]
    [InlineData("RptStudioComparedSelectionOld")]
    public async Task AFormulaWithTheNameOfAHelperIsNoSelection(string name)
    {
        var doc = Place(Script(Plain.Value, name, "Boolean", "{sales.city} > \"m\" And {?Off}"), "Details", "Named", "@" + name, "Formula", 4000);
        foreach (var (selection, printed) in new[] { ("{sales.amount} > 20", "200 False 30 False"), ("Not {@Small}", "200 False 30 False"), ("{sales.city} <> \"oslo\"", "200 False") })
        {
            var (text, warnings) = await Print(Select(doc, selection), new { rows = Sales, parameters = Answers.Where(a => a.Key != "Off").ToDictionary() });
            Assert.Equal((selection, printed), (selection, text));
            Assert.Contains("'Off'", Assert.Single(warnings));
        }
    }

    // The message has the text of the selection, so that the report's author can find it.
    [Theory]
    [InlineData("InRepeatedGroupHeader")]
    [InlineData("Not InRepeatedGroupHeader")]
    [InlineData("Rnd(1) >= 0")]
    public async Task ASelectionThatNothingCanApplyStopsThePrint(string selection)
    {
        var error = await Assert.ThrowsAnyAsync<ArgumentException>(() => Print(Stored(Plain.Value, selection), new { rows = Sales, parameters = Answers }));
        Assert.StartsWith("Record selection on row 1: unsupported: ", error.Message);
    }

    // The report engine calls the formula engine with the value that a parameter has in the placement.
    [Theory]
    [InlineData("Not IsBig({?Limit})", "")]
    [InlineData("IsBig({?Limit})", "10 200 30")]
    [InlineData("IsBig({?Limit}) And IsBig({sales.amount})", "200 30")]
    [InlineData("Local NumberVar i; For i := 1 To 2 Do i; {?Off}", "")]
    [InlineData("Local NumberVar i; For i := 1 To 2 Do i; {?On}", "10 200 30")]
    [InlineData("Local NumberVar i; For i := 1 To 2 Do i; Not {?Off} And {sales.amount} > 20", "200 30")]
    public async Task ASubreportSelectionWithStepsReadsItsParameters(string selection, string expected)
    {
        object data = new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = Sales }, subreportParameters = new { Lines = Answers } };
        var (inside, warnings) = await Print(Inside(Select(Plain.Value, selection)), data);
        Assert.Empty(warnings);
        Assert.Equal(expected, inside);
        Assert.Equal(expected, (await Print(Select(Plain.Value, selection), new { rows = Sales, parameters = Answers })).Text);
    }

    // The formula engine has no value for a repeated group header.
    [Theory]
    [InlineData("InRepeatedGroupHeader Or {?Off}", "InRepeatedGroupHeader")]
    public async Task ASubreportSelectionThatNothingCanApplyStopsThePrint(string selection, string names)
    {
        var error = await Assert.ThrowsAnyAsync<ArgumentException>(() => Print(Inside(Stored(Plain.Value, selection)), new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } },
            subreports = new { Lines = Sales }, subreportParameters = new { Lines = Answers } }));
        Assert.StartsWith("RptStudio cannot apply this record selection in subreport Lines", error.Message);
        Assert.EndsWith(": " + selection, error.Message);
        Assert.Contains(names, error.Message);
    }

    [Theory]
    [InlineData("Lines")]
    [InlineData("Delivery.rpt")]
    public async Task ASelectionStillProtectsNamedRowsWhenAnotherSubreportUsesAScope(string name)
    {
        var child = Stored(Plain.Value, "InRepeatedGroupHeader Or {?Off}");
        var doc = Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Number)]));
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Subreport", "Lines", new(0, 0, 9000, 600))
            { ReportName = "Delivery.rpt", Report = child.SaveDesign(new()) }));
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Subreport", "Other", new(0, 600, 9000, 600))
            { ReportName = "Other.rpt", Report = Plain.Value.SaveDesign(new()) }));
        var data = new
        {
            rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } },
            subreports = new Dictionary<string, object> { [name] = Sales, [doc.Layout.Subreports.Last().Id] = Sales },
            subreportParameters = new { Lines = Answers, Other = Answers }
        };
        var error = await Assert.ThrowsAnyAsync<ArgumentException>(() => Print(doc, data));
        Assert.StartsWith("RptStudio cannot apply this record selection in subreport Lines", error.Message);
        Assert.Contains("InRepeatedGroupHeader", error.Message);
    }

    // A report without records has nothing to select, so it prints.
    [Fact]
    public async Task AReportWithoutRecordsPrints() =>
        Assert.Equal("", (await Print(Stored(Plain.Value, "InRepeatedGroupHeader"), new { rows = Array.Empty<object>(), parameters = Answers })).Text);
}
