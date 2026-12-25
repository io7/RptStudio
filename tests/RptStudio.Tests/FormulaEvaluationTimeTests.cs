using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

/// <summary>
/// A formula is valid only at the time it is evaluated. The record selection runs on each record
/// as it is read; the group selection once the groups and their summaries are known; formatting and
/// formulas evaluated while printing last. A formula that reads a value its time comes before is
/// refused with the value named, and the stored formula and its syntax stay. No archived report
/// stores such a selection: the group selections there read group summaries only.
/// </summary>
public sealed class FormulaEvaluationTimeTests
{
    private static byte[] Ledger()
    {
        var report = ReportDocument.CreateFromTable("ledger", [
            new("id", TableColumnType.Integer), new("region", TableColumnType.Text), new("amount", TableColumnType.Decimal)]);
        report = ReportDocument.Open(report).InsertGroup(new("", "ledger.region", "Ascending"));
        report = ReportDocument.Open(report).InsertRunningTotal(new("", "Plain", "ledger.amount", "Sum"));
        report = ReportDocument.Open(report).SetScript(new("", "Printed", "Crystal", "Number", "WhilePrintingRecords; PageNumber"));
        report = ReportDocument.Open(report).SetScript(new("", "Total", "Crystal", "Number", "Sum({ledger.amount})"));
        report = ReportDocument.Open(report).SetScript(new("", "IsLaterPage", "Crystal", "Boolean", "Function (NumberVar n) PageNumber > n") { Kind = "Custom function" });
        report = ReportDocument.Open(report).SetScript(new("", "LaterThan", "Crystal", "Boolean", "Function (NumberVar n) IsLaterPage(n)") { Kind = "Custom function" });
        return ReportDocument.Open(report).SetScript(new("", "Twice", "Basic", "Number", "formula = {ledger.amount} * 2"));
    }

    private static ScriptChange Selection(ReportDocument doc, string kind, string text)
    {
        var slot = doc.Layout.Scripts.Single(s => s.Kind == kind);
        return new("", slot.Name, "Crystal", "Boolean", text) { Ordinal = slot.Ordinal, Kind = slot.Kind };
    }

    [Theory]
    [InlineData("Sum({ledger.amount}) > 3", "the summary Sum({ledger.amount})")]
    [InlineData("Sum({ledger.amount}, {ledger.region}) > 3", "the summary Sum({ledger.amount})")]
    [InlineData("{#Plain} > 3", "the running total {#Plain}")]
    [InlineData("PageNumber > 1", "PageNumber")]
    [InlineData("WhilePrintingRecords; {ledger.id} > 1", "WhilePrintingRecords")]
    [InlineData("{@Printed} > 1", "{@Printed}, which uses WhilePrintingRecords")]
    [InlineData("{@Total} > 1", "{@Total}, which uses the summary Sum({ledger.amount})")]
    [InlineData("Sum(({ledger.amount})) > 3", "the summary Sum({ledger.amount})")]
    [InlineData("IsLaterPage(1)", "the custom function IsLaterPage, which uses PageNumber")]
    [InlineData("LaterThan(1)", "the custom function IsLaterPage, which uses PageNumber")]
    [InlineData("Shared NumberVar seen; seen > 0", "the shared variable seen")]
    [InlineData("GroupNumber = 1", "GroupNumber")]
    [InlineData("GroupName({ledger.region}) = \"North\"", "GroupName({ledger.region})")]
    public void TheRecordSelectionCannotReadAValueThatComesLater(string text, string value)
    {
        var bytes = Ledger();
        var doc = ReportDocument.Open(bytes);
        var before = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        string message = $"The record selection cannot use {value}. Records are selected while they are read, before that value is known.";
        // The formula workshop's check and the save give the same reason.
        Assert.Equal(message, Assert.Throws<ArgumentException>(() => doc.CheckScript(Selection(doc, "Record selection", text))).Message);
        var edit = new NativeEdit(doc.Layout.Revision!, new DesignChanges(), SetScript: Selection(doc, "Record selection", text));
        Assert.Equal(message, Assert.Throws<ArgumentException>(() => edit.Apply(doc)).Message);
        var after = ReportDocument.Open(bytes).Layout.Scripts.Single(s => s.Kind == "Record selection");
        Assert.Equal((before.Text, before.Syntax), (after.Text, after.Syntax));
    }

