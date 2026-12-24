using System.Text.Json;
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
    [Theory]
    [InlineData("True", "10 200 30")]
    [InlineData("Not False", "10 200 30")]
    [InlineData("{?On}", "10 200 30")]
    [InlineData("Not {?Off}", "10 200 30")]
    [InlineData("{@Large}", "200 30")]
    [InlineData("{sales.amount} In 10 To 40", "10 30")]
    [InlineData("InStr({sales.city}, \"slo\") > 0", "10 30")]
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
        Assert.Equal(amounts.Replace("10", "").Trim(), (await Print(Select(doc, "{sales.amount} > 20"), data, saved: true)).Text);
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

    // The message has the text of the selection, so that the report's author can find it.
    [Theory]
    [InlineData("InRepeatedGroupHeader")]
    [InlineData("Not InRepeatedGroupHeader")]
    [InlineData("Rnd(1) >= 0")]
    public async Task ASelectionThatNothingCanApplyStopsThePrint(string selection)
    {
        var error = await Assert.ThrowsAnyAsync<ArgumentException>(() => Print(Select(Plain.Value, selection), new { rows = Sales, parameters = Answers }));
        Assert.StartsWith("Record selection on row 1: unsupported: ", error.Message);
    }

    // The formula engine cannot give a subreport's parameter its value for each placement yet.
    [Theory]
    [InlineData("Not IsBig({?Limit})", "IsBig")]
    [InlineData("InRepeatedGroupHeader Or {?Off}", "InRepeatedGroupHeader")]
    [InlineData("Local NumberVar i; For i := 1 To 2 Do i; {?Off}", "For i := 1")]
    public async Task ASubreportSelectionThatNothingCanApplyStopsThePrint(string selection, string names)
    {
        var error = await Assert.ThrowsAnyAsync<ArgumentException>(() => Print(Inside(Select(Plain.Value, selection)), new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } },
            subreports = new { Lines = Sales }, subreportParameters = new { Lines = Answers } }));
        Assert.StartsWith("RptStudio cannot apply this record selection in subreport Lines", error.Message);
        Assert.EndsWith(": " + selection, error.Message);
        Assert.Contains(names, error.Message);
    }

    // A report without records has nothing to select, so it prints.
    [Fact]
    public async Task AReportWithoutRecordsPrints() =>
        Assert.Equal("", (await Print(Select(Plain.Value, "InRepeatedGroupHeader"), new { rows = Array.Empty<object>(), parameters = Answers })).Text);
}
