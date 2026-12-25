using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class ConditionalCurrencyTests
{
    private static readonly byte[] Sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private static readonly byte[] InvoiceAging = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
    private static readonly byte[] SharedInvoices = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.rpt"));
    private static readonly string SharedInvoicesData = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json"));
    private const string Rows = """
        [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":124.3489,"customer.account_code":"D1"},
         {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":-246.8551,"customer.account_code":"D2"},
         {"customer.name":"Cedar","customer.tier":"C","customer.credit_limit":0,"customer.account_code":"D3"}]
        """;

    private static FormatTarget Target(ReportDocument doc, string name, string scope = "") => new(scope,
        (scope == "" ? doc.Layout : doc.Layout.Subreports.Single(s => s.Id == scope).Layout)
            .Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value);

    private static FormatProperty Prop(ReportDocument doc, FormatTarget target, string key) =>
        doc.InspectFormat(target).Properties.Single(p => p.Key == key);

    private static async Task<string> Print(byte[] report, JsonElement data)
    {
        var printed = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(printed.Warnings);
        return PrintedReport.ReadPage(printed.Pdf, 1).Text;
    }

    [Theory]
    [InlineData("DetCreditLimit", "Crystal",
        "If CurrentFieldValue = 0 Then crNoCurrencySymbol Else crFloatingCurrencySymbol",
        "If CurrentFieldValue < 0 Then \"EUR \" Else \"NOK \"")]
    [InlineData("DetBasicDoubleFn", "Basic",
        "If CurrentFieldValue = 0 Then\n Formula = crNoCurrencySymbol\nElse\n Formula = crFloatingCurrencySymbol\nEnd If",
        "If CurrentFieldValue < 0 Then\n Formula = \"EUR \"\nElse\n Formula = \"NOK \"\nEnd If")]
    public async Task ScalarFieldsReopenAndPrintNativeConditionalCurrency(string name, string syntax, string typeFormula, string symbolFormula)
    {
        var original = ReportDocument.Open(Sample);
        var target = Target(original, name);
        var changed = original.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", Value: "2", Formula: typeFormula, Syntax: syntax),
            new("CurrencySymbol", Value: "$", Formula: symbolFormula, Syntax: syntax)
        ]));
        var doc = ReportDocument.Open(changed);
        var typeProp = Prop(doc, target, "CurrencySymbolType");
        var symbolProp = Prop(doc, target, "CurrencySymbol");
        Assert.Equal(syntax, typeProp.Syntax);
        Assert.Equal(typeFormula, typeProp.Formula!.ReplaceLineEndings("\n"));
        Assert.Equal(syntax, symbolProp.Syntax);
        Assert.Equal(symbolFormula, symbolProp.Formula!.ReplaceLineEndings("\n"));

        var records = TslvReader.ReadAll(NativeReportFixture.Payload(changed));
        var hooks = records.Where(r => r.Tag == 249).SelectMany(r => NativeConditions.Hooks(r, 248, formulaPoolOnly: true)).ToArray();
        Assert.Equal(6, Assert.Single(hooks, h => h.Name == "Currency_Symbol_Type").Entry);
        Assert.Equal(11, Assert.Single(hooks, h => h.Name == "Currency_Symbol").Entry);

        // Re-applying identical formulas is byte-identical.
        Assert.Equal(changed, doc.SetObjectFormat(new(target, [
            new("CurrencySymbolType", Formula: typeFormula, Syntax: syntax),
            new("CurrencySymbol", Formula: symbolFormula, Syntax: syntax)
        ])));

        using var input = JsonDocument.Parse(Rows);
        var (band, index) = doc.Layout.Sections.SelectMany((s, band) => s.Objects.Select((o, index) => (o, band, index)))
            .Where(x => x.o.Name == name).Select(x => (x.band, x.index)).Single();
        var previewed = input.RootElement.EnumerateArray()
            .Select(r => Assert.IsType<string>(doc.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text))
            .ToArray();
        Assert.Equal(["NOK 124.35", "EUR -246.86", "0.00"], previewed);

        string printed = await Print(changed, input.RootElement);
        Assert.Contains("NOK 124.35", printed);
        Assert.Contains("EUR -246.86", printed);
        Assert.Contains("0.00", printed);

        // Clearing both formulas removes hooks and restores literal stored currency formatting.
        var cleared = ReportDocument.Open(doc.SetObjectFormat(new(target, [
            new("CurrencySymbolType", Formula: ""),
            new("CurrencySymbol", Formula: "")
        ])));
        Assert.Null(Prop(cleared, target, "CurrencySymbolType").Formula);
        Assert.Null(Prop(cleared, target, "CurrencySymbol").Formula);
        string afterClear = await Print(cleared.SaveDesign(new()), input.RootElement);
        Assert.Contains("$124.35", afterClear);
        Assert.DoesNotContain("NOK 124.35", afterClear);
    }

    [Theory]
    [InlineData("0", "\"kr \"", "124.35", "-246.86")]
    [InlineData("crNoCurrencySymbol", "\"kr \"", "124.35", "-246.86")]
    [InlineData("1", "\"kr \"", "kr     124.35", "kr    -246.86")]
    [InlineData("crFixedCurrencySymbol", "\"kr \"", "kr     124.35", "kr    -246.86")]
    [InlineData("2", "\"kr \"", "kr 124.35", "kr -246.86")]
    [InlineData("crFloatingCurrencySymbol", "\"kr \"", "kr 124.35", "kr -246.86")]
    [InlineData("DefaultAttribute", "\"kr \"", "kr 124.35", "kr -246.86")]
    [InlineData("crFloatingCurrencySymbol", "DefaultAttribute", "USD 124.35", "USD -246.86")]
    [InlineData("crFloatingCurrencySymbol", "\"\"", "124.35", "-246.86")]
    public async Task CurrencySymbolTypeAndDefaultAttributeMatchSap(string typeFormula, string symbolFormula, string firstExpected, string secondExpected)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", Value: "2", Formula: typeFormula, Syntax: "Crystal"),
            new("CurrencySymbol", Value: "USD ", Formula: symbolFormula, Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains(firstExpected, printed);
        Assert.Contains(secondExpected, printed);
    }

    [Fact]
    public async Task CurrencySymbolOnlyWithoutTypeFormulaHonorsStoredNoSymbol()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", "0"),
            new("CurrencySymbol", Formula: "\"kr \"", Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains("124.35", printed);
        Assert.DoesNotContain("kr ", printed);
    }

    [Fact]
    public async Task SystemDefaultWithConditionalCurrencyStillEvaluates()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "true"),
            new("CurrencySymbolType", Formula: "crFloatingCurrencySymbol", Syntax: "Crystal"),
            new("CurrencySymbol", Formula: "\"kr \"", Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains("kr 124.35", printed);
        Assert.Contains("-kr 246.86", printed);
    }

    [Fact]
    public async Task TenDecimalPlacesPreservesStoredCurrencySymbol()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "10"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"),
            new("Rounding", Value: "1", Formula: "2", Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains("$124.3500000000", printed);
        Assert.Contains("$-246.8600000000", printed);
    }

    [Theory]
    [InlineData("-1", "Crystal")]
    [InlineData("3", "Crystal")]
    [InlineData("1.5", "Crystal")]
    [InlineData("Formula = 3", "Basic")]
    public async Task InvalidCurrencySymbolTypeFailsPrintAndReportsPreviewDiagnostic(string formula, string syntax)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("CurrencySymbolType", Value: "2", Formula: formula, Syntax: syntax),
            new("CurrencySymbol", Value: "$")
        ]));
        var reopened = ReportDocument.Open(changed);
        using var input = JsonDocument.Parse(Rows);
        var preview = reopened.PreviewRow("", input.RootElement[0].GetRawText());
        Assert.NotEmpty(preview.Diagnostics);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
        Assert.Contains("Currency_Symbol_Type", ex.Message);
    }

    [Theory]
    [InlineData("CurrencySymbolType", "\"$\"", "Crystal")]
    [InlineData("CurrencySymbol", "123", "Crystal")]
    [InlineData("CurrencySymbol", "Formula = 123", "Basic")]
    public void TypeMismatchedCurrencyFormulaRejectedAtSave(string key, string formula, string syntax)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [
            new(key, Formula: formula, Syntax: syntax)
        ])));
    }

    [Fact]
    public async Task RuntimeErrorInCurrencySymbolFormulaReportsWarningAndPreviewDiagnostic()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", Value: "$", Formula: "ToText(1 / (CurrentFieldValue - CurrentFieldValue))", Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(Rows);
        var preview = ReportDocument.Open(changed).PreviewRow("", input.RootElement[0].GetRawText());
        Assert.NotEmpty(preview.Diagnostics);

        var printed = await PrintedReport.RenderAsync(changed, input.RootElement);
        Assert.NotEmpty(printed.Warnings);
    }

    [Theory]
    [InlineData("Crystal", "If CurrentFieldValue >= 500 Then crFloatingCurrencySymbol Else crNoCurrencySymbol", "If CurrentFieldValue >= 500 Then \"¥\" Else \"\"")]
    [InlineData("Basic", "If CurrentFieldValue >= 500 Then\n Formula = crFloatingCurrencySymbol\nElse\n Formula = crNoCurrencySymbol\nEnd If",
        "If CurrentFieldValue >= 500 Then\n Formula = \"¥\"\nElse\n Formula = \"\"\nEnd If")]
    public async Task CrossTabCurrencyOnlyFormulasEvaluateInPreviewAndPrint(string syntax, string typeFormula, string symbolFormula)
    {
        var original = ReportDocument.Open(InvoiceAging);
        // Cell 14 is the ordinary detail intersection (1,1) in InvoiceAging.rpt.
        var target = new FormatTarget("", 14) { FormatDialog = true };
        var changed = original.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", Value: "2", Formula: typeFormula, Syntax: syntax),
            new("CurrencySymbol", Value: "$", Formula: symbolFormula, Syntax: syntax)
        ]));
        var doc = ReportDocument.Open(changed);
        var grid = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        const string data = """
            [{"@AgingBucket":"Current","name":"North","amount_net":100,"amount_gross":125.5,"invoice_id":1},
             {"@AgingBucket":"Current","name":"South","amount_net":500,"amount_gross":750.25,"invoice_id":2}]
            """;
        var preview = doc.PreviewCrossTab(grid.Id, data, 0);
        var texts = preview.Rows.SelectMany(r => r).ToArray();
        Assert.Contains("125.50", texts);
        Assert.Contains("¥750.25", texts);

        using var input = JsonDocument.Parse(data);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains("125.50", printed);
        Assert.Contains("¥750.25", printed);
    }

    [Fact]
    public async Task CrossTabInvalidCurrencySymbolTypeBlanksOnlySelectedIntersection()
    {
        var original = ReportDocument.Open(InvoiceAging);
        var target = new FormatTarget("", 14) { FormatDialog = true };
        var changed = original.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("CurrencySymbolType", Value: "2", Formula: "3", Syntax: "Crystal"),
            new("CurrencySymbol", Value: "$")
        ]));
        var doc = ReportDocument.Open(changed);
        var grid = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        const string data = """[{"@AgingBucket":"Current","name":"North","amount_net":100,"amount_gross":125.5,"invoice_id":1}]""";
        var preview = doc.PreviewCrossTab(grid.Id, data, 0);
        // Detail cell (Current, North) is blanked; row/column totals remain intact.
        Assert.Equal(["Current", "", "125.50"], preview.Rows[0]);
        Assert.Equal(["Total", "125.50", "125.50"], preview.Rows[1]);

        using var input = JsonDocument.Parse(data);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains("Total", printed);
    }

    [Fact]
    public async Task UnsupportedCurrencyFormulaDoesNotDropUnrelatedPrintVariables()
    {
        var doc = ReportDocument.Open(Sample);
        var script = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        byte[] withVar = doc.SetScript(new("", "BasicHello", "Crystal", "String",
            "WhilePrintingRecords; Shared NumberVar n; n := n + 1; \"Var\" & ToText(n, 0)") { Ordinal = script.Ordinal });
        var withVarDoc = ReportDocument.Open(withVar);
        var target = Target(withVarDoc, "DetCreditLimit");
        var changed = withVarDoc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("CurrencySymbolType", Value: "2", Formula: "If Sum({customer.credit_limit}, {customer.account_code}) > 0 Then 2 Else 0", Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(Rows);
        var printed = await PrintedReport.RenderAsync(changed, input.RootElement);
        Assert.Contains(printed.Warnings, w => w.Contains("CurrencySymbolType"));
        string page = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        // Unrelated WhilePrintingRecords shared variables still evaluate cleanly.
        Assert.Contains("Var1", page);
        Assert.Contains("Var2", page);
    }

    [Fact]
    public async Task CurrencyComposesWithDecimalPlacesRoundingAndDisplayString()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var combined = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", Formula: "If CurrentFieldValue < 0 Then 3 Else 1", Syntax: "Crystal"),
            new("Rounding", Formula: "If CurrentFieldValue < 0 Then 1 Else 0", Syntax: "Crystal"),
            new("CurrencySymbolType", Formula: "If CurrentFieldValue < 0 Then crFloatingCurrencySymbol Else crNoCurrencySymbol", Syntax: "Crystal"),
            new("CurrencySymbol", Formula: "If CurrentFieldValue < 0 Then \"kr \" Else DefaultAttribute", Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(combined, input.RootElement);
        Assert.Contains("124.0", printed);
        Assert.Contains("kr -246.900", printed);

        // DisplayString wins over numeric currency formatting when both are set (DefaultAttribute prints blank in Crystal).
        var withDisplay = ReportDocument.Open(combined).SetObjectFormat(new(target, [
            new("DisplayString", Formula: "If CurrentFieldValue = 0 Then \"ZERO\" Else DefaultAttribute", Syntax: "Crystal")
        ]));
        string printedWithDisplay = await Print(withDisplay, input.RootElement);
        Assert.Contains("ZERO", printedWithDisplay);
        Assert.DoesNotContain("kr -246.900", printedWithDisplay);
    }

    [Fact]
    public async Task SubreportFieldSupportsConditionalCurrency()
    {
        var original = ReportDocument.Open(SharedInvoices);
        var target = Target(original, "SubAmount", "/1");
        var changed = original.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", Value: "2", Formula: "crFloatingCurrencySymbol", Syntax: "Crystal"),
            new("CurrencySymbol", Value: "$", Formula: "\"NOK \"", Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(SharedInvoicesData);
        string page = await Print(changed, input.RootElement);
        Assert.Contains("NOK ", page);
    }

    [Theory]
    [InlineData(false, "$124.35")]
    [InlineData(true, "124.35")]
    public async Task NullCurrencySymbolFollowsNullTreatmentAndMatchesSap(bool defaultValuesForNulls, string firstRowExpected)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", Value: "$", Formula: "{customer.account_code}", Syntax: "Crystal")
                { DefaultValuesForNulls = defaultValuesForNulls }
        ]));
        const string nullRows = """
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":124.35,"customer.account_code":null},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":-246.86,"customer.account_code":"NOK "}]
            """;
        var reopened = ReportDocument.Open(changed);
        var (band, index) = reopened.Layout.Sections.SelectMany((s, b) => s.Objects.Select((o, i) => (o, b, i)))
            .Where(x => x.o.Name == "DetCreditLimit").Select(x => (x.b, x.i)).Single();
        using var input = JsonDocument.Parse(nullRows);
        var preview0 = reopened.PreviewRow("", input.RootElement[0].GetRawText());
        Assert.Empty(preview0.Diagnostics);
        Assert.Equal(firstRowExpected, preview0.Sections[band].Objects[index].Text);

        string printed = await Print(changed, input.RootElement);
        Assert.Contains(firstRowExpected, printed);
        if (defaultValuesForNulls) Assert.DoesNotContain("$124.35", printed);
        Assert.Contains("NOK -246.86", printed);
    }

    [Fact]
    public async Task NullCurrencySymbolTypeUnderExceptionsForNullsFallsBackToStoredType()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", Value: "2", Formula: "If IsNull({customer.account_code}) Then ToNumber({customer.account_code}) Else 0", Syntax: "Crystal")
                { DefaultValuesForNulls = false },
            new("CurrencySymbol", Value: "$")
        ]));
        const string nullRows = """
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":124.35,"customer.account_code":null},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":-246.86,"customer.account_code":"1"}]
            """;
        using var input = JsonDocument.Parse(nullRows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains("$124.35", printed);
        Assert.Contains("-246.86", printed);
    }

    [Theory]
    [InlineData("true", null, "Crystal", "99")]
    [InlineData("false", "{customer.tier} = \"A\"", "Crystal", "If {customer.tier} = \"A\" Then 99 Else 2")]
    [InlineData("false", "Formula = {customer.tier} = \"A\"", "Basic", "If {customer.tier} = \"A\" Then 99 Else 2")]
    [InlineData("false", "OnFirstRecord", "Crystal", "If {customer.tier} = \"A\" Then 99 Else 2")]
    public async Task SuppressedFieldWithCurrencyOnlyFormulaStillRejectsInvalidType(string staticSuppress, string? suppressFormula, string suppressSyntax, string typeFormula)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var edits = new List<PropertyEdit>
        {
            new("SystemDefaults", "false"),
            new("Suppress", Value: staticSuppress, Formula: suppressFormula, Syntax: suppressFormula == null ? null : suppressSyntax),
            new("CurrencySymbolType", Value: "2", Formula: typeFormula, Syntax: "Crystal"),
            new("CurrencySymbol", Value: "$")
        };
        if (suppressFormula == "OnFirstRecord") edits.Add(new("CanGrow", Value: "true"));
        var changed = doc.SetObjectFormat(new(target, edits));
        using var input = JsonDocument.Parse(Rows);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
        Assert.Contains("Currency_Symbol_Type", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateSuppressedFieldEvaluatesCurrencyFormulaAndPreservesSuppression(bool invalidDuplicate)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        string typeFormula = invalidDuplicate
            ? "If {customer.tier} = \"B\" Then 99 Else 2"
            : "If {customer.tier} = \"B\" Then 0 Else 2";
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("SuppressDuplicate", Value: "true"),
            new("CurrencySymbolType", Value: "2", Formula: typeFormula, Syntax: "Crystal"),
            new("CurrencySymbol", Value: "kr ")
        ]));
        const string dupRows = """
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":124.35,"customer.account_code":"D1"},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":124.35,"customer.account_code":"D2"},
             {"customer.name":"Cedar","customer.tier":"C","customer.credit_limit":-246.86,"customer.account_code":"D3"}]
            """;
        using var input = JsonDocument.Parse(dupRows);
        if (invalidDuplicate)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
            Assert.Contains("Currency_Symbol_Type", error.Message);
            return;
        }
        string printed = await Print(changed, input.RootElement);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(printed, @"kr 124\.35"));
        Assert.Contains("kr -246.86", printed);
    }
}
