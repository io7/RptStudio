using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class ConditionalRoundingTests
{
    private static readonly byte[] Sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private static readonly byte[] SharedInvoices = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.rpt"));
    private static readonly string SharedInvoicesData = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json"));
    private const string Rows = """
        [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":124.3489,"customer.account_code":"D1"},
         {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":-246.8551,"customer.account_code":"D2"},
         {"customer.name":"Cedar","customer.tier":"C","customer.credit_limit":2799.5001,"customer.account_code":"D3"},
         {"customer.name":"Dove","customer.tier":"D","customer.credit_limit":0,"customer.account_code":"D4"},
         {"customer.name":"Elder","customer.tier":"E","customer.credit_limit":13.4997,"customer.account_code":"D5"}]
        """;
    private const string Crystal = "If CurrentFieldValue < 0 Then 2 Else -1";
    private const string Basic = "If CurrentFieldValue < 0 Then\n Formula = 2\nElse\n Formula = -1\nEnd If";

    private static FormatTarget Target(ReportDocument doc, string name, string scope = "") => new(scope,
        (scope == "" ? doc.Layout : doc.Layout.Subreports.Single(s => s.Id == scope).Layout)
            .Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value);
    private static FormatTarget SectionTarget(ReportDocument doc, string name) => new("",
        Section: doc.Layout.Sections.Select((section, index) => (section, index)).Single(x => x.section.Name == name).index);
    private static FormatProperty Rounding(ReportDocument doc, FormatTarget target) =>
        doc.InspectFormat(target).Properties.Single(p => p.Key == "Rounding");
    private static async Task<string> Print(byte[] report, JsonElement data)
    {
        var printed = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(printed.Warnings);
        return PrintedReport.ReadPage(printed.Pdf, 1).Text;
    }

    [Theory]
    [InlineData("DetCreditLimit", "Crystal", Crystal)]
    [InlineData("DetBasicDoubleFn", "Basic", Basic)]
    public async Task NumericAndCurrencyFieldsReopenAndPrintNativeConditionalRounding(string name, string syntax, string source)
    {
        var original = ReportDocument.Open(Sample);
        var target = Target(original, name);
        var changed = original.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "4"),
            new("Rounding", Value: "7", Formula: source, Syntax: syntax)
        ]));
        var doc = ReportDocument.Open(changed);
        var rule = Rounding(doc, target);
        Assert.Equal(syntax, rule.Syntax);
        Assert.Equal(source, rule.Formula!.ReplaceLineEndings("\n"));
        var records = TslvReader.ReadAll(NativeReportFixture.Payload(changed));
        var slot = Assert.Single(records.Where(r => r.Tag == 249).SelectMany(r =>
            NativeConditions.Hooks(r, 248, formulaPoolOnly: true)), h => h.Name == "Rounding_Type");
        Assert.Equal(5, slot.Entry);
        Assert.Equal(changed, doc.SetObjectFormat(new(target, [new("Rounding", Formula: source, Syntax: syntax)])));

        using var input = JsonDocument.Parse(Rows);
        var (band, index) = doc.Layout.Sections.SelectMany((s, band) => s.Objects.Select((o, index) => (o, band, index)))
            .Where(x => x.o.Name == name).Select(x => (x.band, x.index)).Single();
        var amounts = input.RootElement.EnumerateArray().Select(r => Assert.IsType<string>(doc.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text)).ToArray();
        Assert.Equal(["120.0000", "-246.8600", "2,800.0000", "0.0000", "10.0000"], amounts);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains("120.0000", printed);
        Assert.Contains("-246.8600", printed);
        Assert.Contains("2,800.0000", printed);
        Assert.Contains("10.0000", printed);

        var cleared = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("Rounding", Formula: "")])));
        Assert.Null(Rounding(cleared, target).Formula);
        string afterClear = await Print(cleared.SaveDesign(new()), input.RootElement);
        Assert.Contains("124.3489", afterClear);
        Assert.DoesNotContain("120.0000", afterClear);
    }

    [Theory]
    [InlineData("-6", "0.0000", "0.0000")]
    [InlineData("-1", "120.0000", "-250.0000")]
    [InlineData("0", "124.0000", "-247.0000")]
    [InlineData("1", "124.3000", "-246.9000")]
    [InlineData("10", "124.3489", "-246.8551")]
    [InlineData("DefaultAttribute", "124.3489", "-246.8551")]
    [InlineData("If CurrentFieldValue > 0 Then DefaultAttribute Else 0", "124.3489", "-247.0000")]
    public async Task RoundingBoundsAndDefaultAttributeMatchSap(string formula, string firstExpected, string secondExpected)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "4"),
            new("Rounding", Value: "7", Formula: formula, Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains(firstExpected, printed);
        Assert.Contains(secondExpected, printed);
        Assert.DoesNotContain("-0.0000", printed);
    }

    [Fact]
    public async Task SystemDefaultWithConditionalRoundingEvaluatesOnSystemPrecision()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "true"),
            new("Rounding", Formula: "If CurrentFieldValue < 0 Then 3 Else 0", Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains("124.00", printed);
        Assert.Contains("-246.86", printed);
        Assert.Contains("2,800.00", printed);
        Assert.Contains("13.00", printed);
    }

    [Theory]
    [InlineData(false, "Crystal", "If CurrentFieldValue < 0 Then 1 Else 0", "124.00", "-246.900", "2,800.00")]
    [InlineData(false, "Basic", "Formula = -1", "120.00", "-250.000", "2,800.00")]
    [InlineData(false, "Crystal", "-6", "0.00", "0.000", "0.00")]
    [InlineData(false, "Crystal", "PageNumber - 1", "124.00", "-247.000", "2,800.00")]
    [InlineData(false, "Crystal", "DefaultAttribute", "124.35", "-246.855", "2,799.50")]
    [InlineData(true, "Crystal", "2", "124.35", "-246.860", "2,799.50")]
    public async Task CombinedConditionalDecimalsAndRoundingMatchSap(bool systemDefaults, string roundingSyntax, string roundingFormula,
        string firstExpected, string secondExpected, string thirdExpected)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", systemDefaults ? "true" : "false"),
            new("DecimalPlaces", Value: "4", Formula: "If CurrentFieldValue < 0 Then 3 Else 2", Syntax: "Crystal"),
            new("Rounding", Value: "7", Formula: roundingFormula, Syntax: roundingSyntax)
        ]));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains(firstExpected, printed);
        Assert.Contains(secondExpected, printed);
        Assert.Contains(thirdExpected, printed);
        Assert.DoesNotContain("-0.000", printed);
    }

    [Theory]
    [InlineData("-7")]
    [InlineData("11")]
    [InlineData("17")]
    [InlineData("18")]
    [InlineData("2.7")]
    [InlineData("0.01")]
    public async Task InvalidPrintedRoundingRejectsExport(string formula)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [new("Rounding", Formula: formula)]));
        using var input = JsonDocument.Parse(Rows);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
        Assert.Contains("Rounding_Type", error.Message);
    }

    [Theory]
    [InlineData("DetCreditLimit", "true", null, "Crystal", "11")]
    [InlineData("DetBasicDoubleFn", "true", null, "Crystal", "If CurrentFieldValue < 0 Then -7 Else 2")]
    [InlineData("DetCreditLimit", "false", "{customer.tier} = \"A\"", "Crystal", "If {customer.tier} = \"A\" Then 11 Else 2")]
    [InlineData("DetCreditLimit", "false", "Formula = {customer.tier} = \"A\"", "Basic", "If {customer.tier} = \"A\" Then 11 Else 2")]
    [InlineData("DetCreditLimit", "false", "OnFirstRecord", "Crystal", "If {customer.tier} = \"A\" Then -7 Else 2")]
    public async Task SuppressedNumericFieldsStillRejectInvalidConditionalRounding(string name, string staticSuppress, string? suppressFormula, string suppressSyntax, string roundingFormula)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, name);
        var edits = new List<PropertyEdit>
        {
            new("Suppress", Value: staticSuppress, Formula: suppressFormula, Syntax: suppressFormula == null ? null : suppressSyntax),
            new("Rounding", Formula: roundingFormula, Syntax: "Crystal")
        };
        if (suppressFormula == "OnFirstRecord") edits.Add(new("CanGrow", Value: "true"));
        var changed = doc.SetObjectFormat(new(target, edits));
        using var input = JsonDocument.Parse(Rows);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
        Assert.Contains("Rounding_Type", error.Message);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SuppressedSectionDoesNotEvaluateConditionalRoundingForSkippedRows(bool staticSection, bool hideObject)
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
            new("Rounding", Formula: staticSection ? "11" : "If {customer.tier} = \"A\" Then 11 Else -1", Syntax: "Crystal")
        };
        if (hideObject) edits.Add(new("Suppress", Value: "true"));
        bytes = reopened.SetObjectFormat(new(field, edits));
        using var input = JsonDocument.Parse("""
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":124.3489,"customer.account_code":"D1"},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":-246.8551,"customer.account_code":"D2"}]
            """);
        string printed = await Print(bytes, input.RootElement);
        Assert.DoesNotContain("Aster", printed);
        if (staticSection) Assert.DoesNotContain("Birch", printed);
        else
        {
            Assert.Contains("Birch", printed);
            if (hideObject) Assert.DoesNotContain("-250.00", printed);
            else Assert.Contains("-250.00", printed);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateSuppressedNumericFieldEvaluatesConditionalRoundingAndPreservesSuppression(bool invalidDuplicate)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        string roundingFormula = invalidDuplicate
            ? "If {customer.tier} = \"B\" Then -7 Else 0"
            : "If {customer.tier} = \"B\" Then -1 Else 0";
        var changed = doc.SetObjectFormat(new(target, [
            new("SuppressDuplicate", Value: "true"),
            new("Rounding", Formula: roundingFormula, Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse("""
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":124.3489,"customer.account_code":"D1"},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":124.3489,"customer.account_code":"D2"},
             {"customer.name":"Cedar","customer.tier":"C","customer.credit_limit":-246.8551,"customer.account_code":"D3"}]
            """);
        if (invalidDuplicate)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
            Assert.Contains("Rounding_Type", error.Message);
            return;
        }
        string printed = await Print(changed, input.RootElement);
        Assert.Single(Regex.Matches(printed, @"124\.00(?!\d)"));
        Assert.DoesNotContain("120.00", printed);
        Assert.Contains("-247.00", printed);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task SubreportHiddenNumericFieldEvaluatesRoundingOnlyOnPrintedChildRows(bool staticSuppress, bool invalidPrintedRow)
    {
        var doc = ReportDocument.Open(SharedInvoices);
        var target = Target(doc, "SubAmount", "/1");
        var suppressEdit = staticSuppress
            ? new PropertyEdit("Suppress", Value: "true")
            : new PropertyEdit("Suppress", Value: "false", Formula: "{invoice.invoice_id} = 11", Syntax: "Crystal");
        string roundingFormula = invalidPrintedRow
            ? "If {invoice.invoice_id} = 11 Then 11 Else -1"
            : "If {invoice.invoice_id} = 99 Then 11 Else -1";
        var changed = doc.SetObjectFormat(new(target, [suppressEdit, new("Rounding", Formula: roundingFormula, Syntax: "Crystal")]));
        using var input = JsonDocument.Parse(SharedInvoicesData);
        if (invalidPrintedRow)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
            Assert.Contains("Rounding_Type", error.Message);
            return;
        }
        string printed = await Print(changed, input.RootElement);
        Assert.DoesNotContain("20.00", printed);
        if (staticSuppress)
        {
            Assert.DoesNotContain("30.00", printed);
            Assert.DoesNotContain("40.00", printed);
        }
        else
        {
            Assert.Contains("30.00", printed);
            Assert.Contains("40.00", printed);
        }
    }

    [Fact]
    public async Task DisplayStringTakesPrecedenceOverConditionalRounding()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("Rounding", Formula: "-1", Syntax: "Crystal"),
            new("DisplayString", Formula: "If CurrentFieldValue < 0 Then \"NEG\" Else DefaultAttribute", Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse("""
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":124.3489,"customer.account_code":"D1"},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":-246.8551,"customer.account_code":"D2"}]
            """);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains("NEG", printed);
        Assert.DoesNotContain("120.00", printed);
        Assert.DoesNotContain("-250.00", printed);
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
    public async Task HiddenStatefulFormulaEvaluatesOnceInFieldOrderBeforeItsConditionalRounding(bool staticSuppress, bool invalidOnFirstRow)
    {
        var bytes = ChangeScript(Sample, "BasicHello", "Crystal", "String",
            "WhilePrintingRecords; Shared NumberVar n; \"Before\" & ToText(n, 0)");
        bytes = ChangeScript(bytes, "BasicDoubleFn", "Crystal", "Number",
            "WhilePrintingRecords; Shared NumberVar n; n := n + 1; n * 100 + 4.3489");
        var doc = ReportDocument.Open(bytes);
        var target = Target(doc, "DetBasicDoubleFn");
        var suppressEdit = staticSuppress
            ? new PropertyEdit("Suppress", Value: "true")
            : new PropertyEdit("Suppress", Value: "false", Formula: "{customer.tier} = \"A\"", Syntax: "Crystal");
        string roundingFormula = invalidOnFirstRow
            ? "If CurrentFieldValue < 200 Then -7 Else -1"
            : "If CurrentFieldValue < 200 Then 0 Else -1";
        bytes = doc.SetObjectFormat(new(target, [suppressEdit, new("Rounding", Formula: roundingFormula, Syntax: "Crystal")]));

        using var input = JsonDocument.Parse("""
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":10,"customer.account_code":"D1"},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":20,"customer.account_code":"D2"},
             {"customer.name":"Cedar","customer.tier":"C","customer.credit_limit":30,"customer.account_code":"D3"}]
            """);
        if (invalidOnFirstRow)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(bytes, input.RootElement));
            Assert.Contains("Rounding_Type", error.Message);
            return;
        }
        string printed = await Print(bytes, input.RootElement);
        Assert.Equal(["Before0", "Before1", "Before2"], Regex.Matches(printed, @"Before\d+").Select(m => m.Value));
        Assert.DoesNotContain("104.00", printed);
        if (staticSuppress)
        {
            Assert.DoesNotContain("200.00", printed);
            Assert.DoesNotContain("300.00", printed);
        }
        else
        {
            Assert.Contains("200.00", printed);
            Assert.Contains("300.00", printed);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConditionalRoundingPreservesDynamicCurrencySymbolInScalarPrintAndPreview(bool alsoDecimals)
    {
        var original = ReportDocument.Open(Sample);
        var target = Target(original, "DetCreditLimit");
        byte[] withCurrency = ConditionalDecimalsTests.WithCurrencyFormulas(Sample, target.Index,
            "If {customer.tier} = \"A\" Then \"¥\" Else If {customer.tier} = \"C\" Then DefaultAttribute Else \"kr \"",
            "If {customer.tier} = \"D\" Then crNoCurrencySymbol Else crFloatingCurrencySymbol");
        var edits = new List<PropertyEdit>
        {
            new("SystemDefaults", "false"),
            new("DecimalPlaces", Value: "2", Formula: alsoDecimals ? "If {customer.tier} = \"A\" Then 0 Else 3" : null, Syntax: alsoDecimals ? "Crystal" : null),
            new("Rounding", Value: "9", Formula: "If {customer.tier} = \"A\" Then 0 Else If {customer.tier} = \"B\" Then -1 Else If {customer.tier} = \"C\" Then DefaultAttribute Else -6", Syntax: "Crystal")
        };
        byte[] combined = ReportDocument.Open(withCurrency).SetObjectFormat(new(target, edits));
        var doc = ReportDocument.Open(combined);
        const string rows = """
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":1234.567,"customer.account_code":"D1"},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":-1234.567,"customer.account_code":"D2"},
             {"customer.name":"Cedar","customer.tier":"C","customer.credit_limit":99.9999,"customer.account_code":"D3"},
             {"customer.name":"Dove","customer.tier":"D","customer.credit_limit":-246.8551,"customer.account_code":"D4"}]
            """;
        string[] expected = alsoDecimals
            ? ["¥1,235", "kr -1,230.000", "$100.000", "0.000"]
            : ["¥1,235.00", "kr -1,230.00", "$100.00", "0.00"];

        using var input = JsonDocument.Parse(rows);
        var (band, index) = doc.Layout.Sections.SelectMany((s, b) => s.Objects.Select((o, i) => (o, b, i)))
            .Where(x => x.o.Name == "DetCreditLimit").Select(x => (x.b, x.i)).Single();
        var previewed = input.RootElement.EnumerateArray().Select(r =>
        {
            var preview = doc.PreviewRow("", r.GetRawText());
            Assert.Empty(preview.Diagnostics);
            return Assert.IsType<string>(preview.Sections[band].Objects[index].Text);
        }).ToArray();
        Assert.Equal(expected, previewed);

        var printed = await PrintedReport.RenderAsync(combined, input.RootElement);
        Assert.Empty(printed.Warnings);
        Assert.Equal(expected, ConditionalDecimalsTests.PrintedCreditLimitLines(printed.Pdf));
    }

    [Fact]
    public async Task UnsupportedCurrencySymbolWithConditionalRoundingWarnsAndPreservesOtherVariables()
    {
        var bytes = ChangeScript(Sample, "BasicHello", "Crystal", "String",
            "WhilePrintingRecords; Shared NumberVar n; n := n + 1; \"Var\" & ToText(n, 0)");
        var doc = ReportDocument.Open(bytes);
        var target = Target(doc, "DetCreditLimit");
        byte[] withUnsupported = ConditionalDecimalsTests.WithCurrencyFormulas(bytes, target.Index,
            "If Sum({customer.credit_limit}, {customer.account_code}) > 0 Then \"¥\" Else \"kr \"", null);
        byte[] combined = ReportDocument.Open(withUnsupported).SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("Rounding", Value: "9", Formula: "-1", Syntax: "Crystal")
        ]));

        using var input = JsonDocument.Parse("""
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":124.3489,"customer.account_code":"D1"},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":-243.3218,"customer.account_code":"D2"}]
            """);
        var printed = await PrintedReport.RenderAsync(combined, input.RootElement);
        Assert.Contains(printed.Warnings, w => w.Contains("CurrencySymbol", StringComparison.Ordinal));
        string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Equal(["Var1", "Var2"], Regex.Matches(text, @"Var\d+").Select(m => m.Value));
        string[] currencyCells = Regex.Matches(text, @"\b[AB]\s+(.+?)Var[12]\b")
            .Select(match => match.Groups[1].Value.Trim()).ToArray();
        // The symbol stays as stored, and the rule beside it still works.
        Assert.Equal(["$120.00", "$-240.00"], currencyCells);
    }

    [Fact]
    public async Task UnsupportedRoundingFormulaWarnsAndPreservesOtherVariables()
    {
        var bytes = ChangeScript(Sample, "BasicHello", "Crystal", "String",
            "WhilePrintingRecords; Shared NumberVar n; n := n + 1; \"Var\" & ToText(n, 0)");
        var doc = ReportDocument.Open(bytes);
        var target = Target(doc, "DetCreditLimit");
        byte[] combined = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("Rounding", Value: "9", Formula: "If Sum({customer.credit_limit}, {customer.account_code}) > 0 Then -1 Else 0", Syntax: "Crystal")
        ]));

        using var input = JsonDocument.Parse("""
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":124.3489,"customer.account_code":"D1"},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":-243.3218,"customer.account_code":"D2"}]
            """);
        var printed = await PrintedReport.RenderAsync(combined, input.RootElement);
        Assert.Contains(printed.Warnings, w => w.Contains("Rounding", StringComparison.Ordinal));
        string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Equal(["Var1", "Var2"], Regex.Matches(text, @"Var\d+").Select(m => m.Value));
    }

    [Fact]
    public async Task RoundingFinerThanDecimalsRoundsOnceAndStoredCoarseRoundingSurvivesDefaultAttribute()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        // Stored rounding = 12 (-1, tens) is coarser than stored decimals = 2; row 1 returns DefaultAttribute
        // (must still apply stored tens rounding), row 2 returns 3 (finer than 2 decimals: -246.8549 must round
        // once at 2 decimals -> -246.85, NOT twice 3->2 -> -246.86).
        byte[] edited = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", Value: "2"),
            new("Rounding", Value: "12", Formula: "If {customer.tier} = \"A\" Then DefaultAttribute Else 3", Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse("""
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":124.3489,"customer.account_code":"D1"},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":-246.8549,"customer.account_code":"D2"}]
            """);
        var updated = ReportDocument.Open(edited);
        var (band, index) = updated.Layout.Sections.SelectMany((s, b) => s.Objects.Select((o, i) => (o, b, i)))
            .Where(x => x.o.Name == "DetCreditLimit").Select(x => (x.b, x.i)).Single();
        var previewed = input.RootElement.EnumerateArray().Select(r =>
        {
            var preview = updated.PreviewRow("", r.GetRawText());
            Assert.Empty(preview.Diagnostics);
            return Assert.IsType<string>(preview.Sections[band].Objects[index].Text);
        }).ToArray();
        Assert.Equal(["120.00", "-246.85"], previewed);

        var printed = await PrintedReport.RenderAsync(edited, input.RootElement);
        Assert.Empty(printed.Warnings);
        Assert.Equal(["120.00", "-246.85"], ConditionalDecimalsTests.PrintedCreditLimitLines(printed.Pdf));
    }
}
