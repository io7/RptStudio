using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

/// <summary>
/// One invented ledger whose running totals read a formula field, decide with condition formulas
/// in both syntaxes, and print in an embedded subreport placed twice. Each region prints on a page
/// of its own. Every printed value was
/// worked out by hand from the rows below. No Crystal print of this report exists: the values
/// follow the rules the archived SP40 prints of the running-total fixtures show (a reset applies
/// before its record is added, a null adds nothing, a change of field does not reset on the first
/// record), and the subreport totals are unmeasured against SP40.
/// </summary>
public sealed class RunningTotalFormulaPrintTests
{
    // id, region, account, amount, counted. The record selection drops id 7 from the main report;
    // the subreport selects its own rows and keeps it.
    private static readonly (int Id, string Region, string Account, int? Amount, int Counted)[] Ledger =
    [
        (1, "North", "A", 10, 1), (2, "North", "A", -4, 1), (3, "North", "B", 7, 0), (4, "North", "B", null, 1), (5, "North", "B", 3, 1),
        (6, "South", "A", 5, 1), (7, "South", "A", 8, 1), (8, "South", "C", -2, 1), (9, "South", "C", 6, 0), (10, "South", "C", 4, 1),
        (11, "West", "B", 1, 1), (12, "West", "B", null, 0), (13, "West", "D", 9, 1), (14, "West", "D", -5, 1), (15, "West", "D", 2, 1)
    ];

    // Details: id, amount, @Net, #Plain, #NetGroup, #CountFx.
    // @Net is twice the amount, 0 for a null amount.
    // #Plain sums the amount over the whole report.
    // #NetGroup sums @Net for records whose counted = 1 (a Basic formula) and starts over with each region.
    // #CountFx counts ids and starts over at each id where Remainder(id, 4) = 1 (a Crystal formula), before it counts it.
    private static readonly string[] Ascending =
    [
        "1.00 10.00 20.00 10.00 20.00 1", "2.00 -4.00 -8.00 6.00 12.00 2", "3.00 7.00 14.00 13.00 12.00 3", "4.00 0.00 13.00 12.00 4", "5.00 3.00 6.00 16.00 18.00 1",
        "6.00 5.00 10.00 21.00 10.00 2", "8.00 -2.00 -4.00 19.00 6.00 3", "9.00 6.00 12.00 25.00 6.00 1", "10.00 4.00 8.00 29.00 14.00 2",
        "11.00 1.00 2.00 30.00 2.00 3", "12.00 0.00 30.00 2.00 4", "13.00 9.00 18.00 39.00 20.00 1", "14.00 -5.00 -10.00 34.00 10.00 2", "15.00 2.00 4.00 36.00 14.00 3"
    ];

    // The same rows with the regions in descending order. Nothing carries over from the first run.
    private static readonly string[] Descending =
    [
        "11.00 1.00 2.00 1.00 2.00 1", "12.00 0.00 1.00 2.00 2", "13.00 9.00 18.00 10.00 20.00 1", "14.00 -5.00 -10.00 5.00 10.00 2", "15.00 2.00 4.00 7.00 14.00 3",
        "6.00 5.00 10.00 12.00 10.00 4", "8.00 -2.00 -4.00 10.00 6.00 5", "9.00 6.00 12.00 16.00 6.00 1", "10.00 4.00 8.00 20.00 14.00 2",
        "1.00 10.00 20.00 30.00 20.00 1", "2.00 -4.00 -8.00 26.00 12.00 2", "3.00 7.00 14.00 33.00 12.00 3", "4.00 0.00 33.00 12.00 4", "5.00 3.00 6.00 36.00 18.00 1"
    ];

    // The subreport sums the amount and starts over when the account changes. In each group footer
    // it prints the region's rows. In the report header a copy without a link selects the West
    // rows itself, and prints what the linked West instance prints on the last page.
    private static readonly Dictionary<string, string[]> Subreport = new()
    {
        ["North"] = ["SUB 1.00 10.00", "SUB 2.00 6.00", "SUB 3.00 7.00", "SUB 4.00 7.00", "SUB 5.00 10.00"],
        ["South"] = ["SUB 6.00 5.00", "SUB 7.00 13.00", "SUB 8.00 -2.00", "SUB 9.00 4.00", "SUB 10.00 8.00"],
        ["West"] = ["SUB 11.00 1.00", "SUB 12.00 1.00", "SUB 13.00 9.00", "SUB 14.00 4.00", "SUB 15.00 6.00"]
    };

