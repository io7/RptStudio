using System.Text.Json;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class FormulaNullTreatmentTests
{
    private static byte[] Sample(bool convertDatabase = false, string template = "BasicSyntax.rpt")
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, template));
        return NativeReportFixture.ReplaceContents(bytes, "", contents =>
        {
            var raw = ContentsCodec.Decode(contents);
            var records = TslvReader.ReadAll(raw);
            int index = records.FindIndex(r => r.Tag == 352);
            var options = records[index];
            int dataStart = records[index + 1].StreamOffset - options.Data.Length;
            raw[dataStart + 4] ^= (byte)(options.Data[4] ^ (convertDatabase ? 1 : 0));
            return ContentsCodec.Encode(raw, contents);
        });
    }

    // The AccSub print has no parent names. Its three source rows do not
    // supply the numeric key tested by {customer.customer_id} <= 10.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NumericSelectionDistinguishesAMissingKeyFromARealZero(bool defaults)
    {
        var file = Sample(defaults, "EmbeddedSingleCounter.rpt");
        using var input = JsonDocument.Parse("""
            {"rows":[
              {"customer.name":"Absent"},
              {"customer.name":"Explicit","customer.customer_id":null},
              {"customer.name":"Zero","customer.customer_id":0},
              {"customer.name":"Boundary","customer.customer_id":10},
              {"customer.name":"Above","customer.customer_id":11}
            ],"subreports":{"/1":[]}}
            """);
        var print = await PrintedReport.RenderAsync(file, input.RootElement);
        Assert.Empty(print.Warnings);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Contains("Zero", text);
        Assert.Contains("Boundary", text);
        Assert.DoesNotContain("Above", text);
        Assert.Equal(defaults, text.Contains("Absent", StringComparison.Ordinal));
        Assert.Equal(defaults, text.Contains("Explicit", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("< 1", true, false)]
    [InlineData("> -1", true, true)]
    [InlineData(">= 0", true, true)]
    [InlineData("= 0", true, false)]
    [InlineData("<> 1", true, false)]
    [InlineData("<= 0.5", true, false)]
    public async Task DirectNumericComparisonsExcludeNulls(string comparison, bool zero, bool one)
    {
        var doc = ReportDocument.Open(Sample(false, "EmbeddedSingleCounter.rpt"));
        var slot = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        var file = doc.SetScript(new("", slot.Name, "Crystal", "Boolean", "{customer.customer_id} " + comparison)
            { Ordinal = slot.Ordinal, Kind = slot.Kind });
        using var input = JsonDocument.Parse("""
            {"rows":[{"customer.name":"NullKey","customer.customer_id":null},{"customer.name":"RealZero","customer.customer_id":0},
                {"customer.name":"RealOne","customer.customer_id":1}],"subreports":{"/1":[]}}
            """);
        var print = await PrintedReport.RenderAsync(file, input.RootElement);
        Assert.Empty(print.Warnings);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.DoesNotContain("NullKey", text);
        Assert.Equal(zero, text.Contains("RealZero", StringComparison.Ordinal));
        Assert.Equal(one, text.Contains("RealOne", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingNumericKeysLeaveTheSameEmptyBandAsFilteredRows()
    {
        var file = Sample(false, "EmbeddedSingleCounter.rpt");
        using var missing = JsonDocument.Parse("""{"rows":[{"customer.name":"Missing"}],"subreports":{"/1":[]}}""");
        using var above = JsonDocument.Parse("""{"rows":[{"customer.name":"Above","customer.customer_id":11}],"subreports":{"/1":[]}}""");
        var control = await PrintedReport.RenderAsync(file, above.RootElement);
        var print = await PrintedReport.RenderAsync(file, missing.RootElement);
        Assert.Equal(PrintedReport.ReadPage(control.Pdf, 1).Text, PrintedReport.ReadPage(print.Pdf, 1).Text);
    }

    [Fact]
    public void ChangingOnlyNullTreatmentChangesOneNativeByteAndOlderRequestsPreserveIt()
    {
        var original = ReportDocument.Open(Sample());
        var field = original.Layout.Scripts.Single(f => f.Name == "BasicHello");
        var change = new ScriptChange("", field.Name, field.Syntax, field.ResultType, field.Text) { Ordinal = field.Ordinal };
        var before = original.SetScript(change with { DefaultValuesForNulls = false });
        var after = ReportDocument.Open(before).SetScript(change with { DefaultValuesForNulls = true });
        var raw = NativeReportFixture.Payload(before);
        var revised = NativeReportFixture.Payload(after);
        Assert.Equal(raw.Length, revised.Length);
        Assert.Single(raw.Zip(revised), pair => pair.First != pair.Second);
        var report = RptParser.Parse(new MemoryStream(after)).Report!;
        Assert.False(report.ConvertDatabaseNulls);
        Assert.True(report.Fields.OfType<FormulaField>().Single(f => f.Name.TrimStart('@') == field.Name).DefaultValuesForNulls);
        var reopened = ReportDocument.Open(after);
        Assert.True(reopened.Layout.Scripts.Single(f => f.Ordinal == field.Ordinal).DefaultValuesForNulls);
        var edited = ReportDocument.Open(reopened.SetScript(change with { Text = "Formula = \"An unrelated edit\"" }));
        Assert.True(edited.Layout.Scripts.Single(f => f.Ordinal == field.Ordinal).DefaultValuesForNulls);
        Assert.Equal(raw, NativeReportFixture.Payload(reopened.SetScript(change with { DefaultValuesForNulls = false })));
        var selection = reopened.Layout.Scripts.First(s => s.Kind == "Record selection");
        Assert.Null(selection.DefaultValuesForNulls);
        Assert.Throws<ArgumentException>(() => reopened.SetScript(new("", selection.Name, "Crystal", "Boolean", "True")
            { Ordinal = selection.Ordinal, DefaultValuesForNulls = true }));
    }

    [Fact]
    public void AModeOnlyEditPreservesAnExistingFormulaThatNeedsAnExternalFunction()
    {
        var original = NativeReportFixture.ReplaceContents(Sample(), "", contents =>
        {
            var payload = ContentsCodec.Decode(contents);
            var field = NativeFormula.Read(payload, TslvReader.ReadAll(payload)).Single(f => f?.Name == "BasicHello")!;
            using var output = new MemoryStream();
            output.Write(payload, 0, field.Wrapper.StreamOffset);
            field.Write(output, payload, "Formula = PartnerUfl({unavailable.code})", field.Dependencies, defaultValuesForNulls: false);
            output.Write(payload.AsSpan(field.End));
            return ContentsCodec.Encode(output.ToArray(), contents);
        });
        var doc = ReportDocument.Open(original);
        var field = doc.Layout.Scripts.Single(f => f.Name == "BasicHello");
        var change = new ScriptChange("", field.Name, field.Syntax, field.ResultType, field.Text) { Ordinal = field.Ordinal, DefaultValuesForNulls = true };
        var unchanged = change with { DefaultValuesForNulls = false };
        Assert.Throws<ArgumentException>(() => doc.CheckScript(unchanged));
        Assert.Equal(original, doc.SetScript(unchanged));
        Assert.Throws<ArgumentException>(() => doc.SetScript(unchanged with { Text = "Formula = {unavailable.code}" }));
        Assert.Equal("Null treatment checked.", doc.CheckScript(change));
        var saved = doc.SetScript(change);
        var old = NativeReportFixture.Payload(original);
        var revised = NativeReportFixture.Payload(saved);
        Assert.Equal(old.Length, revised.Length);
        Assert.Single(old.Zip(revised), pair => pair.First != pair.Second);
        Assert.Equal(field.Text, ReportDocument.Open(saved).Layout.Scripts.Single(f => f.Name == field.Name).Text);
        Assert.Throws<ArgumentException>(() => doc.CheckScript(change with { Text = "Formula = {unknown.field}" }));
    }

    [Theory]
    [InlineData("Crystal", false, false, "Missing value")]
    [InlineData("Basic", false, true, "Missing value")]
    [InlineData("Basic", true, false, "Amount 2 []")]
    [InlineData("Crystal", false, true, "Missing value")]
    public async Task NullTreatmentReopensInBothDialectsAndAgreesInRowPreviewAndPdf(string syntax, bool global, bool useDefaults, string expected)
    {
        var doc = ReportDocument.Open(Sample(global));
        string amount = "\"Amount \" & ToText({customer.credit_limit} + 2,0) & \" [\" & {customer.name} & \"]\"";
        var expression = syntax == "Basic"
            ? "If IsNull({customer.credit_limit}) Then\nFormula = \"Missing value\"\nElse\nFormula = " + amount + "\nEnd If"
            : "If IsNull({customer.credit_limit}) Then \"Missing value\" Else " + amount;
        var field = doc.Layout.Scripts.Single(f => f.Name == "BasicHello");
        var bytes = doc.SetScript(new("", field.Name, syntax, "String", expression) { Ordinal = field.Ordinal, DefaultValuesForNulls = useDefaults });
        doc = ReportDocument.Open(bytes);
        Assert.Equal(useDefaults, doc.Layout.Scripts.Single(f => f.Ordinal == field.Ordinal).DefaultValuesForNulls);
        const string missing = """{"customer.credit_limit":null,"customer.name":null,"customer.tier":"Silver"}""";
        const string present = """{"customer.credit_limit":5,"customer.name":"Alder","customer.tier":"Gold"}""";
        var row = doc.PreviewRow("", missing);
        Assert.Contains(row.Sections.SelectMany(s => s.Objects), o => o.Text == expected);
        Assert.Contains(doc.PreviewRow("", present).Sections.SelectMany(s => s.Objects), o => o.Text == "Amount 7 [Alder]");
        using var data = JsonDocument.Parse("[" + missing + "," + present + "]");
        var pdf = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Empty(pdf.Warnings);
        string printed = PrintedReport.ReadPage(pdf.Pdf, 1).Text;
        Assert.Contains(expected, printed);
        Assert.Contains("Amount 7 [Alder]", printed);
    }

    [Theory]
    [InlineData("Crystal", false, false, 5)]
    [InlineData("Basic", false, false, 5)]
    [InlineData("Crystal", false, true, 5)]
    [InlineData("Basic", true, false, 0)]
    public async Task GuardedNumberHonorsTheStoredNullMode(string syntax, bool global, bool defaults, int expected)
    {
        var doc = ReportDocument.Open(Sample(global, "CustomerStatement.rpt"));
        var field = doc.Layout.Scripts.Single(s => s.Name == "PaidAmount");
        const string guard = "iif ( IsNull({invoice_payment_totals.paid_total}), 5, {invoice_payment_totals.paid_total} )";
        var source = syntax == "Basic" ? "Formula = " + guard : guard;
        var bytes = doc.SetScript(new("", field.Name, syntax, "Number", source) { Ordinal = field.Ordinal, DefaultValuesForNulls = defaults });
        doc = ReportDocument.Open(bytes);
        var data = StatementFormulaTests.WithEmptyBreakdown();
        var row = data["rows"]![0]!;
        row["invoice_payment_totals.paid_total"] = null;
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var preview = doc.PreviewRow("", row.ToJsonString()).Sections[details];
        var amount = doc.Layout.Sections[details].Objects.Zip(preview.Objects).Single(p => p.First.Binding == "@PaidAmount");
        Assert.Equal(expected, decimal.Parse(amount.Second.Text!, System.Globalization.CultureInfo.InvariantCulture));
        var result = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(data));
        Assert.Empty(result.Warnings);
        Assert.Contains(expected == 0 ? "81.25 0.00 81.25" : "81.25 5.00 76.25", PrintedReport.ReadPage(result.Pdf, 1).Text);
    }

    [Theory]
    [InlineData(false, "Row 1 missing")]
    [InlineData(true, "Row 1 missing")]
    public async Task PrintOrderHonorsTheStoredFormulaModeForEachRecord(bool defaults, string first)
    {
        var doc = ReportDocument.Open(Sample());
        var field = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        const string source = "WhilePrintingRecords; \"Row \" & ToText(RecordNumber,0) & " +
            "(If IsNull({customer.credit_limit}) Then \" missing\" Else \" total \" & ToText({customer.credit_limit}+2,0))";
        var bytes = doc.SetScript(new("", field.Name, "Crystal", "String", source) { Ordinal = field.Ordinal, DefaultValuesForNulls = defaults });
        using var data = JsonDocument.Parse("""[{"name":"Alder","tier":"Silver","credit_limit":null},{"name":"Birch","tier":"Gold","credit_limit":5}]""");
        var pdf = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Empty(pdf.Warnings);
        string printed = PrintedReport.ReadPage(pdf.Pdf, 1).Text;
        Assert.Contains(first, printed);
        Assert.Contains("Row 2 total 7", printed);
    }

    [Fact]
    public void UsesTheNativeScalarTypeAndLeavesNullParametersAndPicturesAlone()
    {
        var report = RptParser.Parse(new MemoryStream(Sample())).Report!;
        var fields = new Dictionary<string, int> { ["n"] = 1, ["c"] = 2, ["b"] = 3, ["d"] = 4, ["t"] = 5, ["dt"] = 6, ["s"] = 7, ["blob"] = 0 };
        var inputs = new FormulaInputs(report, new(fields, false));
        var row = JsonSerializer.SerializeToElement(fields.Keys.Append("?p").ToDictionary(k => k, _ => (string?)null));
        var cases = new Dictionary<string, string> {
            ["{N} + 2"] = "2", ["{c} + 3"] = "3", ["Not {b}"] = "true", ["Year({d})"] = "1899",
            ["Minute({t})"] = "0", ["Month({dt})"] = "12", ["Len({s})"] = "0", ["IsNull({blob})"] = "true", ["IsNull({?p})"] = "true"
        };
        var rules = cases.Keys.Select(source => new FormulaEngine.Rule(source, new(source) { DefaultValuesForNulls = true })).ToList();
        var answers = FormulaEngine.EvaluateRows([row], new Dictionary<string, ReportFormula>(), rules, new DateOnly(2026, 12, 5), false, inputs: inputs)[0];
        foreach (var (source, expected) in cases)
        {
            Assert.Null(answers[source].Error);
            if (int.TryParse(expected, out int number)) Assert.Equal(number, answers[source].Value.GetDouble());
            else Assert.Equal(bool.Parse(expected), answers[source].Value.GetBoolean());
        }
    }

    [Fact]
    public void NestedNamedFormulasUseTheirOwnNullModeAndMissingFieldsStayDiagnostic()
    {
        var doc = ReportDocument.Open(Sample());
        const string amount = "If IsNull({customer.credit_limit}) Then -1 Else {customer.credit_limit} + 2";
        foreach (var (name, defaults) in new[] { ("Optional", false), ("Converted", true) })
            doc = ReportDocument.Open(doc.SetScript(new("", name, "Crystal", "Number", amount) { DefaultValuesForNulls = defaults }));
        var field = doc.Layout.Scripts.Single(f => f.Name == "BasicHello");
        var change = new ScriptChange("", field.Name, "Basic", "String", "Formula = ToText({@Optional},0) & \" / \" & ToText({@Converted},0)")
            { Ordinal = field.Ordinal, DefaultValuesForNulls = true };
        var updated = ReportDocument.Open(doc.SetScript(change));
        const string row = """{"credit_limit":null,"name":"Alder","tier":"Gold"}""";
        Assert.Contains(updated.PreviewRow("", row).Sections.SelectMany(s => s.Objects), o => o.Text == "-1 / -1");
        Assert.Contains(updated.PreviewRow("", """{"name":"Alder","tier":"Gold"}""").Diagnostics,
            message => message.Contains("credit_limit", StringComparison.OrdinalIgnoreCase));
    }
}
