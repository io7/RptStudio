using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.VisualStudio;
using Xunit;

namespace RptStudio.Tests;

/// <summary>
/// Running totals that summarize a formula field or decide with a condition formula. SP40 stores
/// a condition as a formula named "Running Total Condition Formula" (purpose 8) that the total
/// names by its slot among the formulas: the designer-made and SP40-saved running-total fixtures
/// (RtEval-placed and RtReset-placed, R-005/fixtures/modes) show the layout. A new condition goes
/// at the end of the formulas, as SP40 adds one (R-005/fixtures/addremove).
/// </summary>
public sealed class RunningTotalFormulaAuthoringTests
{
    private const string Condition = "Running Total Condition Formula";

    private static byte[] LedgerBytes() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ledger", "Ledger.rpt"));

    private static ReportDocument Ledger() => ReportDocument.Open(LedgerBytes());

    // The formulas of the field list, in slot order. The selection formulas follow outside it.
    // A subreport's scope "/7" is the storage "Subdocument 7".
    private static NativeFormula[] Formulas(byte[] file, string scope = "")
    {
        var payload = ParameterAuthoringTests.Payload(file, scope.Length == 0 ? "" : "Subdocument " + scope[1..]);
        var records = TslvReader.ReadAll(payload);
        int count = NativeFieldPool.Locate(payload, records)!.Count(NativeFieldPool.Formula);
        return NativeFormula.Read(payload, records).Take(count).Select(f => f!).ToArray();
    }

    [Theory]
    [InlineData("Crystal", "{Entry.Units} > 2")]
    [InlineData("Basic", "formula = {Entry.Item} <> \"Pens\"")]
    public void AConditionFormulaIsStoredAsSp40StoresIt(string syntax, string text)
    {
        var before = Formulas(LedgerBytes());
        var saved = Ledger().InsertRunningTotal(new("", "Counted", "Entry.Amount", "Sum", Evaluate: new() { Formula = text, Syntax = syntax }));

        var after = Formulas(saved);
        Assert.Equal(before.Length + 1, after.Length);
        var stored = after[^1];
        Assert.Equal(before.Length, stored.Ordinal);
        Assert.Equal(Condition, stored.Name);
        Assert.Equal(8, stored.Purpose);
        Assert.Equal(8, stored.ResultCode);
        Assert.Equal(syntax == "Basic", stored.Basic);
        Assert.Equal(text, stored.Text);
        Assert.Contains(stored.Dependencies, d => d.Name.StartsWith("Entry.", StringComparison.Ordinal));
        // Every earlier formula keeps its slot and its bytes.
        Assert.Equal(before.Select(f => (f.Ordinal, f.Name, f.Text)), after[..^1].Select(f => (f.Ordinal, f.Name, f.Text)));

        var reopened = ReportDocument.Open(saved).Layout;
        var native = reopened.RunningTotalDefinitions.Single(t => t.Name == "Counted");
        Assert.Equal(3, native.Evaluate.Kind);
        Assert.Equal(stored.Ordinal, native.Evaluate.FormulaSlot);
        Assert.Equal(0, native.Reset.Kind);
        var entry = reopened.RunningTotalEntries!.Single(e => e.Name == "Counted");
        Assert.True(entry.CanEdit);
        Assert.Equal(new RunningTotalWhen { Formula = text, Syntax = syntax }, entry.Evaluate);
    }

