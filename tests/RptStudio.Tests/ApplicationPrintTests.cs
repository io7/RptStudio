using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using RptStudio.EditorHost;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

// An application keeps one process running and prints for one customer after another. These tests
// stand in for that application until a real one exists. The tables hold the rows of both
// customers, so a leaked row, answer or total shows up on the other customer's invoice.
public sealed class ApplicationPrintTests
{
    private sealed record Customer(int Id, string Code, string Name, string City, (int Id, decimal Amount)[] Invoices)
    {
        public decimal Total => Invoices.Sum(i => i.Amount);
        public IEnumerable<string> Marks => Invoices.SelectMany(i => new[] { $"INV-{i.Id:000000}", Money(i.Amount) })
            .Concat([Name, City, Code, Money(Total)]);
        // The same customer with other amounts, so that every request has its own rows.
        public Customer Raised(int step) => this with { Invoices = Invoices.Select(i => (i.Id, i.Amount + step * 1.01m)).ToArray() };
    }

    private static readonly Customer Alder = new(501, "ALD", "Alder Workshop", "Alta", [(701, 120.10m), (702, 29.90m)]);
    private static readonly Customer Birch = new(502, "BRC", "Birch Freight", "Bodo", [(801, 10.25m), (802, 20.50m), (803, 300m)]);

    private static byte[] Template => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt"));
    private static string Money(decimal value) => value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    private static JsonObject Request(Customer customer, int step = 0)
    {
        Customer[] all = [Alder.Raised(step), Birch.Raised(step)];
        static JsonArray Rows<T>(IEnumerable<T> rows) => JsonSerializer.SerializeToNode(rows)!.AsArray();
        JsonArray Invoices() => Rows(all.SelectMany(c => c.Invoices.Select(i => new
        {
            invoice_id = i.Id, customer_id = c.Id, invoice_date = "2026-10-10", due_date = "2026-11-20",
            currency_code = "EUR", amount_gross = i.Amount, status_id = 1
        })));
        JsonArray Statuses() => Rows([new { id = 1, code = "OPEN", name = "Open" }]);
        return new JsonObject
        {
            ["reportDate"] = "2026-10-31",
            ["parameters"] = new JsonObject
            {
                ["Customer"] = new JsonArray(customer.Id), ["StatementDate"] = "2026-10-31", ["ReportingCurrency"] = 10
            },
            ["tables"] = new JsonObject
            {
                ["customer"] = Rows(all.Select(c => new { customer_id = c.Id, city_id = c.Id, name = c.Name, account_code = c.Code, credit_limit = 1000 })),
                ["city"] = Rows(all.Select(c => new { city_id = c.Id, province_id = 1, name = c.City })),
                ["province"] = Rows([new { province_id = 1, country_id = 1, code = "NO" }]),
                ["country"] = Rows([new { country_id = 1, name = "Norway" }]),
                ["invoice"] = Invoices(),
                ["payment_status"] = Statuses(),
                ["invoice_payment_totals"] = Rows(all.SelectMany(c => c.Invoices.Select(i => new { invoice_id = i.Id, paid_total = 0 }))),
                ["exchange_rate_latest"] = Rows([new { currency_code = "EUR", rate_to_usd = 1 }])
            },
            ["subreports"] = new JsonObject
            {
                ["/1"] = new JsonObject { ["tables"] = new JsonObject { ["invoice"] = Invoices(), ["payment_status"] = Statuses() } }
            }
        };
    }

    private static Task<PrintedReport> PrintAsync(JsonObject request) =>
        PrintedReport.RenderAsync(Template, JsonSerializer.SerializeToElement(request));

    private static string[] Pages(byte[] pdf)
    {
        var first = PrintedReport.ReadPage(pdf, 1);
        return Enumerable.Range(1, first.Count).Select(n => n == 1 ? first.Text : PrintedReport.ReadPage(pdf, n).Text).ToArray();
    }

