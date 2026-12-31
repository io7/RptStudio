using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;

namespace RptStudio.Tests;

public sealed class SharedVariablePrintTests
{
    private static byte[] Report() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.rpt"));
    private static JsonObject Data() => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json")))!.AsObject();

    private static async Task<string> Print(byte[] report, JsonObject rows, params string[] warnings)
    {
        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(rows));
        Assert.Equal(warnings, result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        return string.Join("\n", pdf.GetPages().Select(p => ContentOrderTextExtractor.GetText(p)));
    }

    private static byte[] Change(byte[] report, string scope, string name, string syntax, string type, string text)
    {
        var doc = ReportDocument.Open(report);
        var layout = scope.Length == 0 ? doc.Layout : doc.Layout.Subreports.Single(s => s.Id == scope).Layout;
        var script = layout.Scripts.Single(s => s.Name == name);
        return doc.SetScript(new(scope, name, syntax, type, text) { Ordinal = script.Ordinal });
    }

    [Theory]
    [InlineData("Crystal", """If InStr(RecordSelection, "invoice.customer_id") > 0 Then "Child" & ToText({?Pm-customer.customer_id},0) Else "WrongChild" """)]
    [InlineData("Basic", "WhilePrintingRecords\nGlobal chosen As String\nchosen = RecordSelection\nIf InStr(chosen, \"invoice.customer_id\") > 0 Then\n Formula = \"Child\" & ToText({?Pm-customer.customer_id},0)\nElse\n Formula = \"WrongChild\"\nEnd If")]
    public async Task SelectionTextAndBoundParametersBelongToEachReport(string syntax, string formula)
    {
        var bytes = Change(Report(), "", "SharedRead", "Crystal", "String",
            """WhilePrintingRecords; StringVar selected := RecordSelection; If InStr(selected,"customer.customer_id") > 0 Then "ParentSource" Else "WrongParent" """);
        bytes = Change(bytes, "/1", "SharedAccumulate", syntax, "String", formula);
        var text = await Print(bytes, Data());
        Assert.Contains("ParentSource", text);
        Assert.Equal(2, Regex.Matches(text, "Child1").Count);
        Assert.Contains("Child2", text);
        Assert.DoesNotContain("Wrong", text);
        Assert.DoesNotContain("Filtered Workshop", text);
    }

    [Fact]
    public async Task NativeAndBasicSharedFormulasRunInSelectedLinkedPrintOrder()
    {
        var original = Report();
        var basic = Change(original, "/1", "SharedAccumulate", "Basic", "Number",
            "WhilePrintingRecords\nShared acc As Number\nacc = acc + {invoice.amount_gross}\nFormula = acc");
        var report = ReportDocument.Open(basic);
        Assert.Equal("Basic", report.Layout.Subreports.Single().Layout.Scripts.Single(s => s.Name == "SharedAccumulate").Syntax);
        Assert.Contains(report.PreviewRow("/1", """{"invoice.amount_gross":11}""").Diagnostics, d => d.Contains("evaluation order"));

        foreach (var bytes in new[] { original, basic })
        {
            var text = await Print(bytes, Data());
            Assert.Contains("11 17.00 17.00", text);
            Assert.Contains("12 29.00 46.00", text);
            Assert.Contains("21 41.00 87.00", text);
            Assert.Equal(2, Regex.Matches(text, @"\b87\.00").Count);
            Assert.DoesNotContain("Filtered Workshop", text);
            Assert.DoesNotContain("520.00", text);
            Assert.DoesNotContain("900.00", text);
        }
    }

    [Fact]
    public async Task PrintGlobalsAreLocalToEachLinkedReportAndSharedValuesCrossReports()
    {
        var report = Change(Report(), "", "SharedInit", "Crystal", "Number",
            "WhilePrintingRecords; NumberVar ledger := 500; Shared NumberVar acc := 0; ledger");
        report = Change(report, "/1", "SharedAccumulate", "Basic", "Number",
            "WhilePrintingRecords\nGlobal ledger As Number\nShared acc As Number\nledger = ledger + {invoice.amount_gross}\nacc = acc + {invoice.amount_gross}\nFormula = ledger");
        report = Change(report, "", "SharedRead", "Basic", "Number",
            "WhilePrintingRecords\nGlobal LEDGER As Number\nShared acc As Number\nFormula = LEDGER + acc");
        var repeated = Data();
        var rows = repeated["rows"]!.AsArray();
        rows.Insert(1, rows[0]!.DeepClone());
        var texts = await Task.WhenAll(Print(report, Data()), Print(report, repeated));
        foreach (var text in texts)
        {
            Assert.Contains("11 17.00 17.00", text);
            Assert.Contains("12 29.00 46.00", text);
            Assert.Contains("21 41.00 41.00", text);
        }
        Assert.Contains("587.00", texts[0]);
        Assert.Equal(2, Regex.Matches(texts[1], @"11 17\.00 17\.00").Count);
        Assert.Contains("633.00", texts[1]);
    }

