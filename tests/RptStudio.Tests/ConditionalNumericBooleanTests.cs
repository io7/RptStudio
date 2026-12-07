using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class ConditionalNumericBooleanTests
{
    private static readonly byte[] Sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private static readonly byte[] InvoiceAging = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
    private static readonly byte[] SharedInvoices = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.rpt"));
    private static readonly string SharedInvoicesData = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json"));
    private const string Rows = """
        [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":1234.56,"customer.account_code":"D1"},
         {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":-1234.56,"customer.account_code":"D2"},
         {"customer.name":"Cedar","customer.tier":"C","customer.credit_limit":0,"customer.account_code":"D3"},
         {"customer.name":"Delta","customer.tier":"D","customer.credit_limit":0.45,"customer.account_code":"D4"}]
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

    private static (ReportDocument Doc, FormatTarget Target, int Band, int Index) CreateBooleanFieldReport()
    {
        var doc = ReportDocument.Open(Sample);
        doc = ReportDocument.Open(doc.SetScript(new("", "IsNonNegative", "Crystal", "Boolean", "{customer.credit_limit} >= 0")));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var placed = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "DetIsNonNeg", new(10600, 20, 1200, 200))
        {
            BindingKind = "Formula",
            Binding = "@IsNonNegative"
        }));
        var target = Target(placed, "DetIsNonNeg");
        int index = placed.Layout.Sections[details].Objects.ToList().FindIndex(o => o.Name == "DetIsNonNeg");
        return (placed, target, details, index);
    }

    [Fact]
    public async Task DisplayReverseSignStaticAndConditionalWriteSlot13AndMatchSap()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");

        // Static DisplayReverseSign with bracketed negative + floating $.
        var staticBytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("Thousands", "true"),
            new("Negative", "3"),
            new("CurrencySymbolType", "2"),
            new("CurrencyPosition", "0"),
            new("CurrencySymbol", "$"),
            new("DisplayReverseSign", "true")
        ]));
        var staticDoc = ReportDocument.Open(staticBytes);
        Assert.Equal("true", Prop(staticDoc, target, "DisplayReverseSign").Value);
        Assert.Equal("Boolean", Prop(staticDoc, target, "DisplayReverseSign").ResultType);
        Assert.Equal(NumberFormatPresets.CustomId, NumberFormatPresets.Classify(staticDoc.InspectFormat(target).Properties));
        Assert.Equal(staticBytes, staticDoc.SetObjectFormat(new(target, [new("DisplayReverseSign", "true")])));

        using var input = JsonDocument.Parse(Rows);
        var (band, index) = staticDoc.Layout.Sections.SelectMany((s, b) => s.Objects.Select((o, i) => (o, b, i)))
            .Where(x => x.o.Name == "DetCreditLimit").Select(x => (x.b, x.i)).Single();
        var staticPreview = input.RootElement.EnumerateArray()
            .Select(r => Assert.IsType<string>(staticDoc.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text).TrimEnd('\u00A0'))
            .ToArray();
        Assert.Equal(["$(1,234.56)", "$1,234.56", "$0.00", "$(0.45)"], staticPreview);

        string staticPrinted = await Print(staticBytes, input.RootElement);
        Assert.Contains("$(1,234.56)", staticPrinted);
        Assert.Contains("$1,234.56", staticPrinted);
        Assert.Contains("$0.00", staticPrinted);
        Assert.Contains("$(0.45)", staticPrinted);

        // Conditional Crystal hook on slot 13 (Use_Reverse_Sign_For_Display).
        var condBytes = staticDoc.SetObjectFormat(new(target, [
            new("DisplayReverseSign", Value: "false", Formula: "If {customer.account_code} = \"D1\" Or {customer.account_code} = \"D2\" Then True Else False", Syntax: "Crystal")
        ]));
        var records = TslvReader.ReadAll(NativeReportFixture.Payload(condBytes));
        var hooks = records.Where(r => r.Tag == 249).SelectMany(r => NativeConditions.Hooks(r, 248, formulaPoolOnly: true)).ToArray();
        Assert.Equal(13, Assert.Single(hooks, h => h.Name == "Use_Reverse_Sign_For_Display").Entry);

        var condDoc = ReportDocument.Open(condBytes);
        Assert.Equal("If {customer.account_code} = \"D1\" Or {customer.account_code} = \"D2\" Then True Else False",
            Prop(condDoc, target, "DisplayReverseSign").Formula);
        Assert.Equal(condBytes, condDoc.SetObjectFormat(new(target, [
            new("DisplayReverseSign", Formula: "If {customer.account_code} = \"D1\" Or {customer.account_code} = \"D2\" Then True Else False", Syntax: "Crystal")
        ])));

        var condPreview = input.RootElement.EnumerateArray()
            .Select(r => Assert.IsType<string>(condDoc.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text).TrimEnd('\u00A0'))
            .ToArray();
        Assert.Equal(["$(1,234.56)", "$1,234.56", "$0.00", "$0.45"], condPreview);

        string condPrinted = await Print(condBytes, input.RootElement);
        Assert.Contains("$(1,234.56)", condPrinted);
        Assert.Contains("$1,234.56", condPrinted);
        Assert.Contains("$0.45", condPrinted);
    }

    [Fact]
    public async Task DisplayReverseSignBasicSyntaxAndSystemDefaultsMatchSap()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");

        // Under SystemDefaults = true, explicit True overrides system default, while DefaultAttribute falls back to false even if stored DisplayReverseSign = true.
        var bytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "true"),
            new("DisplayReverseSign", Value: "true", Formula: "If {customer.account_code} = \"D1\" Then\n  Formula = True\nElse\n  Formula = DefaultAttribute\nEnd If", Syntax: "Basic")
        ]));
        var reopened = ReportDocument.Open(bytes);
        Assert.Equal("Basic", Prop(reopened, target, "DisplayReverseSign").Syntax);

        using var input = JsonDocument.Parse(Rows);
        var (band, index) = reopened.Layout.Sections.SelectMany((s, b) => s.Objects.Select((o, i) => (o, b, i)))
            .Where(x => x.o.Name == "DetCreditLimit").Select(x => (x.b, x.i)).Single();
        var previewed = input.RootElement.EnumerateArray()
            .Select(r => Assert.IsType<string>(reopened.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text))
            .ToArray();
        Assert.Equal(["-1,234.56", "-1,234.56", "0.00", "0.45"], previewed);

        string printed = await Print(bytes, input.RootElement);
        Assert.Contains("Aster D1 A -1,234.56", printed);
        Assert.Contains("Birch D2 B -1,234.56", printed);
        Assert.Contains("Delta D4 D 0.45", printed);
    }

    [Fact]
    public async Task ZeroValueStringRoundtripsAndHonorsSuppressIfZeroPrecedence()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        Assert.Equal("<Default Format>", Prop(doc, target, "ZeroValueString").Value);
        Assert.Null(Prop(doc, target, "ZeroValueString").ResultType);

        // Custom ZeroValueString = "NIL" with SystemDefaults = false.
        var nilBytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2"),
            new("Rounding", "9"),
            new("Zero", "false"),
            new("ZeroValueString", "NIL")
        ]));
        var nilDoc = ReportDocument.Open(nilBytes);
        Assert.Equal("NIL", Prop(nilDoc, target, "ZeroValueString").Value);
        Assert.Equal(NumberFormatPresets.CustomId, NumberFormatPresets.Classify(nilDoc.InspectFormat(target).Properties));
        Assert.Equal(nilBytes, nilDoc.SetObjectFormat(new(target, [new("ZeroValueString", "NIL")])));

        using var input = JsonDocument.Parse(Rows);
        string nilPrinted = await Print(nilBytes, input.RootElement);
        Assert.Contains("NIL", nilPrinted);

        // SuppressIfZero takes precedence over ZeroValueString (matching SAP SP40).
        var suppressedBytes = nilDoc.SetObjectFormat(new(target, [
            new("Zero", "true")
        ]));
        string suppressedPrinted = await Print(suppressedBytes, input.RootElement);
        Assert.DoesNotContain("NIL", suppressedPrinted);

        // Under SystemDefaults = true with NO formulas, stored custom ZeroValueString must be ignored and 0.00 prints (matching SAP SP40).
        var staticSysDefBytes = nilDoc.SetObjectFormat(new(target, [
            new("SystemDefaults", "true")
        ]));
        var staticSysDefDoc = ReportDocument.Open(staticSysDefBytes);
        var (band, index) = staticSysDefDoc.Layout.Sections.SelectMany((s, b) => s.Objects.Select((o, i) => (o, b, i)))
            .Where(x => x.o.Name == "DetCreditLimit").Select(x => (x.b, x.i)).Single();
        Assert.Equal("0.00", staticSysDefDoc.PreviewRow("", input.RootElement[2].GetRawText()).Sections[band].Objects[index].Text);
        string staticSysDefPrinted = await Print(staticSysDefBytes, input.RootElement);
        Assert.DoesNotContain("NIL", staticSysDefPrinted);
        Assert.Contains("Cedar D3 C 0.00", staticSysDefPrinted);

        // Under SystemDefaults = true with floating currency symbol and NO formulas, $0.00 prints (not $NIL).
        var staticSysDefCurrencyBytes = nilDoc.SetObjectFormat(new(target, [
            new("SystemDefaults", "true"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$")
        ]));
        string staticSysDefCurrencyPrinted = await Print(staticSysDefCurrencyBytes, input.RootElement);
        Assert.DoesNotContain("NIL", staticSysDefCurrencyPrinted);
        Assert.Contains("$0.00", staticSysDefCurrencyPrinted);

        // With SystemDefaults = false and currency symbol enabled, ZeroValueString keeps the currency symbol in leading or trailing position ($NIL, NIL$, $-, $).
        var leadSymBytes = nilDoc.SetObjectFormat(new(target, [
            new("CurrencySymbolType", "2"),
            new("CurrencyPosition", "0"),
            new("CurrencySymbol", "$")
        ]));
        var leadSymDoc = ReportDocument.Open(leadSymBytes);
        Assert.Equal("$NIL", leadSymDoc.PreviewRow("", input.RootElement[2].GetRawText()).Sections[band].Objects[index].Text?.TrimEnd('\u00A0'));
        Assert.Contains("$NIL", await Print(leadSymBytes, input.RootElement));

        var trailSymBytes = leadSymDoc.SetObjectFormat(new(target, [new("CurrencyPosition", "2")]));
        var trailSymDoc = ReportDocument.Open(trailSymBytes);
        Assert.Equal("NIL$", trailSymDoc.PreviewRow("", input.RootElement[2].GetRawText()).Sections[band].Objects[index].Text?.TrimEnd('\u00A0'));
        Assert.Contains("NIL$", await Print(trailSymBytes, input.RootElement));

        var emptyZeroSymBytes = leadSymDoc.SetObjectFormat(new(target, [new("ZeroValueString", "")]));
        var emptyZeroSymDoc = ReportDocument.Open(emptyZeroSymBytes);
        Assert.Equal("$", emptyZeroSymDoc.PreviewRow("", input.RootElement[2].GetRawText()).Sections[band].Objects[index].Text?.TrimEnd('\u00A0'));
        Assert.Contains("Cedar D3 C $", await Print(emptyZeroSymBytes, input.RootElement));

        // Same with conditional DisplayReverseSign + floating $ + NIL (AuthRevZeroCrystal parity -> $NIL).
        var condRevSymBytes = leadSymDoc.SetObjectFormat(new(target, [
            new("Negative", "3"),
            new("DisplayReverseSign", Formula: "If {customer.account_code} = \"D1\" Then True Else False", Syntax: "Crystal")
        ]));
        var condRevSymDoc = ReportDocument.Open(condRevSymBytes);
        Assert.Equal("$NIL", condRevSymDoc.PreviewRow("", input.RootElement[2].GetRawText()).Sections[band].Objects[index].Text?.TrimEnd('\u00A0'));
        Assert.Contains("$NIL", await Print(condRevSymBytes, input.RootElement));
    }

    [Fact]
    public async Task CrossTabDisplayReverseSignStaticAndConditionalWorkInPreviewAndPrint()
    {
        var doc = ReportDocument.Open(InvoiceAging);
        var cell = doc.Layout.Sections.SelectMany(s => s.Objects)
            .First(o => o.GridId != null && o.FormatIndex == 14);
        var target = new FormatTarget("", cell.FormatIndex!.Value);

        var staticBytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DisplayReverseSign", "true")
        ]));
        var staticDoc = ReportDocument.Open(staticBytes);
        var grid = staticDoc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        const string agingRows = """
            [{"@AgingBucket":"Current","name":"North","amount_net":1000,"amount_gross":1250.5,"invoice_id":1},
             {"@AgingBucket":"Current","name":"South","amount_net":-1500,"amount_gross":-1750.25,"invoice_id":2}]
            """;
        var preview = staticDoc.PreviewCrossTab(grid.Id, agingRows, 0);
        Assert.Contains(preview.Rows.SelectMany(r => r), cellText => cellText.Contains("-1,250", StringComparison.Ordinal));
        using var data = JsonDocument.Parse(agingRows);

        string staticPrinted = await Print(staticBytes, data.RootElement);
        Assert.Contains("-1,250", staticPrinted);

        // Conditional Crystal formula on Cross-Tab summary cell.
        var condBytes = staticDoc.SetObjectFormat(new(target, [
            new("DisplayReverseSign", Value: "false", Formula: "CurrentFieldValue > 100", Syntax: "Crystal")
        ]));
        var condDoc = ReportDocument.Open(condBytes);
        var condGrid = condDoc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var condPreview = condDoc.PreviewCrossTab(condGrid.Id, agingRows, 0);
        Assert.Contains(condPreview.Rows.SelectMany(r => r), cellText => cellText.Contains("-1,250", StringComparison.Ordinal));
        string condPrinted = await Print(condBytes, data.RootElement);
        Assert.Contains("-1,250", condPrinted);
    }

    [Fact]
    public async Task BooleanOutputStaticModesHonoredIncludingUnderSystemDefaults()
    {
        var (doc, target, band, index) = CreateBooleanFieldReport();
        var prop = Prop(doc, target, "BooleanOutput");
        Assert.Equal("Number", prop.ResultType);
        Assert.Equal(["0", "1", "2", "3", "4"], prop.Choices!.Select(c => c.Value));

        using var input = JsonDocument.Parse(Rows);
        // Row 0 = 1234.56 (True), Row 1 = -1234.56 (False).
        var cases = new (string Value, string TrueText, string FalseText)[]
        {
            ("1", "T", "F"),
            ("2", "Yes", "No"),
            ("3", "Y", "N"),
            ("4", "1", "0")
        };
        foreach (var (val, t, f) in cases)
        {
            // SAP SP40 honors tag 239 BooleanOutput even when EnableSystemDefault = true.
            var bytes = doc.SetObjectFormat(new(target, [
                new("SystemDefaults", "true"),
                new("BooleanOutput", val)
            ]));
            var reopened = ReportDocument.Open(bytes);
            Assert.Equal(val, Prop(reopened, target, "BooleanOutput").Value);
            var previewed = input.RootElement.EnumerateArray().Take(2)
                .Select(r => Assert.IsType<string>(reopened.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text))
                .ToArray();
            Assert.Equal([t, f], previewed);

            string printed = await Print(bytes, input.RootElement);
            var lines = printed.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Contains(lines, l => l.Contains("Aster") && Regex.IsMatch(l, $@"(?<![A-Za-z0-9]){Regex.Escape(t)}(?![A-Za-z0-9])"));
            Assert.Contains(lines, l => l.Contains("Birch") && Regex.IsMatch(l, $@"(?<![A-Za-z0-9]){Regex.Escape(f)}(?![A-Za-z0-9])"));
            if (val != "0")
            {
                Assert.DoesNotContain("True", printed);
                Assert.DoesNotContain("False", printed);
            }
        }
    }

    [Fact]
    public async Task BooleanOutputConditionalCrystalAndBasicWriteSlot0AndMatchSap()
    {
        var (doc, target, band, index) = CreateBooleanFieldReport();
        const string crystal = """
            If {customer.account_code} = "D1" Then crTrueOrFalse
            Else If {customer.account_code} = "D2" Then crTOrF
            Else If {customer.account_code} = "D3" Then crYOrN
            Else crOneOrZero
            """;
        var bytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("BooleanOutput", Value: "2", Formula: crystal, Syntax: "Crystal")
        ]));

        var records = TslvReader.ReadAll(NativeReportFixture.Payload(bytes));
        var hooks = records.Where(r => r.Tag == 239).SelectMany(r => NativeConditions.Hooks(r, 238, formulaPoolOnly: true)).ToArray();
        Assert.Equal(0, Assert.Single(hooks, h => h.Name == "Boolean_Output_Type").Entry);

        var reopened = ReportDocument.Open(bytes);
        Assert.Equal(NativeFormula.NormalizeLineBreaks(crystal), NativeFormula.NormalizeLineBreaks(Prop(reopened, target, "BooleanOutput").Formula!));
        Assert.Equal(bytes, reopened.SetObjectFormat(new(target, [
            new("BooleanOutput", Formula: crystal, Syntax: "Crystal")
        ])));

        using var input = JsonDocument.Parse(Rows);
        var previewed = input.RootElement.EnumerateArray()
            .Select(r => Assert.IsType<string>(reopened.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text))
            .ToArray();
        // D1: 1234.56 >= 0 (True) -> True; D2: -1234.56 (False) -> F; D3: 0 >= 0 (True) -> Y; D4: 0.45 >= 0 (True) -> 1.
        Assert.Equal(["True", "F", "Y", "1"], previewed);

        string printed = await Print(bytes, input.RootElement);
        var lines = printed.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(lines, l => l.Contains("Aster") && Regex.IsMatch(l, @"(?<![A-Za-z0-9])True(?![A-Za-z0-9])"));
        Assert.Contains(lines, l => l.Contains("Birch") && Regex.IsMatch(l, @"(?<![A-Za-z0-9])F(?![A-Za-z0-9])") && !l.Contains("False"));
        Assert.Contains(lines, l => l.Contains("Cedar") && Regex.IsMatch(l, @"(?<![A-Za-z0-9])Y(?![A-Za-z0-9])") && !l.Contains("Yes"));
        Assert.Contains(lines, l => l.Contains("Delta") && Regex.IsMatch(l, @"(?<![A-Za-z0-9])1(?![A-Za-z0-9])"));

        // Basic syntax + SystemDefaults = true + DefaultAttribute falls back to stored tag 239 Yes / No (2).
        const string basic = """
            If {customer.account_code} = "D1" Then
              Formula = crOneOrZero
            Else
              Formula = DefaultAttribute
            End If
            """;
        var basicBytes = reopened.SetObjectFormat(new(target, [
            new("SystemDefaults", "true"),
            new("BooleanOutput", Value: "2", Formula: basic, Syntax: "Basic")
        ]));
        var basicDoc = ReportDocument.Open(basicBytes);
        var basicPreview = input.RootElement.EnumerateArray()
            .Select(r => Assert.IsType<string>(basicDoc.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text))
            .ToArray();
        Assert.Equal(["1", "No", "Yes", "Yes"], basicPreview);

        string basicPrinted = await Print(basicBytes, input.RootElement);
        Assert.Contains("No", basicPrinted);
        Assert.Contains("Yes", basicPrinted);

        // DisplayString wins over BooleanOutput.
        var withDisplay = basicDoc.SetObjectFormat(new(target, [
            new("DisplayString", Formula: "\"OVERRIDE\"", Syntax: "Crystal")
        ]));
        string overridePrinted = await Print(withDisplay, input.RootElement);
        Assert.Contains("OVERRIDE", overridePrinted);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("-1")]
    [InlineData("1.5")]
    public async Task BooleanOutputOutOfRangeFailsPrintEvenWhenSuppressedAndReportsPreviewDiagnostic(string badExpr)
    {
        var (doc, target, _, _) = CreateBooleanFieldReport();
        var bytes = doc.SetObjectFormat(new(target, [
            new("Suppress", "true"),
            new("BooleanOutput", Formula: badExpr, Syntax: "Crystal")
        ]));
        var reopened = ReportDocument.Open(bytes);
        using var input = JsonDocument.Parse(Rows);
        var preview = reopened.PreviewRow("", input.RootElement[0].GetRawText());
        Assert.Contains(preview.Diagnostics, d => d.Contains("Expected 0 (True / False)", StringComparison.Ordinal));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(bytes, input.RootElement));
        Assert.Contains("Boolean_Output_Type", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NumberFormatSampleHandlesReverseSignAndZeroValueString()
    {
        // ReverseSign turns the negative -55,555.56 sample positive.
        Assert.Equal("55,555.56", NumberFormatSample.Format(false, "1", true, true, 2, 9, ",", ".", "0", "", "0", reverseSign: true));
        Assert.Equal("$55,555.56", NumberFormatSample.Format(false, "3", true, true, 2, 9, ",", ".", "2", "$", "0", reverseSign: true));
        Assert.Equal("55,555.56$", NumberFormatSample.Format(false, "3", true, true, 2, 9, ",", ".", "2", "$", "2", reverseSign: true));

        // Rounding = 17 (1,000,000) rounds -55,555.56 to 0 -> honors ZeroValueString + currency symbol unless SuppressZero is true.
        Assert.Equal("NIL", NumberFormatSample.Format(false, "1", true, true, 2, 17, ",", ".", "0", "", "0", false, "NIL"));
        Assert.Equal("$NIL", NumberFormatSample.Format(false, "1", true, true, 2, 17, ",", ".", "2", "$", "0", false, "NIL"));
        Assert.Equal("NIL$", NumberFormatSample.Format(false, "1", true, true, 2, 17, ",", ".", "2", "$", "2", false, "NIL"));
        Assert.Equal("$", NumberFormatSample.Format(false, "1", true, true, 2, 17, ",", ".", "2", "$", "0", false, ""));
        Assert.Equal("", NumberFormatSample.Format(true, "1", true, true, 2, 17, ",", ".", "2", "$", "0", false, "NIL"));
        Assert.Equal("0.00", NumberFormatSample.Format(false, "1", true, true, 2, 17, ",", ".", "0", "", "0", false, "<Default Format>"));
    }

    [Fact]
    public async Task SharedInvoicesSubreportDisplayReverseSignWorks()
    {
        var doc = ReportDocument.Open(SharedInvoices);
        string scope = doc.Layout.Subreports.Single().Id;
        var numericField = doc.Layout.Subreports.Single().Layout.Sections.SelectMany(s => s.Objects)
            .First(o => o.Kind == "Field" && o.FormatIndex != null &&
                doc.InspectFormat(new(scope, o.FormatIndex.Value)).Properties.Any(p => p.Key == "DisplayReverseSign"));
        var target = new FormatTarget(scope, numericField.FormatIndex!.Value);
        var bytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DisplayReverseSign", Formula: "True", Syntax: "Crystal")
        ]));
        using var data = JsonDocument.Parse(SharedInvoicesData);
        string baseline = await Print(SharedInvoices, data.RootElement);
        Assert.DoesNotContain("-11", baseline);
        string printed = await Print(bytes, data.RootElement);
        Assert.Contains("-11", printed);
        Assert.Contains("-12", printed);
    }
}
