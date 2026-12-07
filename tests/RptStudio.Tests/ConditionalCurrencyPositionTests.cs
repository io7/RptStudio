using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class ConditionalCurrencyPositionTests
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
        "If CurrentFieldValue < 0 Then crTrailingCurrencyInsideNegative Else crLeadingCurrencyOutsideNegative")]
    [InlineData("DetBasicDoubleFn", "Basic",
        "If CurrentFieldValue < 0 Then\n Formula = crTrailingCurrencyInsideNegative\nElse\n Formula = crLeadingCurrencyOutsideNegative\nEnd If")]
    public async Task ScalarFieldsReopenAndPrintNativeConditionalCurrencyPosition(string name, string syntax, string positionFormula)
    {
        var original = ReportDocument.Open(Sample);
        var target = Target(original, name);
        var changed = original.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("Negative", "3"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", Value: "0", Formula: positionFormula, Syntax: syntax)
        ]));
        var doc = ReportDocument.Open(changed);
        var prop = Prop(doc, target, "CurrencyPosition");
        Assert.Equal(syntax, prop.Syntax);
        Assert.Equal(positionFormula, prop.Formula!.ReplaceLineEndings("\n"));

        var records = TslvReader.ReadAll(NativeReportFixture.Payload(changed));
        var hooks = records.Where(r => r.Tag == 249).SelectMany(r => NativeConditions.Hooks(r, 248, formulaPoolOnly: true)).ToArray();
        Assert.Equal(8, Assert.Single(hooks, h => h.Name == "Currency_Position_Type").Entry);

        // Re-applying the identical formula is byte-identical.
        Assert.Equal(changed, doc.SetObjectFormat(new(target, [
            new("CurrencyPosition", Formula: positionFormula, Syntax: syntax)
        ])));

        using var input = JsonDocument.Parse(Rows);
        var (band, index) = doc.Layout.Sections.SelectMany((s, band) => s.Objects.Select((o, index) => (o, band, index)))
            .Where(x => x.o.Name == name).Select(x => (x.band, x.index)).Single();
        var previewed = input.RootElement.EnumerateArray()
            .Select(r => Assert.IsType<string>(doc.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text).TrimEnd('\u00A0'))
            .ToArray();
        Assert.Equal(["$124.35", "(246.86$)", "$0.00"], previewed);

        string printed = await Print(changed, input.RootElement);
        Assert.Contains("$124.35", printed);
        Assert.Contains("(246.86$)", printed);
        Assert.Contains("$0.00", printed);

        // Clearing the formula removes the hook and restores literal stored position 0 ($(246.86)).
        var cleared = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("CurrencyPosition", Formula: "")])));
        Assert.Null(Prop(cleared, target, "CurrencyPosition").Formula);
        string afterClear = await Print(cleared.SaveDesign(new()), input.RootElement);
        Assert.Contains("$(246.86)", afterClear);
        Assert.DoesNotContain("(246.86$)", afterClear);
    }

    // Verified against licensed SAP Crystal Reports SP40 (RPT-SAP-REF) across all four
    // CrCurrencyPositionFormatEnum values, both numeric literals and Crystal constants,
    // and all three signed negative formats.
    [Theory]
    [InlineData("1", "0", "$-246.86")]
    [InlineData("1", "crLeadingCurrencyOutsideNegative", "$-246.86")]
    [InlineData("1", "1", "-$246.86")]
    [InlineData("1", "crLeadingCurrencyInsideNegative", "-$246.86")]
    [InlineData("1", "2", "-246.86$")]
    [InlineData("1", "crTrailingCurrencyOutsideNegative", "-246.86$")]
    [InlineData("1", "3", "-246.86$")]
    [InlineData("1", "crTrailingCurrencyInsideNegative", "-246.86$")]
    [InlineData("2", "0", "$246.86-")]
    [InlineData("2", "1", "$246.86-")]
    [InlineData("2", "2", "246.86-$")]
    [InlineData("2", "3", "246.86$-")]
    [InlineData("3", "0", "$(246.86)")]
    [InlineData("3", "crLeadingCurrencyOutsideNegative", "$(246.86)")]
    [InlineData("3", "1", "($246.86)")]
    [InlineData("3", "crLeadingCurrencyInsideNegative", "($246.86)")]
    [InlineData("3", "2", "(246.86)$")]
    [InlineData("3", "crTrailingCurrencyOutsideNegative", "(246.86)$")]
    [InlineData("3", "3", "(246.86$)")]
    [InlineData("3", "crTrailingCurrencyInsideNegative", "(246.86$)")]
    [InlineData("3", "DefaultAttribute", "(246.86)$")]
    public async Task AllFourPositionsAndConstantsMatchSapAcrossNegativeFormats(string negative, string formula, string expectedNegative)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("Negative", negative),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", Value: "2", Formula: formula, Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains(expectedNegative, printed);
    }

    [Theory]
    [InlineData("0", "2", "$-246.86")]
    [InlineData("2", "0", "-246.86$")]
    [InlineData("DefaultAttribute", "0", "$-246.86")]
    [InlineData("DefaultAttribute", "2", "-246.86$")]
    public async Task SystemDefaultFieldsHonorCurrencyPositionFormulaAndFallbackToStoredPosition(string formula, string storedPosition, string expectedNegative)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "true"),
            new("Negative", "3"),
            new("CurrencySymbolType", "1"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", Value: storedPosition, Formula: formula, Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains(expectedNegative, printed);
    }

    [Fact]
    public async Task NullPositionFormulaFollowsNullTreatmentPolicy()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        const string nullRows = """
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":-124.35,"customer.account_code":null},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":-246.86,"customer.account_code":"3"}]
            """;
        using var input = JsonDocument.Parse(nullRows);

        // Exceptions for Nulls: null column falls back to stored CurrencyPosition (2 => (124.35)$).
        var excDoc = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("Negative", "3"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", "1"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", Value: "2", Formula: "ToNumber({customer.account_code})", Syntax: "Crystal")
            { DefaultValuesForNulls = false }
        ]));
        string excPrinted = await Print(excDoc, input.RootElement);
        Assert.Contains("(124.35)$", excPrinted);
        Assert.Contains("(246.86$)", excPrinted);

        var reopenedExc = ReportDocument.Open(excDoc);
        var (band, index) = reopenedExc.Layout.Sections.SelectMany((s, band) => s.Objects.Select((o, index) => (o, band, index)))
            .Where(x => x.o.Name == "DetCreditLimit").Select(x => (x.band, x.index)).Single();
        var previewExc = reopenedExc.PreviewRow("", input.RootElement[0].GetRawText());
        Assert.Empty(previewExc.Diagnostics);
        Assert.Equal("(124.35)$", previewExc.Sections[band].Objects[index].Text);

        // Default Values for Nulls: null string becomes "" rather than falling back to stored position.
        var defDoc = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("Negative", "3"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", "1"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", Value: "2", Formula: "If {customer.account_code} = \"\" Then 0 Else 3", Syntax: "Crystal")
            { DefaultValuesForNulls = true }
        ]));
        string defPrinted = await Print(defDoc, input.RootElement);
        Assert.Contains("$(124.35)", defPrinted);
        Assert.Contains("(246.86$)", defPrinted);
    }

    [Theory]
    [InlineData("-1", "Crystal", false, "1")]
    [InlineData("4", "Crystal", false, "1")]
    [InlineData("1.5", "Crystal", false, "1")]
    [InlineData("Formula = 4", "Basic", false, "1")]
    [InlineData("4", "Crystal", true, "1")]
    [InlineData("4", "Crystal", false, "0")]
    public async Task InvalidCurrencyPositionFailsPrintAndReportsPreviewDiagnostic(string badFormula, string syntax, bool suppressed, string symbolType)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("Suppress", suppressed ? "true" : "false"),
            new("CurrencySymbolType", symbolType),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", Value: "0", Formula: badFormula, Syntax: syntax)
        ]));
        var reopened = ReportDocument.Open(changed);
        using var input = JsonDocument.Parse(Rows);

        var preview = reopened.PreviewRow("", input.RootElement[0].GetRawText());
        Assert.NotEmpty(preview.Diagnostics);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
        Assert.Contains("Currency_Position_Type", ex.Message);
    }

    [Theory]
    [InlineData("\"2\"", "Crystal")]
    [InlineData("Formula = \"2\"", "Basic")]
    public void TypeMismatchedCurrencyPositionFormulaRejectedAtSave(string formula, string syntax)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [
            new("CurrencyPosition", Formula: formula, Syntax: syntax)
        ])));
    }

    [Fact]
    public async Task AllFiveNumericHooksCombineCleanlyOnScalarAndCanGrowSuppressedFields()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("CanGrow", "true"),
            new("Suppress", Formula: "CurrentFieldValue = 0", Syntax: "Crystal"),
            new("Negative", "3"),
            new("DecimalPlaces", Formula: "If CurrentFieldValue < 0 Then 3 Else 1", Syntax: "Crystal"),
            new("Rounding", Formula: "If CurrentFieldValue < 0 Then 1 Else 0", Syntax: "Crystal"),
            new("CurrencySymbolType", Formula: "If CurrentFieldValue < 0 Then crFloatingCurrencySymbol Else crNoCurrencySymbol", Syntax: "Crystal"),
            new("CurrencyPosition", Formula: "If CurrentFieldValue < 0 Then crTrailingCurrencyInsideNegative Else crLeadingCurrencyOutsideNegative", Syntax: "Crystal"),
            new("CurrencySymbol", Formula: "If CurrentFieldValue < 0 Then \" kr\" Else DefaultAttribute", Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains("124.0", printed);
        Assert.Contains("(246.900 kr)", printed);
        Assert.DoesNotContain("Cedar D3 C 0.0", printed);
    }

    [Theory]
    [InlineData("true", null, "Crystal", "4")]
    [InlineData("false", "{customer.tier} = \"A\"", "Crystal", "If {customer.tier} = \"A\" Then 4 Else 2")]
    [InlineData("false", "Formula = {customer.tier} = \"A\"", "Basic", "If {customer.tier} = \"A\" Then 4 Else 2")]
    [InlineData("false", "OnFirstRecord", "Crystal", "If {customer.tier} = \"A\" Then 4 Else 2")]
    public async Task SuppressedFieldWithCurrencyPositionOnlyFormulaStillRejectsInvalidPosition(string staticSuppress, string? suppressFormula, string suppressSyntax, string posFormula)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var edits = new List<PropertyEdit>
        {
            new("SystemDefaults", "false"),
            new("Suppress", Value: staticSuppress, Formula: suppressFormula, Syntax: suppressFormula == null ? null : suppressSyntax),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", Value: "0", Formula: posFormula, Syntax: "Crystal")
        };
        if (suppressFormula == "OnFirstRecord") edits.Add(new("CanGrow", Value: "true"));
        var changed = doc.SetObjectFormat(new(target, edits));
        using var input = JsonDocument.Parse(Rows);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
        Assert.Contains("Currency_Position_Type", error.Message);
    }

    [Fact]
    public async Task CrossTabSummaryCellSupportsConditionalCurrencyPositionOnly()
    {
        var doc = ReportDocument.Open(InvoiceAging);
        var cell = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.GridId != null && o.FormatIndex == 14);
        var target = new FormatTarget("", cell.FormatIndex!.Value);
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("Negative", "3"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", Formula: "If CurrentFieldValue < 0 Then crTrailingCurrencyInsideNegative Else crLeadingCurrencyOutsideNegative", Syntax: "Crystal")
        ]));
        var reopened = ReportDocument.Open(changed);
        Assert.Equal("If CurrentFieldValue < 0 Then crTrailingCurrencyInsideNegative Else crLeadingCurrencyOutsideNegative",
            Prop(reopened, target, "CurrencyPosition").Formula);

        const string agingRows = """
            [{"@AgingBucket":"Current","name":"North","amount_net":-100,"amount_gross":-125.5,"invoice_id":1},
             {"@AgingBucket":"Current","name":"South","amount_net":500,"amount_gross":750.25,"invoice_id":2}]
            """;
        using var input = JsonDocument.Parse(agingRows);
        var grid = reopened.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var preview = reopened.PreviewCrossTab(grid.Id, agingRows, 0);
        var allCells = preview.Rows.SelectMany(r => r).ToArray();
        Assert.Contains("(125.50$)", allCells);
        Assert.Contains("$750.25", allCells);

        string printed = await Print(changed, input.RootElement);
        Assert.Contains("(125.50$)", printed);
        Assert.Contains("$750.25", printed);
    }

    [Fact]
    public async Task SubreportFieldSupportsConditionalCurrencyPosition()
    {
        var doc = ReportDocument.Open(SharedInvoices);
        string scope = doc.Layout.Subreports.Single().Id;
        var numericField = doc.Layout.Subreports.Single().Layout.Sections.SelectMany(s => s.Objects)
            .First(o => o.Kind == "Field" && o.FormatIndex != null &&
                doc.InspectFormat(new(scope, o.FormatIndex.Value)).Properties.Any(p => p.Key == "CurrencyPosition"));
        var target = new FormatTarget(scope, numericField.FormatIndex!.Value);
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", " kr"),
            new("CurrencyPosition", Formula: "crTrailingCurrencyOutsideNegative", Syntax: "Crystal")
        ]));
        using var data = JsonDocument.Parse(SharedInvoicesData);
        string printed = await Print(changed, data.RootElement);
        Assert.Contains(" kr", printed);
    }

    [Fact]
    public async Task UnsupportedCurrencyPositionFormulaDoesNotBreakSiblingField()
    {
        var doc = ReportDocument.Open(Sample);
        var credit = Target(doc, "DetCreditLimit");
        var dbl = Target(doc, "DetBasicDoubleFn");
        var changed = doc.SetObjectFormat(new(credit, [
            new("SystemDefaults", "false"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", Formula: "WhileReadingRecords; 2", Syntax: "Crystal")
        ]));
        var doc2 = ReportDocument.Open(changed);
        var both = doc2.SetObjectFormat(new(dbl, [
            new("SystemDefaults", "false"),
            new("Negative", "3"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", Formula: "crTrailingCurrencyInsideNegative", Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(Rows);
        var printed = await PrintedReport.RenderAsync(both, input.RootElement);
        Assert.Contains(printed.Warnings, w => w.Contains("CurrencyPosition", StringComparison.Ordinal));
        string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains("(246.86$)", text);
    }
}