    // A sum of a text prints zero, so the formula keeps a number while a total calculates with it.
    [Theory]
    [InlineData("Sum", null, true)]
    [InlineData("Median", null, true)]
    [InlineData("WeightedAverage", "@Net", true)]
    [InlineData("Count", null, false)]
    [InlineData("Maximum", null, false)]
    public void AFormulaStaysANumberWhileARunningTotalCalculatesWithIt(string function, string? weight, bool kept)
    {
        var doc = ReportDocument.Open(Ledger().SetScript(new("", "Net", "Crystal", "Number", "{Entry.Amount} * 2")));
        doc = ReportDocument.Open(doc.InsertRunningTotal(new("", "NetTotal", weight == null ? "@Net" : "Entry.Amount", function, SecondaryField: weight)));
        ScriptChange Net(string type, string text) => new("", "Net", "Crystal", type, text) { Ordinal = doc.Layout.Scripts.Single(s => s.Name == "Net").Ordinal };

        // Another number is fine.
        Assert.Equal("Number", ReportDocument.Open(doc.SetScript(Net("Auto", "{Entry.Amount} * 3"))).Layout.Scripts.Single(s => s.Name == "Net").ResultType);
        var text = Net("Auto", "'EUR ' + ToText({Entry.Amount})");
        if (!kept)
        {
            Assert.Equal("String", ReportDocument.Open(doc.SetScript(text)).Layout.Scripts.Single(s => s.Name == "Net").ResultType);
            return;
        }
        const string message = "The running total {#NetTotal} calculates with this formula and needs a number. Change the running total first.";
        Assert.Equal(message, Assert.Throws<ArgumentException>(() => doc.CheckScript(text)).Message);
        Assert.Equal(message, Assert.Throws<ArgumentException>(() => doc.SetScript(text)).Message);
        // A formula that no total uses changes its type as before.
        var other = ReportDocument.Open(doc.SetScript(new("", "Free", "Crystal", "Number", "{Entry.Amount}")));
        int free = other.Layout.Scripts.Single(s => s.Name == "Free").Ordinal;
        Assert.NotEmpty(other.SetScript(new("", "Free", "Crystal", "Auto", "'x'") { Ordinal = free }));
    }

    // @Total reads @Copy, @Copy reads @Net, and @Net calls the function Twice. A sum of @Total needs all of them.
    [Fact]
    public void AFormulaThatReachesTheRunningTotalThroughOthersStaysANumberToo()
    {
        var doc = ReportDocument.Open(Ledger().SetScript(new("", "Twice", "Crystal", "Number", "Function (NumberVar n) n * 2") { Kind = "Custom function" }));
        doc = ReportDocument.Open(doc.SetScript(new("", "Net", "Crystal", "Number", "Twice({Entry.Amount})")));
        doc = ReportDocument.Open(doc.SetScript(new("", "Copy", "Crystal", "Number", "{@Net}")));
        doc = ReportDocument.Open(doc.SetScript(new("", "Total", "Crystal", "Number", "{@Copy}")));
        doc = ReportDocument.Open(doc.InsertRunningTotal(new("", "NetTotal", "@Total", "Sum")));
        ScriptChange Edit(string name, string text) => new("", name, "Crystal", "Auto", text)
            { Ordinal = doc.Layout.Scripts.Single(s => s.Name == name).Ordinal, Kind = name == "Twice" ? "Custom function" : "Formula field" };

        foreach (var (name, text) in new[] { ("Net", "ToText({Entry.Amount})"), ("Copy", "ToText({@Net})"), ("Total", "ToText({@Copy})") })
            Assert.Equal("The running total {#NetTotal} calculates with this formula and needs a number. Change the running total first.",
                Assert.Throws<ArgumentException>(() => doc.SetScript(Edit(name, text))).Message);
        Assert.Equal("The running total {#NetTotal} calculates with this function and needs a number. Change the running total first.",
            Assert.Throws<ArgumentException>(() => doc.SetScript(Edit("Twice", "Function (NumberVar n) ToText(n)"))).Message);
        Assert.NotEmpty(doc.SetScript(Edit("Twice", "Function (NumberVar n) n * 3")));

        // The length of a text is a number, so @Net can become a text when @Copy only measures it.
        doc = ReportDocument.Open(doc.SetScript(Edit("Copy", "Length(ToText({@Net}))")));
        Assert.NotEmpty(doc.SetScript(Edit("Net", "ToText({Entry.Amount})")));
    }

    [Fact]
    public void BothConditionsCanBeFormulasAndEachGetsItsOwnSlot()
    {
        int first = Formulas(LedgerBytes()).Length;
        var saved = ReportDocument.Open(Ledger().InsertRunningTotal(new("", "Both", "Entry.Amount", "Sum",
            Evaluate: new() { Formula = "{Entry.Units} > 0", Syntax = "Crystal" },
            Reset: new() { Formula = "formula = {Entry.Item} = \"Pens\"", Syntax = "Basic" })));
        var native = saved.Layout.RunningTotalDefinitions.Single(t => t.Name == "Both");
        Assert.Equal(first, native.Reset.FormulaSlot);
        Assert.Equal(first + 1, native.Evaluate.FormulaSlot);
        Assert.Equal("formula = {Entry.Item} = \"Pens\"", native.Reset.Formula!.Text);
        Assert.True(native.Reset.Formula.Basic);
    }