    [Theory]
    [InlineData("Crystal", "Shared NumberVar v; v := v + 1; \"Write\" & ToText(v,0)", "Shared NumberVar V; \"Read\" & ToText(V,0)", 1)]
    [InlineData("Basic", "WhilePrintingRecords\nShared v As Number\nv = v + 1\nFormula = \"Write\" & ToText(v,0)", "Shared V As Number\nFormula = \"Read\" & ToText(V,0)", 1)]
    [InlineData("Basic", "Shared v As Number\nv = 0\nFormula = \"Write\" & ToText(v,0)", "WhilePrintingRecords\nShared v As Number\nFormula = \"Read\" & ToText(v,0)", 0)]
    public async Task WritersAndReadersSharePrintStateWithinOneReport(string dialect, string writer, string reader, int increment)
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicHello", dialect, "String", writer);
        report = Change(report, "", "BasicTierLabel", dialect, "String", reader);
        var rows = new JsonArray(
            new JsonObject { ["customer.name"] = "First" },
            new JsonObject { ["customer.name"] = "Second" });
        var parent = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(new("", 0, "Subreport", "Child", new(0, 0, 10500, 700))
            { ReportName = "Child.rpt", Report = report });
        var mainRows = new JsonObject { ["rows"] = rows };
        var childRows = new JsonObject { ["rows"] = new JsonArray(new JsonObject()),
            ["subreports"] = new JsonObject { ["Child.rpt"] = rows.DeepClone() } };
        foreach (var text in new[] { await Print(report, mainRows), await Print(parent, childRows) })
            Assert.Equal(new[] { $"Write{increment}", $"Read{increment}", $"Write{2 * increment}", $"Read{2 * increment}" },
                Regex.Matches(text, @"(?:Write|Read)\d+").Select(m => m.Value));
    }

    [Fact]
    public async Task ChildOnlySharedStateContinuesAcrossRepeatedLinkedInvocations()
    {
        var report = Change(Report(), "/1", "SharedAccumulate", "Basic", "Number",
            "Shared visits As Number\nvisits = visits + 1\nFormula = visits");
        var doc = ReportDocument.Open(report);
        doc = ReportDocument.Open(doc.SetScript(new("/1", "ReadVisit", "Crystal", "String",
            "Shared NumberVar visits; \"Read\" & ToText(visits,0)")));
        var detail = doc.Layout.Subreports.Single().Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        report = doc.InsertControl(new("/1", detail, "Field", "ReadVisitField", new(0, 320, 2600, 230))
            { BindingKind = "Formula", Binding = "@ReadVisit" });
        var input = Data();
        var parents = input["rows"]!.AsArray();
        parents.Insert(1, parents[0]!.DeepClone());
        var text = await Print(report, input);
        Assert.Equal(new[] { "Read1", "Read2", "Read3", "Read4", "Read5" },
            Regex.Matches(text, @"Read\d+").Select(m => m.Value));
        Assert.Contains("0.00", text);
    }

    private static byte[] DuplicateField(byte[] bytes, string name, string scope, string sectionName, int left, int top)
    {
        var doc = ReportDocument.Open(bytes);
        var layout = scope.Length == 0 ? doc.Layout : doc.Layout.Subreports.Single(s => s.Id == scope).Layout;
        int section = layout.Sections.ToList().FindIndex(s => s.Name == sectionName);
        return doc.InsertControl(new(scope, section, "Field", "SecondWriter", new(left, top, 1300, 200))
            { BindingKind = "Formula", Binding = "@" + name });
    }

    [Theory]
    [InlineData("Crystal", "WhilePrintingRecords; Shared NumberVar n; n := n+1; \"Write\" & ToText(n,0)")]
    [InlineData("Basic", "WhilePrintingRecords\nShared n As Number\nn=n+1\nFormula=\"Write\" & ToText(n,0)")]
    public async Task EvaluateAfterCanReadAWriterPlacedTwiceToItsRight(string dialect, string formula)
    {
        var template = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var bytes = Change(template, "", "BasicTierLabel", dialect, "String", formula);
        bytes = Change(bytes, "", "BasicHello", "Crystal", "String", "WhilePrintingRecords; EvaluateAfter({@BasicTierLabel}); \"Seen\" & {@BasicTierLabel}");
        var doc = ReportDocument.Open(bytes);
        bytes = doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetBasicCreditBand").Id);
        bytes = DuplicateField(bytes, "BasicTierLabel", "", "Details", 8100, 20);
        var text = await Print(bytes, new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() });
        Assert.Equal(["SeenWrite1", "Write1", "Write1", "SeenWrite2", "Write2", "Write2", "SeenWrite3", "Write3", "Write3"],
            Regex.Matches(text, @"(?:SeenWrite|Write)\d+").Select(m => m.Value));
    }

    [Theory]
    [InlineData("Report header", "Write1 Write2 Read2 Write3 Read3 Write4 Read4")]
    [InlineData("Report footer", "Write1 Read1 Write2 Read2 Write3 Read3 Write4")]
    public async Task TheSameWriterRunsAgainInADifferentSection(string section, string expected)
    {
        var template = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var bytes = Change(template, "", "BasicHello", "Crystal", "String", "WhilePrintingRecords; Shared NumberVar n; n := n+1; \"Write\" & ToText(n,0)");
        bytes = Change(bytes, "", "BasicTierLabel", "Basic", "String", "Shared n As Number\nFormula=\"Read\" & ToText(n,0)");
        bytes = DuplicateField(bytes, "BasicHello", "", section, 0, 10);
        var text = await Print(bytes, new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() });
        Assert.Equal(expected.Split(' '), Regex.Matches(text, @"(?:Write|Read)\d+").Select(m => m.Value));
    }

    private static byte[] CounterFields(bool repeat)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        bytes = Change(bytes, "", "BasicHello", "Crystal", "String", "WhilePrintingRecords; Shared NumberVar n; n := n+1; \"Write\" & ToText(n,0)");
        bytes = Change(bytes, "", "BasicTierLabel", "Basic", "String", "Shared n As Number\nFormula=\"Read\" & ToText(n,0)");
        var doc = ReportDocument.Open(bytes);
        bytes = doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetBasicCreditBand").Id);
        return repeat ? DuplicateField(bytes, "BasicHello", "", "Details", 8100, 20) : bytes;
    }

    [Theory]
    [InlineData("{customer.tier} = \"A\"")]
    [InlineData("WhilePrintingRecords; Shared NumberVar n; n = 1")]
    public async Task ConditionalGrowthPreservesRepeatedWritersAndReaders(string condition)
    {
        var bytes = CounterFields(true);
        var doc = ReportDocument.Open(bytes);
        var writer = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetBasicHello");
        bytes = doc.SetObjectFormat(new(new("", writer.FormatIndex!.Value), [new("CanGrow", "false", condition, "Crystal")]));
        var rows = Data()["rows"]!.DeepClone().AsArray();
        for (int i = 0; i < rows.Count; i++) rows[i]!["customer.tier"] = i == 0 ? "A" : "B";
        var text = await Print(bytes, new JsonObject { ["rows"] = rows });
        Assert.Equal("Write1 Read1 Write1 Write2 Read2 Write2 Write3 Read3 Write3".Split(' '),
            Regex.Matches(text, @"(?:Write|Read)\d+").Select(m => m.Value));
    }

    [Fact]
    public async Task SharedGrowthMeasuresThePrintedMultilineValueAndClipsTheFollowingRecords()
    {
        var bytes = CounterFields(false);
        bytes = Change(bytes, "", "BasicHello", "Crystal", "String",
            "WhilePrintingRecords; Shared NumberVar n; n := n+1; \"Write\" & ToText(n,0) & Chr(13) & Chr(10) & \"Tail\" & ToText(n,0)");
        var doc = ReportDocument.Open(bytes);
        var writer = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetBasicHello");
        bytes = doc.SetObjectFormat(new(new("", writer.FormatIndex!.Value), [
            new("CanGrow", "false", "WhilePrintingRecords; Shared NumberVar n; n = 1"), new("KeepTogether", "false")]));
        var text = await Print(bytes, new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() });
        Assert.Equal(["Tail1"], Regex.Matches(text, @"Tail\d+").Select(m => m.Value));
        Assert.Equal(["Write1", "Write2", "Write3"], Regex.Matches(text, @"Write\d+").Select(m => m.Value));
        Assert.Equal(["Read1", "Read2", "Read3"], Regex.Matches(text, @"Read\d+").Select(m => m.Value));
    }

    [Theory]
    [InlineData("Crystal", null)]
    [InlineData("Crystal", "Page header")]
    [InlineData("Basic", "Page header")]
    [InlineData("Crystal", "Page footer")]
    public async Task ReadOnlyDetailSizingUsesTheCurrentRecordsWriter(string dialect, string? pageBand)
    {
        var bytes = CounterFields(false);
        string reader = dialect == "Basic"
            ? "WhilePrintingRecords\nShared n As Number\nFormula = \"Read\" & ToText(n,0)"
            : "WhilePrintingRecords; Shared NumberVar n; \"Read\" & ToText(n,0)";
        bytes = Change(bytes, "", "BasicTierLabel", dialect, "String", reader);
        if (pageBand != null) bytes = DuplicateField(bytes, "BasicTierLabel", "", pageBand, 8100, 10);
        var doc = ReportDocument.Open(bytes);
        var name = doc.Layout.Sections.SelectMany(section => section.Objects).Single(o => o.Name == "DetName");
        bytes = doc.SetObjectFormat(new(new("", name.FormatIndex!.Value), [
            new("CanGrow", "false", "WhilePrintingRecords; Shared NumberVar n; n Mod 2 = 1"),
            new("KeepTogether", "false")]));
        var rows = new[] { "One", "Two", "Three", "After" }.Select((prefix, i) =>
            new Dictionary<string, object> {
                ["customer.name"] = prefix == "After" ? prefix : string.Join("\r\n", Enumerable.Range(1, 4).Select(n => $"{prefix}{n:00}")),
                ["customer.tier"] = "B", ["customer.account_code"] = $"R{i+1:000}",
                ["customer.customer_id"] = i + 1, ["customer.credit_limit"] = i + 2
            }).ToArray();
        var preview = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(new { rows }));
        Assert.Empty(preview.Warnings);
        using var pdf = PdfDocument.Open(preview.Pdf);
        var text = ContentOrderTextExtractor.GetText(Assert.Single(pdf.GetPages()));
        Assert.Equal(["One01", "One02", "One03", "One04", "Two01", "Three01", "Three02", "Three03", "Three04", "After"],
            Regex.Matches(text, @"(?:One|Two|Three)\d{2}|After").Select(m => m.Value));
        Assert.Equal(["Write1", "Write2", "Write3", "Write4"], Regex.Matches(text, @"Write\d+").Select(m => m.Value));
        if (pageBand == "Page footer")
            Assert.Equal(["Read1", "Read2", "Read3", "Read4", "Read4"], Regex.Matches(text, @"Read\d+").Select(m => m.Value));
    }

    [Fact]
    public async Task DetailFontReadsSharedStateBeforeTheLinkedSubreportBelowIt()
    {
        var bytes = Change(Report(), "/1", "SharedAccumulate", "Crystal", "Number",
            "WhilePrintingRecords; Shared NumberVar acc; acc := {invoice.customer_id}; acc");
        bytes = Change(bytes, "", "SharedRead", "Crystal", "Number", "WhilePrintingRecords; Shared NumberVar unrelated; unrelated");
        var doc = ReportDocument.Open(bytes);
        int detail = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var format = doc.Layout.Sections[detail].Objects.Single(o => o.Name == "DetAccount").FormatIndex!.Value;
        doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", format), [
            new("FontSize", "8", "WhilePrintingRecords; Shared NumberVar acc; If acc Mod 2 = 1 Then 16 Else 8")])));
        bytes = doc.InsertControl(new("", detail, "Field", "AfterChild", new(6800, 1800, 1300, 180))
            { BindingKind = "Formula", Binding = "@SharedRead" });
        var preview = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(Data()));
        Assert.Empty(preview.Warnings);
        using var pdf = PdfDocument.Open(preview.Pdf);
        var sizes = pdf.GetPages().SelectMany(p => p.GetWords()).Where(w => w.Text is "AL-1" or "BI-2")
            .Select(w => w.Letters[0].PointSize).ToArray();
        Assert.Equal(2, sizes.Length);
        Assert.InRange(sizes[1] / sizes[0], 1.95d, 2.05d);
    }

    [Theory]
    [InlineData(false, "Shared NumberVar n; n = 1", false)]
    [InlineData(true, "Shared n As Number\nFormula = n = 1", false)]
    [InlineData(false, "Shared NumberVar n; N := 1; n", true)]
    [InlineData(true, "Shared n As Number\nN = 1\nFormula = n", true)]
    [InlineData(false, "Global NumberVar n := 1; n", true)]
    [InlineData(false, "Shared NumberVar n; For n := 1 To 2 Do (n); n", true)]
    public void PrintVariablesDistinguishComparisonsFromWrites(bool basic, string source, bool assigned)
    {
        var check = Assert.Single(FormulaEngine.CheckFormulas([new(source, basic)]));
        Assert.Null(check.Error);
        Assert.Equal(assigned, Assert.Single(check.Variables).Assigned);
    }

    [Fact]
    public async Task SharedStateWrittenOnEachPageDefersOnlyTheDependentSizingRule()
    {
        var bytes = DuplicateField(CounterFields(false), "BasicHello", "", "Page header", 0, 10);
        var doc = ReportDocument.Open(bytes);
        var field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetName");
        const string rule = "WhilePrintingRecords; Shared NumberVar n; n > 0";
        bytes = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("CanGrow", "false", rule)]));
        var preview = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() }));
        Assert.Contains("DetName: print preview uses the saved Can grow", Assert.Single(preview.Warnings));
        using var pdf = PdfDocument.Open(preview.Pdf);
        var text = string.Concat(pdf.GetPages().Select(p => ContentOrderTextExtractor.GetText(p)));
        Assert.Contains("Write", text);
        Assert.Contains("Read", text);
    }

    [Theory]
    [InlineData(false, false, "Read1 Read2 Read3")]
    [InlineData(true, false, "Read1 Write1 Read2 Write2 Read3 Write3")]
    [InlineData(true, true, "Read1 Read2 Read3")]
    public async Task SuppressedWritersStillRunBeforeTheNextVisibleField(bool repeat, bool hideSecond, string expected)
    {
        var bytes = CounterFields(repeat);
        foreach (string name in hideSecond ? new[] { "DetBasicHello", "SecondWriter" } : ["DetBasicHello"])
        {
            var doc = ReportDocument.Open(bytes);
            var field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);
            bytes = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("Suppress", "true")]));
        }
        var text = await Print(bytes, new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() });
        Assert.Equal(expected.Split(' '), Regex.Matches(text, @"(?:Write|Read)\d+").Select(m => m.Value));
    }

    [Theory]
    [InlineData("Crystal", "WhilePrintingRecords; Shared NumberVar n; \"Copy\" & CurrentFieldValue & ToText(n,0)")]
    [InlineData("Basic", "WhilePrintingRecords\nShared n As Number\nFormula=\"Copy\" & CurrentFieldValue & ToText(n,0)")]
    public async Task RepeatedFieldsApplyTheirOwnDisplayStringToTheSameValue(string dialect, string expression)
    {
        var doc = ReportDocument.Open(CounterFields(true));
        var copy = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SecondWriter");
        var bytes = doc.SetObjectFormat(new(new("", copy.FormatIndex!.Value), [new("DisplayString", Formula: expression, Syntax: dialect)]));
        var text = await Print(bytes, new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() });
        Assert.Equal(["Write1", "Read1", "CopyWrite11", "Write2", "Read2", "CopyWrite22", "Write3", "Read3", "CopyWrite33"],
            Regex.Matches(text, @"(?:CopyWrite|Write|Read)\d+").Select(m => m.Value));
    }

    [Theory]
    [InlineData("Crystal", "\"Copy\" & CurrentFieldValue", "Write1 CopyWrite1 Write2 CopyWrite2 Write3 CopyWrite3")]
    [InlineData("Basic", "If {customer.account_code} = \"B\" Then\nFormula=\"Copy\" & CurrentFieldValue\nElse\nFormula=DefaultAttribute\nEnd If", "Write1 Write2 CopyWrite2 Write3")]
    public async Task ADisplayStringCanUseThePrintedValueWithoutDeclaringTheCounter(string syntax, string expression, string expected)
    {
        var doc = ReportDocument.Open(CounterFields(true));
        var copy = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SecondWriter");
        var bytes = doc.SetObjectFormat(new(new("", copy.FormatIndex!.Value), [new("DisplayString", Formula: expression, Syntax: syntax)]));
        var rows = JsonNode.Parse("""{"rows":[{"customer.account_code":"A"},{"customer.account_code":"B"},{"customer.account_code":"C"}]}""")!.AsObject();
        var text = await Print(bytes, rows);
        Assert.Equal(expected.Split(' '), Regex.Matches(text, @"(?:CopyWrite|Write)\d+").Select(m => m.Value));
    }

    [Theory]
    [InlineData("Basic", "If {customer.account_code} = \"B\" Then\nFormula=\"Copy\" & CurrentFieldValue\nElse\nFormula=DefaultAttribute\nEnd If")]
    [InlineData("Crystal", "If {customer.account_code} = \"B\" Then \"Copy\" & CurrentFieldValue Else DefaultAttribute")]
    public async Task DisplayStringDefaultIsEmptyInRowPreviewAndPrint(string syntax, string expression)
    {
        var doc = ReportDocument.Open(CounterFields(false));
        var band = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var index = doc.Layout.Sections[band].Objects.ToList().FindIndex(f => f.Name == "DetName");
        var target = new FormatTarget("", doc.Layout.Sections[band].Objects[index].FormatIndex!.Value);
        var saved = doc.SetObjectFormat(new(target, [new("DisplayString", Formula: expression, Syntax: syntax)]));
        var reopened = ReportDocument.Open(saved);
        Assert.Equal("", reopened.PreviewRow("", """{"customer.account_code":"A","customer.name":"Alder"}""").Sections[band].Objects[index].Text);
        Assert.Equal("CopyBirch", reopened.PreviewRow("", """{"customer.account_code":"B","customer.name":"Birch"}""").Sections[band].Objects[index].Text);
        var rows = JsonNode.Parse("""{"rows":[{"customer.account_code":"A","customer.name":"Alder"},{"customer.account_code":"B","customer.name":"Birch"}]}""")!.AsObject();
        var text = await Print(saved, rows);
        Assert.DoesNotContain("Alder", text);
        Assert.Contains("CopyBirch", text);
    }

    [Fact]
    public async Task RepeatingAnInitializerKeepsItsFirstValueThroughoutTheReport()
    {
        var template = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var bytes = Change(template, "", "BasicHello", "Crystal", "String", "BeforeReadingRecords; NumberVar n; n := n+1; \"Start\" & ToText(n,0)");
        bytes = DuplicateField(bytes, "BasicHello", "", "Details", 0, 280);
        var text = await Print(bytes, new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() });
        Assert.Equal(Enumerable.Repeat("Start1", 6), Regex.Matches(text, @"Start\d+").Select(m => m.Value));
    }

    [Fact]
    public async Task RepeatedFieldsShareEachValueInsideEachLinkedChildInvocation()
    {
        var bytes = Change(Report(), "/1", "SharedAccumulate", "Crystal", "String", "WhilePrintingRecords; Shared NumberVar n; n := n+1; \"Visit\" & ToText(n,0)");
        bytes = DuplicateField(bytes, "SharedAccumulate", "/1", "Details", 0, 325);
        var input = Data();
        var parents = input["rows"]!.AsArray();
        parents.Insert(1, parents[0]!.DeepClone());
        var text = await Print(bytes, input);
        Assert.Equal(["Visit1","Visit1","Visit2","Visit2","Visit3","Visit3","Visit4","Visit4","Visit5","Visit5"],
            Regex.Matches(text, @"Visit\d+").Select(m => m.Value));
    }

    [Fact]
    public async Task TwoPlacedFormulasUseTheSameGlobalInAStandaloneReport()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicHello", "Crystal", "String",
            "WhilePrintingRecords; NumberVar visits; visits := visits + 1; \"Visit \" & ToText(visits, 0)");
        report = Change(report, "", "BasicTierLabel", "Basic", "String",
            "WhilePrintingRecords\nGlobal VISITS As Number\nFormula = \"Read \" & ToText(VISITS, 0)");
        var rows = new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() };
        var text = await Print(report, rows);
        Assert.Contains("Visit 1", text);
        Assert.Contains("Read 1", text);
        Assert.Contains("Visit 2", text);
        Assert.Contains("Read 2", text);
    }

    [Theory]
    [InlineData("Basic", "WhilePrintingRecords\nEvaluateAfter({@BasicTierLabel})\nGlobal visits As Number\nFormula = \"Seen \" & ToText(visits, 0)")]
    [InlineData("Crystal", "WhilePrintingRecords; EvaluateAfter({@BasicTierLabel}); NumberVar visits; \"Seen \" & ToText(visits, 0)")]
    public async Task EvaluateAfterRunsTheRightHandWriterBeforeTheLeftHandReaderForEachRecord(string syntax, string source)
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicTierLabel", "Crystal", "String",
            "WhilePrintingRecords; NumberVar visits; visits := visits + 1; \"Set \" & ToText(visits, 0)");
        report = Change(report, "", "BasicHello", syntax, "String", source);
        var doc = ReportDocument.Open(report);
        Assert.Equal(source.Split('\n'), doc.Layout.Scripts.Single(s => s.Name == "BasicHello").Text.Replace("\r\n", "\n").Split('\n'));
        Assert.Contains(doc.PreviewRow("", """{"customer.name":"QA"}""").Diagnostics, d => d.Contains("evaluation order"));
        var text = await Print(report, new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() });
        Assert.Contains("Seen 1", text);
        Assert.Contains("Seen 2", text);
        Assert.DoesNotContain("Seen 0", text);
        Assert.Contains("Set 2", text);
    }

    [Fact]
    public async Task EvaluateAfterReturnsTheAlreadyPrintedValueWithoutRunningItsWriterTwice()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicTierLabel", "Crystal", "String",
            "WhilePrintingRecords; NumberVar visits; visits := visits + 1; \"Set \" & ToText(visits, 0)");
        report = Change(report, "", "BasicHello", "Basic", "String",
            "WhilePrintingRecords\nEvaluateAfter({@BasicTierLabel})\nFormula = \"Got \" & {@BasicTierLabel}");
        var rows = new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() };
        var text = await Print(report, rows);
        Assert.Contains("Got Set 1", text);
        Assert.Contains("Got Set 2", text);
        Assert.DoesNotContain("Got Set 4", text);
    }

    [Fact]
    public async Task ALinkedFieldsFormatWaitsForALaterPlacedFormulaInEachInstance()
    {
        var report = Change(Report(), "/1", "SharedAccumulate", "Crystal", "Number",
            "WhilePrintingRecords; NumberVar visits; Shared NumberVar acc; visits := visits + 1; acc := acc + visits; visits");
        var doc = ReportDocument.Open(report);
        var child = doc.Layout.Subreports.Single();
        var field = child.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SubAmount");
        var target = new FormatTarget(child.Id, field.FormatIndex!.Value);
        const string formula = "WhilePrintingRecords; EvaluateAfter({@SharedAccumulate}); NumberVar visits; \"After \" & ToText(visits,0) & \":\" & ToText(CurrentFieldValue,0)";
        var saved = doc.SetObjectFormat(new(target, [new("DisplayString", Formula: formula, Syntax: "Crystal")]));
        Assert.Equal(formula, ReportDocument.Open(saved).InspectFormat(target).Properties.Single(p => p.Key == "DisplayString").Formula);
        var repeated = Data();
        repeated["rows"]!.AsArray().Insert(1, repeated["rows"]![0]!.DeepClone());
        var text = await Print(saved, repeated);
        Assert.Equal(2, Regex.Matches(text, "After 1:17").Count);
        Assert.Equal(2, Regex.Matches(text, "After 2:29").Count);
        Assert.Contains("After 1:41", text);
    }

    [Fact]
    public void WorkshopRejectsCircularEvaluationOrderBeforeSaving()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicHello", "Crystal", "String",
            "WhilePrintingRecords; EvaluateAfter({@BasicTierLabel}); \"First\"");
        var error = Assert.Throws<ArgumentException>(() => Change(report, "", "BasicTierLabel", "Basic", "String",
            "WhilePrintingRecords\nEvaluateAfter({@BasicHello})\nFormula = \"Second\""));
        Assert.Contains("Circular formula reference", error.Message);
    }

    [Fact]
    public void EvaluateAfterChecksTheFormulaFieldArgument()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var error = Assert.Throws<ArgumentException>(() => Change(original, "", "BasicHello", "Crystal", "String",
            "WhilePrintingRecords; EvaluateAfter({customer.name}); \"Done\""));
        Assert.Contains("takes one formula field", error.Message);
    }

    [Theory]
    [InlineData("Crystal", "BeforeReadingRecords; NumberVar visits; visits := visits + 100; \"Start \" & ToText(visits, 0)")]
    [InlineData("Basic", "BeforeReadingRecords\nGlobal visits As Number\nvisits = visits + 100\nFormula = \"Start \" & ToText(visits, 0)")]
    public async Task BeforeReadingRecordsInitializesOnceEvenWhenItsPrintedFieldComesLater(string syntax, string initializer)
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicTierLabel", syntax, "String", initializer);
        report = Change(report, "", "BasicHello", "Crystal", "String",
            "WhilePrintingRecords; NumberVar visits; visits := visits + 1; \"Visit \" & ToText(visits, 0)");
        var data = new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() };
        var text = await Print(report, data);
        Assert.Contains("Visit 101", text);
        Assert.Contains("Visit 102", text);
        Assert.Equal(data["rows"]!.AsArray().Count, Regex.Matches(text, "Start 100").Count);
    }

    [Fact]
    public async Task PrintTimeFormulaReadsTheCachedResultOfItsBeforeReadingFormula()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicTierLabel", "Crystal", "String",
            "BeforeReadingRecords; NumberVar visits; visits := visits + 100; \"Opening \" & ToText(visits, 0)");
        report = Change(report, "", "BasicHello", "Basic", "String",
            "WhilePrintingRecords\nEvaluateAfter({@BasicTierLabel})\nGlobal visits As Number\nvisits = visits + 1\nFormula = {@BasicTierLabel} & \" Now \" & ToText(visits,0)");
        var text = await Print(report, new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() });
        Assert.Contains("Opening 100 Now 101", text);
        Assert.Contains("Opening 100 Now 102", text);
    }

    [Fact]
    public async Task BeforeReadingRecordsInitializesEachLinkedInvocationWithItsOwnParameter()
    {
        var report = Change(Report(), "/1", "SharedAccumulate", "Crystal", "Number",
            "BeforeReadingRecords; NumberVar visits; visits := visits + 10 * {?Pm-customer.customer_id}; visits");
        var data = Data();
        var rows = data["rows"]!.AsArray();
        rows.Insert(1, rows[0]!.DeepClone());
        var text = await Print(report, data);
        Assert.Equal(2, Regex.Matches(text, @"11 17\.00 10\.00").Count);
        Assert.Equal(2, Regex.Matches(text, @"12 29\.00 10\.00").Count);
        Assert.Contains("21 41.00 20.00", text);
    }

    [Theory]
    [InlineData("Crystal", "BeforeReadingRecords; Shared NumberVar acc; acc")]
    [InlineData("Crystal", "WhileReadingRecords; Shared NumberVar acc; acc")]
    [InlineData("Basic", "BeforeReadingRecords\nShared acc As Number\nFormula = acc")]
    [InlineData("Basic", "WhileReadingRecords\nShared acc As Number\nFormula = acc")]
    public void FormulaWorkshopRejectsSharedVariablesBeforePrintTime(string syntax, string source)
    {
        var error = Assert.Throws<ArgumentException>(() => Change(Report(), "/1", "SharedAccumulate", syntax, "Number", source));
        Assert.Contains("shared variable can only be used while printing", error.Message);
    }

    [Fact]
    public async Task EarlyFormulaReferencesRunInDependencyOrderAndWorkOnTheEmptyDetailPass()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicHello", "Basic", "String", "BeforeReadingRecords\nFormula = \"First \" & {@BasicTierLabel}");
        report = Change(report, "", "BasicTierLabel", "Crystal", "String", "BeforeReadingRecords; NumberVar visits; visits := visits + 1; \"Start \" & ToText(visits, 0)");
        var text = await Print(report, new JsonObject { ["rows"] = new JsonArray() });
        Assert.Contains("First Start 1", text);
    }

    [Fact]
    public async Task BeforeReadingCannotWaitForAPrintTimeFormula()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicHello", "Crystal", "String", "BeforeReadingRecords; EvaluateAfter({@BasicTierLabel}); \"early\"");
        report = Change(report, "", "BasicTierLabel", "Crystal", "String", "WhilePrintingRecords; \"late\"");
        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new { rows = new[] { new { name = "Row" } } }));
        Assert.Contains(result.Warnings, w => w.Contains("cannot wait for a print-time formula", StringComparison.Ordinal));
        var error = Assert.Throws<ArgumentException>(() => Change(report, "", "BasicTierLabel", "Crystal", "String",
            "BeforeReadingRecords; EvaluateAfter({@BasicHello}); \"cycle\""));
        Assert.Contains("Circular", error.Message);
    }

    [Theory]
    [InlineData("Crystal", "WhilePrintingRecords; NumberVar n; n := n + 1; \"R\" & ToText(RecordNumber, 0) & (If OnFirstRecord Then \"F\" Else \"-\") & (If OnLastRecord Then \"L\" Else \"-\") & ToText(n, 0)")]
    [InlineData("Basic", "WhilePrintingRecords\nGlobal n As Number\nn = n + 1\nFormula = \"R\" & ToText(RecordNumber, 0) & IIf(OnFirstRecord, \"F\", \"-\") & IIf(OnLastRecord, \"L\", \"-\") & ToText(n, 0)")]
    public async Task PrintRecordFunctionsFollowTheSelectedAndSortedRows(string syntax, string source)
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var doc = ReportDocument.Open(Change(original, "", "BasicHello", syntax, "String", source));
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        doc = ReportDocument.Open(doc.SetScript(new("", selection.Name, "Crystal", "Boolean", "{customer.name} <> \"Drop\"")
            { Ordinal = selection.Ordinal, Kind = selection.Kind }));
        var report = doc.InsertGroup(new("", "customer.tier", "Descending"));
        var data = JsonNode.Parse("""{"rows":[{"name":"Drop","tier":"X"},{"name":"Cedar","tier":"A"},{"name":"Alder","tier":"Z"},{"name":"Birch","tier":"Z"}]}""")!.AsObject();
        string printed = await Print(report, data);
        Assert.Matches(@"Alder[^\n]*R1F-1", printed);
        Assert.Matches(@"Birch[^\n]*R2--2", printed);
        Assert.Matches(@"Cedar[^\n]*R3-L3", printed);
        Assert.DoesNotContain("Drop", printed);
    }

    [Theory]
    [InlineData("Crystal", "WhilePrintingRecords; NumberVar visits; visits := visits + 1; \"Empty record \" & ToText(RecordNumber,0)")]
    [InlineData("Basic", "Formula = \"Empty record \" & ToText(RecordNumber,0)")]
    public async Task EmptyReportsPrintRecordNumberOne(string syntax, string source)
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicHello", syntax, "String", source);
        var text = await Print(report, new JsonObject { ["rows"] = new JsonArray() });
        Assert.Contains("Empty record 1", text);
    }

    [Theory]
    [InlineData("Crystal", "WhilePrintingRecords; NumberVar n; n := n + 1; \"G\" & ToText(GroupNumber,0) & \"R\" & ToText(n,0)")]
    [InlineData("Basic", "WhilePrintingRecords\nGlobal n As Number\nn = n + 1\nFormula = \"G\" & ToText(GroupNumber,0) & \"R\" & ToText(n,0)")]
    public async Task GroupNumbersFollowSelectedSortedGroupsAndCountNullAsOneGroup(string syntax, string code)
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var doc = ReportDocument.Open(Change(source, "", "BasicHello", syntax, "String", code));
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        doc = ReportDocument.Open(doc.SetScript(new("", selection.Name, "Crystal", "Boolean", "{customer.name} <> \"Drop\"")
            { Ordinal = selection.Ordinal, Kind = selection.Kind }));
        var grouped = doc.InsertGroup(new("", "customer.tier", "Descending"));
        var rows = JsonNode.Parse("""
            {"rows":[{"name":"Ash","tier":"Bronze"},{"name":"Drop","tier":"Top"},
              {"name":"Birch","tier":"Gold"},{"name":"Cedar","tier":"Bronze"},
              {"name":"Dahlia","tier":"Silver"},{"name":"Elm","tier":null},{"name":"Fir","tier":null}]}
            """)!.AsObject();
        var printed = await Print(grouped, rows);
        Assert.DoesNotContain("Drop", printed);
        Assert.Equal(new[] { "G1R1", "G2R2", "G3R3", "G3R4", "G4R5", "G4R6" },
            Regex.Matches(printed, @"G\d+R\d+").Select(m => m.Value));
    }

    [Theory]
    [InlineData("Crystal", "WhilePrintingRecords; NumberVar n; n := n + 1; \"T\" & GroupName({customer.tier}) & ToText(n,0)")]
    [InlineData("Basic", "WhilePrintingRecords\nGlobal n As Number\nn = n + 1\nFormula = \"T\" & GroupName({customer.tier}) & ToText(n,0)")]
    public async Task ScriptsReadGroupCaptionsInSelectedPrintOrder(string syntax, string code)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var doc = ReportDocument.Open(Change(bytes, "", "BasicHello", syntax, "String", code));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.tier", "Descending")));
        var rule = doc.Layout.Scripts.Single(s => s.Kind == "Group selection");
        var report = doc.SetScript(new("", rule.Name, "Crystal", "Boolean", """GroupName({customer.tier}) <> "Hide" """)
            { Kind = rule.Kind, Ordinal = rule.Ordinal });
        var data = JsonNode.Parse("""{"rows":[{"name":"Ash","tier":"Bronze"},{"name":"Elm","tier":null},{"name":"Drop","tier":"Hide"},{"name":"Cedar","tier":"Silver"},{"name":"Beech","tier":"Bronze"}]}""")!.AsObject();
        var text = await Print(report, data);
        Assert.DoesNotContain("Drop", text);
        Assert.Equal(new[] { "TSilver1", "TBronze2", "TBronze3", "T4" },
            Regex.Matches(text, @"T(?:Silver|Bronze)?\d+").Select(m => m.Value));
    }

    // GroupName of a number group is text in the machine's culture ("94,0" under nb-NO and de-DE). ToNumber
    // reads it back in that culture, so the section formula hides the 85 group in every culture.
    [Fact, Culture("en-US")]
    public Task FormulaGroupAndDatabaseGroupHaveSeparateNamesInSectionAndObjectScripts() => FormulaAndDatabaseGroupNames(@"\.");

    [Fact, Culture("nb-NO")]
    public Task NorwegianFormulaGroupNameReadsBackAsItsNumber() => FormulaAndDatabaseGroupNames(",");

    [Fact, Culture("de-DE")]
    public Task GermanFormulaGroupNameReadsBackAsItsNumber() => FormulaAndDatabaseGroupNames(",");

    private async Task FormulaAndDatabaseGroupNames(string decimalPoint)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CarrierScorecard.rpt"));
        var doc = ReportDocument.Open(ReportDocument.Open(bytes).InsertGroup(new("", "@TargetPct", "Descending")));
        int detail = doc.Layout.Sections.Select(s => s.Name).ToList().IndexOf("Details");
        doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: detail), [new("SectionSuppress", Formula: """ToNumber(GroupName({@TargetPct})) = 85 """)])));
        doc = ReportDocument.Open(doc.SetScript(new("", "BothNames", "Crystal", "String",
            """WhilePrintingRecords; NumberVar n; n := n + 1; "G[" & GroupName({carrier.name}) & "/" & GroupName({@TargetPct}) & "]" """)));
        var file = doc.InsertControl(new("", detail, "Field", "Group names", new(0, 340, 5400, 240))
            { BindingKind = "Formula", Binding = "@BothNames" });
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "FormulaScorecards.json")))!.AsObject();
        var text = await Print(file, data, ChartWarningTests.ScorecardWarnings);
        Assert.Matches(@"G\[Apex Freight/94(?:" + decimalPoint + @"0+)?\]", text);
        Assert.DoesNotMatch(@"/85(?:[.,]0+)?\]", text);
    }

    // GroupName of a monthly group names the month in the machine's language ("januar - 2026" under nb-NO,
    // "Januar - 2026" under de-DE). IsDate and CDate read it back in that language. SP40 names months in
    // the thread locale's language too, but its GroupName and IsDate there are unmeasured.
    [Fact, Culture("en-US")]
    public Task MonthlyGroupCaptionsUseThePeriodAndAreConvertibleToItsFirstDate() => MonthlyGroupCaptions("January");

    [Fact, Culture("nb-NO")]
    public Task NorwegianMonthlyGroupCaptionsAreConvertibleToTheirFirstDate() => MonthlyGroupCaptions("januar");

    [Fact, Culture("de-DE")]
    public Task GermanMonthlyGroupCaptionsAreConvertibleToTheirFirstDate() => MonthlyGroupCaptions("Januar");

    private async Task MonthlyGroupCaptions(string january)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CarrierScorecard.rpt"));
        var doc = ReportDocument.Open(ReportDocument.Open(bytes).InsertGroup(new("", "carrier_scorecard.period_month", "Descending") { Interval = "Monthly" }));
        int detail = doc.Layout.Sections.Select(s => s.Name).ToList().IndexOf("Details");
        const string code = "WhilePrintingRecords\nDim s As String\ns = GroupName({carrier_scorecard.period_month}, \"monthly\")\nIf IsDate(s) Then\n Formula = s & \"/\" & ToText(CDate(s), \"yyyy-MM-dd\")\nElse\n Formula = \"Bad month: \" & s\nEnd If";
        doc = ReportDocument.Open(doc.SetScript(new("", "MonthName", "Basic", "String", code)));
        var file = doc.InsertControl(new("", detail, "Field", "Month caption", new(0, 340, 5400, 240)) { BindingKind = "Formula", Binding = "@MonthName" });
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "DateScorecards.json")))!.AsObject();
        string text = await Print(file, data, ChartWarningTests.ScorecardWarnings);
        Assert.Contains(january + " - 2026/2026-01-01", text);
        Assert.Equal(3, Regex.Matches(text, january + " - 2025/2025-01-01").Count);
        Assert.DoesNotContain("Bad month", text);
    }

    [Theory]
    [InlineData("GroupNumber Mod 2 = 1")]
    [InlineData("{@OddGroup}")]
    [InlineData("GroupNumber Mod 2 = 1 And Count({customer.name}, {customer.tier}) >= 1")]
    public async Task GroupNumberSelectionUsesTheWholeSortedGroupAfterRecordSelection(string predicate)
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var doc = ReportDocument.Open(ReportDocument.Open(source).InsertGroup(new("", "customer.tier", "Descending")));
        doc = ReportDocument.Open(doc.SetScript(new("", "OddGroup", "Basic", "Boolean", "Formula = GroupNumber Mod 2 = 1")));
        foreach (var (kind, sourceText) in new[] { ("Record selection", "{customer.name} <> \"Drop\""), ("Group selection", predicate) })
        {
            var slot = doc.Layout.Scripts.Single(s => s.Kind == kind);
            doc = ReportDocument.Open(doc.SetScript(new("", slot.Name, "Crystal", "Boolean", sourceText) { Ordinal = slot.Ordinal, Kind = kind }));
        }
        var rows = JsonNode.Parse("""{"rows":[{"name":"Ash","tier":"Bronze"},{"name":"Drop","tier":"Top"},{"name":"Birch","tier":"Gold"},{"name":"Cedar","tier":"Bronze"},{"name":"Dahlia","tier":"Silver"},{"name":"Elm","tier":null}]}""")!.AsObject();
        string printed = await Print(doc.SaveDesign(new()), rows);
        foreach (string kept in new[] { "Ash", "Cedar", "Dahlia" }) Assert.Contains(kept, printed);
        foreach (string excluded in new[] { "Drop", "Birch", "Elm" }) Assert.DoesNotContain(excluded, printed);
    }

    [Fact]
    public async Task NestedGroupNumbersFollowTheContainingHeaderAndCompositeDetailKey()
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var doc = ReportDocument.Open(Change(source, "", "BasicHello", "Crystal", "String", "\"DetailG\" & ToText(GroupNumber,0)"));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.tier", "Ascending")));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.account_code", "Ascending")));
        foreach (var (section, name) in new[] { ("Group header 0", "Outer"), ("Group header 1", "Inner") })
        {
            doc = ReportDocument.Open(doc.SetScript(new("", name, "Basic", "String", $"Formula = \"{name}G\" & ToText(GroupNumber,0)")));
            int index = doc.Layout.Sections.Select(s => s.Name).ToList().IndexOf(section);
            doc = ReportDocument.Open(doc.InsertControl(new("", index, "Field", name + "Number", new(2800, 0, 2000, 240))
                { BindingKind = "Formula", Binding = "@" + name }));
        }
        var rows = JsonNode.Parse("""{"rows":[{"name":"Ash","tier":"A","account_code":"Y"},{"name":"Beech","tier":"B","account_code":"X"},{"name":"Cedar","tier":"A","account_code":"X"},{"name":"Dogwood","tier":"A","account_code":"Y"}]}""")!.AsObject();
        var printed = await Print(doc.SaveDesign(new()), rows);
        Assert.Equal(new[] { "DetailG1", "DetailG2", "DetailG2", "DetailG3" }, Regex.Matches(printed, @"DetailG\d+").Select(m => m.Value));
        Assert.Equal(new[] { "OuterG1", "OuterG2" }, Regex.Matches(printed, @"OuterG\d+").Select(m => m.Value));
        Assert.Equal(new[] { "InnerG1", "InnerG2", "InnerG3" }, Regex.Matches(printed, @"InnerG\d+").Select(m => m.Value));
    }

    [Fact]
    public async Task GrowingGroupNumberConditionsUseTheSelectedGroupBeforePagination()
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var doc = ReportDocument.Open(ReportDocument.Open(source).InsertGroup(new("", "customer.tier", "Descending")));
        var field = doc.Layout.Sections.Single(s => s.Name == "Details").Objects.Single(o => o.Name == "DetName");
        var report = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value),
            [new("CanGrow","true"), new("Suppress", Formula:"GroupNumber = 2 Or (GroupNumber = 3 And NextIsNull({customer.name}))")]));
        var rows = JsonNode.Parse("""{"rows":[{"name":"Alder","tier":"A"},{"name":"Birch","tier":"B"},{"name":"Cedar","tier":"C"}]}""")!.AsObject();
        var printed = await Print(report, rows);
        Assert.Contains("Cedar", printed);
        Assert.DoesNotContain("Birch", printed);
        Assert.DoesNotContain("Alder", printed);
    }

    [Fact]
    public async Task GroupNumberWithoutAPrintedGroupIsZeroAndRowPreviewNeedsGroupOrder()
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        const string code = "\"Group\" & ToText(GroupNumber,0)";
        var bytes = Change(source, "", "BasicHello", "Crystal", "String", code);
        var report = ReportDocument.Open(bytes);
        Assert.Contains(report.PreviewRow("", """{"customer.name":"Alder"}""").Diagnostics,
            warning => warning.Contains("group order", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Group0", await Print(bytes, JsonNode.Parse("""{"rows":[{"name":"Alder"}]}""")!.AsObject()));
        var grouped = report.InsertGroup(new("", "customer.tier", "Ascending"));
        Assert.Contains("Group0", await Print(grouped, JsonNode.Parse("""{"rows":[]}""")!.AsObject()));
    }

    [Fact]
    public async Task RepeatedRecordNumbersAlsoPrintWhenSelectionDropsEveryRow()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var doc = ReportDocument.Open(Change(original, "", "BasicHello", "Crystal", "String", "\"TagR\" & ToText(RecordNumber, 0)"));
        int detail = doc.Layout.Sections.Select(s => s.Name).ToList().IndexOf("Details");
        doc = ReportDocument.Open(doc.InsertControl(new("", detail, "Field", "SecondNumber", new(90, 250, 1300, 240))
            { BindingKind = "Formula", Binding = "@BasicHello" }));
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        var report = doc.SetScript(new("", selection.Name, "Crystal", "Boolean", "{customer.name} <> \"Drop\"")
            { Ordinal = selection.Ordinal, Kind = selection.Kind });
        var selected = JsonNode.Parse("""{"rows":[{"name":"Alder"},{"name":"Birch"}]}""")!.AsObject();
        var text = await Print(report, selected);
        Assert.Equal(2, Regex.Matches(text, "TagR1").Count);
        Assert.Equal(2, Regex.Matches(text, "TagR2").Count);
        var excluded = JsonNode.Parse("""{"rows":[{"name":"Drop"}]}""")!.AsObject();
        text = await Print(report, excluded);
        Assert.Equal(2, Regex.Matches(text, "TagR1").Count);
        Assert.DoesNotContain("Drop", text);
    }

    [Fact]
    public async Task ReportFooterReadsTheLastSelectedRecord()
    {
        var report = Change(Report(), "", "SharedRead", "Basic", "Number",
            "WhilePrintingRecords\nShared acc As Number\nFormula = acc + IIf(OnLastRecord, RecordNumber, 0)");
        var text = await Print(report, Data());
        Assert.Contains("89.00", text);
    }

    [Theory]
    [InlineData("Crystal", "WhilePrintingRecords; NumberVar n; n := n + 1; ToText(n,0) & (If PreviousIsNull({customer.name}) Then \"start\" Else Previous({customer.name})) & \"/\" & (If NextIsNull({customer.name}) Then \"end\" Else Next({customer.name}))")]
    [InlineData("Basic", "WhilePrintingRecords\nGlobal n As Number\nn = n + 1\nFormula = ToText(n,0) & IIf(PreviousIsNull({customer.name}), \"start\", PreviousValue({customer.name})) & \"/\" & IIf(NextIsNull({customer.name}), \"end\", NextValue({customer.name}))")]
    public async Task NeighboringFieldsFollowSortedSelectedRecordsAcrossGroups(string syntax, string source)
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var doc = ReportDocument.Open(Change(original, "", "BasicHello", syntax, "String", source));
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        doc = ReportDocument.Open(doc.SetScript(new("", selection.Name, "Crystal", "Boolean", "{customer.name} <> \"Drop\"")
            { Ordinal = selection.Ordinal, Kind = selection.Kind }));
        var report = doc.InsertGroup(new("", "customer.tier", "Descending"));
        var data = JsonNode.Parse("""{"rows":[{"name":"Drop","tier":"X"},{"name":"Cedar","tier":"A"},{"name":"Alder","tier":"Z"},{"name":"Birch","tier":"Z"}]}""")!.AsObject();
        string text = await Print(report, data);
        Assert.Matches(@"Alder[^\n]*1start/Birch", text);
        Assert.Matches(@"Birch[^\n]*2Alder/Cedar", text);
        Assert.Matches(@"Cedar[^\n]*3Birch/end", text);
        Assert.DoesNotContain("Drop", text);
        var empty = await Print(report, new JsonObject { ["rows"] = new JsonArray() });
        Assert.Contains("1start/end", empty);
    }

    [Fact]
    public async Task NeighborNullChecksSeeDatabaseNullsAndPreserveZero()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var field = doc.Layout.Sections.Single(s => s.Name == "Details").Objects.Single(o => o.Name == "DetName");
        byte[] report = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value),
            [new("Suppress", Formula: "Formula = NextIsNull({customer.credit_limit})", Syntax: "Basic")]));
        var rows = JsonNode.Parse("""{"rows":[{"name":"Alder","credit_limit":1},{"name":"Beech","credit_limit":null},{"name":"Cedar","credit_limit":5},{"name":"Dogwood","credit_limit":0}]}""")!.AsObject();
        var text = await Print(report, rows);
        Assert.DoesNotContain("Alder", text);
        Assert.Contains("Beech", text);
        Assert.Contains("Cedar", text);
        Assert.DoesNotContain("Dogwood", text);
    }

    [Theory]
    [InlineData("sku")]
    [InlineData("name")]
    public async Task AFormatEditorNeighborCheckCanInspectABlobWithoutDisplayingIt(string column)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt")));
        var field = doc.Layout.Sections.Single(s => s.Name == "Details").Objects.Single(o => o.Binding == "product." + column);
        var report = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("Suppress", Formula: "NextIsNull({product.image})")]));
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedProducts.json")))!.AsObject();
        var products = data["tables"]!["product"]!.AsArray();
        products[0]![column] = "ItemAlpha";
        products[1]![column] = "ItemBeta";
        var text = await Print(report, data);
        Assert.Contains("ItemAlpha", text);
        Assert.DoesNotContain("ItemBeta", text);
        products[1]!["image"] = null;
        Assert.DoesNotContain("ItemAlpha", await Print(report, data));
    }

    [Theory]
    [InlineData("Crystal", "WhilePrintingRecords; PreviousIsNull({customer.credit_limit})")]
    [InlineData("Basic", "Formula = Not NextIsNull({customer.credit_limit}) And RecordNumber Mod 2 = 1")]
    public async Task SuppressingAGrowingFieldMeasuresOnlyTheVisibleText(string syntax, string condition)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var field = doc.Layout.Sections.Single(s => s.Name == "Details").Objects.Single(o => o.Name == "DetName");
        var target = new FormatTarget("", field.FormatIndex!.Value);
        var growing = doc.SetObjectFormat(new(target, [new("CanGrow", "true"), new("Width", "1050")]));
        var suppressed = ReportDocument.Open(growing).SetObjectFormat(new(target, [new("Suppress", Formula: condition, Syntax: syntax)]));
        string longName = string.Join("\r\n", Enumerable.Repeat("Hiddenword", 8));
        var shortResult = await Locate(suppressed, "Hiddenword");
        var longResult = await Locate(suppressed, longName);
        var visible = await Locate(growing, longName);
        Assert.False(shortResult.FirstVisible);
        Assert.False(longResult.FirstVisible);
        Assert.True(visible.FirstVisible);
        Assert.Equal(shortResult.Page, longResult.Page);
        Assert.Equal(shortResult.Y, longResult.Y, 2);
        Assert.True(visible.Page > longResult.Page || visible.Y < longResult.Y - 20);

        async Task<(int Page, double Y, bool FirstVisible)> Locate(byte[] bytes, string first)
        {
            JsonObject rows = new() { ["rows"] = new JsonArray(new JsonObject { ["name"] = first, ["credit_limit"] = 2 },
                new JsonObject { ["name"] = "Tailrow", ["credit_limit"] = 4 }) };
            var result = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(rows));
            Assert.Empty(result.Warnings);
            using var pdf = PdfDocument.Open(result.Pdf);
            var words = pdf.GetPages().SelectMany(p => p.GetWords().Select(w => (p.Number, Word: w))).ToArray();
            var last = words.Single(item => item.Word.Text == "Tailrow");
            return (last.Number, last.Word.BoundingBox.Bottom, words.Any(item => item.Word.Text == "Hiddenword"));
        }
    }

    [Theory]
    [InlineData("Crystal", "If PreviousIsNull({customer.credit_limit}) Then 24 Else 8")]
    [InlineData("Crystal", "If {customer.credit_limit} < 25 Then 24 Else 8")]
    [InlineData("Basic", "Formula = IIf({customer.credit_limit} = 20, 24, 8)")]
    [InlineData("Basic", "Dim credit As Number\ncredit = {customer.credit_limit}\nFormula = 56 - credit * 1.6")]
    [InlineData("Basic", "Formula = IIf(OnFirstRecord And Not OnLastRecord, 24, 8)")]
    [InlineData("Basic", "WhilePrintingRecords\nIf RecordNumber = 1 Then\nFormula = 24\nElse\nFormula = 8\nEnd If")]
    public async Task AConditionalFontSizeMeasuresAGrowingFieldBeforeTheFollowingRecord(string syntax, string condition)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var target = new FormatTarget("", doc.Layout.Sections.Single(s => s.Name == "Details").Objects.Single(o => o.Name == "DetName").FormatIndex!.Value);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("CanGrow", "true"), new("Width", "1980")])));
        var large = await Locate(doc.SetObjectFormat(new(target, [new("FontSize", "24")])));
        var small = await Locate(doc.SetObjectFormat(new(target, [new("FontSize", "8")])));
        var conditional = await Locate(doc.SetObjectFormat(new(target, [new("FontSize", Formula: condition, Syntax: syntax)])));
        Assert.Equal(large.FirstSize, conditional.FirstSize, 2);
        Assert.Equal(small.LastSize, conditional.LastSize, 2);
        Assert.True(conditional.FirstSize > conditional.LastSize * 2);
        // Use the independent formula-field column as the baseline for the next row.
        Assert.Equal(large.NextBaseline, conditional.NextBaseline, 2);
        Assert.True(conditional.NextBaseline < small.NextBaseline - 10);

        async Task<(double FirstSize, double LastSize, double NextBaseline)> Locate(byte[] report)
        {
            var rows = new JsonObject { ["rows"] = new JsonArray(
                new JsonObject { ["name"] = "Startrow\r\nSecond\r\nThird", ["credit_limit"] = 20 },
                new JsonObject { ["name"] = "Tailrow", ["credit_limit"] = 30 }) };
            var rendered = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(rows));
            Assert.Empty(rendered.Warnings);
            using var pdf = PdfDocument.Open(rendered.Pdf);
            var words = pdf.GetPage(1).GetWords().ToArray();
            var first = words.Single(w => w.Text == "Startrow");
            var last = words.Single(w => w.Text == "Tailrow");
            var baseline = words.Where(w => w.BoundingBox.Left > 150 && Math.Abs(w.BoundingBox.Bottom - last.BoundingBox.Bottom) < 18)
                .Max(w => w.BoundingBox.Bottom);
            return (first.Letters[0].PointSize, last.Letters[0].PointSize, baseline);
        }
    }

    [Theory]
    [InlineData(false, "1")]
    [InlineData(true, "1")]
    [InlineData(true, "2")]
    [InlineData(true, "3")]
    [InlineData(true, "4")]
    public async Task ConditionalTypefaceAndSizeShareTheSameGrowingRowMetrics(bool chooseSize, string alignment)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var target = new FormatTarget("", doc.Layout.Sections.Single(s => s.Name == "Details").Objects.Single(o => o.Name == "DetName").FormatIndex!.Value);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("CanGrow", "true"), new("Width", "2050"), new("FontSize", "18"), new("Alignment", alignment)])));
        List<PropertyEdit> rules = [
            new("FontName", Formula: "If {customer.credit_limit} > 0 Then \"Courier New\" Else \"Arial\""),
            new("FontStyle", Formula: "Formula = IIf({customer.credit_limit} > 0, crBoldItalic, crRegular)", Syntax: "Basic")
        ];
        if (chooseSize) rules.Add(new("FontSize", Formula: "{customer.credit_limit}"));
        var staticReport = doc.SetObjectFormat(new(target, [new("FontName", "Courier New"), new("FontSize", chooseSize ? "24" : "18"),
            new("FontStyle", "3")]));
        var conditionalReport = doc.SetObjectFormat(new(target, rules));
        var data = new JsonObject { ["rows"] = new JsonArray(new JsonObject { ["name"] = "Tallrow\r\nSecond\r\nThird\r\nAsh Bee Cat", ["credit_limit"] = 24 },
            new JsonObject { ["name"] = "Tailrow", ["credit_limit"] = 24 }) };
        var output = await Task.WhenAll(new[] { staticReport, conditionalReport }.Select(bytes =>
            PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(data))));
        Assert.All(output, report => Assert.Empty(report.Warnings));
        using var reference = PdfDocument.Open(output[0].Pdf);
        using var actual = PdfDocument.Open(output[1].Pdf);
        foreach (string text in new[] { "Tallrow", "Second", "Third", "Ash", "Bee", "Cat", "Tailrow" })
        {
            var expected = reference.GetPage(1).GetWords().Single(w => w.Text == text);
            var word = actual.GetPage(1).GetWords().Single(w => w.Text == text);
            Assert.Equal(expected.Letters[0].FontName, word.Letters[0].FontName);
            Assert.Equal(expected.Letters[0].PointSize, word.Letters[0].PointSize, 2);
            Assert.Equal(expected.BoundingBox.Left, word.BoundingBox.Left, 2);
            Assert.Equal(expected.BoundingBox.Bottom, word.BoundingBox.Bottom, 2);
        }
    }

    [Fact]
    public async Task TheLineLimitUsesThePointSizeChosenForEachRecord()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var target = new FormatTarget("", doc.Layout.Sections.Single(s => s.Name == "Details").Objects.Single(o => o.Name == "DetName").FormatIndex!.Value);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("CanGrow", "true"), new("Width", "1400"), new("MaxLines", "2")])));
        string[] first = ["Axe", "Bay", "Cat", "Dew", "Elk", "Fig", "Gum", "Hen", "Ink", "Jug"];
        string[] second = ["Oak", "Pea", "Rye", "Sun", "Tar", "Urn", "Van", "Wax", "Yam", "Zed"];
        var large = await Words(new("FontSize", "24"));
        var small = await Words(new("FontSize", "8"));
        var conditional = await Words(new("FontSize", Formula: "If OnFirstRecord Then 24 Else 8"));
        Assert.True(first.Count(large.Contains) > 0 && first.Count(large.Contains) < first.Count(small.Contains));
        Assert.Equal(first.Where(large.Contains), first.Where(conditional.Contains));
        Assert.Equal(second.Where(small.Contains), second.Where(conditional.Contains));

        async Task<HashSet<string>> Words(PropertyEdit size)
        {
            var report = doc.SetObjectFormat(new(target, [size]));
            var rows = new JsonObject { ["rows"] = new JsonArray(new JsonObject { ["name"] = string.Join(" ", first) },
                new JsonObject { ["name"] = string.Join(" ", second) }) };
            var rendered = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(rows));
            Assert.Empty(rendered.Warnings);
            using var pdf = PdfDocument.Open(rendered.Pdf);
            return pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text).ToHashSet();
        }
    }

    [Fact]
    public void NeighborOperatorsNeedARealFieldAndAReportPrintPosition()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicHello", "Crystal", "String", "If NextIsNull({customer.name}) Then \"End\" Else Next({customer.name})");
        var preview = ReportDocument.Open(report).PreviewRow("", """{"customer.name":"Alder"}""");
        Assert.Contains(preview.Diagnostics, m => m.Contains("neighboring records"));
        var invalid = Assert.Throws<ArgumentException>(() => Change(report, "", "BasicHello", "Crystal", "String", "Previous(\"constant\")"));
        Assert.Contains("database or formula field", invalid.Message);
        var dialect = Assert.Throws<ArgumentException>(() => Change(report, "", "BasicHello", "Basic", "String", "Formula = Previous({customer.name})"));
        Assert.Contains("PreviousValue", dialect.Message);
    }

    [Fact]
    public async Task NeighboringInvoicesStayInsideTheLinkedSubreportInstance()
    {
        byte[] report = Change(Report(), "/1", "SharedAccumulate", "Basic", "Number",
            "WhilePrintingRecords\nGlobal visit As Number\nvisit = visit + 1\nFormula = visit * 10000 + IIf(PreviousIsNull({invoice.amount_gross}), 0, PreviousValue({invoice.amount_gross})) * 100 + IIf(NextIsNull({invoice.amount_gross}), 0, NextValue({invoice.amount_gross}))");
        string text = await Print(report, Data());
        Assert.Matches(@"11 17\.00 10,?029\.00", text);
        Assert.Matches(@"12 29\.00 21,?700\.00", text);
        Assert.Matches(@"21 41\.00 10,?000\.00", text);
    }

    [Fact]
    public async Task NeighboringFormulasKeepTheirFieldTypeAndTheCurrentValue()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicTierLabel", "Crystal", "Number", "{customer.credit_limit} * 2");
        report = Change(report, "", "BasicHello", "Crystal", "String",
            "WhilePrintingRecords; \"Total \" & ToText({customer.credit_limit} + (If NextIsNull({@BasicTierLabel}) Then 0 Else Next({@BasicTierLabel})),0)");
        var rows = JsonNode.Parse("""{"rows":[{"name":"Alder","credit_limit":2},{"name":"Beech","credit_limit":4}]}""")!.AsObject();
        string text = await Print(report, rows);
        Assert.Matches(@"Alder[^\n]*Total 10", text);
        Assert.Matches(@"Beech[^\n]*Total 4", text);
    }

    [Fact]
    public async Task AdjacentRecordsCrossAPhysicalPageBreak()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicHello", "Crystal", "String",
            "WhilePrintingRecords; (If PreviousIsNull({customer.credit_limit}) Then \"x\" Else ToText(Previous({customer.credit_limit}),0)) & \"/\" & (If NextIsNull({customer.credit_limit}) Then \"x\" Else ToText(Next({customer.credit_limit}),0))");
        var rows = JsonSerializer.SerializeToElement(new { rows = Enumerable.Range(1, 75).Select(i => new { name = $"Shop{i:000}", tier = "A", credit_limit = i }) });
        var result = await PrintedReport.RenderAsync(report, rows);
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        var pages = pdf.GetPages().Select(p => ContentOrderTextExtractor.GetText(p)).ToArray();
        var lastOnFirst = int.Parse(Regex.Matches(pages[0], @"Shop(\d{3})")[^1].Groups[1].Value);
        Assert.Matches($@"Shop{lastOnFirst:000}[^\n]*{lastOnFirst - 1}/{lastOnFirst + 1}", pages[0]);
        Assert.Matches($@"Shop{lastOnFirst + 1:000}[^\n]*{lastOnFirst}/{lastOnFirst + 2}", pages[1]);
    }

    [Fact]
    public async Task PrintRecordFunctionsRestartForEachLinkedSubreport()
    {
        var report = Change(Report(), "/1", "SharedAccumulate", "Basic", "Number",
            "WhilePrintingRecords\nGlobal visits As Number\nvisits = visits + 1\nFormula = visits * 1000 + RecordNumber * 100 + IIf(OnFirstRecord, 10, 0) + IIf(OnLastRecord, 1, 0)");
        var printed = await Print(report, Data());
        Assert.Matches(@"11 17\.00 1,?110\.00", printed);
        Assert.Matches(@"12 29\.00 2,?201\.00", printed);
        Assert.Matches(@"21 41\.00 1,?111\.00", printed);
    }

    [Fact]
    public async Task AFormatEditorConditionCanHideTheFirstAndLastRecords()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt")));
        var field = doc.Layout.Sections.Single(s => s.Name == "Details").Objects.Single(o => o.Binding?.EndsWith(".CustomerName") == true);
        var report = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [
            new("Suppress", Formula: "Formula = OnFirstRecord Or OnLastRecord", Syntax: "Basic")]));
        var data = JsonNode.Parse("""{"rows":[{"CustomerName":"Alder"},{"CustomerName":"Beech"},{"CustomerName":"Cedar"}]}""")!.AsObject();
        var text = await Print(report, data);
        Assert.DoesNotContain("Alder", text);
        Assert.Contains("Beech", text);
        Assert.DoesNotContain("Cedar", text);
    }

    private static JsonElement PageRows(int count) => JsonSerializer.SerializeToElement(new
    {
        rows = Enumerable.Range(1, count).Select(i => new { name = $"Shop{i:000}", tier = i <= 65 ? "A" : "B", credit_limit = 999 })
    });

    [Theory]
    [InlineData("Crystal", "WhilePrintingRecords; NumberVar visits; visits := visits + 1; PageNofM & \" row \" & ToText(visits, 0)")]
    [InlineData("Basic", "WhilePrintingRecords\nGlobal visits As Number\nvisits = visits + 1\nFormula = \"Page \" & ToText(PageNumber, 0) & \" of \" & ToText(TotalPageCount, 0) & \" row \" & ToText(visits, 0)")]
    public async Task GlobalScriptsUseTheFinalPageOfEachPrintedRow(string dialect, string source)
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicHello", dialect, "String", source);
        var result = await PrintedReport.RenderAsync(report, PageRows(75));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        string first = ContentOrderTextExtractor.GetText(pdf.GetPage(1)), last = ContentOrderTextExtractor.GetText(pdf.GetPage(2));
        Assert.Contains("Page 1 of 2 row 1", first);
        Assert.DoesNotContain("Page 2 of 2", first);
        Assert.Contains("Page 2 of 2 row 75", last);
        Assert.DoesNotContain("Page 1 of 2", last);
    }

    [Fact]
    public async Task LocalBasicLoopWaitsForThePrintedPage()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicHello", "Basic", "String",
            "Dim n As Number\nDim label As String\nFor n = 1 To PageNumber\nlabel = label & \"x\"\nNext n\nFormula = \"Sheet[\" & label & \"]\"");
        var result = await PrintedReport.RenderAsync(report, PageRows(75));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Contains("Sheet[x]", ContentOrderTextExtractor.GetText(pdf.GetPage(1)));
        Assert.Contains("Sheet[xx]", ContentOrderTextExtractor.GetText(pdf.GetPage(2)));
    }

    private static byte[] HeaderField(byte[] bytes, string name, string syntax, string source, int left)
    {
        var doc = ReportDocument.Open(ReportDocument.Open(bytes).SetScript(new("", name, syntax, "String", source)));
        int header = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Page header");
        return doc.InsertControl(new("", header, "Field", name + "Field", new(left, 10, 1600, 200))
            { BindingKind = "Formula", Binding = "@" + name });
    }

    private static string[] Bracketed(string text, string label) =>
        Regex.Matches(text, @"\[" + label + @"([^\]]*)\]").Select(m => Regex.Replace(m.Groups[1].Value, @"[^\dP]", "")).ToArray();

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 11)]
    public async Task ReadOnlyPageHeaderShowsTheValueAfterTheFirstDetailRecordOfEachPage(bool secondWriter, int step)
    {
        var bytes = CounterFields(false);
        if (secondWriter)
            bytes = Change(bytes, "", "BasicTierLabel", "Crystal", "String", "WhilePrintingRecords; Shared NumberVar n; n := n + 10; \"Up\" & ToText(n,0)");
        bytes = HeaderField(bytes, "HeadOnly", "Crystal", "WhilePrintingRecords; Shared NumberVar n; \"[Head\" & ToText(n,0) & \"]\"", 4000);
        bytes = HeaderField(bytes, "HeadPage", "Basic",
            "WhilePrintingRecords\nShared n As Number\nFormula = \"[Mark\" & ToText(n,0) & \"P\" & ToText(PageNumber,0) & \"]\"", 5800);
        var result = await PrintedReport.RenderAsync(bytes, PageRows(240));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.True(pdf.NumberOfPages >= 3, $"Expected at least three pages, got {pdf.NumberOfPages}.");
        var pages = pdf.GetPages().Select(p => ContentOrderTextExtractor.GetText(p)).ToArray();
        for (int p = 0; p < pages.Length; p++)
        {
            int first = int.Parse(Regex.Match(pages[p], @"Shop(\d{3})").Groups[1].Value);
            Assert.Equal([(first * step).ToString()], Bracketed(pages[p], "Head"));
            Assert.Equal([$"{first * step}P{p + 1}"], Bracketed(pages[p], "Mark"));
        }
        Assert.Equal(1, int.Parse(Regex.Match(pages[0], @"Shop(\d{3})").Groups[1].Value));
        if (!secondWriter)
            Assert.Equal(Enumerable.Range(1, 240).Select(n => $"Write{n}"), Regex.Matches(string.Join("\n", pages), @"Write\d+").Select(m => m.Value));
    }

    [Theory]
    [InlineData(true, "0")]
    [InlineData(false, "10")]
    public async Task APageHeaderWriterKeepsItsHeaderReaderInPrintOrder(bool readerFirst, string head)
    {
        var bytes = HeaderField(CounterFields(false), "HeadUp", "Crystal",
            "WhilePrintingRecords; Shared NumberVar n; n := n + 10; \"[Up\" & ToText(n,0) & \"]\"", readerFirst ? 5800 : 4000);
        bytes = HeaderField(bytes, "HeadOnly", "Crystal", "WhilePrintingRecords; Shared NumberVar n; \"[Head\" & ToText(n,0) & \"]\"", readerFirst ? 4000 : 5800);
        var text = await Print(bytes, new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() });
        Assert.Equal(["10"], Bracketed(text, "Up"));
        Assert.Equal([head], Bracketed(text, "Head"));
        Assert.Equal("Write11", Regex.Match(text, @"Write\d+").Value);
    }

    private const string HiddenUpdate = "Shared NumberVar n; n := n + 10; \"[Up\" & ToText(n,0) & \"]\"";

    private static byte[] HiddenWriter(string syntax, string source) =>
        ReportDocument.Open(CounterFields(false)).SetScript(new("", "HiddenUpdate", syntax, "String", source));

    // SP40 (original-native.json IndirectFirst and IndirectLast): a page-header field that writes only through an
    // unplaced formula runs it once, after the first detail record, in header x-order with the pure reader.
    [Theory]
    [InlineData(true, "Crystal", HiddenUpdate, "Up11 Head11")]
    [InlineData(false, "Crystal", HiddenUpdate, "Head1 Up11")]
    [InlineData(true, "Basic", "Shared n As Number\nn = n + 10\nFormula = \"[Up\" & ToText(n,0) & \"]\"", "Up11 Head11")]
    [InlineData(false, "Basic", "Shared n As Number\nn = n + 10\nFormula = \"[Up\" & ToText(n,0) & \"]\"", "Head1 Up11")]
    public async Task APageHeaderCallToAnUnplacedWriterRunsWithTheHeaderReaders(bool callerFirst, string syntax, string helper, string header)
    {
        var bytes = HeaderField(HiddenWriter(syntax, helper), "HeadCall", "Crystal", "WhilePrintingRecords; {@HiddenUpdate}", callerFirst ? 4000 : 5800);
        bytes = HeaderField(bytes, "HeadOnly", "Crystal", "WhilePrintingRecords; Shared NumberVar n; \"[Head\" & ToText(n,0) & \"]\"", callerFirst ? 5800 : 4000);
        var text = await Print(bytes, new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() });
        Assert.Equal((header + " Write1 Read1 Write12 Read12 Write13 Read13").Split(' '),
            Regex.Matches(text, @"\[(?:Up|Head)\d+\]|(?:Write|Read)\d+").Select(m => m.Value.Trim('[', ']')));
    }

    [Fact]
    public async Task AFieldThatReadsAnUnplacedWriterTwiceRunsItOnce()
    {
        var bytes = HiddenWriter("Crystal", "Shared NumberVar n; n := n + 10; ToText(n,0)");
        bytes = HeaderField(bytes, "HeadCall", "Basic", "WhilePrintingRecords\nFormula = \"[Up\" & {@HiddenUpdate} & \"/\" & {@HiddenUpdate} & \"]\"", 4000);
        var text = await Print(bytes, new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() });
        Assert.Equal(["11/11"], Regex.Matches(text, @"\[Up([^\]]*)\]").Select(m => m.Groups[1].Value));
        Assert.Equal(["Write1", "Write12", "Write13"], Regex.Matches(text, @"Write\d+").Select(m => m.Value));
    }

    private const string HeadReader = "WhilePrintingRecords; Shared NumberVar n; \"[Head\" & ToText(n,0) & \"]\"";

    private static byte[] Unplaced(byte[] bytes, string name, string source) =>
        ReportDocument.Open(bytes).SetScript(new("", name, "Crystal", "String", source));

    private static async Task<string[]> PrintedTokens(byte[] bytes, int rows, bool includeRows = false)
    {
        var result = await PrintedReport.RenderAsync(bytes, PageRows(rows));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var text = string.Join("\n", pdf.GetPages().Select(p => ContentOrderTextExtractor.GetText(p)));
        string pattern = @"\[(?:Up|Head|More|Also)\d+\]|(?:Write|Read)\d+" + (includeRows ? @"|Shop\d{3}" : "");
        return Regex.Matches(text, pattern).Select(m => m.Value.Trim('[', ']')).ToArray();
    }

    // SP40 (new-native.json, every row): a called formula runs once in each section and record, also from a branch
    // that does not run, bare or through another unplaced formula. A header field that writes directly keeps the
    // header before the first detail. When the header and the first detail both call it, both show the header's run.
    [Theory]
    [InlineData("Chain", "Head1 Up11 Write1 Read1 Write12 Read12 Write13 Read13 Write14 Read14")]
    [InlineData("Conditional", "Head1 Also0 Write1 Read1 Write12 Read12 Write13 Read13 Write14 Read14")]
    [InlineData("HeaderDetail", "Up21 Write1 Up21 Write22 Up32 Write33 Up43 Write44 Up54")]
    [InlineData("Implicit", "Head1 Up11 Write1 Read1 Write12 Read12 Write13 Read13 Write14 Read14")]
    [InlineData("Mixed", "More100 Up110 Write111 Read111 Write112 Read112 Write113 Read113 Write114 Read114")]
    [InlineData("Twice", "Up11 Up11 Write1 Read1 Write12 Read12 Write13 Read13 Write14 Read14")]
    [InlineData("TwicePlaced", "Up11 Up11 Write1 Read1 Write12 Read12 Write13 Read13 Write14 Read14")]
    public async Task CalledFormulasRunOncePerSectionAndRecordAsInSP40(string measured, string expected)
    {
        const string call = "WhilePrintingRecords; {@HiddenUpdate}";
        var bytes = HiddenWriter("Crystal", HiddenUpdate);
        bytes = measured switch
        {
            "Chain" => HeaderField(HeaderField(Unplaced(bytes, "Bridge", call), "HeadOnly", "Crystal", HeadReader, 4000),
                "HeadCall", "Crystal", "WhilePrintingRecords; {@Bridge}", 5800),
            "Conditional" => HeaderField(HeaderField(bytes, "HeadOnly", "Crystal", HeadReader, 4000),
                "HeadCall", "Crystal", "WhilePrintingRecords; If False Then {@HiddenUpdate} Else \"[Also0]\"", 5800),
            "HeaderDetail" => HeaderField(Change(bytes, "", "BasicTierLabel", "Crystal", "String", call), "HeadCall", "Crystal", call, 4000),
            "Implicit" => HeaderField(HeaderField(bytes, "HeadOnly", "Crystal", HeadReader, 4000), "HeadCall", "Crystal", "{@HiddenUpdate}", 5800),
            "Mixed" => HeaderField(HeaderField(bytes, "HeadMore", "Crystal",
                "WhilePrintingRecords; Shared NumberVar n; n := n + 100; \"[More\" & ToText(n,0) & \"]\"", 4000), "HeadCall", "Crystal", call, 5800),
            "Twice" => HeaderField(bytes, "HeadCall", "Crystal", "WhilePrintingRecords; {@HiddenUpdate} & {@HiddenUpdate}", 4000),
            "TwicePlaced" => HeaderField(HeaderField(bytes, "HeadCall", "Crystal", call, 4000), "HeadCallAgain", "Crystal", call, 5800),
            _ => throw new ArgumentOutOfRangeException(nameof(measured))
        };
        Assert.Equal(expected.Split(' '), await PrintedTokens(bytes, 4));
    }

    // These four cases were rendered by Crystal Reports for Visual Studio SP40 before and after native Save/Reopen.
    [Theory]
    [InlineData("LabelSuppressionCall", "Head1 Write1 Read1 Write12 Read12 Write13 Read13 Write14 Read14")]
    [InlineData("LabelPageSuppressionCall", "Head1 Write1 Read1 Write12 Read12 Write13 Read13 Write14 Read14")]
    [InlineData("ReportAndPageCalls", "Up10 Head11 Up21 Write11 Read11 Write22 Read22 Write23 Read23 Write24 Read24")]
    [InlineData("TwoPaths", "Head11 Up21 Write1 Up21 Write22 Up32 Write33 Up43 Write44 Up54")]
    public async Task FirstRecordValuesFollowTheMeasuredFieldAndSuppressEvents(string placement, string expected)
    {
        var bytes = Change(HiddenWriter("Crystal", "WhilePrintingRecords; " + HiddenUpdate), "", "LblName", "Crystal", "String", HeadReader);
        if (placement is "LabelSuppressionCall" or "LabelPageSuppressionCall")
        {
            var doc = ReportDocument.Open(bytes);
            var field = doc.Layout.Sections.SelectMany(section => section.Objects).Single(o => o.Name == "HeadAccount");
            string formula = "WhilePrintingRecords; {@HiddenUpdate} = \"[Up999]\"" +
                (placement == "LabelPageSuppressionCall" ? " And PageNumber > 0" : "");
            bytes = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("Suppress", "false", formula, "Crystal")]));
        }
        else
        {
            bytes = Change(bytes, "", "LblAccount", "Crystal", "String", "{@HiddenUpdate}");
            if (placement == "ReportAndPageCalls") bytes = DuplicateField(bytes, "HiddenUpdate", "", "Report header", 4300, 10);
            else
            {
                bytes = Unplaced(bytes, "Bridge", "WhilePrintingRecords; {@HiddenUpdate}");
                bytes = Change(bytes, "", "BasicTierLabel", "Crystal", "String", "WhilePrintingRecords; {@Bridge}");
            }
        }
        Assert.Equal(expected.Split(' '), await PrintedTokens(bytes, 4));
    }

    // SP40 gives the placed helper and its alias one value per record even when the helper moves left,
    // above or below the writer. Recreating the writer after the helper changes which one runs first.
    [Theory]
    [InlineData("DetailRuleFalse", "Head11 Shop001 Write11 Read11 Shop002 Write22 Read22 Shop003 Write33 Read33 Shop004 Write44 Read44")]
    [InlineData("DetailRuleTrue", "Head11 Write11 Read11 Shop002 Write22 Read22 Shop003 Write33 Read33 Shop004 Write44 Read44")]
    [InlineData("PlacedAfter", "Head11 Shop001 Write1 Up11 Up11 Shop002 Write12 Up22 Up22 Shop003 Write23 Up33 Up33 Shop004 Write34 Up44 Up44")]
    [InlineData("PlacedBefore", "Head11 Shop001 Write1 Up11 Up11 Shop002 Write12 Up22 Up22 Shop003 Write23 Up33 Up33 Shop004 Write34 Up44 Up44")]
    [InlineData("PlacedLeft", "Head11 Shop001 Up11 Write1 Up11 Shop002 Up22 Write12 Up22 Shop003 Up33 Write23 Up33 Shop004 Up44 Write34 Up44")]
    [InlineData("PlacedAbove", "Head11 Shop001 Write1 Up11 Up11 Shop002 Write12 Up22 Up22 Shop003 Write23 Up33 Up33 Shop004 Write34 Up44 Up44")]
    [InlineData("PlacedBelow", "Head11 Shop001 Write1 Up11 Up11 Shop002 Write12 Up22 Up22 Shop003 Write23 Up33 Up33 Shop004 Write34 Up44 Up44")]
    [InlineData("WriterLast", "Head11 Shop001 Write11 Up10 Up10 Shop002 Write22 Up21 Up21 Shop003 Write33 Up32 Up32 Shop004 Write44 Up43 Up43")]
    [InlineData("HelperFirst", "Head11 Shop001 Write11 Up10 Up10 Shop002 Write22 Up21 Up21 Shop003 Write33 Up32 Up32 Shop004 Write44 Up43 Up43")]
    public async Task APlacedOrSuppressedDetailCallUsesOneValueInItsNativeRow(string placement, string expected)
    {
        var bytes = Change(HiddenWriter("Crystal", "WhilePrintingRecords; " + HiddenUpdate), "", "LblName", "Crystal", "String", HeadReader);
        if (placement.StartsWith("DetailRule", StringComparison.Ordinal))
        {
            var doc = ReportDocument.Open(bytes);
            var field = doc.Layout.Sections.SelectMany(section => section.Objects).Single(o => o.Name == "DetName");
            string formula = placement == "DetailRuleTrue" ? "{@HiddenUpdate} = \"[Up10]\"" : "{@HiddenUpdate} = \"[Up999]\"";
            bytes = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("Suppress", "false", formula, "Crystal")]));
        }
        else
        {
            bytes = Change(bytes, "", "BasicTierLabel", "Crystal", "String", "{@HiddenUpdate}");
            var (left, top) = placement switch
            {
                "PlacedLeft" => (1400, 20), "PlacedAbove" => (6100, 0), "PlacedBelow" => (6100, 90),
                "PlacedBefore" => (5650, 20), _ => (8200, 20)
            };
            bytes = DuplicateField(bytes, "HiddenUpdate", "", "Details", left, top);
            if (placement is "WriterLast" or "HelperFirst") bytes = Recreate(bytes, "DetBasicHello");
            if (placement == "HelperFirst") bytes = Recreate(bytes, "DetBasicTierLabel");
        }
        Assert.Equal(expected.Split(' '), await PrintedTokens(bytes, 4, includeRows: true));

        static byte[] Recreate(byte[] report, string name)
        {
            var doc = ReportDocument.Open(report);
            int section = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
            var field = doc.Layout.Sections[section].Objects.Single(o => o.Name == name);
            doc = ReportDocument.Open(doc.DeleteControl(field.Id));
            return doc.InsertControl(new("", section, "Field", name, field.Bounds) { BindingKind = "Formula", Binding = field.Binding });
        }
    }

    // Derived from the measured rules, not measured itself: a row-independent unplaced formula and a diamond of
    // calls. Each called formula runs once, callees first, and both paths show the same run.
    [Fact]
    public async Task CalledFormulasRunInDependencyOrderOnce()
    {
        var bytes = Unplaced(CounterFields(false), "Prefix", "\"[Up\"");
        bytes = Unplaced(bytes, "HiddenUpdate", "Shared NumberVar n; n := n + 10; {@Prefix} & ToText(n,0) & \"]\"");
        bytes = HeaderField(Unplaced(bytes, "Bridge", "{@HiddenUpdate}"), "HeadCall", "Crystal", "{@Bridge} & {@HiddenUpdate}", 4000);
        Assert.Equal("Up11 Up11 Write1 Read1 Write12 Read12 Write13 Read13".Split(' '), await PrintedTokens(bytes, 3));
    }

    // A called formula that print preview cannot run leaves out only its caller and the formulas linked to it.
    [Theory]
    [InlineData("Shared NumberVar other; other := other + 10; {@LblName}",
        "@HeadCall: @HiddenUpdate refers to @LblName, which the report prints or reads separately.")]
    [InlineData("Shared NumberVar other; other := other + 10; GroupName({customer.tier})",
        "@HeadCall: @HiddenUpdate: print preview cannot give GroupName values")]
    public async Task UnsupportedCallsToAnUnplacedWriterAreReportedForTheirCallerOnly(string helper, string message)
    {
        var bytes = HeaderField(HiddenWriter("Crystal", helper), "HeadCall", "Crystal", "WhilePrintingRecords; {@HiddenUpdate}", 4000);
        var result = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() }));
        var warning = Assert.Single(result.Warnings, w => w.StartsWith("Print variables: ", StringComparison.Ordinal));
        Assert.StartsWith("Print variables: " + message, warning, StringComparison.Ordinal);
        using var pdf = PdfDocument.Open(result.Pdf);
        var text = string.Join("\n", pdf.GetPages().Select(p => ContentOrderTextExtractor.GetText(p)));
        Assert.Equal("Write1 Read1 Write2 Read2 Write3 Read3".Split(' '), Regex.Matches(text, @"(?:Write|Read)\d+").Select(m => m.Value));
    }

    [Theory]
    [InlineData(null, "10 20 30 40 50", "50")]
    [InlineData("Details", "10 10 20 20 30 30 40 40 50 50", "50")]
    [InlineData("Report header", "10 20 30 40 50 60 70 80", "80")]
    public async Task ASubreportWriterRunsOncePerSectionAndRecordOfEachLinkedInstance(string? placement, string values, string final)
    {
        var bytes = ReportDocument.Open(Report()).SetScript(new("/1", "SubBump", "Crystal", "String",
            "WhilePrintingRecords; Shared NumberVar n; n := n + 10; \"[Sub\" & ToText(n,0) & \"]\""));
        bytes = Change(bytes, "/1", "SharedAccumulate", "Crystal", "String", "WhilePrintingRecords; {@SubBump}");
        bytes = Change(bytes, "", "SharedRead", "Crystal", "String", "WhilePrintingRecords; Shared NumberVar n; \"[Main\" & ToText(n,0) & \"]\"");
        if (placement != null) bytes = DuplicateField(bytes, "SubBump", "/1", placement, 4400, 10);
        var input = Data();
        var parents = input["rows"]!.AsArray();
        parents.Insert(1, parents[0]!.DeepClone());
        var text = await Print(bytes, input);
        Assert.Equal(values.Split(' '), Bracketed(text, "Sub"));
        Assert.Equal(final, Bracketed(text, "Main")[^1]);
    }

    // Review blocker 2: a caller that print preview cannot run still takes the variables of every formula it calls.
    // The formulas that share them leave print preview with it, instead of printing values without its writes.
    // KeptRule stays in the report, PageRule waits for the page, TwoCallees fails on its first callee.
    [Theory]
    [InlineData("KeptRule", "@DetName.FontSize: a format formula or drilldown caption cannot call @HiddenUpdate in print preview.")]
    [InlineData("PageRule", "a format formula or drilldown caption cannot call @HiddenUpdate in print preview.")]
    [InlineData("TwoCallees", "@HeadCall: @Bad: print preview cannot give GroupName values")]
    [InlineData("UnsupportedSuppress", "@BadSuppress: print preview cannot give GroupName values")]
    public async Task AnUnrunnableCallTakesTheFormulasThatShareItsWritesOutOfPrintPreview(string caller, string message)
    {
        var bytes = HeaderField(HiddenWriter("Crystal", HiddenUpdate), "HeadOnly", "Crystal", HeadReader, 4000);
        if (caller == "TwoCallees")
            bytes = HeaderField(Unplaced(bytes, "Bad", "GroupName({customer.tier})"), "HeadCall", "Crystal", "WhilePrintingRecords; {@Bad} & {@HiddenUpdate}", 5800);
        else
        {
            if (caller == "UnsupportedSuppress")
                bytes = Unplaced(bytes, "BadSuppress", "Shared NumberVar n; n := n + 10; GroupName({customer.tier})");
            var doc = ReportDocument.Open(bytes);
            var name = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetName");
            var edit = caller == "UnsupportedSuppress"
                ? new PropertyEdit("Suppress", Formula: "WhilePrintingRecords; {@BadSuppress} = \"Missing\"", Syntax: "Crystal")
                : new PropertyEdit("FontSize", Formula: "WhilePrintingRecords; If {@HiddenUpdate} = \"[Up999]\"" +
                    (caller == "PageRule" ? " And PageNumber > 0" : "") + " Then 11 Else 9", Syntax: "Crystal");
            bytes = doc.SetObjectFormat(new(new("", name.FormatIndex!.Value), [edit]));
        }
        var result = await PrintedReport.RenderAsync(bytes, PageRows(4));
        // The formulas that leave with it are named too.
        Assert.Collection(result.Warnings.Where(w => w.StartsWith("Print variables: ", StringComparison.Ordinal)), w => Assert.Contains(message, w),
            w => { Assert.Contains("can print another value", w); Assert.Contains("@HeadOnly", w); });
        using var pdf = PdfDocument.Open(result.Pdf);
        var text = string.Join("\n", pdf.GetPages().Select(p => ContentOrderTextExtractor.GetText(p)));
        // Before the fix the header reader and the detail fields kept their print events without the called writes.
        Assert.DoesNotContain("[Head1]", text);
        Assert.DoesNotContain("Write2", text);
        Assert.DoesNotContain("Read2", text);
    }

    // Derived from SP40 HiddenFirst (hidden.json) and Implicit (called.json), not measured itself: a hidden field whose
    // text only names an unplaced writer still runs it, so the reader to its right sees each write.
    [Theory]
    [InlineData(null, "Read10 Read20 Read30")]
    [InlineData("{customer.name} = \"Shop001\"", "Read10 Up20 Read20 Up30 Read30")]
    public async Task AHiddenFieldThatOnlyNamesAnUnplacedWriterStillRunsIt(string? hideWhen, string expected)
    {
        var bytes = Change(HiddenWriter("Crystal", HiddenUpdate), "", "BasicHello", "Crystal", "String", "{@HiddenUpdate}");
        var doc = ReportDocument.Open(bytes);
        var target = new FormatTarget("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetBasicHello").FormatIndex!.Value);
        bytes = hideWhen == null
            ? doc.SetObjectFormat(new(target, [new("Suppress", "true")]))
            : doc.SetObjectFormat(new(target, [new("Suppress", "false", hideWhen, "Crystal")]));
        Assert.Equal(expected.Split(' '), await PrintedTokens(bytes, 3));
    }

    // Derived, not measured: an EvaluateAfter target keeps its print position before the first detail. A header field
    // there that writes through a called formula also keeps the pure reader to its left before it, in header order.
    [Fact]
    public async Task AnEvaluateAfterTargetThatCallsAWriterKeepsThePageHeaderInOrder()
    {
        var bytes = HeaderField(HiddenWriter("Crystal", HiddenUpdate), "HeadOnly", "Crystal", HeadReader, 4000);
        bytes = HeaderField(bytes, "HeadCall", "Crystal", "WhilePrintingRecords; {@HiddenUpdate}", 5800);
        bytes = Change(bytes, "", "BasicTierLabel", "Crystal", "String",
            "WhilePrintingRecords; EvaluateAfter({@HeadCall}); Shared NumberVar n; \"Read\" & ToText(n,0)");
        Assert.Equal("Head0 Up10 Write11 Read11 Write12 Read12 Write13 Read13".Split(' '), await PrintedTokens(bytes, 3));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public async Task AnOpeningGroupHeaderKeepsTheValueBeforeTheFirstDetail(int rows)
    {
        var bytes = HeaderField(CounterFields(false), "OpeningValue", "Crystal",
            "WhilePrintingRecords; Shared NumberVar n; \"[Head\" & ToText(n,0) & \"]\"", 4000);
        var grouped = ReportDocument.Open(bytes).InsertGroup(new("", "customer.tier", "Ascending"));
        var result = await PrintedReport.RenderAsync(grouped, PageRows(rows));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var text = ContentOrderTextExtractor.GetText(pdf.GetPage(1));
        Assert.Equal(["0"], Bracketed(text, "Head"));
        Assert.Contains("Write1", text);
    }

    [Fact]
    public async Task EmptyDetailsStillEndTheFirstSectionBeforeTheNextSectionsWriter()
    {
        var report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "HeaderDetailSections.rpt"));
        var print = await PrintedReport.RenderAsync(report, PageRows(0));
        Assert.Empty(print.Warnings);
        string text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Equal(["Head0", "Write1", "Read1"], Regex.Matches(text, @"(?:Head|Write|Read)\d+").Select(m => m.Value));
    }

    [Theory]
    [InlineData("Group header", "100 201 302 402 503 604 704 805 906")]
    [InlineData("Group footer", "101 202 302 403 504 604 705 806 906")]
    public async Task ACalledWriterAlsoPlacedInAGroupRunsInEveryGroup(string band, string expected)
    {
        var bytes = Unplaced(CounterFields(false), "GroupBump",
            """WhilePrintingRecords; Shared NumberVar n; n := n + 100; "[Up" & ToText(n,0) & "]" """);
        bytes = Change(bytes, "", "BasicTierLabel", "Crystal", "String", "WhilePrintingRecords; {@GroupBump}");
        bytes = ReportDocument.Open(bytes).InsertGroup(new("", "customer.tier", "Ascending"));
        string section = ReportDocument.Open(bytes).Layout.Sections.Single(s => s.Name.StartsWith(band, StringComparison.Ordinal)).Name;
        bytes = DuplicateField(bytes, "GroupBump", "", section, 2100, 10);
        var rows = "AABBCC".Select((tier, i) => new { name = $"Row{i + 1:000}", tier = tier.ToString() });
        var print = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(rows));
        Assert.Empty(print.Warnings);
        Assert.Equal(expected.Split(' '), Bracketed(PrintedReport.ReadPage(print.Pdf, 1).Text, "Up"));
    }

    [Fact]
    public async Task ACallerAndItsPlacedWriterInTheSamePageHeaderShareTheRun()
    {
        var bytes = HeaderField(CounterFields(false), "HeadBump", "Crystal", "WhilePrintingRecords; " + HiddenUpdate, 4000);
        bytes = HeaderField(bytes, "HeadAlias", "Crystal", "WhilePrintingRecords; {@HeadBump}", 6200);
        Assert.Equal("Up10 Up10 Write11 Read11 Write12 Read12".Split(' '), await PrintedTokens(bytes, 2));
    }

    [Fact]
    public async Task RepeatedCallerShowsTheLastHeaderValueOnTheFirstDetail()
    {
        var bytes = HiddenWriter("Crystal", HiddenUpdate);
        bytes = Change(bytes, "", "BasicTierLabel", "Crystal", "String", "WhilePrintingRecords; {@HiddenUpdate}");
        bytes = Change(bytes, "", "LblName", "Crystal", "String", HeadReader);
        bytes = Change(bytes, "", "LblAccount", "Crystal", "String", "{@BasicTierLabel}");
        bytes = DuplicateField(bytes, "BasicTierLabel", "", "Page header", 5800, 10);
        var print = await PrintedReport.RenderAsync(bytes, PageRows(2));
        Assert.Empty(print.Warnings);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Equal(["11"], Bracketed(text, "Head"));
        Assert.Equal(["21", "21", "21", "32"], Bracketed(text, "Up"));
    }

    [Fact]
    public async Task HeaderSuppressCanCallAWriterThatReadsTheSavedReadTimeColumn()
    {
        var bytes = Unplaced(CounterFields(false), "ReadAmount", "WhileReadingRecords; ToText({customer.credit_limit},0)");
        bytes = Unplaced(bytes, "HiddenUpdate", """WhilePrintingRecords; Shared NumberVar n; n := n + ToNumber({@ReadAmount}); "[Up" & ToText(n,0) & "]" """);
        bytes = Change(bytes, "", "LblName", "Crystal", "String", HeadReader);
        var doc = ReportDocument.Open(bytes);
        var item = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "HeadAccount");
        bytes = doc.SetObjectFormat(new(new("", item.FormatIndex!.Value), [new("Suppress", "false", """WhilePrintingRecords; {@HiddenUpdate} = "[Up999]" """, "Crystal")]));
        var print = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(new[]
        {
            new { name = "One", credit_limit = 2 }, new { name = "Two", credit_limit = 3 }
        }));
        Assert.Empty(print.Warnings);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Equal(["1"], Bracketed(text, "Head"));
        Assert.Equal(["Write1", "Write4"], Regex.Matches(text, @"Write\d+").Select(m => m.Value));
    }

    private static byte[] WithOpeningGroupWriter(byte[] report)
    {
        var grouped = ReportDocument.Open(ReportDocument.Open(report).InsertGroup(new("", "customer.tier", "Ascending")));
        var section = grouped.Layout.Sections.Single(s => s.Name.StartsWith("Group header", StringComparison.Ordinal));
        var writer = grouped.SetScript(new("", "GroupBump", "Crystal", "String",
            """WhilePrintingRecords; Shared NumberVar n; n := n + 100; "Up" & ToText(n,0)"""));
        return DuplicateField(writer, "GroupBump", "", section.Name, 400, 10);
    }

    [Theory]
    [InlineData(false, "Head1 Write1 Read1")]
    [InlineData(true, "Head100 Up100 Write101 Read101")]
    public async Task EmptyReportEvaluatesThePageHeaderAfterItsFirstSection(bool group, string expected)
    {
        var bytes = Change(CounterFields(false), "", "LblName", "Crystal", "String", HeadReader);
        var print = await PrintedReport.RenderAsync(group ? WithOpeningGroupWriter(bytes) : bytes, PageRows(0));
        Assert.Empty(print.Warnings);
        var page = PrintedReport.ReadPage(print.Pdf, 1);
        Assert.Equal(1, page.Count);
        Assert.Equal(expected.Split(' '), Regex.Matches(page.Text, @"(?:Head|Write|Read|Up)\d+").Select(m => m.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGroupedDetailCanSplitUnderAHeaderFieldOrStaticLabelCondition(bool staticLabel)
    {
        var bytes = WithOpeningGroupWriter(Change(CounterFields(false), "", "LblName", "Crystal", "String", staticLabel ? "\"Header\"" : HeadReader));
        if (staticLabel)
        {
            var source = Unplaced(bytes, "HiddenUpdate", HiddenUpdate);
            var doc = ReportDocument.Open(source);
            int header = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Page header");
            doc = ReportDocument.Open(doc.InsertControl(new("", header, "Text", "StaticHeaderRule", new(6100, 10, 1500, 180)) { Text = "Marker" }));
            var label = doc.Layout.Sections[header].Objects.Single(o => o.Name == "StaticHeaderRule");
            bytes = doc.SetObjectFormat(new(new("", label.FormatIndex!.Value),
                [new("Suppress", "false", """{@HiddenUpdate} = "Never" """, "Crystal")]));
        }
        var grouped = ReportDocument.Open(bytes);
        var field = grouped.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetName");
        bytes = grouped.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("CanGrow", "true"), new("KeepTogether", "false")]));
        string wrapped = string.Join("\r\n", Enumerable.Range(1, 41).Select(i => $"Cont{i:000}"));
        var rows = Enumerable.Range(1, 121).Select(i => new { name = i == 49 ? wrapped : $"Row{i:000}", tier = i <= 56 ? "A" : i <= 113 ? "B" : "C" });
        var print = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(rows));
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var pages = pdf.GetPages().Select(page => ContentOrderTextExtractor.GetText(page)).ToArray();
        Assert.Equal(3, pages.Length);
        Assert.Contains("Cont009", pages[0]);
        Assert.DoesNotContain("Cont010", pages[0]);
        Assert.Contains("Cont010", pages[1]);
        Assert.Contains("Row080", pages[2]);
    }

    [Fact]
    public async Task HeaderReadsTheFirstPhysicalSectionWhenAGroupStraddlesAPageBreak()
    {
        var bytes = WithOpeningGroupWriter(Change(CounterFields(false), "", "LblName", "Crystal", "String", HeadReader));
        var rows = Enumerable.Range(1, 121).Select(i => new { name = $"Row{i:000}", tier = i <= 56 ? "A" : i <= 113 ? "B" : "C", credit_limit = 1 });
        var print = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(rows));
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var pages = pdf.GetPages().Select(p => ContentOrderTextExtractor.GetText(p)).ToArray();
        Assert.Equal(["100", "256", "414"], pages.Select(p => Bracketed(p, "Head").Single()));
        Assert.Contains("Up256", pages[1]);
        Assert.Contains("Up413", pages[1]);
        Assert.Contains("Write414", pages[2]);
    }

    [Theory]
    [InlineData("Shop001", "Write2 Write3 Write4")]
    [InlineData("Shop002", "Write3 Write4")]
    [InlineData("Shop004", "")]
    public async Task FirstDetailWriterUpdatesTheHeaderEvenWhenTheFieldIsSuppressed(string lastHidden, string visibleWriters)
    {
        var bytes = Change(CounterFields(false), "", "LblName", "Crystal", "String",
            """WhilePrintingRecords; Shared NumberVar n; "[Head" & ToText(n,0) & "]" """);
        var doc = ReportDocument.Open(bytes);
        var reader = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetBasicTierLabel");
        doc = ReportDocument.Open(doc.DeleteControl(reader.Id));
        var field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetBasicHello");
        bytes = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value),
            [new("Suppress", "false", $"{{customer.name}} <= \"{lastHidden}\"", "Crystal")]));
        var result = await PrintedReport.RenderAsync(bytes, PageRows(4));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var text = ContentOrderTextExtractor.GetText(pdf.GetPage(1));
        Assert.Equal(["1"], Bracketed(text, "Head"));
        Assert.Equal(visibleWriters.Split(' ', StringSplitOptions.RemoveEmptyEntries),
            Regex.Matches(text, @"Write\d+").Select(m => m.Value));
    }

    [Fact]
    public async Task PageHeaderStopsAfterTheFirstPrintedDetailsSection()
    {
        // In this native report the database fields are in Details a and both formulas are in Details b.
        var report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "HeaderDetailSections.rpt"));
        var result = await PrintedReport.RenderAsync(report, PageRows(121));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var pages = pdf.GetPages().Select(p => ContentOrderTextExtractor.GetText(p)).ToArray();
        Assert.Equal(["Head0", "Head29", "Head59", "Head89", "Head119"], pages.Select(p => Regex.Match(p, @"Head\d+").Value));
        Assert.Contains("Shop029", pages[0]);
        Assert.DoesNotContain("Write29", pages[0]);
        Assert.Contains("Write29", pages[1]);
    }

    // Review blocker 3 (details.json BothSecond, page 1): Details a prints on the first record even when a field in it
    // is hidden there, so the page header shows the value from before Details b's writer. Each case hides every
    // database field of Details a on the first record except the first or the last one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHiddenFieldInTheFirstDetailsSectionStillEndsThePageHeaderBoundary(bool keepFirst)
    {
        var report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "HeaderDetailSections.rpt"));
        var detailsA = ReportDocument.Open(report).Layout.Sections.First(s => s.Name == "Details").Objects
            .Where(o => o.FormatIndex != null && o.Binding is { Length: > 0 } binding && !binding.StartsWith('@')).ToArray();
        Assert.True(detailsA.Length >= 2, "Details a needs a hidden and a visible database field.");
        string name = detailsA.FirstOrDefault(o => o.Binding!.EndsWith(".name", StringComparison.OrdinalIgnoreCase))?.Binding ?? "customer.name";
        string visible = keepFirst ? detailsA[0].Name : detailsA[^1].Name;
        foreach (var field in detailsA.Where(o => o.Name != visible))
        {
            var doc = ReportDocument.Open(report);
            var target = doc.Layout.Sections.First(s => s.Name == "Details").Objects.Single(o => o.Name == field.Name);
            report = doc.SetObjectFormat(new(new("", target.FormatIndex!.Value), [new("Suppress", "false", $"{{{name}}} = \"Shop001\"", "Crystal")]));
        }
        var result = await PrintedReport.RenderAsync(report, PageRows(4));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var text = ContentOrderTextExtractor.GetText(pdf.GetPage(1));
        Assert.Equal("Head0", Regex.Match(text, @"Head\d+").Value);
        Assert.Contains("Write1", text);
    }

    [Fact]
    public async Task AContinuingDetailKeepsItsHeaderValueOnTheNextPage()
    {
        var bytes = Change(CounterFields(false), "", "LblName", "Crystal", "String",
            """WhilePrintingRecords; Shared NumberVar n; "[Head" & ToText(n,0) & "]" """);
        var doc = ReportDocument.Open(bytes);
        var field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetName");
        bytes = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("CanGrow", "true"), new("KeepTogether", "false")]));
        var longName = string.Join("\r\n", Enumerable.Range(1, 90).Select(i => $"Cont{i:000}"));
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { longName, "Shop002", "Shop003", "Shop004", "Shop005" }.Select(name => new { name, tier = "A", credit_limit = 999 })
        });
        var result = await PrintedReport.RenderAsync(bytes, data);
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        var pages = pdf.GetPages().Select(p => ContentOrderTextExtractor.GetText(p)).ToArray();
        Assert.All(pages, text => Assert.Equal(["1"], Bracketed(text, "Head")));
        Assert.Equal(Enumerable.Range(1, 90).Select(n => $"Cont{n:000}"),
            Regex.Matches(string.Join("\n", pages), @"Cont\d+").Select(m => m.Value));
        Assert.Contains("Write5", pages[1]);
    }

    [Fact]
    public async Task PageOnlySuppressFormulaRunsAfterPaginationWithoutAPlacedVariable()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetName");
        var report = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [
            new("Suppress", Formula:"Formula = PageNumber = TotalPageCount", Syntax:"Basic")]));
        var result = await PrintedReport.RenderAsync(report, PageRows(75));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        Assert.Contains("Shop001", ContentOrderTextExtractor.GetText(pdf.GetPage(1)));
        string last = ContentOrderTextExtractor.GetText(pdf.GetPage(2));
        Assert.DoesNotContain("Shop075", last);
        Assert.Contains("999.00", last);
    }

    [Fact]
    public async Task GroupPageResetRestartsBothScriptPageValues()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var grouped = doc.InsertGroup(new("", "customer.tier", "Ascending"));
        var reset = NativeReportFixture.ReplaceContents(grouped, "", encoded =>
        {
            var bytes = ContentsCodec.Decode(encoded);
            var records = Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(bytes);
            int footer = records.FindIndex(r => r.Tag == 153);
            var properties = records.Skip(footer + 1).TakeWhile(r => r.Tag != 154).Single(r => r.Tag == 255);
            var flags = properties.ParseChildren().Single(r => r.Tag == 254);
            Assert.NotEqual(0, flags.ReadInt16BE(3));
            int at = properties.StreamOffset + 16;
            // The nested area-format words store New Page After and Reset Page Number After.
            bytes[at + 12] = bytes[at + 18] = (byte)(1 ^ 255 ^ 254);
            return ContentsCodec.Encode(bytes, encoded);
        });
        var report = Change(reset, "", "BasicHello", "Crystal", "String",
            "WhilePrintingRecords; NumberVar visits; visits := visits + 1; PageNofM & \" / \" & ToText(visits,0)");
        var result = await PrintedReport.RenderAsync(report, PageRows(75));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var pages = pdf.GetPages().Select(p => ContentOrderTextExtractor.GetText(p)).ToArray();
        Assert.True(pages.Length >= 3);
        Assert.Contains("Page 1 of 2 / 1", pages[0]);
        Assert.Contains("Page 2 of 2 / 65", pages[1]);
        Assert.Contains("Page 1 of 1 / 75", pages[2]);
    }

    [Theory]
    [InlineData("Crystal", "WhileReadingRecords; NumberVar visited; visited := visited + 1; \"Input \" & ToText(visited, 0)")]
    [InlineData("Basic", "WhileReadingRecords\nGlobal visited As Number\nvisited = visited + 1\nFormula = \"Input \" & ToText(visited, 0)")]
    public async Task MainAndChildReadFormulasUseSelectedAndOrderedDatabaseRecords(string dialect, string source)
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicHello", dialect, "String", source);
        report = Change(report, "", "BasicTierLabel", "Crystal", "String",
            "WhilePrintingRecords; NumberVar visited; \"Total \" & ToText(visited, 0) & \" / \" & {@BasicHello}");
        report = ReportDocument.Open(report).InsertGroup(new("", "customer.tier", "Ascending"));
        report = Change(report, "", "Record Selection", "Crystal", "Boolean", "{customer.name} <> \"Hidden\"");
        var rows = new JsonObject { ["rows"] = JsonNode.Parse("""
            [{"customer.name":"Zulu","customer.tier":"C","customer.credit_limit":9},
             {"customer.name":"Hidden","customer.tier":"A","customer.credit_limit":7},
             {"customer.name":"Alpha","customer.tier":"A","customer.credit_limit":3},
             {"customer.name":"Mike","customer.tier":"B","customer.credit_limit":8}]
            """) };
        var embedded = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(new("", 0, "Subreport", "Child", new(0, 0, 10500, 700))
            { ReportName = "Child.rpt", Report = report });
        var childRows = new JsonObject { ["rows"] = new JsonArray(new JsonObject()),
            ["subreports"] = new JsonObject { ["Child.rpt"] = rows["rows"]!.DeepClone() } };
        foreach (var text in new[] { await Print(report, rows), await Print(embedded, childRows) })
        {
            Assert.DoesNotContain("Hidden", text);
            Assert.Matches(@"Alpha[^\n]*Total 3 / Input 1", text);
            Assert.Matches(@"Mike[^\n]*Total 3 / Input 2", text);
            Assert.Matches(@"Zulu[^\n]*Total 3 / Input 3", text);
            Assert.True(text.IndexOf("Alpha", StringComparison.Ordinal) < text.IndexOf("Zulu", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("Crystal", "WhileReadingRecords; NumberVar v; v := v + 1; 10 * {?Pm-customer.customer_id} + v")]
    [InlineData("Basic", "WhileReadingRecords\nGlobal v As Number\nv = v + 1\nFormula = 10 * {?Pm-customer.customer_id} + v")]
    public async Task ReadGlobalsAndLinkedParametersBelongToEachChildInvocation(string syntax, string source)
    {
        var report = Change(Report(), "/1", "SharedAccumulate", syntax, "Number", source);
        var doc = ReportDocument.Open(report);
        doc = ReportDocument.Open(doc.SetScript(new("/1", "PrintCount", "Crystal", "String",
            "WhilePrintingRecords; NumberVar v; \"N\" & ToText(v,0) & \"/\" & ToText({@SharedAccumulate},0)")));
        var detail = doc.Layout.Subreports.Single().Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        report = doc.InsertControl(new("/1", detail, "Field", "ReadCount", new(0, 320, 2600, 230)) { BindingKind = "Formula", Binding = "@PrintCount" });
        var input = Data();
        var rows = input["rows"]!.AsArray();
        rows.Insert(1, rows[0]!.DeepClone());
        string text = await Print(report, input);
        Assert.Equal(2, Regex.Matches(text, "N2/11").Count);
        Assert.Equal(2, Regex.Matches(text, "N2/12").Count);
        Assert.Single(Regex.Matches(text, "N1/21"));
        Assert.DoesNotContain("520.00", text);

        var open = ReportDocument.Open(report);
        var child = open.Layout.Subreports.Single();
        var count = child.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "ReadCount");
        byte[] hidden = open.SetObjectFormat(new(new(child.Id, count.FormatIndex!.Value),
            [new("Suppress", Formula: "{@SharedAccumulate} = 12")]));
        text = await Print(hidden, input);
        Assert.Equal(2, Regex.Matches(text, "N2/11").Count);
        Assert.DoesNotContain("N2/12", text);
        Assert.Single(Regex.Matches(text, "N1/21"));

        var value = child.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Binding == "@SharedAccumulate");
        hidden = open.SetObjectFormat(new(new(child.Id, value.FormatIndex!.Value),
            [new("Suppress", Formula: "Formula = CurrentFieldValue = 12", Syntax: "Basic")]));
        text = await Print(hidden, input);
        Assert.Contains("11 17.00 11.00", text);
        Assert.DoesNotContain("12 29.00 12.00", text);
        Assert.Equal(2, Regex.Matches(text, "N2/12").Count);
    }

    [Fact]
    public async Task ReadTimeResultsCanSelectRecordsAndDependOnAnOpeningFormula()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicTierLabel", "Basic", "String",
            "BeforeReadingRecords\nGlobal visited As Number\nvisited = 10\nFormula = \"Opening \" & ToText(visited,0)");
        report = Change(report, "", "BasicHello", "Crystal", "String",
            "WhileReadingRecords; NumberVar visited; visited := visited + 1; {@BasicTierLabel} & \"/\" & ToText(visited,0)");
        report = Change(report, "", "Record Selection", "Crystal", "Boolean", "{@BasicHello} = \"Opening 10/12\"");
        var text = await Print(report, new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() });
        Assert.Contains("Opening 10/12", text);
        Assert.DoesNotContain("Opening 10/11", text);
        Assert.DoesNotContain("Opening 10/13", text);
    }

    [Fact]
    public async Task EvaluateAfterReadsTheCachedRecordEvenWithoutAPrintVariable()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicTierLabel", "Basic", "String",
            "WhileReadingRecords\nGlobal n As Number\nn = n + 1\nFormula = \"Seq \" & ToText(n,0)");
        report = Change(report, "", "BasicHello", "Crystal", "String",
            "WhilePrintingRecords; EvaluateAfter({@BasicTierLabel}); \"Stored \" & {@BasicTierLabel}");
        var text = await Print(report, new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() });
        Assert.Contains("Stored Seq 1", text);
        Assert.Contains("Stored Seq 3", text);
    }

    [Fact]
    public async Task FormatEditorCanSuppressAFieldUsingItsReadTimeResult()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicHello", "Crystal", "String",
            "WhileReadingRecords; NumberVar n; n := n + 1; \"Ticket \" & ToText(n,0)");
        var doc = ReportDocument.Open(report);
        var target = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Binding == "@BasicHello");
        report = doc.SetObjectFormat(new(new("", target.FormatIndex!.Value), [
            new("Suppress", Formula:"Formula = {@BasicHello} = \"Ticket 2\"", Syntax:"Basic")]));
        var text = await Print(report, new JsonObject { ["rows"] = Data()["rows"]!.DeepClone() });
        Assert.Contains("Ticket 1", text);
        Assert.DoesNotContain("Ticket 2", text);
        Assert.Contains("Ticket 3", text);
    }

    [Fact]
    public async Task OnlyReferencedUnplacedReadTimeFieldsRun()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var doc = ReportDocument.Open(bytes);
        bytes = doc.SetScript(new("", "UnusedCounter", "Crystal", "Number",
            "WhileReadingRecords; NumberVar counter; counter := counter + 500; counter"));
        bytes = ReportDocument.Open(bytes).SetScript(new("", "InputSequence", "Crystal", "Number",
            "WhileReadingRecords; NumberVar counter; counter := counter + 1; counter"));
        bytes = Change(bytes, "", "Record Selection", "Crystal", "Boolean", "{@InputSequence} = 2");
        var rows = new JsonObject { ["rows"] = JsonNode.Parse("""[{"customer.name":"First"},{"customer.name":"Second"},{"customer.name":"Third"}]""") };
        string text = await Print(bytes, rows);
        Assert.Contains("Second", text);
        Assert.DoesNotContain("First", text);
        Assert.DoesNotContain("Third", text);
    }

    [Fact]
    public async Task ReadingFormulasUseTypedReportParametersAndDatabaseDates()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt"));
        var report = Change(original, "", "InvoiceNumber", "Crystal", "String",
            "WhileReadingRecords; ToText(Day({?StatementDate}),0) & \"-\" & ToText(Day({invoice.invoice_date}),0) & \"-\" & ToText({?ReportingCurrency},2)");
        var data = StatementFormulaTests.WithEmptyBreakdown();
        var text = await Print(report, data);
        Assert.Contains("31-10-$12.34", text);
    }

    [Fact]
    public async Task AnEmptyReadPassLeavesTheOpeningReportValueAvailable()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var report = Change(original, "", "BasicTierLabel", "Crystal", "String", "BeforeReadingRecords; NumberVar n := 4; \"Opening \" & ToText(n,0)");
        report = Change(report, "", "BasicHello", "Crystal", "String", "WhileReadingRecords; NumberVar n; n := n + 1; {@BasicTierLabel} & \"/\" & ToText(n,0)");
        var text = await Print(report, new JsonObject { ["rows"] = new JsonArray() });
        Assert.Contains("Opening 4", text);
        Assert.DoesNotContain("Opening 4/", text);
    }

    [Fact]
    public async Task FormatEditorReadsTheCurrentLinkedReportsGlobal()
    {
        var report = Change(Report(), "/1", "SharedAccumulate", "Crystal", "Number",
            "WhilePrintingRecords; NumberVar ledger; Shared NumberVar acc; ledger := ledger + {invoice.amount_gross}; acc := acc + ledger; ledger");
        var doc = ReportDocument.Open(report);
        var child = doc.Layout.Subreports.Single();
        var amount = child.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SubRunningAcc");
        var target = new FormatTarget(child.Id, amount.FormatIndex!.Value);
        var saved = doc.SetObjectFormat(new(target, [
            new("FontSize", Formula:"WhilePrintingRecords\nGlobal LEDGER As Number\nIf LEDGER > 45 And CurrentFieldValue > 45 Then\nFormula = 20\nElse\nFormula = 9\nEnd If", Syntax:"Basic")]));
        var result = await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(Data()));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).ToArray();
        var small = words.Where(w => w.Text == "41.00").Max(w => w.Letters[0].PointSize);
        var large = Assert.Single(words, w => w.Text == "46.00").Letters[0].PointSize;
        Assert.True(large > small * 1.8);
        Assert.Contains(words, w => w.Text == "104.00");
    }

    [Fact]
    public async Task FormatEditorUsesThePlacedSharedValueForSizeAndSuppress()
    {
        var doc = ReportDocument.Open(Report());
        var child = doc.Layout.Subreports.Single();
        var amount = child.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SubRunningAcc");
        var target = new FormatTarget(child.Id, amount.FormatIndex!.Value);
        var saved = doc.SetObjectFormat(new(target, [
            new("FontSize", Formula:"WhilePrintingRecords; Shared NumberVar acc; If acc >= 40 Then 20 Else 9", Syntax:"Crystal"),
            new("Suppress", Formula:"WhilePrintingRecords\nShared acc As Number\nFormula = acc > 80 And CurrentFieldValue > 80", Syntax:"Basic")]));
        var reopened = ReportDocument.Open(saved);
        Assert.Equal("Basic", reopened.InspectFormat(target).Properties.Single(p => p.Key == "Suppress").Syntax);
        var result = await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(Data()));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).ToArray();
        double small = words.Where(w => w.Text == "17.00").Max(w => w.Letters[0].PointSize);
        double big = Assert.Single(words, w => w.Text == "46.00").Letters[0].PointSize;
        Assert.True(big > small * 1.8, $"Running totals printed at {small} and {big} points.");
        Assert.Single(words, w => w.Text == "87.00"); // The parent footer still sees the final child value.
    }

    [Fact]
    public async Task OrdinaryDatabaseFieldUsesEarlierSharedStateAndItsOwnTypedValue()
    {
        var doc = ReportDocument.Open(Report());
        var child = doc.Layout.Subreports.Single();
        var amount = child.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SubAmount");
        var target = new FormatTarget(child.Id, amount.FormatIndex!.Value);
        var saved = doc.SetObjectFormat(new(target, [
            new("DisplayString", Formula:"WhilePrintingRecords; Shared NumberVar acc; If acc >= 15 Then \"Amount \" & ToText(CurrentFieldValue, 0) Else DefaultAttribute", Syntax:"Crystal"),
            new("Suppress", Formula:"WhilePrintingRecords\nShared acc As Number\nFormula = (acc > 40 And CurrentFieldValue = 41)", Syntax:"Basic")]));
        var text = await Print(saved, Data());
        Assert.Contains("11 17.00", text);
        Assert.DoesNotContain("11 17.00 17.00", text);
        Assert.Contains("12 Amount 29 46.00", text);
        Assert.DoesNotContain("Amount 41", text);
        Assert.Equal(2, Regex.Matches(text, @"\b87\.00").Count);
    }

    [Fact]
    public async Task RepeatedAndEmptySubreportsKeepIndependentPrintJobs()
    {
        var report = Report();
        var repeated = Data();
        var rows = repeated["rows"]!.AsArray();
        rows.Insert(1, rows[0]!.DeepClone());
        rows.Add(new JsonObject { ["customer.customer_id"] = 4, ["customer.name"] = "Empty Workshop" });
        var empty = Data();
        empty["subreports"]!["/1"] = new JsonArray();
        var results = await Task.WhenAll(Print(report, repeated), Print(report, empty));
        Assert.Contains("11 17.00 63.00", results[0]);
        Assert.Contains("12 29.00 92.00", results[0]);
        Assert.Equal(2, Regex.Matches(results[0], @"\b133\.00").Count);
        Assert.Contains("Empty Workshop", results[0]);
        Assert.Matches(@"\b0\.00", results[1]);
        Assert.DoesNotContain("17.00", results[1]);
    }

    [Fact]
    public async Task SharedFormulaReadsTheCurrentLinkedParameterAndRunsItsLoopAtPrintTime()
    {
        var report = Change(Report(), "/1", "SharedAccumulate", "Crystal", "Number",
            "WhilePrintingRecords; Shared NumberVar acc; Local NumberVar i; For i := 1 To 2 Do (acc := acc + {?Pm-customer.customer_id}); acc");
        var text = await Print(report, Data());
        Assert.Contains("11 17.00 2.00", text);
        Assert.Contains("12 29.00 4.00", text);
        Assert.Contains("21 41.00 8.00", text);
        Assert.Equal(2, Regex.Matches(text, @"\b8\.00").Count);
    }

    [Fact]
    public async Task SharedStringUsesTheExactDatabaseTextAcrossDialects()
    {
        var report = Change(Report(), "", "SharedInit", "Crystal", "String",
            "WhilePrintingRecords; Shared StringVar label := {customer.account_code}; \"\"");
        report = Change(report, "/1", "SharedAccumulate", "Basic", "String",
            "WhilePrintingRecords\nShared label As String\nlabel = label & \"!\"\nFormula = label");
        report = Change(report, "", "SharedRead", "Crystal", "String", "WhilePrintingRecords; Shared StringVar label; label");
        var data = Data();
        data["rows"]![0]!["customer.account_code"] = "A:|Ø";
        var text = await Print(report, data);
        Assert.Contains("17.00 A:|Ø!", text);
        Assert.Contains("29.00 A:|Ø!!", text);
        Assert.Equal(2, Regex.Matches(text, Regex.Escape("A:|Ø!!!")).Count);
    }

    [Fact]
    public async Task SharedStoreSurvivesPageBreaks()
    {
        var data = Data();
        var rows = data["rows"]!.AsArray();
        var repeated = rows[0]!.DeepClone();
        rows.Clear();
        for (int i = 0; i < 24; i++) rows.Add(repeated.DeepClone());
        var result = await PrintedReport.RenderAsync(Report(), JsonSerializer.SerializeToElement(data));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        // SAP case SharedStore: Crystal prints the rows on five pages, each child ending below its
        // blank report and page footers, and the grand total on a sixth.
        Assert.Equal(6, pdf.NumberOfPages);
        Assert.Contains("1,104.00", ContentOrderTextExtractor.GetText(pdf.GetPage(5)));
        Assert.Single(Regex.Matches(ContentOrderTextExtractor.GetText(pdf.GetPage(6)), @"1,104\.00"));
    }
}
