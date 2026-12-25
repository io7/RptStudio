using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

/// <summary>
/// A formula that calculates with a text, or compares one with a number, prints an invented value. The editors refuse it
/// when the user makes it, also through a formula that gets another result type. A report that has one already still opens,
/// saves and prints.
/// </summary>
public sealed class FormulaOperandTypeTests
{
    private static ReportDocument Open(byte[] report) => ReportDocument.Open(report);

    private static ReportDocument Table() => Open(ReportDocument.CreateFromTable("sales",
        [new("city", TableColumnType.Text), new("note", TableColumnType.Text), new("amount", TableColumnType.Number)]));

    private static ScriptChange Change(ReportDocument doc, string name, string text, string type = "Auto", string kind = "Formula field", string syntax = "Crystal") =>
        new("", kind == "Formula field" ? name : doc.Layout.Scripts.Single(s => s.Kind == kind).Name, syntax, type, text)
            { Kind = kind, Ordinal = doc.Layout.Scripts.SingleOrDefault(s => s.Kind == kind && (kind != "Formula field" || s.Name == name))?.Ordinal };

    private static ReportDocument Set(ReportDocument doc, string name, string text, string type = "Auto", string kind = "Formula field") =>
        Open(doc.SetScript(Change(doc, name, text, type, kind)));

    private static string Refusal(ReportDocument doc, ScriptChange change)
    {
        string message = Assert.Throws<ArgumentException>(() => doc.CheckScript(change)).Message;
        Assert.Equal(message, Assert.Throws<ArgumentException>(() => doc.SetScript(change)).Message);
        return message;
    }

    [Theory]
    [InlineData("{sales.city} * 3", "Line 1, column 1: operator `*` cannot be applied to a string and a number")]
    [InlineData("If {sales.city} > 5 Then 1 Else 0", "Line 1, column 4: operator `>` cannot be applied to a string and a number")]
    [InlineData("{sales.amount} & \" kr\" & {sales.amount}", null)]
    [InlineData("{sales.city} + {sales.note}", null)]
    [InlineData("Val({sales.city}) * 3", null)]
    [InlineData("If {sales.city} > \"M\" Then 1 Else 0", null)]
    [InlineData("If IsNull({sales.amount}) Then 0 Else {sales.amount} * 2", null)]
    public void AFormulaCalculatesOnlyWithFieldsOfTheRightType(string text, string? refusal)
    {
        var doc = Table();
        if (refusal == null) Assert.Contains(Set(doc, "F", text).Layout.Scripts, s => s.Name == "F");
        else Assert.Equal(refusal, Refusal(doc, Change(doc, "F", text)));
    }

    [Fact]
    public void ASelectionComparesAFieldWithAValueOfItsOwnType()
    {
        var doc = Table();
        Assert.Contains("operator `>` cannot be applied to a string and a number",
            Refusal(doc, Change(doc, "", "{sales.city} > 5", "Boolean", "Record selection")));
        Assert.Equal("{sales.city} > \"5\"", Set(doc, "", "{sales.city} > \"5\"", "Boolean", "Record selection").Layout.Selections.Record);
    }

    [Fact]
    public void AFormulaKeepsATypeThatItsReadersCalculateWith()
    {
        var doc = Set(Set(Table(), "Num", "{sales.amount} * 2"), "Reads", "{@Num} * 3");
        Assert.Equal("{@Reads} uses this formula and does not work with the result type String: Line 1, column 1: operator `*` cannot be applied " +
            "to a string and a number. Change {@Reads} first.", Refusal(doc, Change(doc, "Num", "\"abc\"")));
        // A reader that takes either type gets the new one, as before.
        doc = Set(Set(Table(), "Num", "{sales.amount} * 2"), "Reads", "{@Num}");
        Assert.Equal("String", Set(doc, "Num", "\"abc\"").Layout.Scripts.Single(s => s.Name == "Reads").ResultType);
    }