    [Fact]
    public void EditingAConditionKeepsItsSlotAndAnotherKindRetiresIt()
    {
        int count = Formulas(LedgerBytes()).Length;
        var twoBytes = ReportDocument.Open(Ledger().InsertRunningTotal(new("", "First", "Entry.Amount", "Sum",
            Reset: new() { Formula = "{Entry.Units} > 5", Syntax = "Crystal" }))).InsertRunningTotal(new("", "Second", "Entry.Amount", "Sum",
            Evaluate: new() { Formula = "{Entry.Units} < 3", Syntax = "Crystal" }));
        Assert.Equal(count + 2, Formulas(twoBytes).Length);
        var withTwo = ReportDocument.Open(twoBytes);

        // New text and syntax: the same slot holds the new formula.
        var request = new NewRunningTotal("", "First", "Entry.Amount", "Sum", Reset: new() { Formula = "formula = {Entry.Units} > 6", Syntax = "Basic" });
        var editedBytes = withTwo.SetRunningTotal(new("", "Edit", "First", Definition: request));
        Assert.Equal(count + 2, Formulas(editedBytes).Length);
        var edited = ReportDocument.Open(editedBytes);
        var first = edited.Layout.RunningTotalDefinitions.Single(t => t.Name == "First");
        Assert.Equal(count, first.Reset.FormulaSlot);
        Assert.Equal("formula = {Entry.Units} > 6", first.Reset.Formula!.Text);
        Assert.True(first.Reset.Formula.Basic);

        // A group instead of the formula: the formula goes, and the later condition moves up a slot.
        var groupedBytes = edited.SetRunningTotal(new("", "Edit", "First", Definition: request with { Reset = new(Group: 1) }));
        Assert.Equal(count + 1, Formulas(groupedBytes).Length);
        Assert.DoesNotContain(Formulas(groupedBytes), f => f.Text == "formula = {Entry.Units} > 6");
        var grouped = ReportDocument.Open(groupedBytes);
        Assert.Equal(new RunningTotalTrigger(2, Group: 1), grouped.Layout.RunningTotalDefinitions.Single(t => t.Name == "First").Reset);
        var second = grouped.Layout.RunningTotalDefinitions.Single(t => t.Name == "Second");
        Assert.Equal(count, second.Evaluate.FormulaSlot);
        Assert.Equal("{Entry.Units} < 3", second.Evaluate.Formula!.Text);
        Assert.Equal(new RunningTotalWhen { Formula = "{Entry.Units} < 3", Syntax = "Crystal" },
            grouped.Layout.RunningTotalEntries!.Single(e => e.Name == "Second").Evaluate);

        // A formula where there was none goes at the end.
        var formulaBytes = grouped.SetRunningTotal(new("", "Edit", "First",
            Definition: request with { Reset = new(Group: 1), Evaluate = new() { Formula = "{Entry.Price} > 1", Syntax = "Crystal" } }));
        var formula = ReportDocument.Open(formulaBytes);
        Assert.Equal(count + 1, formula.Layout.RunningTotalDefinitions.Single(t => t.Name == "First").Evaluate.FormulaSlot);

        // Applying the settings the editor shows changes nothing.
        var entry = formula.Layout.RunningTotalEntries!.Single(e => e.Name == "First");
        var same = new NewRunningTotal("", "First", entry.Field, entry.Function, entry.Parameter, entry.SecondaryField, entry.Evaluate, entry.Reset);
        Assert.Equal(formulaBytes, formula.SetRunningTotal(new("", "Edit", "First", Definition: same)));
    }

    [Theory]
    [InlineData("{#BranchSum} > 3", "the running total {#BranchSum}")]
    [InlineData("Sum({Entry.Amount}) > 3", "the summary Sum({Entry.Amount})")]
    [InlineData("WhilePrintingRecords; NumberVar n := n + 1; n > 2", "the variable n")]
    [InlineData("PageNumber > 1", "PageNumber")]
    [InlineData("{@Head} = \"x\"", "{@Head}, which uses the shared variable n")]
    public void AConditionThatNeedsAPrintValueIsRefusedByName(string text, string value)
    {
        var doc = Ledger();
        var error = Assert.Throws<ArgumentException>(() => doc.InsertRunningTotal(new("", "Refused", "Entry.Amount", "Sum",
            Reset: new() { Formula = text, Syntax = "Crystal" })));
        Assert.Equal($"The reset formula cannot use {value}. RptStudio computes a running total record by record and cannot read that value there.", error.Message);
    }

