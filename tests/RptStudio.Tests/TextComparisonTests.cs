using System.Globalization;
using System.Text.Json;
using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// One rule for text in a comparison, a list, a range, a Case and a parameter: trailing spaces do not count, case counts
// only where the report's option Database Server is Case-Insensitive is off, and the machine's culture never does. Like,
// StartsWith and a substring In follow the option too. InStr and StrCmp heed case by default, as SAP documents.
// The same condition selects the same records in each place that can hold it.
[Collection("Text comparison")]
public sealed class TextComparisonTests
{
    // The records that a condition selects, as the sum of their units (Ada 1, Bea 2, Cia 4, Dag 8, Eva 16, iris 32),
    // first in a report that ignores case and then in one that heeds it.
    public static TheoryData<string, int, int> Conditions => new()
    {
        { "{N} = \"ADA\"", 1, 0 },
        { "\"ADA\" = {N}", 1, 0 },
        { "{N} = \"iris\"", 32, 32 },
        { "{N} <> \"ADA\"", 62, 63 },
        { "{N} < \"cia\"", 3, 3 },
        { "{N} <= \"CIA\"", 7, 7 },
        { "{N} > \"CIA\"", 56, 56 },
        { "{N} In [\"ADA\", \"IRIS\"]", 33, 0 },
        { "{N} In [\"Ada\", \"iris\"]", 33, 33 },
        { "{N} In \"bea\" To \"CIA\"", 6, 6 },
        { "{N} In \"DAG\" To \"IRIS\"", 56, 48 },
        { "{N} In \"bea\" _To_ \"IRIS\"", 28, 62 },
        { "{N} In UpFrom \"DAG\"", 56, 48 },
        { "{N} In [\"ADA\", \"bea\" To \"cia\", \"IRIS\"]", 39, 2 },
        { "(Select {N} Case \"ADA\", \"IRIS\": True Default: False)", 33, 0 },
        { "(Select {N} Case \"bea\" To \"cia\": True Default: False)", 6, 2 },
        { "(Select {N} Case Is >= \"DAG\": True Default: False)", 56, 48 },
        { "{N} Like \"a*\"", 1, 0 },
        { "\"DA\" In {N}", 9, 0 },
        { "{N} StartsWith \"IR\"", 32, 0 },
        { "{N} = {?One}", 32, 0 },
        { "{N} <> {?One}", 31, 63 },
        { "{N} = {?List}", 33, 0 },
        { "Not ({N} In {?List})", 30, 63 },
        { "{N} In {?Range}", 6, 6 },
        { "{N} = {?Mix}", 39, 6 },
        { "UpperCase({N}) = \"Ada\"", 1, 0 },
        { "StrCmp({N}, \"ADA\") = 0", 0, 0 },
        { "InStr({N}, \"DA\") > 0", 0, 0 },
    };

    [Theory]
    [MemberData(nameof(Conditions))]
    public async Task EveryPlaceSelectsTheRecordsOfTheRule(string condition, int ignoringCase, int heedingCase)
    {
        foreach (bool ignores in new[] { true, false })
        {
            var selected = await Task.WhenAll(Places.Select(async place => (place, await SelectedAsync(place, condition, ignores))));
            Assert.Equal(Places.Select(place => (place, ignores ? ignoringCase : heedingCase)), selected);
        }
    }

    // In Turkish an upper-case i is not I, and in Norwegian aa sorts last.
    [Theory]
    [InlineData("nb-NO")]
    [InlineData("tr-TR")]
    public async Task TheCultureOfTheMachineDoesNotDecide(string culture)
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            foreach (var (condition, expected) in new[] { ("{N} In [\"ADA\", \"IRIS\"]", 33), ("{N} In \"DAG\" To \"IRIS\"", 56), ("{N} = {?One}", 32), ("{N} > \"EVA\"", 32), ("{N} = \"IRIS\"", 32), ("{N} Like \"IRIS*\"", 32) })
                foreach (string place in Places) Assert.Equal((place, expected), (place, await SelectedAsync(place, condition, ignores: true)));
            var rows = Rows(["Aardal", "Zebra"]);
            Assert.Equal("K0", (await PrintAsync(Select(New, "{Crew.Name} < \"BERGEN\""), rows: rows)).Text);
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    private static readonly string[] Places =
        ["record selection", "group selection", "formula in a selection", "formula", "suppression", "running total", "cross-tab print", "cross-tab preview", "record preview"];

    private static readonly Lazy<ReportDocument> Grouped = new(() => Open(New.InsertGroup(new("", "Crew.Name", "Ascending"))));
    private static readonly Lazy<ReportDocument> CrossTab = new(() =>
        Open(New.InsertCrossTab(new("", Section(New, "Report header"), "Grid", 0, 0, ["Crew.Key"], ["Crew.Name"], "Crew.Units"))));