    [Fact]
    public void AFormulaKeepsATypeThatASelectionOrAConditionComparesWith()
    {
        var doc = Set(Set(Table(), "Num", "{sales.amount} * 2"), "", "{@Num} > 5", "Boolean", "Record selection");
        Assert.StartsWith("The record selection uses this formula and does not work with its new result type: ", Refusal(doc, Change(doc, "Num", "\"abc\"")));

        doc = Set(Table(), "Num", "{sales.amount} * 2");
        doc = Open(doc.InsertRunningTotal(new("", "Large", "sales.amount", "Sum", Evaluate: new() { Formula = "{@Num} > 5", Syntax = "Crystal" })));
        Assert.StartsWith("The condition of a running total uses this formula", Refusal(doc, Change(doc, "Num", "\"abc\"")));
    }

    // The rows below give 5 and 10 for a text that the report engine reads as a number.
    [Fact]
    public async Task AReportThatHasSuchAFormulaStillOpensSavesAndPrints()
    {
        var doc = Set(Set(Table(), "Num", "{sales.amount} * 2"), "Reads", "{@Num} * 3");
        doc = Open(doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Field", "R", new(0, 0, 3000, 240))
            { Binding = "@Reads", BindingKind = "Formula" }));
        byte[] stored = NativeReportFixture.ReplaceText(doc.SaveDesign(new()), "{sales.amount} * 2", "{sales.city} * 200");
        doc = Open(stored);
        Assert.Equal("{sales.city} * 200", doc.Layout.Scripts.Single(s => s.Name == "Num").Text);
        Assert.Equal(stored, doc.SaveDesign(new()));
        var rows = new { rows = new[] { new Dictionary<string, object> { ["sales.city"] = "5", ["sales.note"] = "n", ["sales.amount"] = 1 } } };
        Assert.NotEmpty((await PrintedReport.RenderAsync(stored, JsonSerializer.SerializeToElement(rows))).Pdf);
        // An edit elsewhere in the formula keeps the calculation. A second one is new.
        Assert.Equal("{sales.city} * 300", Set(doc, "Num", "{sales.city} * 300", "Number").Layout.Scripts.Single(s => s.Name == "Num").Text);
        Assert.Contains("operator `-`", Refusal(doc, Change(doc, "Num", "{sales.city} * 200 - {sales.note}", "Number")));
    }

    [Fact]
    public void AFormulaThatAGroupTotalSumsStaysANumber()
    {
        var doc = Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "RecordFormulaConsumers.rpt")));
        Assert.Contains("@SummaryDigit} calculates with this formula and needs a number. Change the summary first.", Refusal(doc, Change(doc, "SummaryDigit", "\"abc\"")));
        Assert.Contains(" calculates with this formula and needs a number.", Refusal(doc, Change(doc, "SummaryDigit", "CurrentDate")));
        // A currency is a number too.
        Assert.Equal("Currency", Set(doc, "SummaryDigit", "CCur(5)").Layout.Scripts.Single(s => s.Name == "SummaryDigit").ResultType);
    }

    [Fact]
    public void AFormulaOfAChartInAReportFromCrystalStaysANumber()
    {
        var doc = Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ScriptChartSeries.rpt")));
        var formula = doc.Layout.Scripts.First(s => s.Kind == "Formula field" && s.ResultType == "Number" &&
            doc.Layout.Sections.SelectMany(b => b.Objects).Any(o => o.Chart?.FormulaInputs.Contains("@" + s.Name, StringComparer.OrdinalIgnoreCase) == true));
        Assert.Contains(" calculates with this formula and needs a number.", Refusal(doc, Change(doc, formula.Name, "\"abc\"")));
    }

    // The query of a report stores a Decimal column as type 16. A design that does not use the column yet has no other type for it.
    [Fact]
    public void AnUnusedDecimalFieldIsANumber()
    {
        var types = FormulaNulls.DatabaseTypes([new(1, "sales", "Rate", 16, 8), new(2, "sales", "City", 11, 20)], new());
        Assert.Equal((1, 1, 7), (types["sales.rate"], types["rate"], types["sales.city"]));
    }
}
