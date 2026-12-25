using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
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
}
