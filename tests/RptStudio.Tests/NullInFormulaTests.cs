using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// Crystal stops a formula at the first null field that it reads, and the formula then has no value. A read that the formula
// skips does no harm. The right values here are calculated by hand from that rule.
public sealed class NullInFormulaTests
{
    // K0 is Ada with 10 units and Low 4, K1 has only Low 4, and K2 is Moss with -3 units.
    private static IEnumerable<Dictionary<string, object?>> Some => new (string? Name, double? Units, double? Low)[] { ("Ada", 10, 4), (null, null, 4), ("Moss", -3, null) }
        .Select((r, i) => new Dictionary<string, object?> { ["Crew.Name"] = r.Name, ["Crew.Key"] = "K" + i, ["Crew.Units"] = r.Units, ["Crew.Low"] = r.Low });

    // The value of each record, in the order of the records.
    private static async Task<string> Values(ReportDocument doc, IEnumerable<Dictionary<string, object?>>? rows = null)
    {
        var (text, warnings) = await PrintAsync(doc, rows: rows ?? Some);
        Assert.Empty(warnings);
        return string.Join(" | ", text.Split('\n').Select(line => line[..line.LastIndexOf('K')].Trim()));
    }

    [Theory]
    [InlineData("Number", "If {Crew.Key} <> \"\" Then -{Crew.Units} Else 0", "-10.00 |  | 3.00")]
    [InlineData("Number", "If {Crew.Key} <> \"\" Then {Crew.Units} + {Crew.Low} Else 0", "14.00 |  | ")]
    [InlineData("Number", "If {Crew.Key} = \"\" Then 0 Else If {Crew.Units} > 0 Then 1 Else -{Crew.Units}", "1.00 |  | 3.00")]
    [InlineData("Number", "If {Crew.Units} > 0 Then -{Crew.Low} Else 0", "-4.00 |  | 0.00")]
    [InlineData("Number", "If {Crew.Key} <> \"\" And {Crew.Units} < 5 Then 1 Else 2", "2.00 |  | 1.00")]
    [InlineData("Number", "If {Crew.Key} = \"\" And {Crew.Units} < 5 Then 1 Else 2", "2.00 | 2.00 | 2.00")]
    [InlineData("Number", "If {Crew.Key} <> \"\" Or {Crew.Units} < 5 Then 1 Else 2", "1.00 | 1.00 | 1.00")]
    [InlineData("Number", "If {Crew.Key} = \"\" Or {Crew.Units} < 5 Or {Crew.Low} = 4 Then 1 Else 2", "1.00 |  | 1.00")]
    [InlineData("Number", "Select {Crew.Key} Case \"K0\", \"K1\": -{Crew.Units} Case \"K2\": (-{Crew.Low}) Default: 7", "-10.00 |  | ")]
    // The value of a Case can be null too, and it counts only where no Case before it holds.
    [InlineData("Number", "Select Length({Crew.Key}) Case {Crew.Units}: 5 Default: Count({Crew.Key})", "3.00 |  | 3.00")]
    [InlineData("Number", "Select {Crew.Key} Case \"K1\": 5 Case {Crew.Name}: 6 Default: Count({Crew.Key})", "3.00 | 5.00 | 3.00")]
    [InlineData("Number", "Select {Crew.Key} Case \"K1\", {Crew.Name}: 6 Default: Count({Crew.Key})", "3.00 | 6.00 | 3.00")]
    [InlineData("Number", "Select {Crew.Key} Case \"K0\", {Crew.Name}: 6 Default: Count({Crew.Key})", "6.00 |  | 3.00")]
    [InlineData("Number", "If {Crew.Key} <> \"\" Then IIf({Crew.Key} = \"K1\", 5, -{Crew.Units}) Else 0", "-10.00 | 5.00 | 3.00")]
    // SP40 takes a null for an empty text in this test alone.
    [InlineData("String", "If {Crew.Name} = \"\" Then \"none\" Else {Crew.Name}", "Ada | none | Moss")]
    [InlineData("String", "WhilePrintingRecords; If {Crew.Name} <> \"\" Then {Crew.Name} & \"!\" Else \"none\"", "Ada! | none | Moss!")]
    [InlineData("Number", "If {Crew.Name} = \"\" Then {Crew.Units} Else 4", "4.00 |  | 4.00")]
    [InlineData("Boolean", "{Crew.Name} = \"\"", "False | True | False")]
    // A quoted text is no statement of Basic.
    [InlineData("Number", "If {Crew.Key} = \"End If\" Then 0 Else -{Crew.Units}", "-10.00 |  | 3.00")]
    [InlineData("Number", "If {Crew.Key} <> \"\" Then Switch({Crew.Key} = \"K0\", 5, True, -{Crew.Units}) Else 0", "5.00 |  | 3.00")]
    [InlineData("Number", "If IsNull({Crew.Units}) Then 0 Else -{Crew.Units}", "-10.00 | 0.00 | 3.00")]
    [InlineData("Number", "If Not IsNull({Crew.Units}) And {Crew.Units} > 5 Then -{Crew.Units} Else -1", "-10.00 | -1.00 | -1.00")]
    [InlineData("String", "If {Crew.Key} <> \"\" Then {Crew.Name} & \"!\" Else \"x\"", "Ada! |  | Moss!")]
    [InlineData("String", "If {Crew.Key} <> \"\" Then \"No \" & ToText({Crew.Units}, 0) Else \"x\"", "No 10 |  | No -3")]
    // A total and WhilePrintingRecords leave the formula to the report engine.
    [InlineData("Number", "If Count({Crew.Key}) > 2 Then -{Crew.Units} Else 0", "-10.00 |  | 3.00")]
    [InlineData("Number", "WhilePrintingRecords; // the cost\nIf ({Crew.Key} <> \"\") Then (-({Crew.Units})) Else 0", "-10.00 |  | 3.00")]
    public async Task AFormulaStopsAtTheNullThatItReads(string type, string formula, string expected) => Assert.Equal(expected, await Values(Formula(New, type, formula)));

