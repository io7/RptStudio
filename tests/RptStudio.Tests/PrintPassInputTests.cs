using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// A formula that is calculated while the records are read or while the report prints gets the same inputs as every other one.
[InvariantCulture]
public sealed class PrintPassInputTests
{
    private static ReportDocument New(params TableColumn[] columns) => Open(ReportDocument.CreateFromTable("t", columns));

    // Each formula in a box of its own, with its answer between < and >.
    private static async Task<(string[] Answers, IReadOnlyList<string> Warnings)> Print(ReportDocument doc, string[] formulas, object[] rows, object? answers = null, bool child = false)
    {
        for (int i = 0; i < formulas.Length; i++)
        {
            doc = Open(doc.SetScript(new("", "F" + i, "Crystal", "String", formulas[i])));
            doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", "Box" + i, new(0, i * 300, 9000, 240)) { Binding = "@F" + i, BindingKind = "Formula" }));
        }
        var main = doc;
        answers ??= new { };
        object data = new { rows, parameters = answers };
        if (child)
        {
            main = Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Number)]));
            main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 11000, 600)) { ReportName = "Lines.rpt", Report = doc.SaveDesign(new()) }));
            data = new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = rows }, subreportParameters = new { Lines = answers } };
        }
        var (text, warnings) = await PrintAsync(main.SaveDesign(new()), JsonSerializer.SerializeToElement(data));
        return ([.. Regex.Matches(text, "<([^>]*)>").Select(m => m.Groups[1].Value)], warnings);
    }

    [Theory]
    [InlineData("WhilePrintingRecords; ")]
    [InlineData("WhilePrintingRecords; NumberVar n := 1; ")]
    [InlineData("If RecordNumber > 0 Then ")]
    [InlineData("If PageNumber > 0 Then ")]
    [InlineData("")]
    [InlineData("WhileReadingRecords; ")]
    public async Task ACurrencyParameterKeepsItsFormat(string time)
    {
        var doc = New(new TableColumn("name", TableColumnType.Text));
        doc = Parameter(Parameter(doc, new() { Name = "P", Type = "Currency" }), new() { Name = "N", Type = "Number" });
        doc = Open(doc.SetScript(new("", "Price", "Crystal", "Currency", "{?P}")));
        doc = Open(doc.SetScript(new("", "Double", "Crystal", "Currency", "{?P} * 2")));
        string[] formulas = [.. new[] { "ToText({?P})", "\"\" & {?P}", "CStr({?P})", "ToText({?P} * 2)", "ToText({?P} + 1)", "ToText({@Price})", "ToText({@Double})", "ToText(-{?P}, 2)", "ToText({?N})" }
            .Select(f => $"{time}\"<\" & ({f}) & \">\"")];
        foreach (bool child in new[] { false, true })
        {
            if (child && time.Contains("PageNumber")) continue;
            var (answers, warnings) = await Print(doc, formulas, [new Dictionary<string, object> { ["t.name"] = "a" }], new { P = 1234.5, N = 2 }, child);
            Assert.Equal(["$1,234.50", "$1,234.50", "$1,234.50", "$2,469.00", "$1,235.50", "$1,234.50", "$2,469.00", "($1,234.50)", "2.00"], answers);
            Assert.Empty(warnings);
        }
    }

    [Theory]
    [InlineData("WhilePrintingRecords; ")]
    [InlineData("If RecordNumber > 0 Then ")]
    [InlineData("")]
    public async Task ACurrencyRangeOrListKeepsItsFormat(string time)
    {
        var doc = New(new TableColumn("name", TableColumnType.Text));
        doc = Parameter(Parameter(doc, new() { Name = "Range", Type = "Currency", ValueKind = "Range" }), new() { Name = "List", Type = "Currency", AllowMultipleValues = true });
        var (answers, warnings) = await Print(doc, [.. new[] { "ToText(Minimum({?Range}))", "ToText(Maximum({?Range}))", "ToText({?List}[2])" }.Select(f => $"{time}\"<\" & {f} & \">\"")],
            [new Dictionary<string, object> { ["t.name"] = "a" }], new { Range = new { lower = 10, upper = 1234.5 }, List = new[] { 1.5, 2.5 } });
        Assert.Equal(["$10.00", "$1,234.50", "$2.50"], answers);
        Assert.Empty(warnings);
    }

    // The amount of the second record is null. The setting is stored with the formula: "default values" makes it 0, and the other one makes the answer null.
    [Theory]
    [InlineData("")]
    [InlineData("WhileReadingRecords; ")]
    [InlineData("WhilePrintingRecords; ")]
    public async Task TheSettingForNullsBelongsToTheFormula(string time)
    {
        var doc = New(new("id", TableColumnType.Number), new("amount", TableColumnType.Number), new("note", TableColumnType.Text));
        doc = Open(doc.SetScript(new("", "Zero", "Crystal", "Number", "{t.amount} + 1") { DefaultValuesForNulls = true }));
        doc = Open(doc.SetScript(new("", "Text", "Crystal", "String", "\"n\" & {t.note}") { DefaultValuesForNulls = true }));
        doc = Open(doc.SetScript(new("", "Nested", "Crystal", "Number", "{@Zero} * 10")));
        doc = Open(doc.SetScript(new("", "Null", "Crystal", "Number", "{t.amount} + 1")));
        var (answers, warnings) = await Print(doc, [.. new[] { "ToText({@Zero}, 0)", "{@Text}", "ToText({@Nested}, 0)", "If IsNull({t.amount}) Then \"none\" Else ToText({@Null}, 0)" }.Select(f => $"{time}\"<\" & ({f}) & \">\"")],
            [new Dictionary<string, object?> { ["t.id"] = 1, ["t.amount"] = 5, ["t.note"] = "x" }, new Dictionary<string, object?> { ["t.id"] = 2, ["t.amount"] = null, ["t.note"] = null }]);
        Assert.Equal(["6", "nx", "60", "6", "1", "n", "10", "none"], answers);
        Assert.Empty(warnings);
    }

    // A null formula is the default value of its type in a formula with that setting, and nothing in another one. IsNull still finds it.
    [Theory]
    [InlineData("")]
    [InlineData("WhileReadingRecords; ")]
    [InlineData("WhilePrintingRecords; ")]
    [InlineData("WhilePrintingRecords; NumberVar n := 1; ")]
    public async Task ANullFormulaHasADefaultValueInAFormulaWithThatSetting(string time)
    {
        var doc = New(new("id", TableColumnType.Number), new("amount", TableColumnType.Number), new("note", TableColumnType.Text));
        foreach (var (name, type, text, defaults) in new[] {
            ("Amount", "Number", "{t.amount}", false), ("Note", "String", "{t.note}", false), ("Price", "Currency", "CCur({t.amount})", false), ("Big", "Boolean", "{t.amount} > 3", false),
            ("Zero", "Boolean", "{@Amount} = 0", true), ("Plus", "Number", "{@Amount} + 1", true), ("Word", "String", "\"w\" & {@Note}", true), ("Cost", "String", "ToText({@Price})", true),
            ("Small", "Boolean", "Not {@Big}", true), ("Found", "Boolean", "IsNull({@Amount})", true) })
            doc = Open(doc.SetScript(new("", name, "Crystal", type, text) { DefaultValuesForNulls = defaults }));
        var (answers, warnings) = await Print(doc, [.. new[] { "ToText({@Zero})", "ToText({@Plus}, 0)", "{@Word}", "{@Cost}", "ToText({@Small})", "ToText({@Found})" }.Select(f => $"{time}\"<\" & ({f}) & \">\"")],
            [new Dictionary<string, object?> { ["t.id"] = 1, ["t.amount"] = 5, ["t.note"] = "x" }, new Dictionary<string, object?> { ["t.id"] = 2, ["t.amount"] = null, ["t.note"] = null }]);
        Assert.Equal(["False", "6", "wx", "$5.00", "False", "False", "True", "1", "w", "$0.00", "True", "True"], answers);
        Assert.Empty(warnings);
    }

    // Without records the total has no value, and neither has a formula that reads it. A setting for the nulls of the database makes no zero of them,
    // so @Share does not divide by zero.
    [Theory]
    [InlineData(false, "Zero", "Sum({t.amount})")]
    [InlineData(true, "Zero", "Sum({t.amount})")]
    [InlineData(false, "Share", "Sum({t.amount})")]
    [InlineData(true, "Share", "Sum({t.amount})")]
    [InlineData(false, "Share", "{@Total}")]
    public async Task ATotalWithoutRecordsIsNoZero(bool child, string defaults, string total)
    {
        var doc = New(new("id", TableColumnType.Number), new("amount", TableColumnType.Number));
        doc = Open(doc.SetScript(new("", "Total", "Crystal", "Number", "Sum({t.amount})")));
        doc = Open(doc.SetScript(new("", "Zero", "Crystal", "Boolean", "{t.amount} = 0") { DefaultValuesForNulls = defaults == "Zero" }));
        doc = Open(doc.SetScript(new("", "Share", "Crystal", "Number", $"100 * {{t.amount}} / {total}") { DefaultValuesForNulls = defaults == "Share" }));
        doc = Open(doc.SetScript(new("", "Before", "Crystal", "Number", "Previous({t.amount})")));
        doc = Open(doc.SetScript(new("", "Same", "Crystal", "String", "If Sum({t.amount}) >= 60 And {@Before} = {@Share} Then \"<y>\" Else \"<n>\"")));
        doc = Open(doc.SetScript(new("", "Twin", "Crystal", "String", "WhilePrintingRecords; NumberVar n := 1; If {@Zero} Then \"<0>\" Else \"<1>\"")));
        doc = Place(Place(doc, "Report footer", "SameField", "@Same", "Formula", 0), "Report footer", "TwinField", "@Twin", "Formula", 2000);
        // The first two reports convert the nulls of the database. In the others a null ends the formula, and the fields are empty.
        bool converts = defaults == "Zero";
        var (answers, _) = await Print(converts ? Open(GroupOrderPrintTests.ConvertNulls(doc.SaveDesign(new()))) : doc, [], [], child: child);
        Assert.Equal(converts ? ["n", "0"] : [], answers);
    }

    // The share of the second record is null because its amount is. That null has the default value, although the formula reads a total too.
    [Theory]
    [InlineData("{t.amount}")]
    [InlineData("{@Line}")]
    public async Task ANullShareOfATotalHasItsDefaultValue(string amount)
    {
        var doc = New(new("id", TableColumnType.Number), new("amount", TableColumnType.Number));
        doc = Open(doc.SetScript(new("", "Line", "Crystal", "Number", "{t.amount}")));
        doc = Open(doc.SetScript(new("", "Share", "Crystal", "Number", amount + " / Sum({t.amount})")));
        doc = Open(doc.SetScript(new("", "Mark", "Crystal", "String", "WhilePrintingRecords; If PreviousIsNull({t.id}) Then \"<first>\" Else \"<\" & ToText({@Share} + 1, 0) & \">\"") { DefaultValuesForNulls = true }));
        var (answers, warnings) = await Print(Place(doc, "Details", "MarkField", "@Mark", "Formula", 0), [],
            [new Dictionary<string, object?> { ["t.id"] = 1, ["t.amount"] = 5 }, new Dictionary<string, object?> { ["t.id"] = 2, ["t.amount"] = null }]);
        Assert.Equal(["first", "1"], answers);
        Assert.Empty(warnings);
    }

    // No record stands before the first one, so a section has no text to compare. An object keeps the rule of the print pass, where that is an empty text.
    [Theory]
    [InlineData("Previous({t.name}) = \"\"", "a - c", "- c")]
    [InlineData("Next({t.name}) = \"\" And RecordNumber > 0", "- b c", "- b")]
    [InlineData("{t.name} = \"\" And RecordNumber > 0", "a b c", "a b c")]
    [InlineData("\"\" = Previous({t.name})", "a - c", "- c")]
    [InlineData("Not (Previous({t.name}) <> \"\")", "a - c", "- c")]
    [InlineData("Not ({t.name} = Previous({t.name}))", "a", "")]
    [InlineData("If {t.name} = Previous({t.name}) Then False Else True", "a", "")]
    [InlineData("Previous({t.name}) = \"a\" Or RecordNumber = 1", "a b c", "b c")]
    [InlineData("RecordNumber = 1 Or Previous({t.name}) = \"a\"", "b c", "b c")]
    [InlineData("PreviousIsNull({t.name}) Or Previous({t.name}) = \"a\"", "b c", "b c")]
    public async Task ASectionHasNoTextOfARecordThatIsNotThere(string condition, string expected, string ofObject)
    {
        var doc = New(new("id", TableColumnType.Number), new("name", TableColumnType.Text));
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Text", "Mark", new(0, 0, 1900, 240)) { Text = "<{t.name}>" }));
        int index = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Mark").FormatIndex!.Value;
        foreach (bool section in new[] { true, false })
        {
            var format = section ? new ObjectFormatChange(new("", Section: Section(doc, "Details")), [new("SectionSuppress", Formula: condition, Syntax: "Crystal")])
                : new(new("", index), [new("Suppress", Formula: condition, Syntax: "Crystal")]);
            var (answers, warnings) = await Print(Open(doc.SetObjectFormat(format)), [], new string?[] { "a", "", "b", "c" }.Select((name, i) => (object)new Dictionary<string, object?> { ["t.id"] = i, ["t.name"] = name }).ToArray());
            Assert.Equal(section ? expected : ofObject, string.Join(" ", answers.Select(a => a.Length == 0 ? "-" : a)));
            Assert.Empty(warnings);
        }
    }

    // A default value for nulls is one for a field. No record after the last one has no field, and gives no number to compare.
    [Theory]
    [InlineData("SectionSuppress", "{t.id} <> Next({t.id})", true, false, "c")]
    [InlineData("SectionSuppress", "{t.id} <> Next({t.id})", false, true, "c")]
    [InlineData("SectionSuppress", "{t.id} <> Next({t.id})", false, false, "c")]
    [InlineData("SectionSuppress", "Not ({t.id} = Previous({t.id}))", true, false, "a")]
    [InlineData("SectionSuppress", "Not ({t.id} = Previous({t.id}))", false, true, "a")]
    [InlineData("NewPageAfter", "Previous({t.id}) = 999", false, false, "a b c")]
    [InlineData("NewPageAfter", "Previous({t.id}) = 999", true, false, "a b c")]
    [InlineData("NewPageAfter", "If Next({t.id}) = 6 Then DefaultAttribute Else False", false, false, "a")]
    public async Task ASectionBesideNoRecordHasNoNumber(string property, string condition, bool defaults, bool converts, string firstPage)
    {
        var doc = New(new("id", TableColumnType.Number), new("name", TableColumnType.Text));
        doc = Open(doc.SetScript(new("", "RptStudioNeighbor0", "Crystal", "String", "\"<\" & {t.name} & \">\"")));
        doc = Place(doc, "Details", "NameField", "@RptStudioNeighbor0", "Formula", 0);
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")), [new(property, property == "NewPageAfter" ? "true" : "false", Formula: condition, Syntax: "Crystal") { DefaultValuesForNulls = defaults }])));
        var design = doc.SaveDesign(new());
        var print = await PrintedReport.RenderAsync(converts ? GroupOrderPrintTests.ConvertNulls(design) : design,
            JsonSerializer.SerializeToElement(new { rows = new[] { "a", "b", "c" }.Select((name, i) => new Dictionary<string, object> { ["t.id"] = i + 5, ["t.name"] = name }) }));
        Assert.Equal(firstPage, string.Join(" ", Regex.Matches(PrintedReport.ReadPage(print.Pdf, 1).Text, "<([^>]*)>").Select(m => m.Groups[1].Value)));
        Assert.Empty(print.Warnings);
    }

    // The rows can give a number as a text. The report has the type of the column.
    [Theory]
    [InlineData("{@First} And {t.amount} > 0")]
    [InlineData("Count({t.id}) = 2 And {@First} And {t.amount} > 0")]
    [InlineData("PageNumber > 0 And {@First} And {t.amount} > 0")]
    public async Task AFormatReadsANumberThatTheDataHasAsAText(string condition)
    {
        var doc = New(new("id", TableColumnType.Number), new("amount", TableColumnType.Number));
        doc = Open(doc.SetScript(new("", "First", "Crystal", "Boolean", "OnFirstRecord")));
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Text", "Mark", new(0, 0, 1900, 240)) { Text = "<shown>" }));
        int index = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Mark").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", index), [new("Suppress", Formula: condition, Syntax: "Crystal")])));
        var (answers, warnings) = await Print(doc, [], [new Dictionary<string, object?> { ["t.id"] = 1, ["t.amount"] = "1200" }, new Dictionary<string, object?> { ["t.id"] = 2, ["t.amount"] = "5" }]);
        Assert.Equal(["shown"], answers);
        Assert.Empty(warnings);
    }

    // When no record is selected, a heading prints as for record 1 of 1, in a suppression as in a field.
    [Theory]
    [InlineData("OnFirstRecord")]
    [InlineData("{@First}")]
    [InlineData("RecordNumber = 1")]
    [InlineData("{@Position} < 25 And {@First}")]
    [InlineData("OnLastRecord")]
    [InlineData("{@Nested}")]
    [InlineData("{@Alone}")]
    [InlineData("{@First} And PreviousIsNull({t.id})")]
    [InlineData("Count({t.id}) = RecordNumber")]
    public async Task ASuppressionWithoutARecordReadsThePositionOfAField(string condition)
    {
        var doc = New(new("id", TableColumnType.Number), new("amount", TableColumnType.Number));
        doc = Open(doc.SetScript(new("", "First", "Crystal", "Boolean", "OnFirstRecord // \"RecordNumber\"")));
        doc = Open(doc.SetScript(new("", "Position", "Crystal", "Number", "RecordNumber * 10")));
        doc = Open(doc.SetScript(new("", "Nested", "Crystal", "Boolean", "{@Position} = 10 And \"RecordNumber\" <> \"\"")));
        doc = Open(doc.SetScript(new("", "Alone", "Crystal", "Boolean", "Not (Not PreviousIsNull({t.id}) Or Not NextIsNull({t.id}))")));
        doc = Open(doc.SetScript(new("", "Shown", "Crystal", "String", $"If {condition} Then \"<y>\" Else \"<n>\"")));
        int top = 0;
        foreach (string section in new[] { "Page header", "Report header", "Report footer" })
        {
            top++;
            doc = Place(doc, section, "Field" + top, "@Shown", "Formula", 0);
            foreach (var (name, rule) in new[] { ("yes", $"Not ({condition})"), ("no", condition) })
            {
                doc = Open(doc.InsertControl(new("", Section(doc, section), "Text", name + top, new(name == "yes" ? 3000 : 6000, 0, 1900, 240)) { Text = $"<{name}>" }));
                int index = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name + top).FormatIndex!.Value;
                doc = Open(doc.SetObjectFormat(new(new("", index), [new("Suppress", Formula: rule, Syntax: "Crystal")])));
            }
        }
        object[] rows = [new Dictionary<string, object?> { ["t.id"] = 1, ["t.amount"] = 5 }];
        foreach (bool nulls in new[] { false, true })
            foreach (bool child in new[] { false, true })
                foreach (string selection in new[] { "{t.amount} > 1000", "{t.amount} > 0" })
                {
                    var selected = Select(doc, selection);
                    var (answers, warnings) = await Print(nulls ? Open(GroupOrderPrintTests.ConvertNulls(selected.SaveDesign(new()))) : selected, [], rows, child: child);
                    Assert.Equal(["y", "yes", "y", "yes", "y", "yes"], answers);
                    Assert.Empty(warnings);
                }
    }

    // The report engine decides the suppression of a section. When no record is selected, it has position 0 for that.
    [Theory]
    [InlineData("{@Position} > 0", "<band>")]
    [InlineData("Not ({@First})", "")]
    public async Task ASectionWithoutARecordKeepsThePositionOfTheReportEngine(string condition, string expected)
    {
        var doc = New(new("id", TableColumnType.Number), new("amount", TableColumnType.Number));
        doc = Open(doc.SetScript(new("", "First", "Crystal", "Boolean", "OnFirstRecord")));
        doc = Open(doc.SetScript(new("", "Position", "Crystal", "Number", "RecordNumber * 10")));
        int section = Section(doc, "Report footer");
        doc = Open(doc.InsertControl(new("", section, "Text", "Band", new(0, 0, 1900, 240)) { Text = "<band>" }));
        doc = Select(Open(doc.SetObjectFormat(new(new("", Section: section), [new("SectionSuppress", Formula: condition, Syntax: "Crystal")]))), "{t.amount} > 1000");
        var (answers, warnings) = await Print(doc, [], [new Dictionary<string, object?> { ["t.id"] = 1, ["t.amount"] = 5 }]);
        Assert.Equal(expected, string.Concat(answers.Select(a => $"<{a}>")));
        Assert.Empty(warnings);
    }

    // The data has no column for the amount. A formula reads a null there, also on the record before.
    [Theory]
    [InlineData("Previous({@Safe}) = 1")]
    [InlineData("PageNumber > 0 And Previous({@Safe}) = 1")]
    [InlineData("Count({t.id}) = 2 And {@Safe} = 1 And RecordNumber = 2")]
    [InlineData("Count({t.id}) = 2 And IsNull({t.amount}) And RecordNumber = 2")]
    public async Task AFormatReadsANullForAColumnThatTheDataDoesNotHave(string condition)
    {
        var doc = New(new("id", TableColumnType.Number), new("amount", TableColumnType.Number));
        doc = Open(doc.SetScript(new("", "Safe", "Crystal", "Number", "{t.amount} + 1") { DefaultValuesForNulls = true }));
        doc = Place(doc, "Details", "Mark", "t.id", null, 0);
        int index = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Mark").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", index), [new("DisplayString", Formula: $"If {condition} Then \"<y>\" Else \"<n>\"", Syntax: "Crystal")])));
        var (answers, warnings) = await Print(doc, [], [new Dictionary<string, object?> { ["t.id"] = 1 }, new Dictionary<string, object?> { ["t.id"] = 2 }]);
        Assert.Equal(["n", "y"], answers);
        Assert.Empty(warnings);
    }

    // The setting of the formula that reads the records itself.
    [Theory]
    [InlineData("WhileReadingRecords; ")]
    [InlineData("WhilePrintingRecords; NumberVar n := 1; ")]
    public async Task AFormulaOfAPassHasItsOwnSettingForANullFormula(string time)
    {
        var doc = New(new("id", TableColumnType.Number), new("amount", TableColumnType.Number));
        doc = Open(doc.SetScript(new("", "Amount", "Crystal", "Number", "{t.amount}")));
        foreach (bool defaults in new[] { true, false })
        {
            var read = Open(doc.SetScript(new("", "Read", "Crystal", "String", time + "\"<\" & ToText({@Amount} + 1, 0) & \">\"") { DefaultValuesForNulls = defaults }));
            var (answers, warnings) = await Print(Place(read, "Details", "ReadField", "@Read", "Formula", 0), [], [new Dictionary<string, object?> { ["t.id"] = 1, ["t.amount"] = null }, new Dictionary<string, object?> { ["t.id"] = 2, ["t.amount"] = 5 }]);
            Assert.Equal(defaults ? ["1", "6"] : ["6"], answers);
            Assert.Empty(warnings);
        }
    }

    [Theory]
    [InlineData("WhilePrintingRecords; ")]
    [InlineData("WhilePrintingRecords; NumberVar n := 1; ")]
    [InlineData("If RecordNumber > 0 Then ")]
    [InlineData("If PageNumber > 0 Then ")]
    [InlineData("WhileReadingRecords; ")]
    [InlineData("")]
    public async Task ACurrencyFormulaKeepsItsFormat(string time)
    {
        var doc = New(new("id", TableColumnType.Number), new("amount", TableColumnType.Number));
        doc = Open(doc.SetScript(new("", "Price", "Crystal", "Currency", "CCur({t.amount})")));
        var (answers, warnings) = await Print(doc, [.. new[] { "ToText({@Price})", "ToText({@Price} * 2, 1)", "\"\" & {@Price}" }.Select(f => $"{time}\"<\" & ({f}) & \">\"")],
            [new Dictionary<string, object> { ["t.id"] = 1, ["t.amount"] = 12.5 }, new Dictionary<string, object> { ["t.id"] = 2, ["t.amount"] = -1000 }]);
        Assert.Equal(["$12.50", "$25.0", "$12.50", "($1,000.00)", "($2,000.0)", "($1,000.00)"], answers);
        Assert.Empty(warnings);
    }

    // The report engine counts and adds, and the formula engine writes the amount.
    [Theory]
    [InlineData("")]
    [InlineData("WhilePrintingRecords; ")]
    [InlineData("If RecordNumber > 0 Then ")]
    public async Task ACurrencyKeepsItsFormatBesideATotal(string time)
    {
        var doc = Parameter(New(new("id", TableColumnType.Number), new("amount", TableColumnType.Number)), new() { Name = "P", Type = "Currency" });
        doc = Open(Open(doc.SetScript(new("", "Price", "Crystal", "Currency", "CCur({t.amount})"))).SetScript(new("", "Grand", "Crystal", "Currency", "CCur(Sum({t.amount}))")));
        string[] formulas = [.. new[] { "ToText({?P}) & \" \" & ToText(Count({t.id}), 0)", "ToText({@Price}) & \" \" & ToText(Sum({t.amount}), 1)", "ToText(Sum({@Price}))", "ToText({@Grand})", "ToText({?P} * Count({t.id}))" }.Select(f => $"{time}\"<\" & ({f}) & \">\"")];
        foreach (bool child in new[] { false, true })
        {
            var (answers, warnings) = await Print(doc, formulas, [new Dictionary<string, object> { ["t.id"] = 1, ["t.amount"] = 12.5 }, new Dictionary<string, object> { ["t.id"] = 2, ["t.amount"] = 5 }], new { P = 1.5 }, child);
            Assert.Equal(["$1.50 2", "$12.50 17.5", "$17.50", "$17.50", "$3.00", "$1.50 2", "$5.00 17.5", "$17.50", "$17.50", "$3.00"], answers);
            Assert.Empty(warnings);
        }
    }

    // An amount beside the number of the page. The running count of the records keeps its values whatever the other field needs.
    [Theory]
    [InlineData("{@Grand}", "Details", false, false)]
    [InlineData("{@Price}", "Details", true, false)]
    [InlineData("{@Price}", "Details", false, true)]
    [InlineData("{@Fixed}", "Page header", false, false)]
    public async Task AnAmountBesideAPageNumberLeavesTheOtherFormulasAlone(string amount, string section, bool twice, bool grows)
    {
        var doc = New(new("id", TableColumnType.Number), new("amount", TableColumnType.Number));
        foreach (var (name, type, text) in new[] { ("Price", "Currency", "CCur({t.amount})"), ("Grand", "Currency", "CCur(Sum({t.amount}))"), ("Fixed", "Currency", "CCur(7)"),
            ("Paged", "String", $"\"<\" & ToText(PageNumber, 0) & \" \" & ToText({amount}) & \">\""), ("Count", "String", "WhilePrintingRecords; NumberVar n; n := n + 1; \"#\" & ToText(n, 0)") })
            doc = Open(doc.SetScript(new("", name, "Crystal", type, text)));
        doc = Place(doc, "Details", "CountField", "@Count", "Formula", 0);
        for (int i = 0; i < (twice ? 2 : 1); i++) doc = Place(doc, section, "Paged" + i, "@Paged", "Formula", 2000 + i * 2500);
        if (grows) doc = Open(doc.SetObjectFormat(new(new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Paged0").FormatIndex!.Value), [new("CanGrow", "true")])));
        var (text2, warnings) = await PrintAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = new[] { 12.5, 5 }.Select((a, i) => new Dictionary<string, object> { ["t.id"] = i + 1, ["t.amount"] = a }) }));
        string[] expected = amount switch { "{@Grand}" => ["<1 $17.50>", "<1 $17.50>"], "{@Fixed}" => ["<1 $7.00>"], _ => ["<1 $12.50>", "<1 $5.00>"] };
        Assert.Equal(["#1", "#2"], Regex.Matches(text2, @"#\d").Select(m => m.Value));
        Assert.Equal(expected.SelectMany(e => Enumerable.Repeat(e, twice ? 2 : 1)), Regex.Matches(text2, "<[^>]*>").Select(m => m.Value));
        // The print pass writes no field that can grow. The report engine prints it, and the formula engine gives it the value.
        Assert.Empty(warnings);
    }

    // A formula with a parameter goes before the subreport opens, and so does the one that it reads.
    [Theory]
    [InlineData("", "")]
    [InlineData("", "WhilePrintingRecords; ")]
    [InlineData("WhilePrintingRecords; ", "WhilePrintingRecords; ")]
    public async Task AFormulaOfASubreportReadsOneThatIsCalculatedWhileItPrints(string time, string inner)
    {
        var doc = Parameter(New(new("id", TableColumnType.Number), new("amount", TableColumnType.Number)), new() { Name = "P", Type = "Currency" });
        doc = Open(doc.SetScript(new("", "Base", "Crystal", "Number", inner + "{t.amount}")));
        var (answers, warnings) = await Print(doc, [$"{time}\"<\" & ToText({{@Base}} + {{?P}}) & \">\""], [new Dictionary<string, object> { ["t.id"] = 1, ["t.amount"] = 5 }], new { P = 1.5 }, child: true);
        Assert.Equal(["$6.50"], answers);
        Assert.Empty(warnings);
    }

    // No field and no formula of the report is an amount here.
    [Fact]
    public async Task ATotalThatAFormulaMakesAnAmountKeepsItsFormat()
    {
        var doc = New(new TableColumn("amount", TableColumnType.Number));
        var (answers, warnings) = await Print(doc, ["\"<\" & ToText(CCur(Sum({t.amount}))) & \">\""], [.. new[] { 12.5, 5 }.Select(a => new Dictionary<string, object> { ["t.amount"] = a })]);
        Assert.Equal(["$17.50", "$17.50"], answers);
        Assert.Empty(warnings);
    }

    // A record can have an answer of its own. The formula engine calculates a formula with an amount for each record.
    [Fact]
    public async Task AFormulaOfAParameterReadsTheAnswerOfItsRecord()
    {
        var doc = Parameter(New(new TableColumn("amount", TableColumnType.Number)), new() { Name = "On", Type = "Boolean" });
        var (answers, warnings) = await Print(doc, ["\"<\" & (If {?On} Then ToText(CCur(1)) Else ToText(CCur(2))) & \">\""],
            [.. new[] { true, false, true }.Select(on => new Dictionary<string, object> { ["t.amount"] = 1, ["?On"] = on })], new { On = false });
        Assert.Equal(["$1.00", "$2.00", "$1.00"], answers);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("")]
    [InlineData("WhilePrintingRecords; ")]
    [InlineData("WhilePrintingRecords; NumberVar n := 1; ")]
    [InlineData("If PageNumber > 0 Then ")]
    public async Task AHeadingPrintsWithoutARecord(string time)
    {
        var doc = Parameter(Parameter(New(new TableColumn("id", TableColumnType.Number)), new() { Name = "From", Type = "Date" }), new() { Name = "P", Type = "Currency" });
        doc = Open(doc.SetScript(new("", "Period", "Crystal", "String", time + "\"<\" & ToText({?From}, \"dd.MM.yyyy\") & \" \" & ToText({?P}) & \">\"")));
        doc = Select(Place(doc, "Report header", "PeriodField", "@Period", "Formula", 0), "{t.id} > 100");
        var (text, warnings) = await PrintAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["t.id"] = 1 } }, parameters = new { From = "2026-01-15", P = 1.5 } }));
        Assert.Contains("<15.01.2026 $1.50>", text.ReplaceLineEndings(" "));
        Assert.Empty(warnings);
    }
}
