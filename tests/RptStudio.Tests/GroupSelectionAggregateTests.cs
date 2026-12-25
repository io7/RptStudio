using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class GroupSelectionAggregateTests
{
    private static byte[] SelectGroups(ReportDocument doc, string selection)
    {
        var rule = doc.Layout.Scripts.Single(s => s.Kind == "Group selection");
        return doc.SetScript(new("", rule.Name, "Crystal", "Boolean", selection) { Kind = rule.Kind, Ordinal = rule.Ordinal });
    }

    [Theory]
    [InlineData("Sum({@Balance}, {customer.customer_id}) > 500")]
    [InlineData("Average({@Balance}, {customer.customer_id}) = 385 And Sum({@PaidAmount}, {customer.customer_id}) = 65")]
    [InlineData("Sum({invoice.amount_gross}, {customer.customer_id}) > 600")]
    public async Task StatementSelectsCustomersAfterRemovingSmallInvoices(string selection)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt")));
        var report = SelectGroups(doc, selection);
        var data = StatementFormulaTests.WithEmptyBreakdown();
        data["parameters"]!["Customer"] = new JsonArray(417, 418);
        data["parameters"]!["ReportingCurrency"] = 50;
        var example = data["rows"]![0]!;
        JsonNode Invoice(int customer, int number, decimal gross, decimal paid)
        {
            var row = example.DeepClone();
            row["customer.customer_id"] = customer;
            row["invoice.customer_id"] = customer;
            row["customer.name"] = customer == 417 ? "Alder" : "Birch";
            row["invoice.invoice_id"] = number;
            row["invoice.amount_gross"] = gross;
            row["invoice_payment_totals.paid_total"] = paid;
            row["exchange_rate_latest.rate_to_usd"] = customer == 417 ? 1 : 2;
            return row;
        }

        // 417 has 250 + 204.50 after record selection. The excluded 49 would tip it over 500.
        // 418 has 400 + 370, equivalent to 385 in the report currency.
        data["rows"] = new JsonArray(Invoice(417, 101, 305, 55), Invoice(418, 201, 440, 40),
            Invoice(417, 102, 254.50m, 50), Invoice(417, 103, 49, 0), Invoice(418, 202, 395, 25));
        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text).ToArray();
        Assert.Equal(["INV-000201", "INV-000202"], words.Where(w => w.StartsWith("INV-", StringComparison.Ordinal)).Order());
        Assert.Contains("770.00", words);
        // The grand total has the customer that does not print too.
        Assert.Contains("$839.50", words);
    }

    [Theory]
    [InlineData("Sum({@Balance}, {customer.customer_id}) > 500 And {@Balance} >= 600")]
    [InlineData("{@Balance} >= 600")]
    [InlineData("IsNull({invoice_payment_totals.paid_total}) And {invoice.amount_gross} >= 600")]
    public async Task GroupPredicateReadsAnOmittedPaymentAsNull(string selection)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt")));
        var report = SelectGroups(doc, selection);
        var data = StatementFormulaTests.WithEmptyBreakdown();
        data["parameters"]!["Customer"] = new JsonArray(417, 418);
        var rows = data["rows"]!.AsArray();
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i]!.AsObject();
            row["customer.customer_id"] = 417 + i;
            row["invoice.customer_id"] = 417 + i;
            row["invoice.invoice_id"] = 2301 + i;
            row["invoice.amount_gross"] = i == 0 ? 550 : 700;
            row["exchange_rate_latest.rate_to_usd"] = 1;
            row.Remove("invoice_payment_totals.paid_total");
        }

        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data));
        Assert.Contains("no column for invoice_payment_totals.paid_total.", Assert.Single(result.Warnings));
        using var pdf = PdfDocument.Open(result.Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text).ToArray();
        Assert.Equal(["INV-002302"], words.Where(w => w.StartsWith("INV-", StringComparison.Ordinal)));
        Assert.Contains("$1,250.00", words);
    }

    [Fact]
    public async Task GroupPredicateFailureIdentifiesTheRecordInsteadOfKeepingTheGroup()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawings.rpt")));
        var report = SelectGroups(doc, """{customer.name}[Len({customer.name}) - 1] = "O" """);
        using var data = JsonDocument.Parse("""
            [{"customer.tier":"East","customer.name":"Ox"},{"customer.tier":"West","customer.name":"A"}]
            """);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, data.RootElement));
        Assert.Contains("Group selection", error.Message);
        Assert.Contains("row 2", error.Message);
        Assert.Contains("subscript", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FormulaSummariesSkipNullResultsButKeepThoseDetailsInTheSelectedGroup(bool sparse)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawings.rpt")));
        var formula = doc.SetScript(new("", "HalfLimit", "Crystal", "Number", "{customer.credit_limit} / 2"));
        var report = SelectGroups(ReportDocument.Open(formula),
            "Count({@HalfLimit}, {customer.tier}) = 1 And Sum({@HalfLimit}, {customer.tier}) = 42");
        var data = JsonNode.Parse("""
            [
              {"customer.name":"Lime","customer.tier":"East","customer.credit_limit":84},
              {"customer.name":"Ash","customer.tier":"East","customer.credit_limit":null},
              {"customer.name":"Cedar","customer.tier":"West","customer.credit_limit":80},
              {"customer.name":"Elm","customer.tier":"West","customer.credit_limit":4}
            ]
            """)!.AsArray();
        if (sparse) data[1]!.AsObject().Remove("customer.credit_limit");
        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text).ToArray();
        Assert.Contains("Lime", words);
        Assert.Contains("Ash", words);
        Assert.DoesNotContain("Cedar", words);
        Assert.DoesNotContain("Elm", words);
    }

    [Fact]
    public async Task FormulaCountsTreatAnOmittedDatabaseColumnAsNull()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawings.rpt")));
        var formula = doc.SetScript(new("", "HalfLimit", "Crystal", "Number", "{customer.credit_limit} / 2"));
        var report = SelectGroups(ReportDocument.Open(formula), "Count({@HalfLimit}, {customer.tier}) = 0");
        using var rows = JsonDocument.Parse("""[{"customer.name":"Walnut","customer.tier":"West"}]""");
        var result = await PrintedReport.RenderAsync(report, rows.RootElement);
        Assert.Contains("no column for customer.credit_limit.", Assert.Single(result.Warnings));
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Contains("Walnut", pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text));
    }

    [Theory]
    [InlineData("Count")]
    [InlineData("DistinctCount")]
    [InlineData("Sum")]
    public async Task DirectPaymentSummariesTreatAnOmittedColumnLikeExplicitNulls(string operation)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt")));
        var report = SelectGroups(doc, operation + "({invoice_payment_totals.paid_total}, {customer.customer_id}) = 0");
        var data = StatementFormulaTests.WithEmptyBreakdown();
        var rows = data["rows"]!.AsArray();
        const string paid = "invoice_payment_totals.paid_total";
        foreach (var row in rows) row![paid] = null;
        Assert.Equal(["INV-000015", "INV-000016"], await Invoices());
        rows[0]![paid] = 1;
        Assert.Empty(await Invoices());
        foreach (var row in rows) row!.AsObject().Remove(paid);
        Assert.Equal(["INV-000015", "INV-000016"], await Invoices(omitted: true));

        async Task<string[]> Invoices(bool omitted = false)
        {
            var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data));
            if (omitted) Assert.Contains("no column for " + paid + ".", Assert.Single(result.Warnings));
            else Assert.Empty(result.Warnings);
            using var pdf = PdfDocument.Open(result.Pdf);
            return pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text)
                .Where(w => w.StartsWith("INV-", StringComparison.Ordinal)).Order().ToArray();
        }
    }

    [Fact]
    public async Task DirectPaymentSummariesRejectAnUnknownField()
    {
        var layout = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawings.rpt"))).Layout;
        var report = new ReportDefinition
        {
            Groups = [new GroupDefinition { TableName = "customer", FieldName = "tier" }],
            GroupSelectionFormula = "Count({customer.unknown}, {customer.tier}) > 0"
        };
        var rows = new DataTable();
        rows.Columns.Add("customer.tier");
        rows.Rows.Add("West");
        var error = await Assert.ThrowsAsync<NotSupportedException>(() =>
            PrintGroupSelection.FilterAsync(report, "<Report/>", rows, null, null, DateOnly.MinValue, layout));
        Assert.Contains("customer.unknown", error.Message);
    }

    [Theory]
    [InlineData("Count", null)]
    [InlineData("Sum", "PageNumber")]
    [InlineData("Count", "WhilePrintingRecords; NumberVar amount; amount")]
    [InlineData("Sum", "Sum({orders.amount})")]
    public async Task UnsupportedFormulaOperandsCannotUseAnUnrelatedColumn(string operation, string? source)
    {
        var report = new ReportDefinition
        {
            Groups = [new GroupDefinition { TableName = "orders", FieldName = "region" }],
            GroupSelectionFormula = $"{operation}({{@InvoiceTotal}}, {{orders.region}}) > 0"
        };
        if (source != null)
            report.Fields.Add(new FormulaField { Name = "InvoiceTotal", FormulaText = source, ResultType = "Float64" });
        var rows = new DataTable();
        rows.Columns.Add("orders.region");
        rows.Columns.Add("InvoiceTotal", typeof(decimal));
        rows.Rows.Add("North", 9m);
        var error = await Assert.ThrowsAsync<NotSupportedException>(() =>
            PrintGroupSelection.FilterAsync(report, "<Report/>", rows, null, null, DateOnly.MinValue));
        Assert.Contains("@InvoiceTotal", error.Message);
    }

    [Fact]
    public async Task WideFormulaSummariesAndPredicateRowsKeepTheOnlyMatchingGroup()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawings.rpt")));
        var source = doc.SetScript(new("", "HalfLimit", "Crystal", "Number", "{customer.credit_limit} / 2"));
        var report = SelectGroups(ReportDocument.Open(source), "Sum({@HalfLimit}, {customer.tier}) = 40");
        var padding = new string('v', 8000);
        var rows = Enumerable.Range(0, 64).Select(i =>
        {
            var row = new Dictionary<string, object>
            {
                ["customer.tier"] = "G" + i,
                ["customer.name"] = "Row" + i,
                ["customer.credit_limit"] = i == 63 ? 80 : 10
            };
            for (int j = 0; j < 10; j++) row["note" + j] = padding;
            return row;
        });
        // All 64 rows reach the summary and all 64 groups reach the final predicate.
        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(rows));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text);
        Assert.Equal(["Row63"], words.Where(w => w.StartsWith("Row", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AGroupSelectionRowMustStillFitOneFormulaRequest()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawings.rpt")));
        var report = SelectGroups(doc, "{customer.credit_limit} > 50");
        string padding = new('v', 8000);
        var row = Enumerable.Range(0, 530).ToDictionary(i => "note" + i, _ => (object)padding);
        row["customer.name"] = "Row";
        row["customer.tier"] = "West";
        row["customer.credit_limit"] = 80;
        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new[] { row })));
        Assert.Contains("4 MiB", error.Message);
    }

    [Fact]
    public async Task TwoSummariesOfTheSameFormulaShareTheRemainingCellBudget()
    {
        var report = new ReportDefinition
        {
            Groups = [new GroupDefinition { TableName = "orders", FieldName = "region" }],
            GroupSelectionFormula = "Sum({@Net}, {orders.region}) > 0 And Count({@Net}, {orders.region}) = 2"
        };
        report.Fields.Add(new FormulaField { Name = "Net", FormulaText = "{orders.amount} - 1", ResultType = "Float64" });
        var rows = new DataTable();
        rows.Columns.Add("orders.region");
        rows.Columns.Add("orders.amount", typeof(decimal));
        rows.Rows.Add("North", 9m);
        rows.Rows.Add("North", 5m);
        Task<DataTable> Select(long available) =>
            PrintGroupSelection.FilterAsync(report, "<Report/>", rows, null, null, DateOnly.MinValue, availableCells: available);
        Assert.Equal(2, (await Select(2)).Rows.Count);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Select(1));
        Assert.Contains("two million cells", error.Message);
    }
}