    [Theory]
    [InlineData("{Entry.Amount} + 1", null, "The evaluate formula must return True or False. It returns Number.")]
    [InlineData("{Entry.Amount} >", "Crystal", null)]
    [InlineData("   ", "Crystal", "Enter the evaluate formula.")]
    [InlineData("{Entry.Units} > 2", "Pascal", "Choose Crystal or Basic syntax for the evaluate formula.")]
    public void AnInvalidConditionIsRefused(string text, string? syntax, string? message)
    {
        var doc = Ledger();
        var when = new RunningTotalWhen { Formula = text, Syntax = syntax ?? "Crystal" };
        var error = Assert.Throws<ArgumentException>(() => doc.InsertRunningTotal(new("", "Refused", "Entry.Amount", "Sum", Evaluate: when)));
        if (message != null) Assert.Equal(message, error.Message);
        else Assert.StartsWith("The evaluate formula is not valid: ", error.Message);
        // A field and a formula in one condition is refused too.
        Assert.Throws<ArgumentException>(() => doc.InsertRunningTotal(new("", "Refused", "Entry.Amount", "Sum",
            Evaluate: new(Field: "Entry.Item") { Formula = "{Entry.Units} > 2", Syntax = "Crystal" })));
    }

    [Fact]
    public void AFormulaIsSummedOnlyWhenNothingItReachesIsKnownLater()
    {
        // Alpha and Beta hold Basic arrays named like each other, which RptStudio takes for calls, so
        // the two functions call each other; the cycle reads no late value.
        var doc = Ledger();
        doc = ReportDocument.Open(doc.SetScript(new("", "Alpha", "Basic", "Auto",
            "Function Alpha(n As Number) As Number\r\nDim beta(3) As Number\r\nbeta(1) = n\r\nAlpha = beta(1)\r\nEnd Function") { Kind = "Custom function" }));
        doc = ReportDocument.Open(doc.SetScript(new("", "Beta", "Basic", "Auto",
            "Function Beta(n As Number) As Number\r\nDim alpha(3) As Number\r\nalpha(1) = n\r\nBeta = alpha(1)\r\nEnd Function") { Kind = "Custom function" }));
        doc = ReportDocument.Open(doc.SetScript(new("", "Cycled", "Crystal", "Number", "Alpha({Entry.Amount})")));
        doc = ReportDocument.Open(doc.SetScript(new("", "Paged", "Crystal", "Number", "PageNumber")));
        doc = ReportDocument.Open(doc.SetScript(new("", "Late", "Crystal", "Number", "{@Cycled} + {@Paged}")));
        doc = ReportDocument.Open(doc.SetScript(new("", "Later", "Crystal", "Number", "{@Late} * 2")));
        doc = ReportDocument.Open(doc.SetScript(new("", "Early", "Crystal", "Number", "{@Cycled} * 2")));
        // The list asks nothing of the formula engine: every numeric formula field is in it.
        var offered = doc.Layout.RunningTotalOptions!.Sources.Select(s => s.Source).ToHashSet();
        Assert.Superset(new HashSet<string> { "@Cycled", "@Early", "@Paged", "@Late", "@Later" }, offered);
        ReportDocument.Open(doc.InsertRunningTotal(new("", "Cycles", "@Cycled", "Sum")));
        ReportDocument.Open(doc.InsertRunningTotal(new("", "Earlier", "@Early", "Sum")));
        Assert.Contains("cannot sum {@Paged}, which uses PageNumber.",
            Assert.Throws<ArgumentException>(() => doc.InsertRunningTotal(new("", "Pages", "@Paged", "Sum"))).Message);
        Assert.Contains("cannot sum {@Late}, which uses {@Paged}, which uses PageNumber.",
            Assert.Throws<ArgumentException>(() => doc.InsertRunningTotal(new("", "Lates", "@Late", "Sum"))).Message);
        Assert.Contains("cannot sum {@Later}, which uses {@Paged}, which uses PageNumber.",
            Assert.Throws<ArgumentException>(() => doc.InsertRunningTotal(new("", "Laters", "@Later", "Sum"))).Message);
    }

