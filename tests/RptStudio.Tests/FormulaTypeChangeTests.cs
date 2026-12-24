using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

/// <summary>
/// A formula field stores its result type. An edit that gives a formula another type also changes the type of the
/// formulas that read it. What Crystal stores for them in the same edit is unmeasured; it takes a formula's type
/// from its text when it checks the formula.
/// </summary>
public sealed class FormulaTypeChangeTests
{
    private static byte[] Table() => ReportDocument.CreateFromTable("ledger",
        [new("id", TableColumnType.Integer), new("region", TableColumnType.Text), new("amount", TableColumnType.Decimal)]);

    private static byte[] Script(byte[] report, string name, string text, string kind = "Formula field", string scope = "")
    {
        var doc = ReportDocument.Open(report);
        var layout = scope.Length == 0 ? doc.Layout : doc.Layout.Subreports.Single(s => s.Id == scope).Layout;
        return doc.SetScript(new(scope, name, "Crystal", "Auto", text) { Kind = kind, Ordinal = layout.Scripts.SingleOrDefault(s => s.Name == name)?.Ordinal });
    }

    private static Dictionary<string, string> Types(byte[] report) =>
        ReportDocument.Open(report).Layout.Scripts.Where(s => s.Kind == "Formula field").ToDictionary(s => s.Name, s => s.ResultType);

    private static byte[] Chain()
    {
        var report = Script(Table(), "Net", "{ledger.id} * 2");
        report = Script(report, "Copy", "{@Net}");
        report = Script(report, "Again", "{@Copy}");
        report = Script(report, "Length", "Length(ToText({@Again}))");
        return Script(report, "Other", "{ledger.id}");
    }

    [Fact]
    public void AFormulaTakesTheNewTypeOfTheFormulaItReads()
    {
        var report = Chain();
        Assert.Equal(new() { ["Net"] = "Number", ["Copy"] = "Number", ["Again"] = "Number", ["Length"] = "Number", ["Other"] = "Number" }, Types(report));

        var text = Script(report, "Net", "'No ' + ToText({ledger.id})");
        Assert.Equal(new() { ["Net"] = "String", ["Copy"] = "String", ["Again"] = "String", ["Length"] = "Number", ["Other"] = "Number" }, Types(text));
        var payload = ParameterAuthoringTests.Payload(text);
        var stored = NativeFormula.Read(payload, TslvReader.ReadAll(payload)).OfType<NativeFormula>().ToDictionary(f => f.Name);
        // The types of an edited and a dependent formula are stored the same way.
        Assert.Equal(stored["Net"].Storage, stored["Copy"].Storage);
        Assert.Equal(stored["Net"].Storage, stored["Again"].Storage);

        // Back to the first text, every byte is as before.
        Assert.Equal(ParameterAuthoringTests.Payload(report), ParameterAuthoringTests.Payload(Script(text, "Net", "{ledger.id} * 2")));
        Assert.Equal(["Currency", "Currency"], Types(Script(report, "Net", "CCur({ledger.id})")).Where(t => t.Key is "Copy" or "Again").Select(t => t.Value));
    }

    [Fact]
    public void AFormulaTakesTheNewTypeOfTheFunctionItCalls()
    {
        const string function = "Custom function";
        var report = Script(Table(), "Base", "Function (NumberVar x) x * 2", function);
        report = Script(report, "Outer", "Function (NumberVar x) Base(x)", function);
        report = Script(report, "Net", "Outer({ledger.id})");
        report = Script(report, "Copy", "{@Net}");
        report = Script(report, "Other", "{ledger.id}");

        Assert.Equal(new() { ["Net"] = "String", ["Copy"] = "String", ["Other"] = "Number" }, Types(Script(report, "Base", "Function (NumberVar x) ToText(x)", function)));
        // A caller that no longer compiles keeps its type until its own edit.
        Assert.Equal(new() { ["Net"] = "Number", ["Copy"] = "Number", ["Other"] = "Number" }, Types(Script(report, "Base", "Function (NumberVar x, NumberVar y) ToText(x + y)", function)));
    }

    [Fact]
    public void AnEditThatBreaksAnotherFormulaIsRefusedByName()
    {
        var report = Script(Table(), "Net", "ToText({ledger.id})");
        report = Script(report, "Copy", "{@Net}");
        report = Script(report, "Size", "Length({@Copy})");
        var doc = ReportDocument.Open(report);
        var change = new ScriptChange("", "Net", "Crystal", "Auto", "{ledger.id}") { Ordinal = doc.Layout.Scripts.Single(s => s.Name == "Net").Ordinal };

        const string message = "{@Size} uses this formula and does not work with the result type Number: A string is required here. Change {@Size} first.";
        Assert.Equal(message, Assert.Throws<ArgumentException>(() => doc.CheckScript(change)).Message);
        Assert.Equal(message, Assert.Throws<ArgumentException>(() => doc.SetScript(change)).Message);
        // The same edit works when the other formula no longer needs a text.
        report = Script(report, "Size", "Length(ToText({@Copy}))");
        Assert.Equal(new() { ["Net"] = "Number", ["Copy"] = "Number", ["Size"] = "Number" }, Types(Script(report, "Net", "{ledger.id}")));
    }