    private static async Task<int> SelectedAsync(string place, string condition, bool ignores)
    {
        condition = condition.Replace("{N}", "{Crew.Name}", StringComparison.Ordinal);
        var answer = $"If {condition} Then \"YES\" + {{Crew.Key}} Else \"NO\"";
        var doc = place switch
        {
            "record selection" => Select(New, condition),
            "group selection" => Select(Grouped.Value, condition, "Group selection"),
            "formula in a selection" => Select(Open(New.SetScript(new("", "Keep", "Crystal", "Boolean", condition))), "{@Keep}"),
            "suppression" => Open(New.SetObjectFormat(new(new("", Section: Section(New, "Details")),
                [new("SectionSuppress", "false", Formula: $"Not ({condition})", Syntax: "Crystal")]))),
            "running total" => Place(Open(New.InsertRunningTotal(new("", "Total", "Crew.Units", "Sum", Evaluate: new() { Formula = condition, Syntax = "Crystal" }))),
                "Report footer", "TotalField", "#Total", "Running total", 0),
            "cross-tab print" or "cross-tab preview" => Select(CrossTab.Value, condition),
            _ => Formula(New, "String", answer)
        };
        byte[] file = ignores ? doc.SaveDesign(new()) : HeedingCase(doc.SaveDesign(new()));
        var data = Data();
        if (place == "cross-tab preview")
        {
            var design = Open(file);
            string total = design.PreviewCrossTab(design.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null).Id, data.GetRawText()).Rows[^1][^1];
            return total.Length == 0 ? 0 : int.Parse(total.Split('.', ',')[0], CultureInfo.InvariantCulture);
        }
        if (place == "record preview")
        {
            var design = Open(file);
            return data.GetProperty("rows").EnumerateArray().Select((row, i) =>
            {
                var preview = design.PreviewRow("", JsonSerializer.Serialize(new { row, parameters = data.GetProperty("parameters") }));
                Assert.Empty(preview.Diagnostics);
                return preview.Sections.SelectMany(s => s.Objects).Any(o => o.Text == "YESK" + i) ? 1 << i : 0;
            }).Sum();
        }
        var (text, warnings) = await PrintAsync(file, data);
        Assert.Empty(warnings);
        // Each detail line prints its key at the right. The total stands alone on the last line.
        if (place == "running total") return text.Split('\n')[^1] is var last && last.StartsWith('K') ? 0 : int.Parse(last.Split('.', ',')[0], CultureInfo.InvariantCulture);
        return Marked(text, place == "formula" ? "YESK" : "K");
    }

    // The report engine evaluates these: a summary, a print position and a link are known only while it prints.
    [Theory]
    [InlineData("If Count({Crew.Key}) > 0 And {Crew.Name} In [\"ADA\", \"IRIS\"] Then \"YES\" + {Crew.Key} Else \"NO\"", 33)]
    [InlineData("If {Crew.Name} = Maximum({Crew.Name}) Then \"YES\" + {Crew.Key} Else \"NO\"", 32)]
    [InlineData("If Count({Crew.Key}) > 0 And {Crew.Name} In \"Ada, iris\" Then \"YES\" + {Crew.Key} Else \"NO\"", 1)]
    [InlineData("If RecordNumber > 0 And {Crew.Name} In [\"ADA\", \"IRIS\"] Then \"YES\" + {Crew.Key} Else \"NO\"", 33)]
    [InlineData("WhilePrintingRecords; If {Crew.Name} = {?One} Then \"YES\" + {Crew.Key} Else \"NO\"", 32)]
    [InlineData("If Count({Crew.Key}) > 0 And {Crew.Name} = {?One} Then\n' One name\nFormula = \"YES\" + {Crew.Key}\nElse\nFormula = \"NO\"\nEnd If", 32, "Basic")]
    [InlineData("If Count({Crew.Key}) > 0 And {Crew.Name} In \"bea\" To \"IRIS\" Then Formula = \"YES\" + {Crew.Key} Else Formula = \"NO\"", 62, "Basic")]
    [InlineData("If {Crew.Name} = Maximum({Crew.Name}) Then Formula = \"YES\" + {Crew.Key} Else Formula = \"NO\"", 32, "Basic")]
    [InlineData("If RecordNumber > 0 And {Crew.Name} >= \"DAG\" Then Formula = \"YES\" + {Crew.Key} Else Formula = \"NO\"", 56, "Basic")]
    public async Task AFormulaThatWaitsForThePrintFollowsTheRule(string formula, int expected, string syntax = "Crystal") =>
        Assert.Equal(expected, Marked((await PrintAsync(Formula(New, "String", formula, syntax))).Text, "YESK"));

    [Theory]
    [InlineData("")]
    [InlineData(" And {Crew.Units} > 0")]
    [InlineData(" And {Crew.Name} >= \"a\"")]
    [InlineData("", "@Wanted")]
    public async Task ALinkedSubreportFindsItsRecordsByTheRule(string more, string source = "Lead.Who")
    {
        var lines = Select(Parameter(New, new() { Name = "Who", Type = "String" }), "{Crew.Name} = {?Who}" + more);
        var child = Formula(lines, "String", "If {Crew.Name} = {?Who} Then \"YES\" Else \"NO\"").SaveDesign(new());
        var doc = Place(Open(ReportDocument.CreateFromTable("Lead", [new("Who", TableColumnType.Text)])), "Details", "WhoField", "Lead.Who", null, 9000);
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Subreport", "Lines", new(0, 300, 11000, 1200)) { Report = child, ReportName = "Lines.rpt" }));
        // The report engine lacks StrCmp. Only the link reads this formula.
        doc = Open(doc.SetScript(new("", "Wanted", "Crystal", "String", "If StrCmp({Lead.Who}, \"zzz\") <> 0 Then {Lead.Who} Else \"\"")));
        doc = Open(doc.SetSubreportLinks([new(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines").Id, "Who", source, "Add")]));
        var (text, _) = await PrintAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new
        {
            rows = new[] { "ADA", "bea ", "nobody", "IRIS" }.Select(who => new Dictionary<string, object?> { ["Lead.Who"] = who }),
            subreports = new Dictionary<string, object?> { ["Lines"] = Rows() }
        }));
        Assert.Equal(["ADA", "YES", "K0", "bea", "YES", "K1", "nobody", "IRIS", "YES", "K5"], text.Split('\n', ' '));
    }

    // Crystal ends a formula that reads a null field, so the record is not selected. The converter kept it for some forms.
    [Theory]
    [InlineData("{Crew.Name} < \"BEA\"", "K0")]
    [InlineData("Not ({Crew.Name} In [\"ADA\", \"BEA\"])", "K2 K4")]
    [InlineData("{Crew.Name} <> {?One}", "K0 K1 K2 K4")]
    [InlineData("{Crew.Name} <> \"IRIS\"", "K0 K1 K2 K4")]
    [InlineData("Not ({Crew.Name} = \"IRIS\")", "K0 K1 K2 K4")]
    [InlineData("Not ({Crew.Name} Like \"b*\")", "K0 K2 K4")]
    [InlineData("IsNull({Crew.Name}) Or {Crew.Name} In [\"ADA\", \"BEA\"]", "K0 K1 K3")]
    [InlineData("{Crew.Name} = \"\"", "K3")]
    [InlineData("{Crew.Name} = \"\" Or {Crew.Name} In [\"ADA\", \"BEA\"]", "K0 K1 K3")]
    [InlineData("{Crew.Name} <> \"\" And {Crew.Name} In UpFrom \"BEA\"", "K1 K2 K4")]
    public async Task ARecordWithoutANameIsSelectedOnlyByATestForIt(string condition, string expected)
    {
        var rows = Rows(["Ada", "Bea", "Cia", null, "Eva"]).ToArray();
        Assert.Equal(expected.Split(' '), (await PrintAsync(Select(New, condition), rows: rows)).Text.Split('\n'));
        if (!condition.Contains("\"\"", StringComparison.Ordinal)) return;
        // The same test hides a section.
        var shown = Open(New.SetObjectFormat(new(new("", Section: Section(New, "Details")), [new("SectionSuppress", "false", Formula: condition, Syntax: "Crystal")])));
        Assert.Equal(31 - Marked(string.Join(' ', expected)), Marked((await PrintAsync(shown, rows: rows)).Text));
    }

    // An unanswered parameter still lets every record through, with its warning, also beside a list.
    [Theory]
    [InlineData("{Crew.Name} = {?One}")]
    [InlineData("{Crew.Name} In [\"ADA\", {?One}]")]
    [InlineData("{Crew.Units} / {Crew.Low} > {?Rate} And {Crew.Name} = {?One}")]
    public async Task AnUnansweredParameterSelectsEveryRecord(string condition)
    {
        var (text, warnings) = await PrintAsync(Select(Parameter(New, new() { Name = "Rate", Type = "Number" }), condition), new { });
        Assert.Equal(63, Marked(text));
        Assert.Contains(warnings, w => w.Contains("'One' is required", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ATextRangeSelectsTheSameRecordsInTheCrossTabPreviewAndRefusesAReversedOne()
    {
        var doc = Select(CrossTab.Value, "{Crew.Name} In {?Range}");
        string id = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null).Id;
        string Reversed(string lower, string upper) => Data(new { Range = new { lower, upper } }).GetRawText();
        Assert.Contains("exceeds its upper bound", Assert.Throws<ArgumentException>(() => doc.PreviewCrossTab(id, Reversed("cia", "BEA"))).Message);
        Assert.Contains("exceeds its upper bound", (await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc, new { Range = new { lower = "cia", upper = "BEA" } }))).Message);
        Assert.NotEmpty(doc.PreviewCrossTab(id, Reversed("BEA", "bea ")).Rows);
    }
}

[CollectionDefinition("Text comparison", DisableParallelization = true)]
public sealed class TextComparisonCollection;