    private static string[] CheckInvoice(PrintedReport printed, Customer customer, int step = 0)
    {
        var other = (customer.Id == Alder.Id ? Birch : Alder).Raised(step);
        customer = customer.Raised(step);
        Assert.Empty(printed.Warnings);
        var pages = Pages(printed.Pdf);
        Assert.Equal(3, pages.Length);
        string text = string.Join("\n", pages);
        Assert.All(customer.Marks, mark => Assert.Contains(mark, text));
        Assert.All(other.Marks, mark => Assert.DoesNotContain(mark, text));
        // The child report lists every amount again below the statement.
        Assert.All(customer.Invoices, i => Assert.Contains(Money(i.Amount), pages[1]));
        Assert.Contains("$" + Money(customer.Total), pages[2]);
        return pages;
    }

    [Fact]
    public async Task OneProcessPrintsEachCustomersOwnRowsAnswersAndTotals()
    {
        var alder = CheckInvoice(await PrintAsync(Request(Alder)), Alder);
        CheckInvoice(await PrintAsync(Request(Birch)), Birch);
        Assert.Equal(alder, CheckInvoice(await PrintAsync(Request(Alder)), Alder));
    }

    [Fact]
    public async Task SimultaneousCustomersNeverShareRows()
    {
        // Eight requests with different amounts. Each must print as it does on its own.
        static Customer Numbered(int i) => i % 2 == 0 ? Alder : Birch;
        var alone = new List<string[]>();
        for (int i = 0; i < 8; i++) alone.Add(CheckInvoice(await PrintAsync(Request(Numbered(i), i)), Numbered(i), i));
        Assert.Equal(8, alone.Select(pages => string.Join("\n", pages)).Distinct().Count());
        var together = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => PrintAsync(Request(Numbered(i), i)))));
        for (int i = 0; i < 8; i++) Assert.Equal(alone[i], CheckInvoice(together[i], Numbered(i), i));
    }

    [Fact]
    public async Task AFailedPrintLeavesNothingBehindForTheNextCustomer()
    {
        // The last good print and the failed one are both for Alder. Leftovers of either would
        // show on Birch's invoice, which comes next. Then a valid retry prints Alder.
        var birch = CheckInvoice(await PrintAsync(Request(Birch)), Birch);
        var alder = CheckInvoice(await PrintAsync(Request(Alder)), Alder);

        var unanswered = Request(Alder);
        unanswered["parameters"]!.AsObject().Remove("Customer");
        Assert.Contains("Supply 'Customer'", (await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(unanswered))).Message);
        await PrintBoth();

        var unreadable = Request(Alder);
        unreadable["tables"]!["invoice"]![0]!["amount_gross"] = "not an amount";
        Assert.Contains("amount_gross", (await Assert.ThrowsAnyAsync<Exception>(() => PrintAsync(unreadable))).Message);
        await PrintBoth();

        async Task PrintBoth()
        {
            Assert.Equal(birch, CheckInvoice(await PrintAsync(Request(Birch)), Birch));
            Assert.Equal(alder, CheckInvoice(await PrintAsync(Request(Alder)), Alder));
        }
    }

    [Theory]
    [InlineData("StatementDate")]
    [InlineData("ReportingCurrency")]
    public async Task AMissingSingleAnswerIsNamedInTheWarnings(string parameter)
    {
        // The print finishes. The application has to read the warnings before it delivers the PDF.
        var request = Request(Alder);
        request["parameters"]!.AsObject().Remove(parameter);
        Assert.Contains($"'{parameter}' is required and was not supplied", Assert.Single((await PrintAsync(request)).Warnings));
    }

    [Fact]
    public async Task TheApplicationAndTheEditorPrintTheSamePages()
    {
        foreach (var customer in new[] { Alder, Birch })
        {
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(Request(customer));
            byte[] length = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, json.Length);
            using var input = new MemoryStream([..length, ..json, ..Template]);
            using var output = new MemoryStream();
            using var error = new StringWriter();
            int exit = await EditorWorker.Run(["print-report", "--web"], input, output, error);
            Assert.True(exit == 0, error.ToString());
            var preview = JsonDocument.Parse(output.ToArray()).RootElement;
            Assert.Equal(0, preview.GetProperty("warnings").GetArrayLength());
            Assert.Equal(CheckInvoice(await PrintAsync(Request(customer)), customer), Pages(preview.GetProperty("pdf").GetBytesFromBase64()));
        }
    }
}