    [Fact]
    public void AFormulaFieldIsSummarizedByItsSlot()
    {
        var doc = ReportDocument.Open(Ledger().SetScript(new("", "Twice", "Crystal", "Number", "{Entry.Amount} * 2")));
        var options = doc.Layout.RunningTotalOptions!;
        Assert.Contains(new SummarySource("@Twice", true), options.Sources);
        Assert.Contains(new SummarySource("@Title", false), options.Sources);
        // A formula that is set while the report prints cannot be computed record by record: it is
        // listed, and saving a total on it names the value.
        Assert.Contains(options.Sources, s => s.Source == "@Head");
        Assert.Contains("A running total cannot sum {@Head}, which uses the shared variable n.",
            Assert.Throws<ArgumentException>(() => doc.InsertRunningTotal(new("", "Heads", "@Head", "Count"))).Message);
        // Formula fields follow the database fields.
        Assert.True(options.Sources.ToList().FindIndex(s => s.Source.StartsWith('@')) >
            options.Sources.ToList().FindLastIndex(s => !s.Source.StartsWith('@')));

        var saved = doc.InsertRunningTotal(new("", "Doubled", "@Twice", "Sum", Reset: new(Group: 1)));
        var twice = Formulas(saved).Single(f => f.Name == "Twice");
        var native = ReportDocument.Open(saved).Layout.RunningTotalDefinitions.Single(t => t.Name == "Doubled");
        Assert.Equal("@Twice", native.Summarized);
        var frame = ParameterAuthoringTests.Records(saved).Last(r => r.Tag == 128).ParseChildren()[0];
        byte[] reference = new NativeSummaryDefinition.Reference("@Twice", 1, twice.Ordinal).Encode();
        Assert.True(frame.Data.AsSpan().IndexOf(reference) > 0);
        var entry = ReportDocument.Open(saved).Layout.RunningTotalEntries!.Single(e => e.Name == "Doubled");
        Assert.Equal("@Twice", entry.Field);
        Assert.True(entry.CanEdit);

        // A count of a text formula is a whole number, as SP40 stores it.
        var counted = ReportDocument.Open(doc.InsertRunningTotal(new("", "Titles", "@Title", "Count")));
        Assert.Equal("@Title", counted.Layout.RunningTotalEntries!.Single(e => e.Name == "Titles").Field);
        Assert.Throws<ArgumentException>(() => doc.InsertRunningTotal(new("", "Titles", "@Title", "Sum")));
    }

    [Fact]
    public void ARunningTotalInASubreportIsAddedEditedAndDeletedThere()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.rpt"));
        var doc = ReportDocument.Open(original);
        var child = doc.Layout.Subreports[0];
        const string field = "CReport_Models_Customer.CustomerID";
        var request = new NewRunningTotal(child.Id, "Customers", field, "Count",
            Reset: new() { Formula = "{CReport_Models_Customer.CustomerCity} = \"Oslo\"", Syntax = "Crystal" });
        var addedBytes = doc.InsertRunningTotal(request);
        var added = ReportDocument.Open(addedBytes);
        Assert.Empty(added.Layout.RunningTotals);
        var inChild = added.Layout.Subreports.Single(s => s.Id == child.Id).Layout;
        var entry = Assert.Single(inChild.RunningTotalEntries!);
        Assert.Equal(request.Reset, entry.Reset);
        Assert.True(entry.CanEdit);
        Assert.Equal(Condition, Formulas(addedBytes, child.Id)[^1].Name);
        Assert.Equal(Formulas(original).Select(f => f.Text), Formulas(addedBytes).Select(f => f.Text));

        var editedBytes = added.SetRunningTotal(new(child.Id, "Edit", "Customers", Definition: request with { Reset = null }));
        var edited = ReportDocument.Open(editedBytes);
        Assert.Null(Assert.Single(edited.Layout.Subreports.Single(s => s.Id == child.Id).Layout.RunningTotalEntries!).Reset);
        Assert.DoesNotContain(Formulas(editedBytes, child.Id), f => f.Name == Condition);

