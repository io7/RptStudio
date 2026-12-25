using System.Text.Json;
using System.Text.Json.Nodes;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class RecordFormulaConsumptionTests
{
    private const string SubscriptError = "A subscript must be between 1 and the length of the string.";
    private const string Subscript = "Len({customer.name}[Len({customer.name}) - 4])";
    private const string Selection = """If {invoice.invoice_id} >= 80 Then "Token"[{invoice.invoice_id} - {invoice.invoice_id}] = "T" Else True""";
    private const string Link = "{invoice.customer_id} = {?Pm-customer.customer_id}";
    private static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    private static byte[] RecordSelection(ReportDocument doc, string scope, string text)
    {
        var layout = scope.Length == 0 ? doc.Layout : doc.Layout.Subreports.Single().Layout;
        var slot = layout.Scripts.Single(s => s.Kind == "Record selection");
        return doc.SetScript(new(scope, slot.Name, "Crystal", "Boolean", text) { Kind = slot.Kind, Ordinal = slot.Ordinal });
    }

    [Theory]
    [InlineData("GroupDigit")]
    [InlineData("SortDigit")]
    [InlineData("SummaryDigit")]
    public async Task EverySelectedRecordSuppliesTheGroupSortOrSummary(string name)
    {
        // The native fixture has a group, a record sort, and a report-footer sum on three separate fields.
        var doc = ReportDocument.Open(Sample("RecordFormulaConsumers.rpt"));
        var slot = doc.Layout.Scripts.Single(s => s.Name == name);
        var report = doc.SetScript(new("", name, "Crystal", "Number", Subscript) { Ordinal = slot.Ordinal });
        using var rows = JsonDocument.Parse("""[{"name":"Example","tier":"A","credit_limit":1},{"name":"East","tier":"A","credit_limit":1},{"name":"Example","tier":"A","credit_limit":1}]""");
        var issue = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, rows.RootElement));
        Assert.Equal($"@{name} on row 2: {SubscriptError}", issue.Message);

        report = RecordSelection(ReportDocument.Open(report), "", """{customer.name} <> "East" """);
        var printed = await PrintedReport.RenderAsync(report, rows.RootElement);
        Assert.Empty(printed.Warnings);
        Assert.Contains("Example", PrintedReport.ReadPage(printed.Pdf, 1).Text);
    }

    [Theory]
    [InlineData("Sum({@Digit})")]
    [InlineData("{@StoredSum}")]
    public async Task AStoredAggregateOnlyConsumesRowsWhenTheReportUsesIt(string aggregate)
    {
        var doc = ReportDocument.Open(Sample("BasicSyntax.rpt"));
        doc = ReportDocument.Open(doc.SetScript(new("", "Digit", "Crystal", "Number", Subscript)));
        byte[] report = doc.SetScript(new("", "StoredSum", "Crystal", "Number", "Sum({@Digit})"));
        using var rows = JsonDocument.Parse("""[{"name":"Example","tier":"A"},{"name":"East","tier":"A"},{"name":"Example","tier":"A"}]""");
        var unused = await PrintedReport.RenderAsync(report, rows.RootElement);
        Assert.Empty(unused.Warnings);

        doc = ReportDocument.Open(report);
        var slot = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        report = doc.SetScript(new("", slot.Name, "Crystal", "String", $""" "Value" & ToText({aggregate},0,"") """) { Ordinal = slot.Ordinal });
        var issue = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, rows.RootElement));
        Assert.Equal($"@Digit on row 2: {SubscriptError}", issue.Message);
    }

    [Theory]
    [InlineData(false, "Sum({@Digit})")]
    [InlineData(true, "Sum({@Digit})")]
    [InlineData(false, "{@StoredSum}")]
    [InlineData(true, "{@StoredSum}")]
    public async Task AggregateUsedByConditionalSuppressionNeedsEverySelectedRow(bool section, string aggregate)
    {
        var doc = ReportDocument.Open(Sample("BasicSyntax.rpt"));
        doc = ReportDocument.Open(doc.SetScript(new("", "Digit", "Crystal", "Number", Subscript)));
        doc = ReportDocument.Open(doc.SetScript(new("", "StoredSum", "Crystal", "Number", "Sum({@Digit})")));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var site = doc.Layout.Sections[details].Objects.Single(o => o.Name == "DetName");
        var target = section ? new FormatTarget("", Section: details) : new FormatTarget("", site.FormatIndex!.Value);
        var property = new PropertyEdit(section ? "SectionSuppress" : "Suppress", Formula: aggregate + " < 0", Syntax: "Crystal");
        var report = doc.SetObjectFormat(new(target, [property]));
        using var rows = JsonDocument.Parse("""[{"name":"Example","tier":"A"},{"name":"East","tier":"A"},{"name":"Example","tier":"A"}]""");
        var issue = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, rows.RootElement));
        Assert.Equal($"@Digit on row 2: {SubscriptError}", issue.Message);

        report = RecordSelection(ReportDocument.Open(report), "", """{customer.name} <> "East" """);
        Assert.Empty((await PrintedReport.RenderAsync(report, rows.RootElement)).Warnings);
    }

    [Theory]
    [InlineData("Suppress")]
    [InlineData("SectionSuppress")]
    [InlineData("FontSize")]
    public async Task AStoredConditionChecksItsActiveBranchAtThePrintedBand(string property)
    {
        var doc = ReportDocument.Open(Sample("BasicSyntax.rpt"));
        doc = ReportDocument.Open(doc.SetScript(new("", "Digit", "Crystal", "Number", Subscript)));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var site = doc.Layout.Sections[details].Objects.Single(o => o.Name == "DetName");
        var target = property == "SectionSuppress" ? new FormatTarget("", Section: details) : new FormatTarget("", site.FormatIndex!.Value);
        byte[] SetRule(string expression) => doc.SetObjectFormat(new(target, [new(property,
            Formula: property == "FontSize" ? $"If ({expression}) Then 9 Else 10" : expression, Syntax: "Crystal")]));
        using var rows = JsonDocument.Parse("""[{"name":"Example","tier":"A"},{"name":"East","tier":"A"},{"name":"Example","tier":"A"}]""");
        byte[] report = SetRule("{@Digit} < 0");
        var issue = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, rows.RootElement));
        Assert.Contains("on row 2", issue.Message);
        Assert.Contains("@Digit", issue.Message);
        Assert.EndsWith(SubscriptError, issue.Message);

        var guarded = SetRule("""If {customer.name} <> "East" Then {@Digit} < 0 Else False""");
        Assert.Empty((await PrintedReport.RenderAsync(guarded, rows.RootElement)).Warnings);
        if (property != "SectionSuppress")
        {
            var hidden = ReportDocument.Open(report).SetObjectFormat(new(new("", Section: details), [new("SectionSuppress", "true")]));
            Assert.Empty((await PrintedReport.RenderAsync(hidden, rows.RootElement)).Warnings);
        }
    }

    [Theory]
    [InlineData("ScriptChartCategory")]
    [InlineData("ScriptChartSeries")]
    public async Task AChartConsumesItsSavedFormulaEvenWhenItsCaptionStillNamesADatabaseColumn(string name)
    {
        var doc = ReportDocument.Open(Sample(name + ".rpt"));
        var chart = Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.Chart != null).Chart!;
        Assert.Contains("@Digit", chart.FormulaInputs);
        using var rows = JsonDocument.Parse("""[{"Sales.Country":"Example","Sales.Amount":10},{"Sales.Country":"East","Sales.Amount":20},{"Sales.Country":"Sample","Sales.Amount":80}]""");
        var issue = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(Sample(name + ".rpt"), rows.RootElement));
        Assert.Equal($"@Digit on row 2: {SubscriptError}", issue.Message);
        var filtered = RecordSelection(doc, "", """{Sales.Country} <> "East" """);
        Assert.Empty((await PrintedReport.RenderAsync(filtered, rows.RootElement)).Warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunningSumSkipsAnInvalidOperandAndDistinguishesAnActualZero(bool receivesZero)
    {
        var report = Sample("ScriptRunningTotal.rpt");
        if (receivesZero)
        {
            var doc = ReportDocument.Open(report);
            var formula = doc.Layout.Scripts.Single(f => f.Name == "Balance");
            report = doc.SetScript(new("", "Balance", "Crystal", "Number", "0") { Ordinal = formula.Ordinal });
        }
        using var rows = JsonDocument.Parse("""{"parameters":{"Customer":1,"StatementDate":"2025-10-31","ReportingCurrency":12.34},"rows":[{"customer.customer_id":1,"customer.account_code":"First","invoice.invoice_id":11},{"customer.customer_id":1,"customer.account_code":"Second","invoice.invoice_id":12}]}""");
        var result = await PrintedReport.RenderAsync(report, rows.RootElement);
        // @Balance fails on the second record ("East"[0]). The running total keeps the converter's
        // expression, which skips the failed operand as before, and print warns: a running total
        // never prints a value it could not compute without a warning (PR #137).
        Assert.Equal(receivesZero ? Array.Empty<string>()
            : ["#RTBalance: print preview cannot compute this running total from a value it cannot read or a formula that fails."], result.Warnings);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        string text = string.Join(" ", Enumerable.Range(1, first.Count).Select(i => i == 1 ? first.Text : PrintedReport.ReadPage(result.Pdf, i).Text));
        Assert.Contains("Second", text);
        Assert.Equal(receivesZero, text.Contains("0.00", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChildRecordSelectionChecksOnlyRowsMatchingItsSavedLink(bool linkFirst)
    {
        string expression = linkFirst ? $"({Link}) And ({Selection})" : $"({Selection}) And ({Link})";
        var report = RecordSelection(ReportDocument.Open(Sample("SharedInvoices.rpt")), "/1", expression);
        var data = JsonNode.Parse(Sample("SharedInvoices.json"))!;
        var printed = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data));
        Assert.Empty(printed.Warnings);
        string page = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains("Alder Workshop", page);
        Assert.Contains("87.00", page);

        data["subreports"]!["/1"]![3]!["invoice.customer_id"] = 1;
        var issue = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data)));
        Assert.Equal($"Subreport InvoiceAccSub: Record selection on row 4: {SubscriptError}", issue.Message);
    }

    [Fact]
    public async Task ReplacingTheChildLinkMakesAllItsSourceRowsEligible()
    {
        var report = RecordSelection(ReportDocument.Open(Sample("SharedInvoices.rpt")), "/1", Selection);
        using var data = JsonDocument.Parse(Sample("SharedInvoices.json"));
        var issue = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, data.RootElement));
        Assert.Equal($"Subreport InvoiceAccSub: Record selection on row 4: {SubscriptError}", issue.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHiddenDetailsSectionSkipsItsPlacedFormula(bool conditional)
    {
        var doc = ReportDocument.Open(Sample("BasicSyntax.rpt"));
        var slot = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        var report = doc.SetScript(new("", slot.Name, "Crystal", "String", @"""Token"" & {customer.name}[Len({customer.name}) - 4]") { Ordinal = slot.Ordinal });
        doc = ReportDocument.Open(report);
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var suppress = conditional ? new PropertyEdit("SectionSuppress", Formula: """{customer.name} = "East" """, Syntax: "Crystal")
            : new PropertyEdit("SectionSuppress", "true");
        report = doc.SetObjectFormat(new(new("", Section: details), [suppress]));
        using var rows = JsonDocument.Parse("""[{"name":"Example","tier":"A"},{"name":"East","tier":"A"}]""");
        var printed = await PrintedReport.RenderAsync(report, rows.RootElement);
        Assert.Empty(printed.Warnings);
        string page = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.DoesNotContain("East", page);
        if (conditional) Assert.Contains("Tokena", page);
    }
}
