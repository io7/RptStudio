using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class ConditionalDecimalsTests
{
    private static readonly byte[] Sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private static readonly byte[] SharedInvoices = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.rpt"));
    private static readonly string SharedInvoicesData = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json"));
    private const string Rows = """
        [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":124.3489,"customer.account_code":"D1"},
         {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":-243.3218,"customer.account_code":"D2"}]
        """;
    private const string Crystal = "If CurrentFieldValue < 0 Then 3 Else 1";
    private const string Basic = "If CurrentFieldValue < 0 Then\n Formula = 3\nElse\n Formula = 1\nEnd If";

    private static FormatTarget Target(ReportDocument doc, string name, string scope = "") => new(scope,
        (scope == "" ? doc.Layout : doc.Layout.Subreports.Single(s => s.Id == scope).Layout)
            .Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value);
    private static FormatTarget SectionTarget(ReportDocument doc, string name) => new("",
        Section: doc.Layout.Sections.Select((section, index) => (section, index)).Single(x => x.section.Name == name).index);
    private static FormatProperty Digits(ReportDocument doc, FormatTarget target) =>
        doc.InspectFormat(target).Properties.Single(p => p.Key == "DecimalPlaces");
    private static async Task<string> Print(byte[] report, JsonElement data)
    {
        var printed = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(printed.Warnings);
        return PrintedReport.ReadPage(printed.Pdf, 1).Text;
    }

    [Theory]
    [InlineData("DetCreditLimit", "Crystal", Crystal)]
    [InlineData("DetBasicDoubleFn", "Basic", Basic)]
    public async Task NumericAndCurrencyFieldsReopenAndPrintTheNativeConditionalPrecision(string name, string syntax, string source)
    {
        var original = ReportDocument.Open(Sample);
        var target = Target(original, name);
        var changed = original.SetObjectFormat(new(target, [new("SystemDefaults", "false"), new("DecimalPlaces", Formula: source, Syntax: syntax)]));
        var doc = ReportDocument.Open(changed);
        var rule = Digits(doc, target);
        Assert.Equal(syntax, rule.Syntax);
        Assert.Equal(source, rule.Formula!.ReplaceLineEndings("\n"));
        var records = TslvReader.ReadAll(NativeReportFixture.Payload(changed));
        var slot = Assert.Single(records.Where(r => r.Tag == 249).SelectMany(r =>
            NativeConditions.Hooks(r, 248, formulaPoolOnly: true)), h => h.Name == "N_Decimal_Places");
        Assert.Equal(4, slot.Entry);
        Assert.Equal(changed, doc.SetObjectFormat(new(target, [new("DecimalPlaces", Formula: source, Syntax: syntax)])));

        using var input = JsonDocument.Parse(Rows);
        var (band, index) = doc.Layout.Sections.SelectMany((s, band) => s.Objects.Select((o, index) => (o, band, index)))
            .Where(x => x.o.Name == name).Select(x => (x.band, x.index)).Single();
        var amounts = input.RootElement.EnumerateArray().Select(r => Assert.IsType<string>(doc.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text)).ToArray();
        Assert.Equal(["124.3", "-243.320"], amounts);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains("124.3", printed);
        Assert.Contains("-243.320", printed);
        var cleared = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("DecimalPlaces", Formula: "")])));
        Assert.Null(Digits(cleared, target).Formula);
        Assert.DoesNotContain("-243.320", await Print(cleared.SaveDesign(new()), input.RootElement));
    }

    [Theory]
    [InlineData("0", "124")]
    [InlineData("10", "124.3500000000")]
    public async Task DisplayedPrecisionAndRoundingAreIndependent(string formula, string expected)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [new("DecimalPlaces", Formula: formula)]));
        using var input = JsonDocument.Parse(Rows);
        Assert.Contains(expected, await Print(changed, input.RootElement));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("11")]
    [InlineData("2.7")]
    public async Task InvalidPrintedPrecisionRejectsExport(string formula)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [new("DecimalPlaces", Formula: formula)]));
        using var input = JsonDocument.Parse(Rows);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
        Assert.Contains("N_Decimal_Places", error.Message);
    }

    [Theory]
    [InlineData("DetCreditLimit", "true", null, "Crystal", "11")]
    [InlineData("DetBasicDoubleFn", "true", null, "Crystal", "If CurrentFieldValue < 0 Then 11 Else 3")]
    [InlineData("DetCreditLimit", "false", "{customer.tier} = \"A\"", "Crystal", "If {customer.tier} = \"A\" Then 11 Else 3")]
    [InlineData("DetCreditLimit", "false", "Formula = {customer.tier} = \"A\"", "Basic", "If {customer.tier} = \"A\" Then 11 Else 3")]
    [InlineData("DetCreditLimit", "false", "OnFirstRecord", "Crystal", "If {customer.tier} = \"A\" Then 11 Else 3")]
    public async Task SuppressedNumericFieldsStillRejectInvalidConditionalPrecision(string name, string staticSuppress, string? suppressFormula, string suppressSyntax, string decimalFormula)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, name);
        var edits = new List<PropertyEdit>
        {
            new("Suppress", Value: staticSuppress, Formula: suppressFormula, Syntax: suppressFormula == null ? null : suppressSyntax),
            new("DecimalPlaces", Formula: decimalFormula, Syntax: "Crystal")
        };
        if (suppressFormula == "OnFirstRecord") edits.Add(new("CanGrow", Value: "true"));
        var changed = doc.SetObjectFormat(new(target, edits));
        using var input = JsonDocument.Parse(Rows);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
        Assert.Contains("N_Decimal_Places", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuppressedNumericFieldsStayHiddenWhenConditionalPrecisionIsValid(bool staticSuppress)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var suppressEdit = staticSuppress
            ? new PropertyEdit("Suppress", Value: "true")
            : new PropertyEdit("Suppress", Value: "false", Formula: "{customer.tier} = \"A\"", Syntax: "Crystal");
        var changed = doc.SetObjectFormat(new(target, [
            suppressEdit,
            new("DecimalPlaces", Formula: "If {customer.tier} = \"A\" Then 4 Else 3", Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains("Aster", printed);
        Assert.Contains("Birch", printed);
        Assert.DoesNotContain("124.3500", printed);
        Assert.Single(Regex.Matches(printed, @"124\.35(?!\d)")); // DetBasicDoubleFn only
        if (staticSuppress) Assert.DoesNotContain("-243.320", printed);
        else Assert.Contains("-243.320", printed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SuppressedSectionDoesNotEvaluateConditionalPrecisionForSkippedRows(bool staticSection, bool hideObject)
    {
        var doc = ReportDocument.Open(Sample);
        var section = SectionTarget(doc, "Details");
        var sectionEdit = staticSection
            ? new PropertyEdit("SectionSuppress", Value: "true")
            : new PropertyEdit("SectionSuppress", Value: "false", Formula: "{customer.tier} = \"A\"", Syntax: "Crystal");
        var bytes = doc.SetObjectFormat(new(section, [sectionEdit]));
        var reopened = ReportDocument.Open(bytes);
        var field = Target(reopened, "DetCreditLimit");
        var edits = new List<PropertyEdit>
        {
            new("DecimalPlaces", Formula: staticSection ? "11" : "If {customer.tier} = \"A\" Then 11 Else 3", Syntax: "Crystal")
        };
        if (hideObject) edits.Add(new("Suppress", Value: "true"));
        bytes = reopened.SetObjectFormat(new(field, edits));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(bytes, input.RootElement);
        Assert.DoesNotContain("Aster", printed);
        if (staticSection) Assert.DoesNotContain("Birch", printed);
        else
        {
            Assert.Contains("Birch", printed);
            if (hideObject) Assert.DoesNotContain("-243.320", printed);
            else Assert.Contains("-243.320", printed);
        }
    }

    private static byte[] ChangeScript(byte[] report, string name, string syntax, string type, string text)
    {
        var doc = ReportDocument.Open(report);
        var script = doc.Layout.Scripts.Single(s => s.Name == name);
        return doc.SetScript(new("", name, syntax, type, text) { Ordinal = script.Ordinal });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task HiddenStatefulFormulaEvaluatesOnceInFieldOrderBeforeItsConditionalPrecision(bool staticSuppress, bool invalidOnFirstRow)
    {
        var bytes = ChangeScript(Sample, "BasicHello", "Crystal", "String",
            "WhilePrintingRecords; Shared NumberVar n; \"Before\" & ToText(n, 0)");
        bytes = ChangeScript(bytes, "BasicDoubleFn", "Crystal", "Number",
            "WhilePrintingRecords; Shared NumberVar n; n := n + 1; n + 0.1234");
        var doc = ReportDocument.Open(bytes);
        var target = Target(doc, "DetBasicDoubleFn");
        var suppressEdit = staticSuppress
            ? new PropertyEdit("Suppress", Value: "true")
            : new PropertyEdit("Suppress", Value: "false", Formula: "{customer.tier} = \"A\"", Syntax: "Crystal");
        string decimalFormula = invalidOnFirstRow
            ? "If CurrentFieldValue < 2 Then 11 Else 3"
            : "If CurrentFieldValue < 2 Then 1 Else 3";
        bytes = doc.SetObjectFormat(new(target, [suppressEdit, new("DecimalPlaces", Formula: decimalFormula, Syntax: "Crystal")]));

        using var input = JsonDocument.Parse("""
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":10,"customer.account_code":"D1"},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":20,"customer.account_code":"D2"},
             {"customer.name":"Cedar","customer.tier":"C","customer.credit_limit":30,"customer.account_code":"D3"}]
            """);
        if (invalidOnFirstRow)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(bytes, input.RootElement));
            Assert.Contains("N_Decimal_Places", error.Message);
            return;
        }
        string printed = await Print(bytes, input.RootElement);
        Assert.Equal(["Before0", "Before1", "Before2"], Regex.Matches(printed, @"Before\d+").Select(m => m.Value));
        Assert.DoesNotContain("1.1", printed);
        if (staticSuppress)
        {
            Assert.DoesNotContain("2.120", printed);
            Assert.DoesNotContain("3.120", printed);
        }
        else
        {
            Assert.Contains("2.120", printed);
            Assert.Contains("3.120", printed);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateSuppressedNumericFieldEvaluatesConditionalPrecisionAndPreservesSuppression(bool invalidDuplicate)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        string decimalFormula = invalidDuplicate
            ? "If {customer.tier} = \"B\" Then 11 Else 3"
            : "If {customer.tier} = \"B\" Then 4 Else 3";
        var changed = doc.SetObjectFormat(new(target, [
            new("SuppressDuplicate", Value: "true"),
            new("DecimalPlaces", Formula: decimalFormula, Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse("""
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":124.3489,"customer.account_code":"D1"},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":124.3489,"customer.account_code":"D2"},
             {"customer.name":"Cedar","customer.tier":"C","customer.credit_limit":-243.3218,"customer.account_code":"D3"}]
            """);
        if (invalidDuplicate)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
            Assert.Contains("N_Decimal_Places", error.Message);
            return;
        }
        string printed = await Print(changed, input.RootElement);
        Assert.Single(Regex.Matches(printed, @"124\.350(?!\d)"));
        Assert.DoesNotContain("124.3500", printed);
        Assert.Contains("-243.320", printed);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task SubreportHiddenNumericFieldEvaluatesOnlyPrintedChildRows(bool staticSuppress, bool invalidPrintedRow)
    {
        var doc = ReportDocument.Open(SharedInvoices);
        var target = Target(doc, "SubAmount", "/1");
        var suppressEdit = staticSuppress
            ? new PropertyEdit("Suppress", Value: "true")
            : new PropertyEdit("Suppress", Value: "false", Formula: "{invoice.invoice_id} = 11", Syntax: "Crystal");
        string decimalFormula = invalidPrintedRow
            ? "If {invoice.invoice_id} = 11 Then 11 Else 3"
            : "If {invoice.invoice_id} = 99 Then 11 Else 3";
        var changed = doc.SetObjectFormat(new(target, [suppressEdit, new("DecimalPlaces", Formula: decimalFormula, Syntax: "Crystal")]));
        using var input = JsonDocument.Parse(SharedInvoicesData);
        if (invalidPrintedRow)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
            Assert.Contains("N_Decimal_Places", error.Message);
            return;
        }
        string printed = await Print(changed, input.RootElement);
        Assert.DoesNotContain("17.000", printed);
        if (staticSuppress)
        {
            Assert.DoesNotContain("29.000", printed);
            Assert.DoesNotContain("41.000", printed);
        }
        else
        {
            Assert.Contains("29.000", printed);
            Assert.Contains("41.000", printed);
        }
    }
}