    // A later statement gives another value, but Crystal has stopped by then.
    [Theory]
    [InlineData("If {Crew.Key} <> \"\" Then Formula = {Crew.Units}\nFormula = 7", "7.00 |  | 7.00")]
    [InlineData("If {Crew.Key} = \"\" Then Formula = {Crew.Units}\nFormula = 7", "7.00 | 7.00 | 7.00")]
    [InlineData("If {Crew.Key} = \"K1\" Then Formula = 1 Else Formula = {Crew.Units}\nIf {Crew.Key} = \"K0\" Then Formula = 3", "3.00 | 1.00 | -3.00")]
    [InlineData("If {Crew.Name} = \"\" Then Formula = 1 Else Formula = 2\nFormula = Formula + 4", "6.00 | 5.00 | 6.00")]
    [InlineData("Formula = {Crew.Units}\nIf {Crew.Key} = \"K1\" Then Formula = 4", "10.00 |  | -3.00")]
    // Formula has its value from the statements before, also in one that a later statement replaces.
    [InlineData("Formula = {Crew.Low}\nIf Formula < 3 Then Formula = {Crew.Units}\nIf {Crew.Key} = \"K9\" Then Formula = 0", "4.00 | 4.00 | ")]
    [InlineData("Formula = {Crew.Low}\nIf Formula > 3 Then Formula = {Crew.Units}\nFormula = 7", "7.00 |  | ")]
    [InlineData("Formula = 1\nIf Formula = 1 Then Formula = {Crew.Units}\nFormula = 7", "7.00 |  | 7.00")]
    [InlineData("Formula = 1\nIf Formula = 0 Then Formula = {Crew.Units}\nFormula = 7", "7.00 | 7.00 | 7.00")]
    [InlineData("If {Crew.Key} <> \"K0\" Then\nFormula = {Crew.Units}\nFormula = 7\nEnd If", "0.00 |  | 7.00")]
    [InlineData("If {Crew.Key} = \"k1\" Then Formula = {Crew.Units}\nIf {Crew.Key} = \"K1\" Then Formula = {Crew.Units}\nFormula = 7", "7.00 |  | 7.00")]
    [InlineData("Formula = {Crew.Units}\nIf ({Crew.Units}) = 10 Then Formula = 8", "8.00 |  | -3.00")]
    [InlineData("Formula = Sum({Crew.Units})\nFormula = 100 * Count({Crew.Key}) / Formula\nIf {Crew.Key} = \"K9\" Then Formula = 0", "42.86 | 42.86 | 42.86")]
    // The formula engine knows Xor. Formula is 0 where the first statement does not set it.
    [InlineData("If ({Crew.Key} = \"K0\") Xor False Then Formula = 1\nFormula = Formula + {Crew.Units}", "11.00 |  | -3.00")]
    [InlineData("If ({Crew.Key} = \"K0\") Xor False Then Formula = 1\nIf {Crew.Low} = 4 Then Formula = Formula + 2 Else Formula = 5", "3.00 | 2.00 | ")]
    [InlineData("Formula = {Crew.Low}\nIf {Crew.Key} = \"K1\" Then Formula = Formula + {Crew.Low}", "4.00 | 8.00 | ")]
    public async Task ABasicFormulaStopsAtTheStatementThatReadsTheNull(string formula, string expected) =>
        Assert.Equal(expected, await Values(Formula(New, "Number", formula, "Basic")));

    [Theory]
    [InlineData("If {Crew.Key} <> \"\" Then {@Cost} + 1 Else 0", "-9.00 |  | 4.00")]
    [InlineData("{@Cost} + 1", "-9.00 |  | 4.00")]
    [InlineData("If IsNull({@Cost}) Then 5 Else {@Cost}", "-10.00 | 5.00 | 3.00")]
    [InlineData("If {Crew.Key} = \"K1\" Then 5 Else {@Cost}", "-10.00 | 5.00 | 3.00")]
    public async Task AFormulaWithoutAValueStopsItsCaller(string formula, string expected) =>
        Assert.Equal(expected, await Values(Formula(Cost(New), "Number", formula)));

