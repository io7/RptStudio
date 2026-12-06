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
        Assert.Equal($"Record selection on row 4: {SubscriptError}", issue.Message);
    }

    [Fact]
    public async Task ReplacingTheChildLinkMakesAllItsSourceRowsEligible()
    {
        var report = RecordSelection(ReportDocument.Open(Sample("SharedInvoices.rpt")), "/1", Selection);
        using var data = JsonDocument.Parse(Sample("SharedInvoices.json"));
        var issue = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, data.RootElement));
        Assert.Equal($"Record selection on row 4: {SubscriptError}", issue.Message);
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
