using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Majorsilence.Crystal.Parser.Chunks;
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
        Assert.Contains("operator `*`", Refusal(doc, Change(doc, "Num", "{sales.city} * 200 + {sales.amount} + {sales.note} * 3", "Number")));
    }

    [Fact]
    public void AFunctionOfTheReportComesBeforeOneOfTheLanguage()
    {
        var doc = Open(Table().SetScript(new("", "Round", "Crystal", "Auto", "Function (StringVar s) Length(s)") { Kind = "Custom function" }));
        Assert.Equal("Number", Set(doc, "F", "Round({sales.city}) * 2", "Number").Layout.Scripts.Single(s => s.Name == "F").ResultType);
    }

    [Fact]
    public void AStoredConditionCalculatesOnlyWithFieldsOfTheRightType()
    {
        var doc = Table();
        doc = Open(doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Field", "C", new(0, 0, 3000, 240)) { Binding = "sales.city" }));
        LayoutObject Placed() => doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "C");
        doc = Open(doc.SetObjectFormat(new(new("", Placed().FormatIndex!.Value) { FormatDialog = true }, [new("Suppress", null, "{sales.city} = \"5\"")])));
        Assert.Equal("The Crystal formula is not valid: operator `*` cannot be applied to a string and a number. The saved condition is unchanged.",
            Assert.Throws<ArgumentException>(() => doc.ValidateSuppressFormula(Placed().Id, "{sales.city} * 3 > 5")).Message);
        Assert.Equal("{sales.city} > \"5\"", doc.ValidateSuppressFormula(Placed().Id, "{sales.city} > \"5\""));
    }

    // Nothing compares the value of the selection itself, so no operator is wrong.
    [Fact]
    public void AFormulaThatIsAWholeSelectionOrConditionKeepsItsType()
    {
        foreach (var (kind, name) in new[] { ("Record selection", "record"), ("Group selection", "group") })
        {
            var doc = Set(Set(Table(), "Keep", "{sales.amount} > 1"), "", "{@Keep}", "Boolean", kind);
            Assert.Equal($"The {name} selection uses this formula and does not work with its new result type: it would give a value of type String instead of Boolean. " +
                $"Change the {name} selection first.", Refusal(doc, Change(doc, "Keep", "\"exclude\"")));
            Assert.Equal("{sales.amount} > 2", Set(doc, "Keep", "{sales.amount} > 2").Layout.Scripts.Single(s => s.Name == "Keep").Text);
        }
    }

    // An earlier version saved it. The edit that gives the selection its type again is no new problem.
    [Fact]
    public void ASelectionThatGivesATextCanBeRepaired()
    {
        var doc = Set(Set(Set(Table(), "Keep", "\"no\""), "Good", "{sales.amount} > 1"), "", "{@Good}", "Boolean", "Record selection");
        doc = Open(NativeReportFixture.ReplaceContents(doc.SaveDesign(new()), "", stored =>
        {
            byte[] payload = ContentsCodec.Decode(stored);
            for (int mask = 0; mask < 256; mask++)
                for (int at; (at = payload.AsSpan().IndexOf("{@Good}"u8.ToArray().Select(b => (byte)(b ^ mask)).ToArray())) >= 0;)
                    for (int i = 0; i < 4; i++) payload[at + 2 + i] = (byte)("Keep"[i] ^ mask);
            return ContentsCodec.Encode(payload, stored);
        }));
        Assert.Equal("{@Keep}", doc.Layout.Selections.Record);
        Assert.Equal("Boolean", Set(doc, "Keep", "{sales.amount} > 1").Layout.Scripts.Single(s => s.Name == "Keep").ResultType);
        Assert.Contains("a value of type Number instead of Boolean", Refusal(doc, Change(doc, "Keep", "5")));
    }

    // The parameters stay, so the new result type is what the selection cannot use.
    [Fact]
    public void AFunctionKeepsATypeThatASelectionCalculatesWith()
    {
        ScriptChange Label(ReportDocument doc, string text) => new("", "Label", "Crystal", "Auto", text)
            { Kind = "Custom function", Ordinal = doc.Layout.Scripts.SingleOrDefault(s => s.Name == "Label")?.Ordinal };
        var doc = Open(Table().SetScript(Label(Table(), "Function () \"abc\"")));
        doc = Set(doc, "", "Length(Label()) > 2", "Boolean", "Record selection");
        Assert.Contains("uses this function", Refusal(doc, Label(doc, "Function () 5")));
        Assert.NotEmpty(doc.SetScript(Label(doc, "Function () \"abcd\"")));

        Assert.Contains("uses this function", Refusal(doc, Label(doc, "Function (optional NumberVar n := 1) 5")));

        // The selection is edited after a function that takes another parameter.
        Assert.NotEmpty(doc.SetScript(Label(doc, "Function (NumberVar n) \"abc\"")));
        doc = Set(Open(doc.SetScript(Label(doc, "// The label (short)\nFunction () \"abc\""))), "Uses", "Label() & \"!\"");
        Assert.NotEmpty(doc.SetScript(Label(doc, "// The label (short)\nFunction (NumberVar n) \"abc\"")));
        doc = Open(doc.SetScript(Label(doc, "Function (optional NumberVar n := 1) \"abc\"")));
        Assert.NotEmpty(doc.SetScript(Label(doc, "Function (NumberVar n) \"abc\"")));
    }

    // An operand can have a type that RptStudio does not know. A number of days makes a date right.
    [Theory]
    [InlineData("CurrentDate + Days(3)", null)]
    [InlineData("CurrentDate + RecordNumber", null)]
    [InlineData("CurrentDate * Days(3)", "operator `*` cannot be applied to a date/time")]
    public void ADateTakesANumberOfDaysFromAFunction(string text, string? refusal)
    {
        var doc = Open(Table().SetScript(new("", "Days", "Crystal", "Auto", "Function (NumberVar n) n") { Kind = "Custom function" }));
        if (refusal == null) Assert.NotEmpty(doc.SetScript(Change(doc, "Due", text, "Date")));
        else Assert.Contains(refusal, Refusal(doc, Change(doc, "Due", text, "Date")));
    }

    [Fact]
    public void ABranchCannotBringATextIntoATotal()
    {
        var doc = Set(Set(Table(), "Num", "{sales.amount} * 2"), "Copy", "If {sales.amount} > 0 Then 0 Else {@Num}");
        doc = Open(doc.InsertRunningTotal(new("", "Total", "@Copy", "Sum")));
        Assert.Contains("one branch gives a number and another a string", Refusal(doc, Change(doc, "Num", "\"abc\"")));
    }

    [Fact]
    public void AConditionKeepsTheArgumentThatItsFunctionTakes()
    {
        var doc = Set(Table(), "Label", "{sales.city} & \"!\"");
        doc = Open(doc.InsertRunningTotal(new("", "Named", "sales.amount", "Sum", Evaluate: new() { Formula = "Length({@Label}) > 3", Syntax = "Crystal" })));
        Assert.Contains("The condition of a running total uses this formula and does not work with its new result type: ", Refusal(doc, Change(doc, "Label", "5")));
    }

    // Crystal adds 0 for a text, so the total would lose its values.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFormulaThatARunningTotalSumsStaysANumber(bool staleSlot)
    {
        var doc = Set(Set(Set(Table(), "Num", "{sales.amount} * 2"), "Copy", "{@Num}"), "Other", "1");
        byte[] report = doc.InsertRunningTotal(new("", "Total", "@Copy", "Sum"));
        // The print finds the formula by its name, also where another program left the slot of an earlier formula.
        if (staleSlot) report = NativeReportFixture.ReplaceContents(report, "", stored =>
        {
            byte[] payload = ContentsCodec.Decode(stored);
            var total = TslvReader.ReadAll(payload).Single(r => r.Tag == 128);
            var named = NativeFieldPool.FindReferences(payload, "@Copy", 1, 1).Where(r => r.At > total.StreamOffset && r.At < total.StreamOffset + 8 + total.Data.Length).ToArray();
            Assert.NotEmpty(named);
            NativeFieldPool.Renumber(payload, named, 2);
            return ContentsCodec.Encode(payload, stored);
        });
        doc = Open(report);
        Assert.Equal("The running total {#Total} calculates with this formula and needs a number. Change the running total first.", Refusal(doc, Change(doc, "Copy", "\"abc\"")));
        Assert.Equal("{@Copy} takes its result type from this formula. The running total {#Total} calculates with {@Copy} and needs a number. Change the running total first.",
            Refusal(doc, Change(doc, "Num", "\"abc\"")));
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