    // IIf reads the name in its last value. Whether IsNull ran before that is not to be seen in the text.
    [Theory]
    [InlineData("Basic", "If {Crew.Low} > 0 Then\n formula = IIf({Crew.Units} < 5 And (IsNull({Crew.Name})), \"small\", \"[\" & {Crew.Name} & \"]\")\nElse\n formula = \"other\"\nEnd If")]
    [InlineData("Crystal", "If {Crew.Low} > 0 Then IIf({Crew.Units} < 5 And (IsNull({Crew.Name})), \"small\", \"[\" & {Crew.Name} & \"]\") Else \"other\"")]
    public async Task ASelectionFindsTheFormulaThatANullEnds(string syntax, string formula)
    {
        var rows = new (string? Name, double Units, double Low)[] { ("Ada", 1, 1), (null, 10, 1), ("Moss", 10, 1), (null, 1, 1), (null, 1, 0) }
            .Select((r, i) => new Dictionary<string, object?> { ["Crew.Name"] = r.Name, ["Crew.Key"] = "K" + i, ["Crew.Units"] = r.Units, ["Crew.Low"] = r.Low }).ToArray();
        var doc = Formula(New, "String", formula, syntax);
        Assert.Equal("[Ada] |  | [Moss] | small | other", await Values(doc, rows));
        Assert.Equal("", await Values(Select(doc, "IsNull({@Answer})"), rows));
        Assert.Equal("[Ada] | [Moss] | small | other", await Values(Select(doc, "Not IsNull({@Answer})"), rows));
    }

    private static ReportDocument Cost(ReportDocument doc) => Open(doc.SetScript(new("", "Cost", "Crystal", "Number", "If {Crew.Key} <> \"\" Then -{Crew.Units} Else 0")));

    [Theory]
    [InlineData("If {Crew.Key} <> \"\" Then -{Crew.Units} Else 5", "-10.00 | 0.00 | 3.00")]
    [InlineData("If {Crew.Key} <> \"\" And {Crew.Units} < 5 Then 1 Else 2", "2.00 | 1.00 | 1.00")]
    public async Task AFormulaWithDefaultValuesForNullsGoesOn(string formula, string expected)
    {
        var doc = Formula(New, "Number", formula);
        var script = doc.Layout.Scripts.Single(s => s.Name == "Answer");
        Assert.Equal(expected, await Values(Open(doc.SetScript(new("", "Answer", "Crystal", "Number", formula) { Ordinal = script.Ordinal, DefaultValuesForNulls = true }))));
    }

    // -10 and 3, and no value for the null.
    [Theory]
    [InlineData("Sum({@Cost})", "-7.00")]
    [InlineData("Count({@Cost})", "2.00")]
    [InlineData("Maximum({@Cost})", "3.00")]
    [InlineData("Minimum({@Cost})", "-10.00")]
    [InlineData("Average({@Cost})", "-3.50")]
    [InlineData("Average({@Twice})", "7.00")]
    [InlineData("Average({@Twice}, {Crew.Low})", "20.00")]
    [InlineData("Average({Crew.Units})", "3.50")]
    public async Task ATotalLeavesOutTheRecordsWithoutAValue(string total, string expected)
    {
        var doc = Open(Cost(New).SetScript(new("", "Twice", "Crystal", "Number", "{Crew.Units} * 2")));
        if (total.Contains(',')) doc = Open(doc.InsertGroup(new("", "Crew.Low", "Descending", null)));
        var (text, warnings) = await PrintAsync(Formula(doc, "Number", total, section: "Details"), rows: Some);
        Assert.Empty(warnings);
        Assert.Equal(expected + " K0", text.Split('\n').First(line => line.EndsWith("K0", StringComparison.Ordinal)));
    }

    // The empty text of an If without an Else is a value. The name in the second record is null, and that is none.
    [Theory]
    [InlineData("If {Crew.Key} = \"K0\" Then {Crew.Name}", "Count({@Part})", "3.00 | 3.00 | 3.00")]
    [InlineData("If {Crew.Key} <> \"K2\" Then {Crew.Name}", "Count({@Part})", "2.00 | 2.00 | 2.00")]
    [InlineData("If {Crew.Key} = \"K0\" Then {Crew.Name}", "DistinctCount({@Part})", "2.00 | 2.00 | 2.00")]
    [InlineData("If {Crew.Key} <> \"K2\" Then {Crew.Name}", "If IsNull({@Part}) Then 1 Else 2", "2.00 | 1.00 | 2.00")]
    public async Task ATotalCountsTheEmptyTextOfAnIfWithoutAnElse(string part, string formula, string expected) =>
        Assert.Equal(expected, await Values(Formula(Open(New.SetScript(new("", "Part", "Crystal", "String", part))), "Number", formula)));