    [Fact]
    public void AFunctionThatBreaksAFormulaBehindItsCallerIsRefusedByName()
    {
        const string function = "Custom function";
        var report = Script(Table(), "Show", "Function (NumberVar x) ToText(x)", function);
        report = Script(report, "Label", "Show({ledger.id})");
        report = Script(report, "Size", "Length({@Label})");

        var error = Assert.Throws<ArgumentException>(() => Script(report, "Show", "Function (NumberVar x) x", function));
        Assert.Equal("{@Size} reads a formula that uses this function and does not work with its new result type: A string is required here. Change {@Size} first.", error.Message);
        // Also when the formula calls another function that uses the edited one.
        report = Script(report, "Wrap", "Function (NumberVar x) ToText(Show(x))", function);
        report = Script(report, "Size", "Length({@Label}) + Length(Wrap({ledger.id}))");
        Assert.Equal(error.Message, Assert.Throws<ArgumentException>(() => Script(report, "Show", "Function (NumberVar x) x", function)).Message);
        report = Script(report, "Size", "Length(ToText({@Label}))");
        Assert.Equal(new() { ["Label"] = "Number", ["Size"] = "Number" }, Types(Script(report, "Show", "Function (NumberVar x) x", function)));
    }

    [Fact]
    public void AFormulaKeepsTheTypeThatNamedGroupsCompare()
    {
        var report = Script(Script(Table(), "Base", "{ledger.id}"), "Age", "{ledger.id}");
        report = Script(ReportDocument.Open(report).InsertGroup(new("", "@Age", "Ascending")), "Age", "{@Base}");
        Assert.Equal("Boolean", Types(Script(report, "Age", "{ledger.id} > 4"))["Age"]);
        var named = GroupOrderPrintTests.SetOrder(report, "Specified", GroupOrderPrintTests.Named("Together", GroupOrderPrintTests.Group("Old", "Greater", "4")));

        foreach (string edited in new[] { "Age", "Base" })
        {
            var error = Assert.Throws<ArgumentException>(() => Script(named, edited, "{ledger.id} > 4"));
            Assert.Equal("The group on {@Age} is in specified order, and its named groups compare {@Age} with values of type Number. Change the order of the group first.", error.Message);
        }
        Assert.Equal("Number", Types(Script(named, "Age", "{@Base} + 1"))["Age"]);
        var back = GroupOrderPrintTests.SetOrder(named, "Ascending");
        Assert.Equal("Boolean", Types(Script(back, "Base", "{ledger.id} > 4"))["Age"]);
    }

    [Fact]
    public void ALinkedFormulaKeepsItsTypeWhenAnotherFormulaChanges()
    {
        var child = ReportDocument.Open(Table()).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }));
        var report = Script(Script(Table(), "Net", "{ledger.id}"), "Copy", "{@Net}");
        var doc = ReportDocument.Open(report);
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        doc = ReportDocument.Open(doc.InsertControl(new("", footer, "Subreport", "Sub", new(0, 0, 6000, 300)) { Report = child, ReportName = "Sub.rpt" }));
        var placed = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Sub");
        report = doc.SetSubreportLink(new(placed.Id, "Key", "@Copy", "Add"));

        var error = Assert.Throws<ArgumentException>(() => Script(report, "Net", "ToText({ledger.id})"));
        Assert.Equal("{@Copy} takes its result type from this formula. It is used by a subreport link and cannot change its result type.", error.Message);
        Assert.Equal("Number", Types(Script(report, "Net", "{ledger.id} + 1"))["Copy"]);
    }

    [Fact]
    public async Task AGroupedRunningTotalPrintsAfterTheFormulaBelowItsFieldBecameAText()
    {
        var report = Script(Script(Table(), "Net", "{ledger.id}"), "Copy", "{@Net}");
        report = ReportDocument.Open(report).InsertRunningTotal(new("", "Largest", "@Copy", "Maximum"));
        var doc = ReportDocument.Open(report);
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        report = doc.InsertControl(new("", details, "Field", "Value", new(0, 0, 3000, 240)) { Binding = "#Largest", BindingKind = "Running total" });
        report = Script(report, "Net", "'No ' + ToText({ledger.id}, 0)");

        var rows = Enumerable.Range(1, 3).Select(id => new Dictionary<string, object?> { ["ledger.id"] = id, ["ledger.region"] = "North", ["ledger.amount"] = 5 });
        var printed = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["rows"] = rows }));
        Assert.Empty(printed.Warnings);
        Assert.Equal(["1 No 1", "1 No 2", "1 No 3"], RunningTotalPrintTests.Lines(printed.Pdf));
    }
}
