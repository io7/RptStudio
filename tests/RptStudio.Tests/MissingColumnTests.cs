using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class MissingColumnTests
{
    private const string Amount = "invoice.amount_gross";

    [Fact]
    public async Task AnInvoiceWithoutItsAmountColumnNamesTheColumn()
    {
        var complete = await Print("CustomerStatement.rpt", Invoice());
        Assert.Empty(complete.Warnings);
        Assert.Contains("174.75", Text(complete));

        var input = Invoice();
        Remove(input["rows"]!, Amount);
        var printed = await Print("CustomerStatement.rpt", input);
        Assert.Equal("The rows have no column for invoice.amount_gross. Lines, totals or fields can be missing from this print. " +
            "Add the column, with null where a row has no value.", Assert.Single(printed.Warnings));
        Assert.DoesNotContain("174.75", Text(printed));
    }

    [Fact]
    public async Task ASubreportTableWithoutAPrintedColumnNamesTheSubreport()
    {
        byte[] report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.rpt"));
        using var main = Customers("CustomerEmail");
        using var lines = Customers();
        var printed = await DataSetReport.RenderAsync(report, main, new Dictionary<string, DataSet> { ["OrderLines"] = lines });
        Assert.All(printed.Warnings, w => Assert.Contains("CustomerEmail.", w));
        Assert.All(printed.Warnings, w => Assert.StartsWith("Subreport ", w));
        Assert.NotEmpty(printed.Warnings);

        static DataSet Customers(params string[] more)
        {
            var data = new DataSet();
            var table = data.Tables.Add("CReport_Models_Customer");
            table.Columns.Add("CustomerID", typeof(int));
            foreach (string name in new[] { "CustomerName", "CustomerCity", "CustomerCountry" }.Concat(more)) table.Columns.Add(name, typeof(string));
            table.Rows.Add(1, "ParentA", "CityA");
            return data;
        }
    }

    [Fact]
    public async Task RowsThatSupplyAFormulasValueNeedNoColumnForIt()
    {
        // The aging bucket decides the grid's column. Its formula reads the due date.
        byte[] report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
        var supplied = await PrintedReport.RenderAsync(report, JsonDocument.Parse(
            """[{"@AgingBucket":"Current","name":"East","amount_gross":10,"invoice_id":1}]""").RootElement);
        Assert.Empty(supplied.Warnings);
    }

    [Fact]
    public async Task ANullAmountIsAValueAndGivesNoWarning()
    {
        var input = Invoice();
        foreach (var row in input["rows"]!.AsArray()) row![Amount] = null;
        Assert.Empty((await Print("CustomerStatement.rpt", input)).Warnings);
    }

    [Fact]
    public async Task ColumnsMissingFromTheFirstRowOnlyGiveNoWarning()
    {
        var input = Invoice();
        input["rows"]![0]!.AsObject().Remove(Amount);
        Assert.Empty((await Print("CustomerStatement.rpt", input)).Warnings);
    }

    [Fact]
    public async Task JsonRowsCanLeaveOutAPrintedFieldButATableMustDeclareIt()
    {
        // The account code is only printed. The tier is the group, so it decides where each line goes.
        var rows = new DataTable();
        rows.Columns.Add("name", typeof(string));
        rows.Columns.Add("tier", typeof(string));
        rows.Columns.Add("credit_limit", typeof(int));
        rows.Rows.Add("Alder", "Key", 10);
        const string json = """[{"name":"Alder","tier":"Key","credit_limit":10}]""";
        byte[] report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));

        var fromTable = await DataTableReport.RenderAsync(report, rows);
        Assert.Contains("no column for customer.account_code.", Assert.Single(fromTable.Warnings));
        var fromJson = await PrintedReport.RenderAsync(report, JsonDocument.Parse(json).RootElement);
        Assert.Empty(fromJson.Warnings);
        Assert.Equal(Text(fromJson), Text(fromTable));

        rows.Columns.Add("account_code", typeof(string));
        Assert.Empty((await DataTableReport.RenderAsync(report, rows)).Warnings);
        // An empty table says nothing about its columns' values, and nothing is missing from the print.
        rows.Clear();
        rows.Columns.Remove("account_code");
        Assert.Empty((await DataTableReport.RenderAsync(report, rows)).Warnings);
    }

    [Fact]
    public async Task AMissingGroupColumnNamesTheColumn()
    {
        var printed = await PrintedReport.RenderAsync(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawings.rpt")),
            JsonDocument.Parse("""[{"name":"Alder","account_code":"A1","credit_limit":10}]""").RootElement);
        Assert.Contains("customer.tier", Assert.Single(printed.Warnings));
    }

    private static JsonObject Invoice() => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "InvoiceHandoff.json")))!.AsObject();

    private static void Remove(JsonNode rows, string column)
    {
        foreach (var row in rows.AsArray()) Assert.True(row!.AsObject().Remove(column));
    }

    private static Task<PrintedReport> Print(string report, JsonNode input) =>
        PrintedReport.RenderAsync(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, report)), JsonSerializer.SerializeToElement(input));

    private static string Text(PrintedReport printed)
    {
        using var pdf = PdfDocument.Open(printed.Pdf);
        return string.Join("\n", pdf.GetPages().Select(p => string.Join(" ", p.GetWords().Select(w => w.Text))));
    }
}