    // The record without a value stands in a group without a name, before the others.
    [Theory]
    [InlineData("If {Crew.Key} <> \"\" Then -{Crew.Units} Else 0")]
    [InlineData("If ({Crew.Key} <> \"\") Xor ({Crew.Key} = \"K9\") Then -{Crew.Units} Else 0")]
    public async Task AGroupOnAFormulaWithoutAValueStandsFirst(string formula)
    {
        var doc = Open(Open(New.SetScript(new("", "Cost", "Crystal", "Number", "{Crew.Units} * 1"))).InsertGroup(new("", "@Cost", "Ascending", null)));
        doc = Open(doc.SetScript(new("", "Cost", "Crystal", "Number", formula) { Ordinal = doc.Layout.Scripts.Single(s => s.Name == "Cost").Ordinal }));
        foreach (string text in new[] { (await PrintAsync(doc, rows: Some)).Text, await Inside(doc) })
        {
            Assert.Equal(["K1", "K0", "K2"], text.Split('\n').Where(line => line.StartsWith('K')));
            Assert.DoesNotContain("79", text);
        }
    }

    // The parameter has the answer 5. A subreport gets it from its place, while the report engine prints.
    [Theory]
    [InlineData("If {Crew.Key} <> \"\" And {Crew.Units} > {?Limit} Then 1 Else 2", "1.00 |  | 2.00")]
    [InlineData("If {Crew.Key} = \"\" Or {Crew.Units} > {?Limit} Then 1 Else 2", "1.00 |  | 2.00")]
    [InlineData("If {?Limit} > 0 Then -{Crew.Units} Else 0", "-10.00 |  | 3.00")]
    [InlineData("If ({Crew.Key} = \"\") Xor ({Crew.Units} > {?Limit}) Then 1 Else 2", "1.00 |  | 2.00")]
    [InlineData("Sqr({Crew.Units} * {Crew.Units}) + {?Limit}", "15.00 |  | 8.00")]
    [InlineData("If Count({Crew.Key}) < {?Limit} Then -{Crew.Units} Else 0", "-10.00 |  | 3.00")]
    [InlineData("If IsNull({Crew.Units}) Then {?Limit} Else {Crew.Units}", "10.00 | 5.00 | -3.00")]
    public async Task AFormulaWithAParameterStopsAtTheNull(string formula, string expected)
    {
        var doc = Formula(Parameter(New, new() { Name = "Limit", Type = "Number" }), "Number", formula);
        foreach (string text in new[] { (await PrintAsync(doc, Limited, Some)).Text, await Inside(doc, new { Limit = 5 }) })
            Assert.Equal(expected, string.Join(" | ", text.Split('\n').Select(line => line[..line.LastIndexOf('K')].Trim())));
    }

    // In the subreport the report engine has a call in place of @Root. The group selection reads the formula itself.
    [Theory]
    [InlineData("Crystal", "If {?Limit} > 0 Then Sqr({Crew.Units} * {Crew.Units}) Else 0")]
    [InlineData("Basic", "If {?Limit} > 0 Then\n formula = Sqr({Crew.Units} * {Crew.Units})\nElse\n formula = 0\nEnd If")]
    public async Task AGroupSelectionReadsAFormulaThatIsCalled(string syntax, string formula)
    {
        var doc = Open(Parameter(New, new() { Name = "Limit", Type = "Number" }).SetScript(new("", "Root", syntax, "Number", formula)));
        doc = Select(Open(doc.InsertGroup(new("", "Crew.Key", "Ascending", null))), "{@Root} > 5", "Group selection");
        foreach (string text in new[] { (await PrintAsync(doc, Limited, Some)).Text, await Inside(doc, new { Limit = 5 }) })
            Assert.Equal(["K0"], text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct());
    }

    private static readonly object Limited = new { One = "", List = new[] { "" }, Range = new { lower = "", upper = "" }, Mix = new[] { "" }, Limit = 5 };

