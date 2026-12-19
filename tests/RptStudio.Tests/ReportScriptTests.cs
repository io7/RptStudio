using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class ReportScriptTests
{
    private static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static ScriptChange Edit(LayoutScript script, string source, string scope = "") =>
        new(scope, script.Name, script.Syntax, script.ResultType, source) { Ordinal = script.Ordinal };

    [Theory]
    [InlineData("BasicSyntax.rpt", "BasicHello")]
    [InlineData("InvoiceAging.rpt", "AgingBucket")]
    [InlineData("runningtotals/E1C-Number.rpt", "RtStamp")]
    public void ApplyingTheDisplayedScriptKeepsTheOriginalReport(string file, string name)
    {
        var bytes = Sample(file);
        var doc = ReportDocument.Open(bytes);
        var script = doc.Layout.Scripts.Single(s => s.Name == name);
        var change = Edit(script, script.Text);
        Assert.Equal(bytes, doc.SetScript(change));
        Assert.Equal(bytes, doc.SetScript(change with { Text = script.Text.ReplaceLineEndings("\r\n"),
            DefaultValuesForNulls = script.DefaultValuesForNulls }));
        Assert.Equal(bytes, doc.SetScript(change with { Text = script.Text.ReplaceLineEndings("\n") }));
        Assert.Throws<ArgumentException>(() => doc.SetScript(change with { Name = "Wrong name" }));
    }

    [Fact]
    public void MatchingTextAloneDoesNotDiscardEditsToSyntaxOrNullTreatment()
    {
        var doc = ReportDocument.Open(Sample("BasicSyntax.rpt"));
        var field = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        var change = Edit(field, field.Text);
        Assert.Throws<ArgumentException>(() => doc.SetScript(change with { Syntax = "Unknown" }));
        Assert.Throws<ArgumentException>(() => doc.SetScript(change with { ResultType = "Date" }));
        Assert.NotNull(field.DefaultValuesForNulls);
        var saved = doc.SetScript(change with { DefaultValuesForNulls = !field.DefaultValuesForNulls });
        var updated = ReportDocument.Open(saved).Layout.Scripts.Single(s => s.Name == field.Name);
        Assert.Equal(field with { DefaultValuesForNulls = !field.DefaultValuesForNulls }, updated);
    }

    [Theory]
    [InlineData("Crystal", "\"REC[\" & RecordSelection & \"] GRP[\" & GroupSelection & \"]\"")]
    [InlineData("Basic", "Formula = \"REC[\" & RecordSelection & \"] GRP[\" & GroupSelection & \"]\"")]
    public async Task SelectionTextIsAvailableInBothRowPreviewAndPrint(string syntax, string source)
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var doc = ReportDocument.Open(ReportDocument.Open(original).InsertGroup(new("", "customer.tier", "Ascending")));
        const string record = "{customer.name} <> \"Skip\"";
        const string group = "GroupNumber = 1";
        foreach (var (kind, text) in new[] { ("Record selection", record), ("Group selection", group) })
        {
            var slot = doc.Layout.Scripts.Single(s => s.Kind == kind);
            doc = ReportDocument.Open(doc.SetScript(new("", slot.Name, "Crystal", "Boolean", text) { Kind = kind, Ordinal = slot.Ordinal }));
        }
        var field = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        var bytes = doc.SetScript(new("", field.Name, syntax, "String", source) { Ordinal = field.Ordinal });
        doc = ReportDocument.Open(bytes);
        string expected = $"REC[{record}] GRP[{group}]";
        var preview = doc.PreviewRow("", """{"name":"Alder","tier":"East","recordselection":"spoofed"}""");
        Assert.Contains(preview.Sections.SelectMany(s => s.Objects), o => o.Text == expected);
        var input = JsonSerializer.SerializeToElement(new[] { new { name = "Skip", tier = "East" },
            new { name = "Alder", tier = "East" }, new { name = "Birch", tier = "West" } });
        var pdf = await PrintedReport.RenderAsync(bytes, input);
        Assert.Empty(pdf.Warnings);
        string printed = PrintedReport.ReadPage(pdf.Pdf, 1).Text;
        Assert.Contains(expected, printed);
        Assert.DoesNotContain("Birch", printed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEmptySelectionCanBePrintedInTheHeaderEvenWithoutRows(bool withRows)
    {
        var doc = ReportDocument.Open(Sample("BasicSyntax.rpt"));
        var header = doc.Layout.Scripts.Single(s => s.Name == "LblName");
        var change = Edit(header, "Formula = \"Empty[\" & RecordSelection & \"|\" & GroupSelection & \"]\"") with { Syntax = "Basic" };
        var saved = doc.SetScript(change);
        var rows = withRows ? new[] { new { name = "Alder" } } : [];
        var pdf = await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(rows));
        Assert.Empty(pdf.Warnings);
        Assert.Contains("Empty[|]", PrintedReport.ReadPage(pdf.Pdf, 1).Text);
    }

    [Fact]
    public async Task MultilineSelectionSourceSurvivesFormattingAndClearingTheRule()
    {
        var doc = ReportDocument.Open(Sample("BasicSyntax.rpt"));
        var slot = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        const string record = "{customer.name} <> \"GroupSelection\"\r\nAnd {customer.name} <> \"RecordSelection\"";
        doc = ReportDocument.Open(doc.SetScript(Edit(slot, record)));
        var field = doc.Layout.Scripts.Single(s => s.Name == "LblName");
        doc = ReportDocument.Open(doc.SetScript(Edit(field, "Formula = \"L\" & ToText(Len(RecordSelection),0) & \"Z\"") with { Syntax = "Basic" }));
        var name = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetName");
        var target = new FormatTarget("", name.FormatIndex!.Value);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("Suppress", Formula:
            """Formula = InStr(RecordSelection,"GroupSelection") > 0 And Len(GroupSelection) = 0""", Syntax: "Basic")])));
        var data = JsonSerializer.SerializeToElement(new[] { new { name = "Alder" } });
        var savedSlot = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        foreach (bool clear in new[] { false, true })
        {
            var bytes = clear ? doc.SetScript(Edit(savedSlot, "")) : doc.SaveDesign(new());
            var current = ReportDocument.Open(bytes);
            string expected = clear ? "" : record;
            Assert.Equal(expected, current.Layout.Scripts.Single(s => s.Kind == "Record selection").Text);
            var label = "L" + expected.Length + "Z";
            Assert.Contains(current.PreviewRow("", """{"name":"Alder"}""").Sections.SelectMany(s => s.Objects), o => o.Text == label);
            var pdf = await PrintedReport.RenderAsync(bytes, data);
            Assert.Empty(pdf.Warnings);
            var printed = PrintedReport.ReadPage(pdf.Pdf, 1).Text;
            Assert.Contains(label, printed);
            Assert.Equal(clear, printed.Contains("Alder", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task CrossDialectLoopsRunInRowPreviewAndPrintedReportAfterNativeReopen()
    {
        var source = Sample("BasicSyntax.rpt");
        var report = ReportDocument.Open(source);
        var amount = new ScriptChange("", "LoopTotal", "Crystal", "Number",
            "Local NumberVar i; Local NumberVar total := 0; For i := 1 To 3 Do (total := total + i); total");
        var created = new NativeEdit(report.Layout.Revision!, SetScript: amount).Apply(report);
        var updated = ReportDocument.Open(created);
        Assert.Contains(new ReportFieldChoice("Formula", "@LoopTotal"), updated.Layout.ReportFields);
        var field = updated.Layout.Scripts.Single(s => s.Name == "BasicHello");
        var display = Edit(field, "Dim n As Number\nDim total As Number\ntotal = 0\nFor n = 1 To 2\ntotal = total + {@LoopTotal}\nNext n\nFormula = \"Loop total \" & ToText(total, 0)");
        var saved = updated.SetScript(display);
        var document = ReportDocument.Open(saved);
        var row = document.PreviewRow("", """{"customer.name":"Example","customer.tier":"Strategic","customer.credit_limit":90000}""");
        var item = document.Layout.Sections.SelectMany((s, i) => s.Objects.Select((o, j) => (o, i, j))).Single(x => x.o.Name == "DetBasicHello");
        Assert.Equal("Loop total 12", row.Sections[item.i].Objects[item.j].Text);
        using var data = JsonDocument.Parse("""{"rows":[{"customer.name":"Example","customer.tier":"Strategic","customer.credit_limit":90000}]}""");
        var printed = await PrintedReport.RenderAsync(saved, data.RootElement);
        Assert.Contains("Loop total 12", PrintedReport.ReadPage(printed.Pdf, 1).Text);
    }

    [Fact]
    public void WorkshopComponentsComeFromTheActiveReportAndInsertUsableSource()
    {
        var doc = ReportDocument.Open(Sample("EmbeddedGroupDrawings.rpt"));
        string childId = Assert.Single(doc.Layout.Subreports).Id;
        doc = ReportDocument.Open(doc.SetScript(new(childId, "Child label", "Basic", "String", "Formula = \"Child\"")));
        doc = ReportDocument.Open(doc.SetScript(new("", "Triple", "Crystal", "Auto", "Function (NumberVar n) n * 3") { Kind = "Custom function" }));
        var child = Assert.Single(doc.Layout.Subreports).Layout;
        Assert.NotNull(doc.Layout.FormulaVocabulary);
        Assert.Null(child.FormulaVocabulary);
        Assert.DoesNotContain(doc.Layout.FormulaReferences.SelectMany(g => g.Items), i => i.Insert == "{@Child label}");
        Assert.Contains(child.FormulaReferences.SelectMany(g => g.Items), i => i.Insert == "{@Child label}");
        Assert.DoesNotContain(child.FormulaReferences.SelectMany(g => g.Items), i => i.Insert == "Triple()");
        Assert.Contains(doc.Layout.FormulaReferences.SelectMany(g => g.Items), i => i.Insert == "Triple()");
        var groupDoc = ReportDocument.Open(ReportDocument.Open(Sample("BasicSyntax.rpt")).InsertGroup(new("", "customer.tier", "Ascending")));
        var groups = groupDoc.Layout.FormulaReferences;
        var reference = Assert.Single(groups, g => g.Name == "Group names").Items.Single();
        Assert.Equal("GroupName({customer.tier})", reference.Insert);
        Assert.Contains(Assert.Single(groups, g => g.Name == "customer").Items, i => i.Insert == "{customer.name}");
        var field = groupDoc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        foreach (var (syntax, source) in new[] { ("Basic", "Formula = " + reference.Insert), ("Crystal", reference.Insert) })
            groupDoc.CheckScript(Edit(field, source) with { Syntax = syntax });
        var vocabulary = doc.Layout.FormulaVocabulary!;
        Assert.Contains(vocabulary, g => g.Syntax == "Basic" && g.Items.Any(i => i.Insert == "PreviousValue()"));
        Assert.Contains(vocabulary, g => g.Syntax == "Crystal" && g.Items.Any(i => i.Insert == "Previous()"));
    }

    [Fact]
    public void InvalidDraftsDoNotAlterBytesAndEmbeddedScopesKeepIndependentFields()
    {
        var original = Sample("EmbeddedGroupDrawings.rpt");
        var main = ReportDocument.Open(original);
        var child = Assert.Single(main.Layout.Subreports);
        var change = new ScriptChange(child.Id, "Local Message", "Basic", "Auto", "Formula = \"Child script 🚚\"");
        var saved = main.SetScript(change);
        Assert.Equal(NativeReportFixture.StreamBytes(original), NativeReportFixture.StreamBytes(saved));
        var reopened = ReportDocument.Open(saved);
        Assert.DoesNotContain(reopened.Layout.Scripts, s => s.Name == change.Name);
        var field = Assert.Single(Assert.Single(reopened.Layout.Subreports).Layout.Scripts, s => s.Name == change.Name);
        Assert.Equal(("String", "Basic", change.Text), (field.ResultType, field.Syntax, field.Text));
        Assert.Throws<ArgumentException>(() => reopened.SetScript(change));
        var invalid = Edit(field, "Formula = {missing.amount}", child.Id);
        Assert.Contains("Unknown field", Assert.Throws<ArgumentException>(() => reopened.CheckScript(invalid)).Message);
        Assert.Contains("Circular", Assert.Throws<ArgumentException>(() => reopened.SetScript(invalid with { Text = "Formula = {@Local Message}" })).Message);
        Assert.Contains("Line", Assert.Throws<ArgumentException>(() => reopened.SetScript(invalid with { Text = "Formula = (" })).Message);
        Assert.Equal(saved, reopened.SaveDesign(new()));
    }

    [Fact]
    public async Task CustomFunctionsUseNativePoolSlotsTypedArgumentsAndSeparateLocalsInBothDialects()
    {
        var report = ReportDocument.Open(Sample("BasicSyntax.rpt"));
        var first = new ScriptChange("", "ScaleAmount", "Crystal", "Auto",
            "Function (NumberVar amount, NumberVar factor)\nLocal NumberVar total := amount * factor; total") { Kind = "Custom function" };
        var saved = report.SetScript(first);
        report = ReportDocument.Open(saved);
        var next = new ScriptChange("", "InvoiceLabel", "Basic", "Auto",
            "Function InvoiceLabel(amount As Number, Optional factor As Number = 3) As String\nDim total As Number\ntotal = ScaleAmount(amount, factor)\nInvoiceLabel = \"Net \" & ToText(total, 0)\nEnd Function") { Kind = "Custom function" };
        saved = report.SetScript(next);
        report = ReportDocument.Open(saved);
        var hello = report.Layout.Scripts.Single(s => s.Name == "BasicHello");
        saved = report.SetScript(Edit(hello, "Formula = InvoiceLabel(4)"));
        report = ReportDocument.Open(saved);
        var methods = report.Layout.Scripts.Where(s => s.Kind == "Custom function").ToArray();
        Assert.Equal(new[] { "ScaleAmount", "InvoiceLabel" }, methods.Select(s => s.Name));
        var raw = Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(NativeReportFixture.Payload(saved));
        var records = NativeFormula.Read(NativeReportFixture.Payload(saved), raw, 335).OfType<NativeFormula>().ToArray();
        Assert.Equal(new byte[] { 11, 0, 0 }, Assert.Single(records[1].Dependencies).Entry[^3..]);
        var caller = NativeFormula.Read(NativeReportFixture.Payload(saved), raw).OfType<NativeFormula>().Single(f => f.Name == "BasicHello");
        Assert.Equal(new byte[] { 11, 0, 1 }, Assert.Single(caller.Dependencies).Entry[^3..]);
        var values = report.PreviewRow("", """{"customer.tier":"Strategic","customer.credit_limit":50}""");
        Assert.Contains(values.Sections.SelectMany(s => s.Objects), o => o.Text == "Net 12");
        using var data = JsonDocument.Parse("""{"rows":[{"customer.name":"Example","customer.tier":"Strategic","customer.credit_limit":50}]}""");
        var printed = await PrintedReport.RenderAsync(saved, data.RootElement);
        Assert.Contains("Net 12", PrintedReport.ReadPage(printed.Pdf, 1).Text);
        Assert.Contains("Circular", Assert.Throws<ArgumentException>(() => report.SetScript(Edit(methods[0],
            "Function (NumberVar amount, NumberVar factor)\nScaleAmount(amount, factor)"))).Message);
        Assert.Contains("Missing argument", Assert.Throws<ArgumentException>(() => report.CheckScript(Edit(hello, "Formula = InvoiceLabel()"))).Message);
        var modified = report.SetScript(Edit(methods[0], "Function (NumberVar amount, NumberVar factor)\namount + factor"));
        Assert.Contains(ReportDocument.Open(modified).PreviewRow("", "{}").Sections.SelectMany(s => s.Objects), o => o.Text == "Net 7");
    }

    [Theory]
    [InlineData("Crystal", "WhilePrintingRecords; Global NumberVar n; n := n + {customer.credit_limit}; \"Balance \" & ToText(n,0)", 1)]
    [InlineData("Basic", "WhilePrintingRecords\nShared n As Number\nn = n + {customer.credit_limit}\nFormula = \"Balance \" & ToText(n,0)", 0)]
    public async Task RunningDisplayKeepsItsNativeVariableAndPrintsEachAccumulatedValue(string syntax, string source, int scope)
    {
        var report = ReportDocument.Open(Sample("BasicSyntax.rpt"));
        var field = report.Layout.Scripts.Single(f => f.Name == "BasicHello");
        var change = Edit(field, source) with { Syntax = syntax };
        var saved = report.SetScript(change);
        var reopened = ReportDocument.Open(saved);
        Assert.Equal(source.ReplaceLineEndings("\r\n"), reopened.Layout.Scripts.Single(f => f.Name == field.Name).Text);
        var records = Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(NativeReportFixture.Payload(reopened.SetScript(change)));
        Assert.Equal(new byte[] { 0, 1 }, Assert.Single(records, r => r.Tag == 278).Data);
        var variable = Assert.Single(records, r => r.Tag == 280);
        Assert.Equal("n", variable.ReadMutf8String(0, out int used));
        Assert.Equal(new[] { (byte)1, (byte)scope }, variable.Data[used..]);
        Assert.Contains(reopened.PreviewRow("", """{"customer.credit_limit":25}""").Diagnostics,
            message => message.Contains("evaluation order", StringComparison.OrdinalIgnoreCase));
        var selection = reopened.Layout.Scripts.Single(s => s.Kind == "Record selection");
        var filtered = reopened.SetScript(Edit(selection, "{customer.credit_limit} > 0"));
        using var data = JsonDocument.Parse("""{"rows":[{"customer.name":"Birch","customer.credit_limit":25},{"customer.name":"Excluded","customer.credit_limit":-10},{"customer.name":"Cedar","customer.credit_limit":45}]}""");
        var printed = await PrintedReport.RenderAsync(filtered, data.RootElement);
        Assert.Empty(printed.Warnings);
        var text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains("Balance 25", text);
        Assert.Contains("Balance 70", text);
        Assert.DoesNotContain("Excluded", text);
    }

    [Fact]
    public async Task SelectionUsesNativePurposeEvenWhenTheReportStoresUnderscores()
    {
        var report = ReportDocument.Open(Sample("ProductCatalog.rpt"));
        var record = report.Layout.Scripts.Single(s => s.Kind == "Record selection");
        const string match = "Function (NumberVar id)\nid = 1";
        report = ReportDocument.Open(report.SetScript(new("", "KeepProduct", "Crystal", "Auto", match) { Kind = "Custom function" }));
        record = report.Layout.Scripts.Single(s => s.Kind == "Record selection");
        var change = Edit(record, "KeepProduct({product.product_id})");
        Assert.Throws<ArgumentException>(() => report.CheckScript(change with { Syntax = "Basic" }));
        Assert.Throws<ArgumentException>(() => report.CheckScript(change with { Text = "\"choose\"" }));
        var saved = report.SetScript(change);
        Assert.Equal(change.Text, ReportDocument.Open(saved).Layout.Scripts.Single(s => s.Kind == record.Kind).Text);
        using var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedProducts.json")));
        var print = await PrintedReport.RenderAsync(saved, data.RootElement);
        string text = string.Join("\n", Enumerable.Range(1, PrintedReport.ReadPage(print.Pdf, 1).Count).Select(n => PrintedReport.ReadPage(print.Pdf, n).Text));
        Assert.DoesNotContain("Linen Chair", text);
        Assert.Contains("Fir Desk", text);
    }
}