    // VS Code sends camel case and Visual Studio Pascal case.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FormulaTotalsPrintTheHandWorkedValuesAfterSaveAndReopen(bool camelCase)
    {
        var report = Build(camelCase);
        var layout = ReportDocument.Open(report).Layout;
        var entries = layout.RunningTotalEntries!.ToDictionary(e => e.Name);
        Assert.Equal("@Net", entries["NetGroup"].Field);
        Assert.Equal(new RunningTotalWhen { Formula = "formula = {ledger.counted} = 1", Syntax = "Basic" }, entries["NetGroup"].Evaluate);
        Assert.Equal(new RunningTotalWhen(Group: 1), entries["NetGroup"].Reset);
        Assert.Equal(new RunningTotalWhen { Formula = "Remainder({ledger.id}, 4) = 1", Syntax = "Crystal" }, entries["CountFx"].Reset);
        Assert.All(entries.Values, e => Assert.True(e.CanEdit, e.Name));
        var child = layout.Subreports.First(s => s.Name == "Accounts.rpt");
        Assert.Equal(new RunningTotalWhen(Field: "ledger.account"), Assert.Single(child.Layout.RunningTotalEntries!).Reset);

        var lines = await Print(report);
        Assert.Equal(Expected(Ascending, ["North", "South", "West"], [("16.00", "18.00"), ("29.00", "14.00"), ("36.00", "14.00")]), lines);
    }

    [Fact]
    public async Task ASecondRunInTheOtherOrderStartsEveryTotalAgain()
    {
        var report = Build(camelCase: true);
        await Print(report);
        var doc = ReportDocument.Open(report);
        var group = Assert.Single(doc.Layout.Groups);
        var changes = new DesignChanges { GroupOrders = { [group.Id] = "Descending" } };
        var reversed = new NativeEdit(doc.Layout.Revision!, changes).Apply(doc);

        var lines = await Print(reversed);
        Assert.Equal(Expected(Descending, ["West", "South", "North"], [("7.00", "14.00"), ("20.00", "14.00"), ("36.00", "18.00")]), lines);
    }

    [Fact]
    public async Task ASubreportTotalThatStartsOverOnAFieldChangeStartsOverInEachInstance()
    {
        // The subreport's own groups do not include the account, so the converter's expression
        // counted through the whole subreport and never started over.
        var lines = await Print(Build(camelCase: true));
        Assert.Equal(Subreport["West"].Select(line => "1 " + line), lines.Take(5));
        Assert.Equal(Subreport["North"].Select(line => "1 " + line), lines.SkipWhile(l => l != "1 GF 18.00").Skip(1).Take(5));
        Assert.Equal(Subreport["West"].Select(line => "3 " + line), lines.SkipWhile(l => l != "3 GF 14.00").Skip(1).Take(5));
    }

    [Fact]
    public async Task ASubreportThatAlreadyStoresItsTotalStartsOverInEachInstance()
    {
        // The child report stores the total before it goes in, as a report from Crystal does.
        var child = ReportDocument.Open(Table()).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Region", Type = "String" }));
        child = ReportDocument.Open(child).InsertRunningTotal(new("", "AccountSum", "ledger.amount", "Sum", Reset: new(Field: "ledger.account")));
        child = Label(child, "", "Details", "SUB");
        child = Place(child, "", "Details", "SubId", "ledger.id", 700, 600);
        child = Place(child, "", "Details", "SubSum", "#AccountSum", 1400, kind: "Running total");
        var main = ReportDocument.Open(Table()).InsertGroup(new("", "ledger.region", "Ascending"));
        main = Label(main, "", "Group footer 0", "GF");
        var doc = ReportDocument.Open(main);
        main = doc.InsertControl(new("", Section(doc.Layout, "Group footer 0"), "Subreport", "ByRegion", new(0, 300, 6000, 300))
            { Report = child, ReportName = "Accounts.rpt" });
        doc = ReportDocument.Open(main);
        var linked = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "ByRegion");
        main = doc.SetSubreportLink(new(linked.Id, "Region", "ledger.region", "Add") { SelectData = true, SelectionField = "ledger.region" });

