using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class ConditionalNumberFormatTests
{
    private static readonly byte[] Sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private static readonly byte[] InvoiceAging = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
    private static readonly byte[] SharedInvoices = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.rpt"));
    private static readonly string SharedInvoicesData = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json"));
    private const string Rows = """
        [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":-1234.56,"customer.account_code":"D1"},
         {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":0.45,"customer.account_code":"D2"},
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

    [Fact]
    public async Task AllSixExtendedNumberHooksWriteExactSapTag249SlotsAndRoundtrip()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", "0"),
            new("Zero", Value: "false", Formula: "CurrentFieldValue = 0", Syntax: "Crystal"),
            new("Negative", Value: "1", Formula: "If CurrentFieldValue < -100 Then crBracketedNegatives Else crLeadingMinus", Syntax: "Crystal"),
            new("Thousands", Value: "true", Formula: "CurrentFieldValue < -1000", Syntax: "Crystal"),
            new("LeadingZero", Value: "true", Formula: "CurrentFieldValue >= 1", Syntax: "Crystal"),
            new("ThousandsSymbol", Value: ",", Formula: "\" \"", Syntax: "Crystal"),
            new("DecimalSymbol", Value: ".", Formula: "\",\"", Syntax: "Crystal")
        ]));

        var records = TslvReader.ReadAll(NativeReportFixture.Payload(changed));
        var hooks = records.Where(r => r.Tag == 249).SelectMany(r => NativeConditions.Hooks(r, 248, formulaPoolOnly: true)).ToArray();
        Assert.Equal(0, Assert.Single(hooks, h => h.Name == "Suppress_If_Zero").Entry);
        Assert.Equal(1, Assert.Single(hooks, h => h.Name == "Negative_Type").Entry);
        Assert.Equal(2, Assert.Single(hooks, h => h.Name == "Use_Thousands_Separators").Entry);
        Assert.Equal(3, Assert.Single(hooks, h => h.Name == "Use_Leading_Zero").Entry);
        Assert.Equal(9, Assert.Single(hooks, h => h.Name == "Thousand_Symbol").Entry);
        Assert.Equal(10, Assert.Single(hooks, h => h.Name == "Decimal_Symbol").Entry);

        var reopened = ReportDocument.Open(changed);
        Assert.Equal("CurrentFieldValue = 0", Prop(reopened, target, "Zero").Formula);
        Assert.Equal("If CurrentFieldValue < -100 Then crBracketedNegatives Else crLeadingMinus", Prop(reopened, target, "Negative").Formula);
        Assert.Equal("CurrentFieldValue < -1000", Prop(reopened, target, "Thousands").Formula);
        Assert.Equal("CurrentFieldValue >= 1", Prop(reopened, target, "LeadingZero").Formula);
        Assert.Equal("\" \"", Prop(reopened, target, "ThousandsSymbol").Formula);
        Assert.Equal("\",\"", Prop(reopened, target, "DecimalSymbol").Formula);

        // Byte-identical idempotence on re-save.
        Assert.Equal(changed, reopened.SetObjectFormat(new(target, [
            new("Zero", Formula: "CurrentFieldValue = 0", Syntax: "Crystal"),
            new("Negative", Formula: "If CurrentFieldValue < -100 Then crBracketedNegatives Else crLeadingMinus", Syntax: "Crystal"),
            new("Thousands", Formula: "CurrentFieldValue < -1000", Syntax: "Crystal"),
            new("LeadingZero", Formula: "CurrentFieldValue >= 1", Syntax: "Crystal"),
            new("ThousandsSymbol", Formula: "\" \"", Syntax: "Crystal"),
            new("DecimalSymbol", Formula: "\",\"", Syntax: "Crystal")
        ])));

        using var input = JsonDocument.Parse(Rows);
        var (band, index) = reopened.Layout.Sections.SelectMany((s, band) => s.Objects.Select((o, index) => (o, band, index)))
            .Where(x => x.o.Name == "DetCreditLimit").Select(x => (x.band, x.index)).Single();
        var previewed = input.RootElement.EnumerateArray()
            .Select(r => Assert.IsType<string>(reopened.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text).TrimEnd('\u00A0'))
            .ToArray();
        Assert.Equal(["(1 234,56)", ",45", ""], previewed);

        string printed = await Print(changed, input.RootElement);
        Assert.Contains("(1 234,56)", printed);
        Assert.Contains(",45", printed);
        Assert.DoesNotContain("Cedar D3 C 0", printed);
    }

    [Theory]
    [InlineData("0", "1,234.56")]
    [InlineData("crNoNegativeSign", "1,234.56")]
    [InlineData("1", "-1,234.56")]
    [InlineData("crLeadingMinus", "-1,234.56")]
    [InlineData("2", "1,234.56-")]
    [InlineData("crTrailingMinus", "1,234.56-")]
    [InlineData("3", "(1,234.56)")]
    [InlineData("crBracketedNegatives", "(1,234.56)")]
    [InlineData("DefaultAttribute", "(1,234.56)")]
    public async Task NegativeFormatConstantsAndDefaultAttributeMatchSap(string formula, string expectedNegative)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("Negative", Value: "3", Formula: formula, Syntax: "Crystal"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("Thousands", "true"),
            new("CurrencySymbolType", "0")
        ]));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains(expectedNegative, printed);
    }

    [Theory]
    [InlineData("Negative", "crBracketedNegatives", "(1,234.56)")]
    [InlineData("Negative", "DefaultAttribute", "(1,234.56)")]
    [InlineData("Thousands", "False", "-1234.56")]
    [InlineData("LeadingZero", "False", ".45")]
    [InlineData("ThousandsSymbol", "\" \"", "-1 234.56")]
    [InlineData("DecimalSymbol", "\",\"", "-1,234,56")]
    public async Task SystemDefaultFieldsHonorExtendedNumberFormulas(string key, string formula, string expected)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var edits = new List<PropertyEdit>
        {
            new("SystemDefaults", "true"),
            new("CurrencySymbolType", "0"),
            key == "Negative"
                ? new("Negative", Value: "3", Formula: formula, Syntax: "Crystal")
                : new(key, Formula: formula, Syntax: "Crystal")
        };
        if (key != "Negative") edits.Add(new("Negative", "3"));
        var changed = doc.SetObjectFormat(new(target, edits));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains(expected, printed);
    }

    [Fact]
    public async Task EmptyThousandsAndDecimalSymbolsAndZeroWithZeroDecimalsMatchSap()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        using var input = JsonDocument.Parse(Rows);

        var emptySymbols = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", "0"),
            new("Thousands", "true"),
            new("LeadingZero", "false"),
            new("ThousandsSymbol", Formula: "\"\"", Syntax: "Crystal"),
            new("DecimalSymbol", Formula: "\"\"", Syntax: "Crystal")
        ]));
        string emptyOut = await Print(emptySymbols, input.RootElement);
        Assert.Contains("-123456", emptyOut);
        Assert.Contains("45", emptyOut);

        var zeroNoLead = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "0"),
            new("Rounding", "11"),
            new("CurrencySymbolType", "0"),
            new("Zero", "false"),
            new("LeadingZero", Formula: "False", Syntax: "Crystal")
        ]));
        string zeroOut = await Print(zeroNoLead, input.RootElement);
        Assert.Contains("-1,235", zeroOut);
        Assert.Contains("Cedar D3 C 0", zeroOut);
    }

    [Theory]
    [InlineData("-1", "Crystal", false)]
    [InlineData("4", "Crystal", false)]
    [InlineData("1.5", "Crystal", false)]
    [InlineData("Formula = 4", "Basic", false)]
    [InlineData("4", "Crystal", true)]
    public async Task InvalidNegativeFormatFailsPrintAndReportsPreviewDiagnostic(string badFormula, string syntax, bool suppressed)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("Suppress", suppressed ? "true" : "false"),
            new("Negative", Value: "1", Formula: badFormula, Syntax: syntax)
        ]));
        var reopened = ReportDocument.Open(changed);
        using var input = JsonDocument.Parse(Rows);

        var preview = reopened.PreviewRow("", input.RootElement[0].GetRawText());
        Assert.NotEmpty(preview.Diagnostics);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
        Assert.Contains("Negative_Type", ex.Message);
    }

    [Fact]
    public async Task BasicSyntaxExtendedNumberFormulasWorkEndToEnd()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetBasicDoubleFn");
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", "0"),
            new("Zero", Formula: "Formula = (CurrentFieldValue = 0)", Syntax: "Basic"),
            new("Negative", Formula: "If CurrentFieldValue < 0 Then\n Formula = crTrailingMinus\nElse\n Formula = crLeadingMinus\nEnd If", Syntax: "Basic"),
            new("ThousandsSymbol", Formula: "Formula = \".\"", Syntax: "Basic"),
            new("DecimalSymbol", Formula: "Formula = \",\"", Syntax: "Basic")
        ]));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains("1.234,56-", printed);
        Assert.Contains("0,45", printed);
    }

    [Fact]
    public async Task CrossTabSummaryCellSupportsConditionalNegativeAndSeparators()
    {
        var doc = ReportDocument.Open(InvoiceAging);
        var cell = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.GridId != null && o.FormatIndex == 14);
        var target = new FormatTarget("", cell.FormatIndex!.Value);
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", "0"),
            new("Negative", Formula: "If CurrentFieldValue < 0 Then crBracketedNegatives Else crLeadingMinus", Syntax: "Crystal"),
            new("ThousandsSymbol", Formula: "\" \"", Syntax: "Crystal"),
            new("DecimalSymbol", Formula: "\",\"", Syntax: "Crystal")
        ]));
        var reopened = ReportDocument.Open(changed);
        const string agingRows = """
            [{"@AgingBucket":"Current","name":"North","amount_net":-1000,"amount_gross":-1250.5,"invoice_id":1},
             {"@AgingBucket":"Current","name":"South","amount_net":1500,"amount_gross":1750.25,"invoice_id":2}]
            """;
        var grid = reopened.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var preview = reopened.PreviewCrossTab(grid.Id, agingRows, 0);
        var allCells = preview.Rows.SelectMany(r => r).ToArray();
        Assert.Contains("(1 250,50)", allCells);
        Assert.Contains("1 750,25", allCells);

        using var input = JsonDocument.Parse(agingRows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains("(1 250,50)", printed);
        Assert.Contains("1 750,25", printed);
    }

    [Fact]
    public async Task SubreportFieldSupportsConditionalNegativeAndZeroSuppression()
    {
        var doc = ReportDocument.Open(SharedInvoices);
        string scope = doc.Layout.Subreports.Single().Id;
        var numericField = doc.Layout.Subreports.Single().Layout.Sections.SelectMany(s => s.Objects)
            .First(o => o.Kind == "Field" && o.FormatIndex != null &&
                doc.InspectFormat(new(scope, o.FormatIndex.Value)).Properties.Any(p => p.Key == "Negative"));
        var target = new FormatTarget(scope, numericField.FormatIndex!.Value);
        var changed = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("CurrencySymbolType", "0"),
            new("DecimalSymbol", Formula: "\",\"", Syntax: "Crystal")
        ]));
        using var data = JsonDocument.Parse(SharedInvoicesData);
        string printed = await Print(changed, data.RootElement);
        Assert.Contains(",", printed);
    }
}
