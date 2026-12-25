using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

// The editor refuses a selection that reads a running total or another value of the print. A later edit of a formula
// that the selection uses has the same effect, and the print must not show the wrong records without a word.
public sealed class LateSelectionTests
{
    private static ReportDocument Open(byte[] report) => ReportDocument.Open(report);

    private static byte[] Script(byte[] report, string name, string text, string kind = "Formula field")
    {
        var old = Open(report).Layout.Scripts.SingleOrDefault(s => s.Name == name && s.Kind == kind);
        return Open(report).SetScript(new("", name, "Crystal", kind == "Custom function" ? "Auto" : kind == "Formula field" ? "Number" : "Boolean", text) { Kind = kind, Ordinal = old?.Ordinal });
    }

    private static byte[] Report(string selection, string formula = "{@Amount} > 25")
    {
        byte[] report = ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("amount", TableColumnType.Number)]);
        report = Open(report).InsertGroup(new("", "sales.city", "Ascending"));
        report = Open(report).InsertRunningTotal(new("", "Run", "sales.amount", "Sum"));
        report = Script(Script(report, "Inner", "{sales.amount}"), "Amount", "{@Inner}");
        report = Script(report, "Late", "Function (NumberVar x) x", "Custom function");
        report = Script(report, Open(report).Layout.Scripts.Single(s => s.Kind == selection).Name, formula, selection);
        return Open(report).InsertControl(new("", Open(report).Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Field", "Value", new(0, 0, 1500, 240)) { Binding = "sales.amount" });
    }

    private static async Task<(string Text, IReadOnlyList<string> Warnings)> Print(byte[] report)
    {
        var rows = new[] { ("A", 30), ("A", 10), ("B", 20) }.Select(r => new Dictionary<string, object> { ["sales.city"] = r.Item1, ["sales.amount"] = r.Item2 });
        var printed = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(rows));
        return (Regex.Replace(PrintedReport.ReadPage(printed.Pdf, 1).Text, @"\s+", " ").Trim(), printed.Warnings);
    }

    [Theory]
    [InlineData("Amount", "{#Run}", "{@Amount}, which uses the running total {#Run}")]
    [InlineData("Amount", "Sum({sales.amount})", "{@Amount}, which uses the summary Sum({sales.amount})")]
    [InlineData("Amount", "Shared NumberVar s; s := s + {sales.amount}; s", "{@Amount}, which uses the shared variable s")]
    [InlineData("Amount", "WhilePrintingRecords; {sales.amount}", "{@Amount}, which uses WhilePrintingRecords")]
    [InlineData("Amount", "PageNumber * 20", "{@Amount}, which uses PageNumber")]
    [InlineData("Amount", "If GroupName({sales.city}) = \"A\" Then 30 Else 0", "{@Amount}, which uses GroupName({sales.city})")]
    [InlineData("Amount", "NumberVar g; g := g + {sales.amount}; g", "{@Amount}, which uses the global variable g")]
    // Crystal has the text of the last record in A here, where the converter puts an empty text.
    [InlineData("Amount", "StringVar t; If {sales.city} = \"A\" Then t := \"yes\"; Length(t) * 10", "{@Amount}, which uses the global variable t")]
    [InlineData("Amount", "If NextIsNull({sales.amount}) Then 30 Else 0", "{@Amount}, which uses the value of {sales.amount} in another record")]
    [InlineData("Amount", "CurrentFieldValue", "{@Amount}, which uses CurrentFieldValue")]
    [InlineData("Inner", "{#Run}", "{@Inner}, which uses the running total {#Run}")]
    public async Task ThePrintNamesTheFormulaThatGivesTheRecordSelectionALateValue(string name, string text, string reads)
    {
        byte[] report = Report("Record selection");
        var before = await Print(report);
        Assert.Equal("A 30.00", before.Text);
        Assert.Empty(before.Warnings);
        var after = await Print(Script(report, name, text));
        Assert.Contains($"The record selection reads {reads}. RptStudio selects the records before it knows that value, so this print can have the wrong records.", after.Warnings);
    }

    // The formula engine takes the selection for its text comparison and has no value for the formula. The report engine applies it then.
    [Fact]
    public async Task ALateValueBesideATextComparisonStillPrints()
    {
        var print = await Print(Script(Report("Record selection", "{sales.city} > \"0\" And {@Amount} <> 5"), "Amount", "CurrentFieldValue"));
        Assert.Contains("The record selection reads {@Amount}, which uses CurrentFieldValue.", Assert.Single(print.Warnings), StringComparison.Ordinal);
    }

    // The converter cannot follow a variable that keeps its value from record to record, so the print has every record.
    [Theory]
    [InlineData("NumberVar g := {sales.amount}; g > 25", "30.00", false)]
    [InlineData("StringVar g := \"A\" + \"*\"; {sales.city} Like g", "30.00 10.00", false)]
    [InlineData("Global BooleanVar g := {@Large}; g", "30.00", false)]
    [InlineData("WhileReadingRecords; Global NumberVar g; g := g + 1; g <= 2", "30.00 10.00 20.00", true)]
    [InlineData("WhileReadingRecords; NumberVar g := {sales.amount}; g > 25", "30.00", false)]
    public async Task ASelectionWithAGlobalVariableIsNamedOnlyWhenItIsLost(string selection, string expected, bool lost)
    {
        byte[] report = ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("amount", TableColumnType.Number)]);
        report = Open(report).SetScript(new("", "Large", "Crystal", "Boolean", "{sales.amount} > 25") { Kind = "Formula field" });
        report = Script(report, Open(report).Layout.Scripts.Single(s => s.Kind == "Record selection").Name, selection, "Record selection");
        report = Open(report).InsertControl(new("", Open(report).Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Field", "Value", new(0, 0, 1500, 240)) { Binding = "sales.amount" });
        var print = await Print(report);
        Assert.Equal(expected, print.Text);
        Assert.Equal(lost, print.Warnings.Any(w => w.StartsWith("The record selection reads the global variable g.", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("Record selection")]
    [InlineData("Group selection")]
    public void ACustomFunctionIsNamedToo(string kind)
    {
        byte[] report = Script(Report(kind), "Inner", "Late({sales.amount})");
        string? Late(byte[] file) => FormulaEvaluationTime.LateValue(Open(file).Layout, "{@Amount} > 25", kind == "Group selection");
        Assert.Null(Late(report));
        Assert.Equal("the custom function Late, which uses PageNumber", Late(Script(report, "Late", "Function (NumberVar x) x * PageNumber", "Custom function")));
    }

    // Values that the record selection has, or that RptStudio has calculated by then.
    [Theory]
    [InlineData("Record selection", "{sales.amount} + 1")]
    [InlineData("Record selection", "Local NumberVar x := {sales.amount}; x")]
    // A global variable that the formula sets before it reads it, and an array that is filled while the records are read.
    [InlineData("Record selection", "NumberVar x := {sales.amount}; x")]
    [InlineData("Record selection", "NumberVar x; If {sales.amount} > 25 Then x := 30 Else x := 1; x")]
    [InlineData("Record selection", "StringVar t; If {sales.amount} > 25 Then t := \"yes\" Else t := \"\"; Length(t) * 10")]
    [InlineData("Record selection", "NumberVar Array a := [{sales.amount}, 1]; a[1]")]
    [InlineData("Record selection", "WhileReadingRecords; Global NumberVar g; g := g + {sales.amount}; g")]
    [InlineData("Record selection", "// {#Run} and Sum({sales.amount})\n{sales.amount}")]
    [InlineData("Group selection", "Local NumberVar x := {sales.amount}; x")]
    [InlineData("Group selection", "If GroupName({sales.city}) = \"A\" Then 30 Else 0")]
    public async Task ThePrintSaysNothingAboutAValueThatTheSelectionHas(string kind, string text)
    {
        var print = await Print(Script(Report(kind), "Amount", text));
        Assert.Empty(print.Warnings);
        if (text.Contains(" x := {") || text.Contains("Array") || text.Contains("Else ")) Assert.Equal(kind == "Record selection" ? "A 30.00" : "A 30.00 10.00", print.Text);
    }

    // The print compares a selection that is only a Boolean value with True, so it applies each of these.
    [Theory]
    [InlineData("Global BooleanVar g := {sales.active}; g")]
    [InlineData("Global BooleanVar g := {sales.active}; Not g")]
    [InlineData("Global BooleanVar g := {@active}; g")]
    [InlineData("Global BooleanVar g := {supplier.active}; g")]
    public void ABooleanValueIsASelection(string selection)
    {
        byte[] file = Report("Record selection", "{sales.amount} > 25");
        var report = Majorsilence.Crystal.Parser.RptParser.Parse(new MemoryStream(file)).Report!;
        foreach (string table in selection.Contains('@') ? [] : selection.Contains("supplier") ? new[] { "sales", "supplier" } : ["sales"])
            report.Fields.Add(new Majorsilence.Crystal.Model.Fields.DatabaseField { Name = table + ".active", TableName = table, ColumnName = "active", DataType = "Boolean" });
        var layout = Open(file).Layout;
        layout = layout with { Selections = layout.Selections with { Record = selection } };
        Assert.Empty(PrintLateSelections.Warnings(report, layout, savedSelection: false));
    }

    // The print joins the two selections, and a variable in one of them then loses both.
    [Fact]
    public void ASavedDataSelectionBesideOneWithAVariableIsNamed()
    {
        byte[] file = Report("Record selection", "NumberVar g := {sales.amount}; g > 25");
        var report = Majorsilence.Crystal.Parser.RptParser.Parse(new MemoryStream(file)).Report!;
        var layout = Open(file).Layout;
        layout = layout with { Scripts = [new(-1, "Saved", "Saved data selection", "Crystal", "Boolean", "{sales.city} = \"A\""), .. layout.Scripts] };
        Assert.Empty(PrintLateSelections.Warnings(report, layout, savedSelection: false));
        Assert.Contains("The record selection reads the global variable g.", Assert.Single(PrintLateSelections.Warnings(report, layout, savedSelection: true)));
    }

    // The same in Basic syntax.
    [Theory]
    [InlineData("Global t As String\nIf {sales.city} = \"A\" Then t = \"yes\"\nformula = Length(t) * 10", true)]
    [InlineData("Global t As _\n  String\nIf {sales.city} = \"A\" Then t = \"yes\"\nformula = Length(t) * 10", true)]
    [InlineData("Global t As String\nt = \"yes\"\nformula = Length(t) * 10", false)]
    [InlineData("Global n As Number\nn = {sales.amount}\nformula = n", false)]
    public async Task ABasicFormulaIsReadToo(string text, bool late)
    {
        byte[] report = Report("Record selection");
        report = Open(report).SetScript(new("", "Amount", "Basic", "Number", text) { Kind = "Formula field", Ordinal = Open(report).Layout.Scripts.Single(s => s.Name == "Amount").Ordinal });
        var print = await Print(report);
        Assert.Equal(late, print.Warnings.Any(w => w.StartsWith("The record selection reads {@Amount}, which uses the global variable t.", StringComparison.Ordinal)));
        if (!late) Assert.Empty(print.Warnings);
    }

    [Fact]
    public async Task AWarningNamesTheSubreport()
    {
        byte[] child = Script(Report("Record selection"), "Amount", "{#Run}");
        byte[] report = ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("amount", TableColumnType.Number)]);
        report = Open(report).InsertControl(new("", Open(report).Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer"), "Subreport", "Totals", new(0, 0, 5000, 1000)) { ReportName = "Totals.rpt", Report = child });
        var rows = new[] { new Dictionary<string, object> { ["sales.city"] = "A", ["sales.amount"] = 30 } };
        var printed = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new { rows, subreports = new Dictionary<string, object> { ["Totals"] = rows } }));
        Assert.Single(printed.Warnings, w => w.StartsWith("Subreport Totals (", StringComparison.Ordinal) && w.Contains("The record selection reads {@Amount}, which uses the running total {#Run}.", StringComparison.Ordinal));
    }

    // The read pass turns the formulas that its own formulas read into columns, which a subreport with a parameter fills
    // when it opens. A record formula and the record selection are calculated before that.
    [Theory]
    [InlineData("{@Town} <> \"oslo\"", "Bergen Rome")]
    [InlineData("{@Town} > \"C\"", "Oslo Rome")]
    [InlineData("{@Town} In [\"Oslo\", \"Paris\"]", "Oslo")]
    [InlineData("{@Town} = \"Oslo\"", "Oslo")]
    [InlineData("{@Money} > 20", "Bergen Rome")]
    [InlineData("{@Day} > Date(2026, 1, 20)", "Bergen Rome")]
    [InlineData("{@Ratio} > 0.04", "Oslo")]
    public async Task ASelectionCanShareItsFormulaWithTheReadPass(string selection, string expected)
    {
        foreach (string reads in new[] { "0", "Length({@Town})", "ToNumber({@Money})", "Day({@Day})", "{@Ratio}" })
        {
            var doc = Open(ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("amount", TableColumnType.Number)]));
            foreach (var (name, type, text) in new[] { ("Town", "String", "{sales.city}"), ("Money", "Currency", "CCur({sales.amount})"), ("Day", "Date", "Date(2026, 1, 1) + {sales.amount}"),
                ("Ratio", "Number", "1 / {sales.amount}"), ("Read", "Number", "WhileReadingRecords; " + reads) })
                doc = Open(doc.SetScript(new("", name, "Crystal", type, text)));
            doc = CrewReport.Parameter(CrewReport.Select(doc, selection), new() { Name = "Limit", Type = "Number" });
            doc = CrewReport.Place(CrewReport.Place(doc, "Details", "City", "sales.city", null, 0), "Details", "Read", "@Read", "Formula", 4000);
            var rows = new[] { ("Oslo", 10), ("Bergen", 200), ("Rome", 30) }.Select(r => new Dictionary<string, object> { ["sales.city"] = r.Item1, ["sales.amount"] = r.Item2 }).ToArray();
            Assert.Equal(expected, await Cities(doc, new { rows, parameters = new { Limit = 1 } }));

            var main = Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Number)]));
            main = Open(main.InsertControl(new("", CrewReport.Section(main, "Details"), "Subreport", "Lines", new(0, 0, 9000, 600)) { ReportName = "Lines.rpt", Report = doc.SaveDesign(new()) }));
            Assert.Equal(expected, await Cities(main, new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = rows }, subreportParameters = new { Lines = new { Limit = 1 } } }));
        }

        static async Task<string> Cities(ReportDocument doc, object data)
        {
            var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(data));
            Assert.Empty(print.Warnings);
            return string.Join(" ", Regex.Matches(PrintedReport.ReadPage(print.Pdf, 1).Text, "Oslo|Bergen|Rome").Select(m => m.Value));
        }
    }
}