    [Theory]
    [InlineData("{#Plain} > 3", "the running total {#Plain}")]
    [InlineData("PageNumber > 1", "PageNumber")]
    [InlineData("{@Printed} > 1", "{@Printed}, which uses WhilePrintingRecords")]
    [InlineData("IsLaterPage(1)", "the custom function IsLaterPage, which uses PageNumber")]
    [InlineData("Shared NumberVar seen; seen > 0", "the shared variable seen")]
    public void TheGroupSelectionCannotReadAValueOfThePrintedReport(string text, string value)
    {
        var doc = ReportDocument.Open(Ledger());
        var error = Assert.Throws<ArgumentException>(() => doc.SetScript(Selection(doc, "Group selection", text)));
        Assert.Equal($"The group selection cannot use {value}. Groups are selected before the report prints, before that value is known.", error.Message);
    }

    // Every print stopped on these: "unsupported: `recordnumber` needs print/record context".
    [Theory]
    [InlineData("Group selection", "RecordNumber = 1", "RecordNumber", true)]
    [InlineData("Group selection", "Not OnLastRecord", "OnLastRecord", true)]
    [InlineData("Group selection", "CurrentFieldValue = 1", "CurrentFieldValue", true)]
    [InlineData("Group selection", "Previous({ledger.id}) = 1", "the value of {ledger.id} in another record", true)]
    [InlineData("Group selection", "NextIsNull({ledger.id})", "the value of {ledger.id} in another record", true)]
    [InlineData("Group selection", "{@Place} = 1", "{@Place}, which uses RecordNumber", true)]
    [InlineData("Group selection", "HierarchyLevel(1) = 1", "HierarchyLevel", false)]
    [InlineData("Group selection", "DataDate > Date(2020, 1, 1)", "DataDate", false)]
    [InlineData("Record selection", "DataDate > Date(2020, 1, 1)", "DataDate", false)]
    [InlineData("Record selection", "ReportTitle = \"A\"", "ReportTitle", false)]
    [InlineData("Record selection", "{ledger.id} > 1 And Rnd > 0.5", "Rnd", false)]
    [InlineData("Record selection", "rnd(5) > 0.5", "Rnd", false)]
    [InlineData("Record selection", "InRepeatedGroupHeader", "InRepeatedGroupHeader", false)]
    [InlineData("Record selection", "DefaultAttribute = 1", "DefaultAttribute", false)]
    [InlineData("Record selection", "Draw() > 0.5", "the custom function Draw, which uses Rnd", false)]
    public void ASelectionCannotReadWhatThePrintHasNoValueFor(string kind, string text, string value, bool oneRecord)
    {
        var doc = ReportDocument.Open(ReportDocument.Open(Ledger()).SetScript(new("", "Place", "Crystal", "Number", "RecordNumber")));
        doc = ReportDocument.Open(doc.SetScript(new("", "Draw", "Crystal", "Number", "Function () Rnd") { Kind = "Custom function" }));
        string message = $"The {kind.ToLowerInvariant()} cannot use {value}. " + (oneRecord ? "It has a value for one record, and the selection reads a group."
            : "RptStudio cannot calculate it there, and the print of a record would stop.");
        Assert.Equal(message, Assert.Throws<ArgumentException>(() => doc.CheckScript(Selection(doc, kind, text))).Message);
        Assert.Equal(message, Assert.Throws<ArgumentException>(() => doc.SetScript(Selection(doc, kind, text))).Message);
    }