    private static async Task<string> Inside(ReportDocument child, object? answers = null)
    {
        var main = Open(ReportDocument.CreateFromTable("Main", [new("Id", TableColumnType.Number)]));
        var file = main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 11000, 600)) { ReportName = "Lines.rpt", Report = child.SaveDesign(new()) });
        return (await PrintAsync(file, JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new Dictionary<string, object?> { ["Main.Id"] = 7 } },
            subreports = new Dictionary<string, object?> { ["Lines"] = Some },
            subreportParameters = new Dictionary<string, object?> { ["Lines"] = answers ?? new { } }
        }))).Text;
    }

    // Each condition selects the same records in the record selection, in the saved data selection and in a subreport.
    [Theory]
    [InlineData("{Crew.Units} <= 0", "K2")]
    [InlineData("{Crew.Units} <= 0 And {Crew.Key} <> \"\"", "K2")]
    [InlineData("{Crew.Units} <> 10 And {Crew.Key} <> \"\"", "K2")]
    [InlineData("{Crew.Key} <> \"\" And {Crew.Units} < 5", "K2")]
    [InlineData("Not ({Crew.Units} > 5)", "K2")]
    [InlineData("Not ({Crew.Units} In 5 To 20)", "K2")]
    [InlineData("-{Crew.Units} > -5", "K2")]
    [InlineData("If {Crew.Key} = \"K0\" Then {Crew.Low} = 4 Else {Crew.Units} < 5", "K0 K2")]
    [InlineData("IsNull({Crew.Units}) Or {Crew.Units} > 5", "K0 K1")]
    // Crystal's own evaluation ends at the null. A database takes these records, and the report does not tell which one it was.
    [InlineData("{Crew.Units} > 5 Or IsNull({Crew.Units})", "K0 K1")]
    [InlineData("{Crew.Units} < 5 Or {Crew.Key} = \"K1\"", "K1 K2")]
    [InlineData("({Crew.Units} > 5 Or {Crew.Key} = \"K1\") And {Crew.Low} = 4", "K0 K1")]
    [InlineData("Not ({Crew.Units} > 5 And {Crew.Low} = 3)", "K0 K1 K2")]
    [InlineData("Not ({Crew.Units} > 5 Or {Crew.Key} = \"K0\")", "K2")]
    [InlineData("{Crew.Low} = 4 Or {Crew.Units} < 5", "K0 K1 K2")]
    // The formula engine applies this one.
    [InlineData("{Crew.Units} > Day(DateSerial(2026, 1, 5)) Or IsNull({Crew.Units})", "K0 K1")]
    [InlineData("Not ({Crew.Units} > Day(DateSerial(2026, 1, 5)))", "K2")]
    [InlineData("{Crew.Name} < \"B\" Or {Crew.Low} = 4", "K0 K1")]
    [InlineData("{Crew.Name} Like [\"A*\", \"X*\"] Or {Crew.Low} = 4", "K0 K1")]
    [InlineData("{Crew.Name} StartsWith \"A\" Or {Crew.Low} = 4", "K0 K1")]
    [InlineData("{Crew.Units} In UpFrom 5 Or {Crew.Low} = 4", "K0 K1")]
    public async Task ASelectionTakesNoRecordWhoseNullItReads(string condition, string expected)
    {
        var selected = Select(New, condition);
        Assert.Equal(expected.Split(' '), (await PrintAsync(selected, rows: Some)).Text.Split('\n'));

        var saved = await PrintedReport.RenderAsync(Select(New, condition, "Saved data selection").SaveDesign(new()), Data(rows: Some), applySavedSelection: true);
        Assert.Equal(expected, string.Join(' ', PrintedReport.ReadPage(saved.Pdf, 1).Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));

        Assert.Equal(expected.Split(' '), (await Inside(selected)).Split('\n'));
    }

    // The converter reads neither of these formulas, and each has no value in the second record.
    [Theory]
    [InlineData("Local NumberVar x := {Crew.Units}; x")]
    [InlineData("If {Crew.Name} StartsWith \"A\" Then 10 Else 0")]
    [InlineData("{Crew.Units} % 50")]
    [InlineData("Formula = {Crew.Units}\nFormula = Formula * 1\nIf {Crew.Units} > 0 Then Formula = 8 Else Formula = 1", "Basic")]
    public async Task ASelectionAsksEachFormulaForItsNull(string formula, string syntax = "Crystal")
    {
        var doc = Select(Open(New.SetScript(new("", "F", syntax, "Number", formula))), "{@F} > 5 Or {Crew.Low} = 4");
        Assert.Equal(["K0", "K1"], (await PrintAsync(doc, rows: Some)).Text.Split('\n'));
        Assert.Equal(["K0", "K1"], (await Inside(doc)).Split('\n'));
    }

    // Choose reads only the value that it returns.
    [Theory]
    [InlineData("Choose(2, {Crew.Name}, \"kept\") <> \"drop\"", "K0 K1 K2")]
    [InlineData("Choose(1, {Crew.Name}, \"kept\") <> \"drop\"", "K0 K2")]
    [InlineData("Choose(2, {Crew.Name}, \"kept\") <> \"drop\" Or {Crew.Low} = 9", "K0 K1 K2")]
    [InlineData("Choose(1, {Crew.Name}, \"kept\") <> \"drop\" Or {Crew.Low} = 4", "K0 K1 K2")]
    [InlineData("Choose({Crew.Low} / 3, {Crew.Units}, 7) > Sqr(4) Or {Crew.Key} = \"K1\"", "K0 K1")]
    public async Task ASelectionReadsWhatChooseReturns(string selection, string expected) =>
        Assert.Equal(expected.Split(' '), (await PrintAsync(Select(New, selection), rows: Some)).Text.Split('\n'));

    // A record can bring the value of a formula with it.
    [Theory]
    [InlineData("CCur({@F}) > 0")]
    [InlineData("CCur({@F}) > 0 Or {Crew.Low} = 9")]
    [InlineData("CCur({@F}) > 0 And ({Crew.Units} > 5 Or {Crew.Low} = 4)")]
    public async Task ASelectionTakesTheValueThatARecordBrings(string selection)
    {
        var doc = Select(Open(New.SetScript(new("", "F", "Crystal", "Number", "{Crew.Units}"))), selection);
        double?[] given = [10, 50, -3];
        var rows = Some.Zip(given, (row, value) => new Dictionary<string, object?>(row) { ["@F"] = value });
        Assert.Equal(["K0", "K1"], (await PrintAsync(doc, rows: rows)).Text.Split('\n'));
    }

    // The read pass reads the records that the print has.
    [Theory]
    [InlineData("{Crew.Units} > Sqr(25) Or {Crew.Low} = 4")]
    [InlineData("{Crew.Name} StartsWith \"A\" Or {Crew.Low} = 4")]
    [InlineData("HasValue({?One}) And ({Crew.Units} > 5 Or {Crew.Low} = 4)")]
    public async Task TheReadPassKeepsARecordThatAnotherPartOfOrTakes(string selection) =>
        Assert.Equal("1.00 | 2.00", await Values(Select(Formula(New, "Number", "WhileReadingRecords; Global NumberVar n; n := n + 1; n"), selection)));

    [Theory]
    [InlineData("{Crew.Units} < 5", "K0 K1")]
    [InlineData("Not ({Crew.Units} > 5)", "K0 K1")]
    [InlineData("{Crew.Key} <> \"\" And {Crew.Units} < 5", "K0 K1")]
    [InlineData("IsNull({Crew.Units}) Or {Crew.Units} < 5", "K0")]
    [InlineData("Next({Crew.Name}) = \"\" And 0 < Length({Crew.Key})", "K0 K1 K2")]
    [InlineData("Previous({Crew.Name}) = \"\" And Sqr(4) = 2", "K0 K1 K2")]
    [InlineData("Next({Crew.Name}) <> \"\" And 0 < Length({Crew.Key})", "K0 K2")]
    public async Task ASuppressionThatReadsANullShowsTheSection(string condition, string expected)
    {
        var doc = Open(New.SetObjectFormat(new(new("", Section: Section(New, "Details")), [new("SectionSuppress", "false", Formula: condition, Syntax: "Crystal")])));
        Assert.Equal(expected.Split(' '), (await PrintAsync(doc, rows: Some)).Text.Split('\n'));
    }

    // The section of the null shows, so its page break counts too.
    [Fact]
    public async Task ASectionThatANullLeavesOnThePageStartsANewOne()
    {
        var doc = Open(New.SetObjectFormat(new(new("", Section: Section(New, "Details")),
            [new("SectionSuppress", "false", Formula: "{Crew.Units} < 5", Syntax: "Crystal"), new("NewPageAfter", "true")])));
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), Data(rows: Some.Append(Some.First())));
        Assert.Equal(["K0", "K1", "K0"], Enumerable.Range(1, 3).Select(page => PrintedReport.ReadPage(print.Pdf, page).Text.Trim()));
    }

    // A minus, a product or a quotient made the print read each text column as a number.
    [Theory]
    [InlineData("Number", "Length({Crew.Name}) - 1", "2.00 |  | 3.00")]
    [InlineData("Number", "Len({Crew.Name}) * 2", "6.00 |  | 8.00")]
    [InlineData("Number", "If IsNull({Crew.Name}) Then 1 Else -{Crew.Units}", "-10.00 | 1.00 | 3.00")]
    [InlineData("Number", "If IsNumeric({Crew.Key}) Then ToNumber({Crew.Key}) Else -1", "-1.00 | -1.00 | -1.00")]
    [InlineData("String", "If {Crew.Low} * 2 > 5 Then {Crew.Key} Else {Crew.Name}", "K0 | K1 | ")]
    public async Task ATextBesideACalculationStaysAText(string type, string formula, string expected) => Assert.Equal(expected, await Values(Formula(New, type, formula)));

    // The test for the null comes from the inner formula, and brings its minus along. The text in the outer one stays a text.
    [Fact]
    public async Task ATestFromAnotherFormulaLeavesTheTextsAlone()
    {
        var doc = Open(New.SetScript(new("", "Inner", "Crystal", "Number", "If {Crew.Units} In -3 To 2 Then 7 Else {Crew.Units}")));
        Assert.Equal("10.00 | 1.00 | 7.00", await Values(Formula(doc, "Number", "If IsNull({Crew.Units}) Then 1 Else If IsNull({Crew.Name}) Then 2 Else {@Inner}")));
        Assert.Equal("5.00 | 2.00 | 5.00", await Values(Formula(doc, "Number", "If IsNull({Crew.Name}) Then 2 Else If {@Inner} > 0 Then 5 Else 6")));
    }

    // Where the formula engine calculates the formula, IIf and Choose take the value that they return, also beside a total. The report engine
    // leaves the field empty. Crystal is not measured. Low is null for Moss.
    [Theory, Culture("en-US")]
    [InlineData("ToText(IIf({Crew.Key} <> \"\", 99.5, {Crew.Units}), 2)", "99.50 | 99.50 | 99.50")]
    [InlineData("ToText(IIf(Count({Crew.Key}) = 3, 99.5, {Crew.Units}), 2)", "99.50 | 99.50 | 99.50")]
    [InlineData("ToText(Choose(1, 96.5, {Crew.Units}) + Count({Crew.Key}), 2)", "99.50 | 99.50 | 99.50")]
    [InlineData("ToText(IIf(Count({Crew.Key}) = 9 And {Crew.Low} > 0, 99.5, 1.5), 2)", "1.50 | 1.50 | 1.50")]
    [InlineData("IIf({Crew.Name} = \"\", \"No name: \", \"Name: \") & ToText(Sum({Crew.Low}), 2)", "Name: 8.00 | No name: 8.00 | Name: 8.00")]
    public async Task ANullInAValueThatIsNotReturnedDoesNotCount(string formula, string expected) => Assert.Equal(expected, await Values(Formula(New, "String", formula)));

    // A null of another formula is no empty text, beside a total too. Name is null for K1.
    [Theory, Culture("en-US")]
    [InlineData("ToText(IIf({@Other} = \"\", Sum({Crew.Low}), 0), 2)", "0.00 |  | 0.00")]
    [InlineData("ToText(IIf(\"\" <> {@Other}, 0, Sum({Crew.Low})), 2)", "0.00 |  | 0.00")]
    [InlineData("If {@Other} = \"\" Or {@Other}[1] = \"A\" Then ToText(Sum({Crew.Low}), 2) Else \"-\"", "8.00 |  | -")]
    [InlineData("If IsNull({@Other}) Or {@Other} = \"\" Then ToText(Sum({Crew.Low}), 2) Else \"-\"", "- | 8.00 | -")]
    [InlineData("If {@Other} = // no name\n\"\" Then ToText(Sum({Crew.Low}), 2) Else \"-\"", "- |  | -")]
    [InlineData("ToText(Sum({Crew.Low}), 2) & ' {v.1} = \"\"'", "8.00 {v.1} = \"\" | 8.00 {v.1} = \"\" | 8.00 {v.1} = \"\"")]
    [InlineData("If Not IsNull({@Other}) And ({@Other}) <> \"\" Then ToText(Sum({Crew.Low}), 2) Else \"-\"", "8.00 | - | 8.00")]
    [InlineData("ToText(IIf({Crew.Name} = \"\", Sum({Crew.Low}), 0), 2)", "0.00 | 8.00 | 0.00")]
    public async Task ANullOfAnotherFormulaIsNoEmptyText(string formula, string expected) => Assert.Equal(expected,
        await Values(Formula(Open(New.SetScript(new("", "Other", "Crystal", "String", "Trim({Crew.Name})"))), "String", formula)));

    // An If without an Else inside an expression has the default of its type too.
    [Theory]
    [InlineData("1 + (If {Crew.Low} = 4 Then 2)", "3.00 | 3.00 | ")]
    [InlineData("1 + (If {Crew.Key} = \"K0\" Then 2)", "3.00 | 1.00 | 1.00")]
    [InlineData("Abs(If {Crew.Key} = \"K0\" Then 2)", "2.00 | 0.00 | 0.00")]
    [InlineData("If Count({Crew.Key}) = 3 Then 1 + (If {Crew.Key} = \"K0\" Then 2)", "3.00 | 1.00 | 1.00")]
    public async Task AnIfWithoutAnElseInAnExpressionHasItToo(string formula, string expected) => Assert.Equal(expected, await Values(Formula(New, "Number", formula)));

    // Default values for nulls hold beside a total and WhilePrintingRecords, as in a plain formula.
    [Theory]
    [InlineData("{0}")]
    [InlineData("WhilePrintingRecords; {0}")]
    [InlineData("If Count({{Crew.Key}}) = 3 Then ({0})")]
    public async Task DefaultValuesForNullsHoldInEveryKindOfFormula(string place)
    {
        async Task<string> Print(string formula)
        {
            var doc = Formula(New, "Number", string.Format(place, formula));
            var script = doc.Layout.Scripts.Single(s => s.Name == "Answer");
            return await Values(Open(doc.SetScript(new("", "Answer", "Crystal", "Number", script.Text) { Ordinal = script.Ordinal, DefaultValuesForNulls = true })));
        }
        Assert.Equal("11.00 | 1.00 | -2.00", await Print("{Crew.Units} + 1"));
        Assert.Equal("40.00 | 0.00 | 0.00", await Print("{Crew.Units} * {Crew.Low}"));
    }

    // A date in a text keeps these with the report engine, and a number of "1,234.50" sends the record back to it.
    [Theory, Culture("en-US")]
    [InlineData("Number", "WhilePrintingRecords; If CDate({Crew.Name}) > CDate(\"2025-01-01\") Then -{Crew.Low} Else 0", "-4.00 | 0.00 | -2.00")]
    [InlineData("Number", "If CDate({Crew.Name}) > CDate(\"2025-01-01\") And Count({Crew.Key}) = 3 Then {Crew.Low} + Sum({Crew.Low}) Else 0", "10.00 | 6.00 | 8.00")]
    [InlineData("Number", "WhilePrintingRecords; 5 + (If CDate({Crew.Name}) > CDate(\"2027-01-01\") Then {Crew.Low})", "5.00 | 5.00 | 5.00")]
    [InlineData("String", "WhilePrintingRecords; If CDate({Crew.Name}) > CDate(\"2025-01-01\") Then ToText({Crew.Low}) & \"/\" & ToText({Crew.Low} * 1000) Else \"\"", "4.00/4,000.00 | 0.00/0.00 | 2.00/2,000.00")]
    [InlineData("Number", "If ToNumber({Crew.Name}) > 0 Then -{Crew.Low} Else 0", "-4.00 | 0.00 | -2.00", "1,234.50")]
    public async Task DefaultValuesForNullsHoldWhereTheReportEngineKeepsTheFormula(string type, string formula, string expected, string name = "2026-03-05") =>
        Assert.Equal(expected, await WithDefaults(type, formula, name));

    // The null is 0 there, and a division by zero stops the print.
    [Theory]
    [InlineData("8 / {Crew.Low}")]
    [InlineData("WhilePrintingRecords; 8 / {Crew.Low}")]
    [InlineData("WhilePrintingRecords; If CDate({Crew.Name}) > CDate(\"2025-01-01\") Then 8 / {Crew.Low} Else 0")]
    public async Task ANullThatDividesIsAZeroWithDefaultValues(string formula) =>
        Assert.EndsWith("Division by zero.", (await Assert.ThrowsAsync<ArgumentException>(() => WithDefaults("Number", formula, "2026-03-05"))).Message);

    private static async Task<string> WithDefaults(string type, string formula, string name)
    {
        var rows = new double?[] { 4, null, 2 }.Select((low, i) => new Dictionary<string, object?> { ["Crew.Name"] = name, ["Crew.Key"] = "K" + i, ["Crew.Units"] = 1, ["Crew.Low"] = low });
        var doc = Formula(New, type, formula);
        var script = doc.Layout.Scripts.Single(s => s.Name == "Answer");
        return await Values(Open(doc.SetScript(new("", "Answer", "Crystal", type, script.Text) { Ordinal = script.Ordinal, DefaultValuesForNulls = true })), rows);
    }

    // The formula reads one of the read pass and stays outside it.
    [Theory]
    [InlineData("1 + (If {@Read} > 5 Then 2)", "3.00 |  | 1.00")]
    [InlineData("Maximum([{@Read}, 2])", "10.00 |  | 2.00")]
    [InlineData("If ({@Read} > 5) Xor ({Crew.Low} = 4) Then 1 Else 2", "2.00 |  | ")]
    public async Task ACallerOfAFormulaOfTheReadPassIsCalculatedAlike(string formula, string expected) =>
        Assert.Equal(expected, await Values(Formula(Open(New.SetScript(new("", "Read", "Crystal", "Number", "WhileReadingRecords; {Crew.Units}"))), "Number", formula)));

    // The read pass takes the records of the selection.
    [Theory]
    [InlineData("({Crew.Units} > 5) Xor ({Crew.Units} < 0)", "10.00 | -3.00")]
    [InlineData("Sgn({Crew.Units}) = 1", "10.00")]
    public async Task TheReadPassAppliesASelectionThatOnlyTheFormulaEngineKnows(string selection, string expected) =>
        Assert.Equal(expected, await Values(Select(Formula(New, "Number", "WhileReadingRecords; {Crew.Units}"), selection)));

    [Theory]
    [InlineData("Number", "If {Crew.Units} > 5 Then (If {Crew.Units} > 50 Then 3 Else 2)", "2.00 |  | 0.00")]
    [InlineData("Number", "If {Crew.Units} > 5 Then ({Crew.Units} + 1)", "11.00 |  | 0.00")]
    [InlineData("Number", "If {Crew.Key} <> \"\" Then If {Crew.Units} > 5 Then ({Crew.Units} + 1)", "11.00 |  | 0.00")]
    [InlineData("Boolean", "If {Crew.Units} > 5 Then ({Crew.Units} > 50)", "False |  | False")]
    public async Task AnIfWithoutAnElseHasTheDefaultOfItsType(string type, string formula, string expected) => Assert.Equal(expected, await Values(Formula(New, type, formula)));
}