        var deleted = ReportDocument.Open(edited.SetRunningTotal(new(child.Id, "Delete", "Customers")));
        Assert.Empty(deleted.Layout.Subreports.Single(s => s.Id == child.Id).Layout.RunningTotals);
    }

    [Fact]
    public void RetiringAConditionInASubreportKeepsTheFormulaItsLinkNames()
    {
        // The parent's link names the child formula by its slot, which follows the condition's.
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.rpt"));
        var doc = ReportDocument.Open(bytes);
        var child = doc.Layout.Subreports[0];
        var request = new NewRunningTotal(child.Id, "Customers", "CReport_Models_Customer.CustomerID", "Count",
            Reset: new() { Formula = "{CReport_Models_Customer.CustomerCity} = \"Oslo\"", Syntax = "Crystal" });
        bytes = doc.InsertRunningTotal(request);
        bytes = ReportDocument.Open(bytes).SetScript(new(child.Id, "ChildCityExpr", "Crystal", "String", "{CReport_Models_Customer.CustomerCity}"));
        doc = ReportDocument.Open(bytes);
        var byName = doc.Layout.Sections[2].Objects.Single(o => o.Name == "ByName");
        var link = Assert.Single(byName.SubreportLinks!);
        bytes = doc.SetSubreportLink(new(byName.Id, link.Parameter, link.Source) { SelectData = true, SelectionField = "@ChildCityExpr" });

        foreach (var change in new RunningTotalChange[]
            { new(child.Id, "Edit", "Customers", Definition: request with { Reset = null }), new(child.Id, "Delete", "Customers") })
        {
            var afterBytes = ReportDocument.Open(bytes).SetRunningTotal(change);
            var after = ReportDocument.Open(afterBytes);
            var kept = Assert.Single(after.Layout.Sections[2].Objects.Single(o => o.Name == "ByName").SubreportLinks!);
            Assert.Equal("@ChildCityExpr", kept.SelectionField);
            Assert.True(kept.CanRemove, change.Action);
            // The condition formula keeps its slot, empty, so that it reads nothing.
            Assert.DoesNotContain(Formulas(afterBytes, child.Id), f => f.Text.Contains("Oslo", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void AGroupConditionInASubreportIsSavedAndEditable()
    {
        static byte[] Table() => ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Integer), new("region", TableColumnType.Text)]);
        var child = ReportDocument.Open(Table()).InsertGroup(new("", "ledger.region", "Ascending"));
        var main = ReportDocument.Open(Table());
        int details = main.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var doc = ReportDocument.Open(main.InsertControl(new("", details, "Subreport", "Regions", new(0, 0, 6000, 300)) { Report = child, ReportName = "Regions.rpt" }));
        string scope = Assert.Single(doc.Layout.Subreports).Id;
        var request = new NewRunningTotal(scope, "PerRegion", "ledger.id", "Count", Reset: new(Group: 1));
        var saved = ReportDocument.Open(doc.InsertRunningTotal(request));
        var entry = Assert.Single(saved.Layout.Subreports.Single(s => s.Id == scope).Layout.RunningTotalEntries!);
        Assert.Equal(new RunningTotalWhen(Group: 1), entry.Reset);
        Assert.True(entry.CanEdit);
        var edited = ReportDocument.Open(saved.SetRunningTotal(new(scope, "Edit", "PerRegion", Definition: request with { Evaluate = new(Group: 1) })));
        Assert.Equal(new RunningTotalWhen(Group: 1), Assert.Single(edited.Layout.Subreports.Single(s => s.Id == scope).Layout.RunningTotalEntries!).Evaluate);
    }

    [Fact]
    public void AConditionThatNamesNoGroupIsRefused()
    {
        var doc = Ledger();
        var error = Assert.Throws<ArgumentException>(() => doc.InsertRunningTotal(new("", "ByItem", "Entry.Amount", "Sum",
            Reset: new() { Formula = "GroupName({Entry.Item}) = \"Pens\"", Syntax = "Crystal" })));
        Assert.Equal("The reset formula cannot use GroupName({Entry.Item}). Choose a field that the report groups by once, or the interval of one of its groups.", error.Message);
    }

    [Fact]
    public void AGroupNameOfEachValueNamesATextGroup()
    {
        var bytes = ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Integer), new("region", TableColumnType.Text), new("amount", TableColumnType.Decimal)]);
        var doc = ReportDocument.Open(ReportDocument.Open(bytes).InsertGroup(new("", "ledger.region", "Ascending")));
        var saved = ReportDocument.Open(doc.InsertRunningTotal(new("", "North", "ledger.amount", "Sum",
            Evaluate: new() { Formula = "GroupName({ledger.region}, \"each value\") = \"North\"", Syntax = "Crystal" })));
        Assert.Contains(saved.Layout.RunningTotalEntries!, e => e.Name == "North");
    }

    [Fact]
    public void AGroupNameWithAnIntervalNamesOneOfTwoGroupsOnTheField()
    {
        const string field = "carrier_scorecard.period_month";
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CarrierScorecard.rpt")));
        doc = ReportDocument.Open(doc.InsertGroup(new("", field, "Ascending") { Interval = "Annually" }));
        doc = ReportDocument.Open(doc.InsertGroup(new("", field, "Ascending") { Interval = "Monthly" }));
        string amount = doc.Layout.RunningTotalOptions!.Sources.First(s => !s.Source.StartsWith('@')).Source;
        var saved = ReportDocument.Open(doc.InsertRunningTotal(new("", "ByMonth", amount, "Count",
            Reset: new() { Formula = $"GroupName({{{field}}}, \"monthly\") = \"January - 2026\"", Syntax = "Crystal" })));
        Assert.Contains(saved.Layout.RunningTotalEntries!, e => e.Name == "ByMonth");
        var error = Assert.Throws<ArgumentException>(() => doc.InsertRunningTotal(new("", "ByDate", amount, "Count",
            Reset: new() { Formula = $"GroupName({{{field}}}) = \"x\"", Syntax = "Crystal" })));
        Assert.Contains($"cannot use GroupName({{{field}}}).", error.Message);
    }

    [Fact]
    public void VisualStudioReadsAndSendsAConditionFormula()
    {
        var doc = Ledger();
        var total = new TemplateNewRunningTotal
        {
            Name = "Pens", Field = "Entry.Amount", Function = "Sum",
            Evaluate = new() { Formula = "formula = {Entry.Item} = \"Pens\"", Syntax = "Basic" }, Reset = new() { Group = 1 }
        };
        string command = $$"""
            { "Revision":"{{doc.Layout.Revision}}", "InsertRunningTotal":{{System.Text.Encoding.UTF8.GetString(EngineJson.Serialize(total))}} }
            """;
        var saved = ReportDocument.Open(JsonSerializer.Deserialize<NativeEdit>(command, NativeEdit.JsonOptions(true))!.Apply(doc));
        var entries = EngineJson.Deserialize<TemplateRunningTotalEntry[]>(JsonSerializer.SerializeToUtf8Bytes(saved.Layout.RunningTotalEntries));
        var entry = entries.Single(e => e.Name == "Pens");
        Assert.Equal("formula = {Entry.Item} = \"Pens\"", entry.Evaluate!.Formula);
        Assert.Equal("Basic", entry.Evaluate.Syntax);
        Assert.Null(entry.Evaluate.Field);
        Assert.Equal(1, entry.Reset!.Group);
        Assert.Null(entry.Reset.Formula);
    }

    // VS Code sends camel case and Visual Studio Pascal case.
    [Theory]
    [InlineData("""{ "revision":"{0}", "insertRunningTotal":{ "scope":"", "name":"Units over one", "field":"Entry.Units", "function":"Sum", "evaluate":{ "formula":"{Entry.Units} > 1", "syntax":"Basic" } } }""")]
    [InlineData("""{ "Revision":"{0}", "InsertRunningTotal":{ "Scope":"", "Name":"Units over one", "Field":"Entry.Units", "Function":"Sum", "Evaluate":{ "Formula":"{Entry.Units} > 1", "Syntax":"Basic" } } }""")]
    public void BothEditorsSendAConditionFormula(string template)
    {
        var doc = Ledger();
        string command = template.Replace("{0}", doc.Layout.Revision, StringComparison.Ordinal);
        var edit = JsonSerializer.Deserialize<NativeEdit>(command, NativeEdit.JsonOptions(true))!;
        var entry = ReportDocument.Open(edit.Apply(doc)).Layout.RunningTotalEntries!.Single(e => e.Name == "Units over one");
        Assert.Equal(new RunningTotalWhen { Formula = "{Entry.Units} > 1", Syntax = "Basic" }, entry.Evaluate);
    }
}