    // The formula was fine when the selection was checked.
    [Theory]
    [InlineData("Group selection", "{@Later} > 1", "RecordNumber", "{@Later}, which uses RecordNumber", "It has a value for one record, and the selection reads a group.")]
    [InlineData("Group selection", "Sum({@Later}, {ledger.region}) > 1", "RecordNumber", "the summary Sum({@Later})", "RptStudio totals a formula there only when it has its value on each record before the report prints.")]
    [InlineData("Group selection", "Sum({@Later}, {ledger.region}) > 1", "WhileReadingRecords; RecordNumber", "the summary Sum({@Later})", "RptStudio totals a formula there only when it has its value on each record before the report prints.")]
    [InlineData("Record selection", "{@Later} > 1", "Rnd", "{@Later}, which uses Rnd", "RptStudio cannot calculate it there, and the print of a record would stop.")]
    [InlineData("Group selection", "Sum({@Later}, {ledger.region}) > 1", "Rnd", "{@Later}, which uses Rnd", "RptStudio cannot calculate it there, and the print of a record would stop.")]
    public async Task AFormulaCannotGiveASelectionWhatThePrintHasNoValueFor(string kind, string selection, string text, string value, string reason)
    {
        const string first = "{ledger.id} + 1 + 0 + 0 + 0 + 0 + 0";
        var doc = ReportDocument.Open(ReportDocument.Open(Ledger()).SetScript(new("", "Later", "Crystal", "Number", first)));
        doc = ReportDocument.Open(doc.SetScript(Selection(doc, kind, selection)));
        ScriptChange Edit(string body) => new("", "Later", "Crystal", "Number", body) { Ordinal = doc.Layout.Scripts.Single(s => s.Name == "Later").Ordinal };
        string message = $"The {kind.ToLowerInvariant()} uses this formula and cannot use {value}. {reason}";
        Assert.Equal(message, Assert.Throws<ArgumentException>(() => doc.CheckScript(Edit(text))).Message);
        Assert.Equal(message, Assert.Throws<ArgumentException>(() => doc.SetScript(Edit(text))).Message);
        Assert.NotEmpty(doc.SetScript(Edit("{ledger.id} + 2")));
        // A report that another program saved so stops its print. An edit that leaves that as it is saves.
        doc = ReportDocument.Open(NativeReportFixture.ReplaceText(doc.SaveDesign(new()), first, text.PadRight(first.Length)));
        var rows = JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["ledger.id"] = 5, ["ledger.region"] = "West", ["ledger.amount"] = 3 } } });
        await Assert.ThrowsAnyAsync<Exception>(() => PrintedReport.RenderAsync(doc.SaveDesign(new()), rows));
        Assert.NotEmpty(doc.SetScript(Edit(text + " + 1")));
    }

    // Every print stopped on these: "Global variable 'x' needs the report's evaluation order." A variable is global by default.
    [Theory]
    [InlineData("NumberVar x := 1; Sum({ledger.amount}, {ledger.region}) > x", null, "the global variable x")]
    [InlineData("WhileReadingRecords; Global NumberVar x := 1; x > 0", null, "the global variable x")]
    [InlineData("NumberVar Array a := [1, 2]; Sum({ledger.amount}, {ledger.region}) > a[1]", null, "the global variable a")]
    [InlineData("{@G} > 0", "NumberVar x := {ledger.amount}; x", "{@G}, which uses the global variable x")]
    [InlineData("{@G} > 0", "BeforeReadingRecords; NumberVar x := 1; x", "{@G}, which uses the global variable x")]
    [InlineData("{@G} > 0", "NumberVar Array a := [1, 2]; If GroupName({ledger.region}) = \"West\" Then a[1] Else a[2]", "{@G}, which uses the global variable a")]
    [InlineData("Local NumberVar x := 1; Sum({ledger.amount}, {ledger.region}) > x", null, null)]
    [InlineData("{@G} > 0", "WhileReadingRecords; NumberVar x := 1; x", null)]
    [InlineData("{@G} > 0", "NumberVar Array a := [1, 2]; a[1]", null)]
    public async Task AGroupSelectionHasNoGlobalVariables(string text, string? formula, string? value)
    {
        var doc = ReportDocument.Open(Ledger());
        if (formula != null) doc = ReportDocument.Open(doc.SetScript(new("", "G", "Crystal", "Number", formula)));
        var change = Selection(doc, "Group selection", text);
        if (value != null)
        {
            Assert.Equal($"The group selection cannot use {value}. RptStudio keeps no global variables there, and every print would stop. Declare it as Local.",
                Assert.Throws<ArgumentException>(() => doc.SetScript(change)).Message);
            return;
        }
        var rows = JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["ledger.id"] = 5, ["ledger.region"] = "West", ["ledger.amount"] = 3 } } });
        Assert.NotEmpty((await PrintedReport.RenderAsync(doc.SetScript(change), rows)).Pdf);
    }

    // Without the other directive the print does not calculate this one before it selects the groups.
    [Theory]
    [InlineData("BeforeReadingRecords; NumberVar r := 2; r", "Line", true)]
    [InlineData("BeforeReadingRecords; Global NumberVar Array a := [1, 2]; a[1]", "Rate", true)]
    [InlineData("BeforeReadingRecords; Global NumberVar Array a := [1, 2]; a[1]", "Line", false)]
    public async Task AGroupSelectionCannotTotalAVariableThatIsSetBeforeTheRecordsAreRead(string text, string total, bool refused)
    {
        var doc = ReportDocument.Open(ReportDocument.Open(Ledger()).SetScript(new("", "Rate", "Crystal", "Number", text)));
        doc = ReportDocument.Open(doc.SetScript(new("", "Line", "Crystal", "Number", "{ledger.amount} * {@Rate}")));
        var change = Selection(doc, "Group selection", $"Sum({{@{total}}}, {{ledger.region}}) > 1");
        if (refused)
        {
            Assert.Contains($"the summary Sum({{@{total}}})", Assert.Throws<ArgumentException>(() => doc.SetScript(change)).Message);
            return;
        }
        var rows = JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["ledger.id"] = 5, ["ledger.region"] = "West", ["ledger.amount"] = 3 } } });
        Assert.NotEmpty((await PrintedReport.RenderAsync(doc.SetScript(change), rows)).Pdf);
    }

    // Some reports store the selection as a formula field after the list of fields.
    [Fact]
    public void ASelectionThatIsStoredAsAFieldIsCheckedAsASelection()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "StringRangeCustomers.rpt")));
        var stored = doc.Layout.Scripts.Single(s => s.Name == "Record Selection");
        Assert.Equal("Formula field", stored.Kind);
        ScriptChange Edit(string text, string type = "Boolean") => new("", stored.Name, stored.Syntax, type, text) { Ordinal = stored.Ordinal, Kind = stored.Kind };
        Assert.Equal("The record selection cannot use Rnd. RptStudio cannot calculate it there, and the print of a record would stop.",
            Assert.Throws<ArgumentException>(() => doc.SetScript(Edit("Rnd(1) >= 0"))).Message);
        foreach (var change in new[] { Edit("5", "Number"), Edit("5"), Edit("True", "Number") })
            Assert.Equal("This formula selects the records of the report and needs the result type Boolean.", Assert.Throws<ArgumentException>(() => doc.SetScript(change)).Message);
        Assert.NotEmpty(doc.SetScript(Edit("True")));
    }

    // The print calculates these while it reads the records: 2 for West and 1 for North.
    [Theory]
    [InlineData("WhileReadingRecords; Global NumberVar n; n := n + 1; If {ledger.region} = \"West\" Then 2 Else 1")]
    [InlineData("WhileReadingRecords; If {ledger.id} > 1 Then 2 Else 1")]
    [InlineData("Global NumberVar Array a := [1, 2]; If {ledger.region} = \"West\" Then a[2] Else a[1]")]
    [InlineData("Global NumberVar Array a := [1, 2]; Global NumberVar i := {ledger.id}; a[i]")]
    [InlineData("Local NumberVar Timer := {ledger.id}; Timer")]
    public async Task AGroupSelectionTotalsAFormulaThatIsCalculatedAsTheRecordsAreRead(string text)
    {
        var doc = ReportDocument.Open(ReportDocument.Open(Ledger()).SetScript(new("", "Place", "Crystal", "Number", text)));
        doc = ReportDocument.Open(doc.SetScript(Selection(doc, "Group selection", "Sum({@Place}, {ledger.region}) > 1")));
        doc = ReportDocument.Open(doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Field", "Region", new(0, 0, 3000, 240)) { Binding = "ledger.region" }));
        var rows = JsonSerializer.SerializeToElement(new { rows = new[] { ("North", 1), ("West", 2) }.Select(r => new Dictionary<string, object> { ["ledger.id"] = r.Item2, ["ledger.region"] = r.Item1, ["ledger.amount"] = 3 }) });
        using var pdf = UglyToad.PdfPig.PdfDocument.Open((await PrintedReport.RenderAsync(doc.SaveDesign(new()), rows)).Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text).ToArray();
        Assert.Contains("West", words);
        Assert.DoesNotContain("North", words);
    }

    [Theory]
    [InlineData("Record selection", "RecordNumber <= 5 And Not OnLastRecord")]
    [InlineData("Record selection", "PreviousIsNull({ledger.id}) Or Previous({ledger.id}) <> {ledger.id}")]
    [InlineData("Record selection", "NumberVar Timer := 5; {ledger.id} < Timer")]
    [InlineData("Record selection", "Local NumberVar Timer := 5; {ledger.id} < Timer")]
    [InlineData("Record selection", "NumberVar a, Timer; Timer := 5; {ledger.id} < Timer")]
    [InlineData("Record selection", "Named({ledger.region}) > 1")]
    [InlineData("Record selection", "{ledger.region} <> \"Rnd DataDate\" // ReportTitle")]
    [InlineData("Group selection", "Sum({@Twice}, {ledger.region}) > 3")]
    [InlineData("Group selection", "Sum({ledger.amount}, {ledger.region}) > 3")]
    [InlineData("Group selection", "{@Total} > 3")]
    [InlineData("Record selection", "{ledger.amount} > 3 And {@Twice} < 40")]
    [InlineData("Record selection", "WhileReadingRecords; NumberVar n := n + 1; n < 5")]
    [InlineData("Record selection", "")]
    [InlineData("Record selection", "{ledger.region} = \"Sum({ledger.amount})\" // Sum({ledger.amount})")]
    [InlineData("Group selection", "GroupName({ledger.region}) <> \"West\" And Sum(({ledger.amount}), {ledger.region}) > 3")]
    public void ASelectionThatReadsAvailableValuesIsSaved(string kind, string text)
    {
        var doc = ReportDocument.Open(ReportDocument.Open(Ledger()).SetScript(new("", "Place", "Crystal", "Number", "RecordNumber")));
        // A parameter can have the name of a special field.
        doc = ReportDocument.Open(doc.SetScript(new("", "Named", "Crystal", "Number", "Function (StringVar filename) Length(filename)") { Kind = "Custom function" }));
        var saved = ReportDocument.Open(doc.SetScript(Selection(doc, kind, text)));
        Assert.Equal(text, saved.Layout.Scripts.Single(s => s.Kind == kind).Text);
    }

    [Theory]
    [InlineData("formula = {ledger.id} > 0 : Rem Sum(({ledger.amount}))", null)]
    [InlineData("' Sum(({ledger.amount})) _\n  Sum(({ledger.amount}))\nformula = {ledger.id} > 0", null)]
    [InlineData("Dim x As Number : Rem \"note\nformula = Sum(({ledger.amount})) > 0 And {ledger.region} = \"North\"", "{@Note}, which uses the summary Sum({ledger.amount})")]
    public void ABasicCommentIsNotRead(string text, string? value)
    {
        // A selection is Crystal; it reads the Basic formula field.
        var doc = ReportDocument.Open(ReportDocument.Open(Ledger()).SetScript(new("", "Note", "Basic", "Boolean", text)));
        var change = Selection(doc, "Record selection", "{@Note}");
        if (value == null)
        {
            Assert.Equal("{@Note}", ReportDocument.Open(doc.SetScript(change)).Layout.Scripts.Single(s => s.Kind == "Record selection").Text);
            return;
        }
        Assert.Contains($"cannot use {value}.", Assert.Throws<ArgumentException>(() => doc.SetScript(change)).Message);
    }

    [Fact]
    public void ASummaryOfAListParameterIsReadWithTheRecords()
    {
        // A multiple-value parameter is known before the records are read.
        var bytes = ReportDocument.Open(Ledger()).SetParameter(new("", "Create",
            Definition: new ParameterDefinition { Name = "Nums", Type = "Number", AllowMultipleValues = true, Optional = true }));
        var doc = ReportDocument.Open(bytes);
        var saved = ReportDocument.Open(doc.SetScript(Selection(doc, "Record selection", "Sum(({?Nums})) > 10")));
        Assert.Equal("Sum(({?Nums})) > 10", saved.Layout.Scripts.Single(s => s.Kind == "Record selection").Text);
        // A continued Basic comment that names a summary, beside a summary of the parameter.
        doc = ReportDocument.Open(doc.SetScript(new("", "Noted", "Basic", "Boolean", "' a note _\n  Sum(({ledger.amount}))\nformula = Sum({?Nums}) > 0")));
        saved = ReportDocument.Open(doc.SetScript(Selection(doc, "Record selection", "{@Noted}")));
        Assert.Equal("{@Noted}", saved.Layout.Scripts.Single(s => s.Kind == "Record selection").Text);
    }

    [Fact]
    public void AFormulaWithAnErrorStillNamesWhatItReads()
    {
        // @Late calls a custom function that a later edit gave a second parameter.
        var doc = ReportDocument.Open(Ledger());
        doc = ReportDocument.Open(doc.SetScript(new("", "Step", "Crystal", "Number", "Function (NumberVar n) n + 1") { Kind = "Custom function" }));
        doc = ReportDocument.Open(doc.SetScript(new("", "Late", "Crystal", "Number", "WhilePrintingRecords; PageNumber + Step(1)")));
        var step = doc.Layout.Scripts.Single(s => s.Name == "Step");
        doc = ReportDocument.Open(doc.SetScript(new("", "Step", "Crystal", "Number", "Function (NumberVar n, NumberVar m) n + m") { Ordinal = step.Ordinal, Kind = step.Kind }));
        var error = Assert.Throws<ArgumentException>(() => doc.SetScript(Selection(doc, "Record selection", "{@Late} > 1")));
        Assert.Equal("The record selection cannot use {@Late}, which uses WhilePrintingRecords. Records are selected while they are read, before that value is known.", error.Message);
    }

    [Fact]
    public void AValueTheStoredSelectionAlreadyReadsDoesNotBlockAnEdit()
    {
        // A selection saved before this check, or by another designer, may read a summary. An
        // edit of another part of it, such as a link that rewrites it, still saves. A value it did
        // not read before is refused.
        var doc = ReportDocument.Open(Ledger());
        var stored = new NativeEdit(doc.Layout.Revision!, new DesignChanges(), SetScript: Selection(doc, "Record selection", "{@Total} > 1"));
        var legacy = ReportDocument.Open(StoreWithoutCheck(doc, "{@Total} > 1"));
        var edited = ReportDocument.Open(legacy.SetScript(Selection(legacy, "Record selection", "{@Total} > 1 And {ledger.id} > 0")));
        Assert.Equal("{@Total} > 1 And {ledger.id} > 0", edited.Layout.Scripts.Single(s => s.Kind == "Record selection").Text);
        Assert.Throws<ArgumentException>(() => stored.Apply(doc));
        foreach (string text in new[] { "PageNumber > 1", "{@Total} > 1 And PageNumber > 1" })
            Assert.Contains("cannot use PageNumber.", Assert.Throws<ArgumentException>(() => legacy.SetScript(Selection(legacy, "Record selection", text))).Message);
    }

    [Fact]
    public void AValueTheStoredSelectionReadThroughAnotherFormulaIsStillRefused()
    {
        // @Listed holds a Basic array named like the custom function Items, which RptStudio takes
        // for a call. A real call of Items is new, though the stored selection seems to read it.
        var doc = ReportDocument.Open(ReportDocument.Open(Ledger()).SetScript(new("", "Listed", "Basic", "Boolean", "Dim items(3) As Number\nitems(1) = {ledger.id}\nformula = items(1) > 0")));
        doc = ReportDocument.Open(doc.SetScript(Selection(doc, "Record selection", "{@Listed}")));
        doc = ReportDocument.Open(doc.SetScript(new("", "Items", "Crystal", "Boolean", "Function (NumberVar n) PageNumber > n") { Kind = "Custom function" }));
        var kept = ReportDocument.Open(doc.SetScript(Selection(doc, "Record selection", "{ledger.id} > 0 And {@Listed}")));
        Assert.Equal("{ledger.id} > 0 And {@Listed}", kept.Layout.Scripts.Single(s => s.Kind == "Record selection").Text);
        var error = Assert.Throws<ArgumentException>(() => doc.SetScript(Selection(doc, "Record selection", "{@Listed} And Items(1)")));
        Assert.Contains("cannot use the custom function Items, which uses PageNumber.", error.Message);
    }

    [Fact]
    public void FormulasSharedOverACycleOfCustomFunctionsAreReadOnce()
    {
        // Alpha and Beta hold Basic arrays named like each other, which RptStudio takes for calls, so
        // the two functions call each other. Thirty formula fields that each read the next one twice
        // reach that cycle in 2^29 ways; the check reads each formula and function once.
        var doc = ReportDocument.Open(Ledger());
        doc = ReportDocument.Open(doc.SetScript(new("", "Alpha", "Basic", "Auto",
            "Function Alpha(n As Number) As Number\r\nDim beta(3) As Number\r\nbeta(1) = n\r\nAlpha = beta(1)\r\nEnd Function") { Kind = "Custom function" }));
        doc = ReportDocument.Open(doc.SetScript(new("", "Beta", "Basic", "Auto",
            "Function Beta(n As Number) As Number\r\nDim alpha(3) As Number\r\nalpha(1) = n\r\nBeta = alpha(1)\r\nEnd Function") { Kind = "Custom function" }));
        doc = ReportDocument.Open(doc.SetScript(new("", "F30", "Crystal", "Number", "Alpha({ledger.id})")));
        for (int i = 29; i >= 1; i--)
            doc = ReportDocument.Open(doc.SetScript(new("", $"F{i}", "Crystal", "Number", $"{{@F{i + 1}}} + {{@F{i + 1}}}")));
        var saved = ReportDocument.Open(doc.SetScript(Selection(doc, "Record selection", "{@F1} > 0")));
        Assert.Equal("{@F1} > 0", saved.Layout.Scripts.Single(s => s.Kind == "Record selection").Text);
        var error = Assert.Throws<ArgumentException>(() => saved.SetScript(Selection(saved, "Record selection", "{@F1} > 0 And LaterThan(1)")));
        Assert.Contains("cannot use the custom function IsLaterPage, which uses PageNumber.", error.Message);
    }

    // The selection as a report from Crystal stores it: through a formula field that reads the
    // summary only after the selection names it.
    private static byte[] StoreWithoutCheck(ReportDocument doc, string text)
    {
        var total = doc.Layout.Scripts.Single(s => s.Name == "Total");
        var plain = doc.SetScript(new("", "Total", "Crystal", "Number", "{ledger.amount}") { Ordinal = total.Ordinal, Kind = total.Kind });
        var named = ReportDocument.Open(plain);
        var selected = ReportDocument.Open(named.SetScript(Selection(named, "Record selection", text)));
        var again = selected.Layout.Scripts.Single(s => s.Name == "Total");
        return selected.SetScript(new("", "Total", "Crystal", "Number", "Sum({ledger.amount})") { Ordinal = again.Ordinal, Kind = again.Kind });
    }

    // An argument of the wrong type, as Mid({ledger.region}, "two", 2), is not refused yet.
    [Theory]
    [InlineData("Crystal", "Left({ledger.region})", "Line 1, column 1: `Left` expects 2 arguments, got 1")]
    [InlineData("Basic", "formula = Left({ledger.region})", "Line 1, column 11: `Left` expects 2 arguments, got 1")]
    public void AnArgumentErrorIsRefusedAndTheFormulaAndItsLanguageStay(string syntax, string text, string message)
    {
        var bytes = ReportDocument.Open(Ledger()).SetScript(new("", "Short", "Basic", "String", "formula = Left({ledger.region}, 2)"));
        var doc = ReportDocument.Open(bytes);
        var slot = doc.Layout.Scripts.Single(s => s.Name == "Short");
        var error = Assert.Throws<ArgumentException>(() => doc.SetScript(new("", "Short", syntax, "String", text) { Ordinal = slot.Ordinal, Kind = slot.Kind }));
        Assert.Equal(message, error.Message);
        var kept = ReportDocument.Open(bytes).Layout.Scripts.Single(s => s.Name == "Short");
        Assert.Equal(("formula = Left({ledger.region}, 2)", "Basic"), (kept.Text, kept.Syntax));
    }

    [Fact]
    public async Task FormattingCallsTheOtherLanguageAndReadsTheRowValue()
    {
        // A Basic rule reads a Crystal formula field, a Crystal rule reads a Basic one, and a
        // Crystal rule reads the row's amount. 1 and 2 print black, -3 red.
        var report = ReportDocument.Open(Ledger()).SetScript(new("", "Net", "Crystal", "Number", "If IsNull({ledger.amount}) Then 0 Else {ledger.amount}"));
        var rules = new (string Name, string Binding, string Kind, string Syntax, string Formula)[]
        {
            ("Basic", "@Net", "Formula", "Basic", "If {@Net} < 0 Then formula = crRed Else formula = crBlack"),
            ("Crystal", "@Twice", "Formula", "Crystal", "If {@Twice} < 0 Then crRed Else crBlack"),
            ("Row", "ledger.id", "", "Crystal", "If {ledger.amount} < 0 Then crRed Else crBlack")
        };
        int x = 0;
        foreach (var rule in rules)
        {
            var doc = ReportDocument.Open(report);
            int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
            report = doc.InsertControl(new("", details, "Field", rule.Name, new(x, 0, 1100, 240))
                { Binding = rule.Binding, BindingKind = rule.Kind.Length == 0 ? null : rule.Kind });
            x += 1200;
            doc = ReportDocument.Open(report);
            var placed = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == rule.Name);
            report = doc.SetObjectFormat(new(new("", placed.FormatIndex!.Value), [new("FontColor", Formula: rule.Formula, Syntax: rule.Syntax)]));
        }
        // Save and open again before printing.
        report = ReportDocument.Open(report).SaveDesign(new DesignChanges());
        var rows = new[] { (1, 1m), (2, 2m), (3, -3m) }.Select(r => new Dictionary<string, object?>
            { ["ledger.id"] = r.Item1, ["ledger.region"] = "North", ["ledger.amount"] = r.Item2 }).ToArray();
        var printed = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new { rows }));
        Assert.Empty(printed.Warnings);
        // Each printed word, with "!" after a red one.
        using var pdf = PdfDocument.Open(printed.Pdf);
        var lines = new List<string>();
        foreach (var line in pdf.GetPage(1).Letters.Where(l => !string.IsNullOrWhiteSpace(l.Value))
                     .GroupBy(l => Math.Round(l.StartBaseLine.Y)).OrderByDescending(g => g.Key))
        {
            var words = new List<string>();
            string word = "";
            bool isRed = false;
            double end = double.NaN;
            foreach (var letter in line.OrderBy(l => l.StartBaseLine.X))
            {
                if (letter.StartBaseLine.X - end > 2)
                {
                    words.Add(word + (isRed ? "!" : ""));
                    (word, isRed) = ("", false);
                }
                word += letter.Value;
                isRed |= letter.Color.ToRGBValues().r > 0.5;
                end = letter.EndBaseLine.X;
            }
            words.Add(word + (isRed ? "!" : ""));
            lines.Add(string.Join(" ", words));
        }
        // @Net, @Twice and the id of each row.
        Assert.Equal(["North", "1.00 2.00 1.00", "2.00 4.00 2.00", "-3.00! -6.00! 3.00!"], lines);
    }
}