        var lines = (await Print(main)).Where(line => line.Contains("SUB", StringComparison.Ordinal)).Select(line => line[(line.IndexOf(' ') + 1)..]);
        Assert.Equal(Subreport["North"].Concat(Subreport["South"]).Concat(Subreport["West"]), lines);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInstanceWhoseRecordsTheSubreportLeavesOutKeepsTheOtherInstancesTotals(bool failing)
    {
        // The child leaves out South. A blank South instance and its blank section are found
        // before the subreport's definition is written; North and West still start over.
        // Or the report leaves South out, and the total of its child cannot be calculated.
        const string NotSouth = "{ledger.region} <> \"South\"";
        var child = ReportDocument.Open(Table()).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Region", Type = "String" }));
        child = ReportDocument.Open(child).SetScript(new("", "Each", "Crystal", "Number", "If {ledger.region} = \"South\" Then 1 / 0 Else If IsNull({ledger.amount}) Then 0 Else {ledger.amount}"));
        child = ReportDocument.Open(child).InsertRunningTotal(new("", "AccountSum", failing ? "@Each" : "ledger.amount", "Sum", Reset: new(Field: "ledger.account")));
        var selection = ReportDocument.Open(child).Layout.Scripts.Single(s => s.Kind == "Record selection");
        child = ReportDocument.Open(child).SetScript(new("", selection.Name, "Crystal", "Boolean", failing ? "" : NotSouth) { Ordinal = selection.Ordinal, Kind = selection.Kind });
        child = Label(child, "", "Details", "SUB");
        child = Place(child, "", "Details", "SubId", "ledger.id", 700, 600);
        child = Place(child, "", "Details", "SubSum", "#AccountSum", 1400, kind: "Running total");
        var main = ReportDocument.Open(Table()).InsertGroup(new("", "ledger.region", "Ascending"));
        var doc = ReportDocument.Open(main);
        selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        if (failing) doc = ReportDocument.Open(doc.SetScript(new("", selection.Name, "Crystal", "Boolean", NotSouth) { Ordinal = selection.Ordinal, Kind = selection.Kind }));
        int footer = Section(doc.Layout, "Group footer 0");
        main = doc.InsertControl(new("", footer, "Subreport", "ByRegion", new(0, 0, 6000, 300)) { Report = child, ReportName = "Accounts.rpt" });
        doc = ReportDocument.Open(main);
        var linked = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "ByRegion");
        main = doc.SetSubreportLink(new(linked.Id, "Region", "ledger.region", "Add") { SelectData = true, SelectionField = "ledger.region" });
        doc = ReportDocument.Open(main);
        main = doc.SetObjectFormat(new(new("", Section: footer), [new("SuppressBlankSection", "true")]));
        doc = ReportDocument.Open(main);
        linked = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "ByRegion");
        main = doc.SetObjectFormat(new(new("", linked.FormatIndex!.Value) { FormatDialog = true }, [new("SuppressBlankSubreport", "true")]));

        var lines = (await Print(main)).Where(line => line.Contains("SUB", StringComparison.Ordinal)).Select(line => line[(line.IndexOf(' ') + 1)..]);
        Assert.Equal(Subreport["North"].Concat(Subreport["West"]), lines);
    }

    private static string[] Expected(string[] details, string[] regions, (string Plain, string NetGroup)[] pages)
    {
        // The unlinked copy prints in the report header, before the first group. Each line
        // starts with its page number.
        var expected = new List<string>(Subreport["West"].Select(line => "1 " + line));
        int row = 0;
        for (int page = 0; page < 3; page++)
        {
            string region = regions[page];
            int count = region == "South" ? 4 : 5;
            var lines = new List<string> { region };
            lines.AddRange(details[row..(row + count)]);
            row += count;
            lines.Add("GF " + pages[page].NetGroup);
            lines.AddRange(Subreport[region]);
            if (page == 2) lines.Add("RF " + pages[page].Plain);
            lines.Add($"PF {pages[page].Plain} {pages[page].NetGroup}");
            expected.AddRange(lines.Select(line => $"{page + 1} {line}"));
        }
        return expected.ToArray();
    }

    // Crystal adds 0 for a formula that gives a text. The editors refuse such an edit. The preview of a report that has it
    // says which formula it reads as 0.
    [Theory]
    [InlineData("Sum", "{@Net}", "#Checked: {@Copy} gives another type than a number. This running total reads each value that is not a number as 0.")]
    [InlineData("WeightedAverage", "{@Net}", "#Checked: {@Copy} gives another type than a number. This running total reads each value that is not a number as 0.")]
    [InlineData("Sum", "Length(ToText({@Net}))", null)]
    [InlineData("Count", "{@Net}", null)]
    public async Task ATotalOfAFormulaThatBecameATextWarns(string function, string copy, string? warning)
    {
        byte[] Script(byte[] report, string name, string body)
        {
            var doc = ReportDocument.Open(report);
            return doc.SetScript(new("", name, "Crystal", "Auto", body) { Ordinal = doc.Layout.Scripts.SingleOrDefault(s => s.Name == name)?.Ordinal });
        }
        // The total of a formula in a stored report reads another one of the same length, with its slot.
        static byte[] Reads(byte[] report, string old, string next) => NativeReportFixture.ReplaceContents(report, "", stored =>
        {
            byte[] payload = ContentsCodec.Decode(stored);
            var records = TslvReader.ReadAll(payload);
            var formulas = StoredFormula.Read(records).ToList();
            var total = records.Single(r => r.Tag == 128);
            var named = NativeFieldPool.FindReferences(payload, "@" + old, 1, formulas.FindIndex(f => f.Name == old))
                .Where(r => r.At > total.StreamOffset && r.At < total.StreamOffset + 8 + total.Data.Length).ToArray();
            Assert.NotEmpty(named);
            foreach (var reference in named)
                for (int i = 0; i < next.Length; i++) payload[reference.At + 5 + i] = (byte)(next[i] ^ reference.Mask);
            NativeFieldPool.Renumber(payload, named, formulas.FindIndex(f => f.Name == next));
            return ContentsCodec.Encode(payload, stored);
        });
        var report = Script(Script(Table(), "Net", "{ledger.id} * 2"), "Text", "ToText({ledger.id})");
        report = Script(Script(report, "Num1", copy), "Copy", copy.Replace("Net", "Text"));
        report = Edit(report, true, function == "WeightedAverage" ? new("", "Checked", "ledger.id", function, SecondaryField: "@Num1") : new("", "Checked", "@Num1", function));
        report = Place(report, "", "Details", "Value", "#Checked", 0, kind: "Running total");
        async Task<IReadOnlyList<string>> Warnings() => (await PrintedReport.RenderAsync(report,
            JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["rows"] = Rows() }))).Warnings;

        Assert.Empty(await Warnings());
        report = Reads(report, "Num1", "Copy");
        Assert.Equal(warning == null ? [] : [warning], await Warnings());
        // A text that is no number does not fit a column of numbers.
        report = Script(report, "Text", "'No ' + ToText({ledger.id})");
        Assert.Equal(warning == null ? [] : [warning], await Warnings());
    }

    // A custom function keeps its parameters and variables to itself, and a local variable ends with its formula.
    // A shared variable, and a global one that the formula reads before it sets it, hold a value that depends on the print order.
    [Theory]
    [InlineData("Crystal", "Function (NumberVar x) x * 2", "Twice({ledger.id})", true)]
    [InlineData("Crystal", "Function (NumberVar x) Local NumberVar y := x; NumberVar z := y; y + z", "Twice({ledger.id})", true)]
    [InlineData("Basic", "Function Twice (x As Number) As Number\r\nDim y As Number\r\ny = x\r\nTwice = y + x\r\nEnd Function", "Twice({ledger.id})", true)]
    [InlineData(null, null, "Local NumberVar y := {ledger.id}; y * 2", true)]
    [InlineData("Crystal", "Function (NumberVar x) x * 2", "Global NumberVar y := Twice({ledger.id}); y", true)]
    [InlineData("Crystal", "Function (NumberVar x) x * 2", "Global NumberVar y; y := y + Twice({ledger.id}); y", false)]
    [InlineData(null, null, "Shared NumberVar y := {ledger.id} * 2; y", false)]
    public async Task ATotalFollowsACustomFunctionOrLocalVariable(string? syntax, string? function, string net, bool computed)
    {
        var report = Table();
        if (function != null) report = ReportDocument.Open(report).SetScript(new("", "Twice", syntax!, "Auto", function) { Kind = "Custom function" });
        report = ReportDocument.Open(report).SetScript(new("", "Net", "Crystal", "Number", "{ledger.id}"));
        report = Edit(report, true, new("", "NetSum", "@Net", "Sum"));
        var doc = ReportDocument.Open(report);
        report = doc.SetScript(new("", "Net", "Crystal", "Number", net) { Ordinal = doc.Layout.Scripts.Single(s => s.Name == "Net").Ordinal });
        report = Place(report, "", "Details", "Value", "#NetSum", 0, kind: "Running total");
        var printed = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["rows"] = Rows() }));

        Assert.Equal(computed ? [] : ["#NetSum: print preview cannot compute this running total from a value that is set while the report prints."], printed.Warnings);
        // Twice the ids 1 to 15, added one by one.
        if (computed)
            Assert.Equal(Enumerable.Range(1, 15).Select(id => (id * (id + 1)).ToString("N2", CultureInfo.InvariantCulture)),
                RunningTotalPrintTests.Lines(printed.Pdf).Select(line => line[(line.IndexOf(' ') + 1)..]));
    }

    private static async Task<string[]> Print(byte[] report)
    {
        var doc = ReportDocument.Open(report);
        var input = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["rows"] = Rows(),
            ["subreports"] = doc.Layout.Subreports.ToDictionary(s => s.Id, _ => (object)Rows())
        });
        var printed = await PrintedReport.RenderAsync(report, input);
        Assert.Empty(printed.Warnings);
        return RunningTotalPrintTests.Lines(printed.Pdf);
    }

    private static Dictionary<string, object?>[] Rows() => Ledger.Select(r => new Dictionary<string, object?>
    {
        ["ledger.id"] = r.Id, ["ledger.region"] = r.Region, ["ledger.account"] = r.Account, ["ledger.amount"] = r.Amount, ["ledger.counted"] = r.Counted
    }).ToArray();

    private static byte[] Table() => ReportDocument.CreateFromTable("ledger", [
        new("id", TableColumnType.Integer), new("region", TableColumnType.Text), new("account", TableColumnType.Text),
        new("amount", TableColumnType.Decimal), new("counted", TableColumnType.Integer)]);

    // The report as the editors build it: each running total goes in through the edit that the
    // editor sends, and the design is saved and opened again after each step.
    internal static byte[] Build(bool camelCase)
    {
        var main = ReportDocument.Open(Table()).InsertGroup(new("", "ledger.region", "Ascending"));
        var doc = ReportDocument.Open(main);
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        main = doc.SetScript(new("", selection.Name, "Crystal", "Boolean", "{ledger.id} <> 7") { Ordinal = selection.Ordinal, Kind = selection.Kind });
        main = ReportDocument.Open(main).SetScript(new("", "Net", "Crystal", "Number", "If IsNull({ledger.amount}) Then 0 Else {ledger.amount} * 2"));
        main = Edit(main, camelCase, new NewRunningTotal("", "Plain", "ledger.amount", "Sum"));
        main = Edit(main, camelCase, new NewRunningTotal("", "NetGroup", "@Net", "Sum",
            Evaluate: new() { Formula = "formula = {ledger.counted} = 1", Syntax = "Basic" }, Reset: new(Group: 1)));
        main = Edit(main, camelCase, new NewRunningTotal("", "CountFx", "ledger.id", "Count",
            Reset: new() { Formula = "Remainder({ledger.id}, 4) = 1", Syntax = "Crystal" }));

        main = Place(main, "", "Details", "Id", "ledger.id", 0, 600);
        main = Place(main, "", "Details", "Amount", "ledger.amount", 700);
        main = Place(main, "", "Details", "NetValue", "@Net", 1900, kind: "Formula");
        main = Place(main, "", "Details", "PlainValue", "#Plain", 3100, kind: "Running total");
        main = Place(main, "", "Details", "NetGroupValue", "#NetGroup", 4300, kind: "Running total");
        main = Place(main, "", "Details", "CountValue", "#CountFx", 5500, kind: "Running total");
        main = Label(main, "", "Group footer 0", "GF");
        main = Place(main, "", "Group footer 0", "NetGroupFooter", "#NetGroup", 700, kind: "Running total");
        main = Label(main, "", "Report footer", "RF");
        main = Place(main, "", "Report footer", "PlainFooter", "#Plain", 700, kind: "Running total");
        main = Label(main, "", "Page footer", "PF");
        main = Place(main, "", "Page footer", "PlainPage", "#Plain", 700, kind: "Running total");
        main = Place(main, "", "Page footer", "NetGroupPage", "#NetGroup", 1900, kind: "Running total");
        doc = ReportDocument.Open(main);
        int groupFooter = Section(doc.Layout, "Group footer 0");
        main = doc.SetObjectFormat(new(new("", Section: groupFooter), [new("NewPageAfter", Formula: "Not OnLastRecord", Syntax: "Crystal")]));

        // The subreport goes in once with a link to the region and once without.
        var child = ReportDocument.Open(Table()).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Region", Type = "String" }));
        child = Label(child, "", "Details", "SUB");
        child = Place(child, "", "Details", "SubId", "ledger.id", 700, 600);
        doc = ReportDocument.Open(main);
        main = doc.InsertControl(new("", Section(doc.Layout, "Group footer 0"), "Subreport", "ByRegion", new(0, 300, 6000, 300))
            { Report = child, ReportName = "Accounts.rpt" });
        doc = ReportDocument.Open(main);
        var linked = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "ByRegion");
        main = doc.SetSubreportLink(new(linked.Id, "Region", "ledger.region", "Add") { SelectData = true, SelectionField = "ledger.region" });
        doc = ReportDocument.Open(main);
        var before = doc.Layout.Subreports.Select(s => s.Id).ToHashSet();
        main = doc.InsertControl(new("", Section(doc.Layout, "Report header"), "Subreport", "West", new(0, 0, 6000, 300))
            { Report = child, ReportName = "Accounts.rpt" });
        // The unlinked copy selects its rows itself.
        doc = ReportDocument.Open(main);
        var copy = doc.Layout.Subreports.Single(s => !before.Contains(s.Id));
        var childSelection = copy.Layout.Scripts.Single(s => s.Kind == "Record selection");
        main = doc.SetScript(new(copy.Id, childSelection.Name, "Crystal", "Boolean", "{ledger.region} = \"West\"")
            { Ordinal = childSelection.Ordinal, Kind = childSelection.Kind });

        // The subreport's running total is added inside each placement, as an editor adds it there.
        foreach (var scope in ReportDocument.Open(main).Layout.Subreports.Select(s => s.Id).ToArray())
        {
            main = Edit(main, camelCase, new NewRunningTotal(scope, "AccountSum", "ledger.amount", "Sum", Reset: new(Field: "ledger.account")));
            main = Place(main, scope, "Details", "SubSum", "#AccountSum", 1400, kind: "Running total");
        }
        return main;
    }

    private static byte[] Edit(byte[] report, bool camelCase, NewRunningTotal total)
    {
        var doc = ReportDocument.Open(report);
        var options = new JsonSerializerOptions { PropertyNamingPolicy = camelCase ? JsonNamingPolicy.CamelCase : null };
        string json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            [camelCase ? "revision" : "Revision"] = doc.Layout.Revision,
            [camelCase ? "insertRunningTotal" : "InsertRunningTotal"] = JsonSerializer.SerializeToElement(total, options)
        }, options);
        var edit = JsonSerializer.Deserialize<NativeEdit>(json, NativeEdit.JsonOptions(true))!;
        return edit.Apply(doc);
    }

    private static int Section(ReportLayout layout, string name) => layout.Sections.ToList().FindIndex(s => s.Name == name);

    private static ReportLayout Scope(ReportDocument doc, string scope) =>
        scope.Length == 0 ? doc.Layout : doc.Layout.Subreports.Single(s => s.Id == scope).Layout;

    private static byte[] Place(byte[] report, string scope, string section, string name, string binding, int x, int width = 1100, string? kind = null)
    {
        var doc = ReportDocument.Open(report);
        return doc.InsertControl(new(scope, Section(Scope(doc, scope), section), "Field", name, new(x, 0, width, 240)) { Binding = binding, BindingKind = kind });
    }

    private static byte[] Label(byte[] report, string scope, string section, string text)
    {
        var doc = ReportDocument.Open(report);
        return doc.InsertControl(new(scope, Section(Scope(doc, scope), section), "Text", "Label" + text, new(0, 0, 600, 240), text));
    }
}
