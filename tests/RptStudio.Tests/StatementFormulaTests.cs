using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class StatementFormulaTests
{
    // The sample has rows only for the main statement. These checks intentionally
    // leave its separate invoice breakdown empty.
    internal static JsonObject WithEmptyBreakdown()
    {
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "StatementFields.json")))!.AsObject();
        data["subreports"] = new JsonObject { ["/1"] = new JsonArray() };
        return data;
    }

    [Fact]
    public async Task TheRunningBalanceContinuesAcrossBatchesAndPages()
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt"));
        var doc = ReportDocument.Open(source);
        int detail = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var report = doc.InsertControl(new("", detail, "Field", "Cumulative", new(0, 480, 2400, 240))
            { BindingKind = "Running total", Binding = "#RTBalance" });
        var input = WithEmptyBreakdown();
        var example = input["rows"]![0]!;
        var rows = new JsonArray();
        decimal balance = 0;
        // The saved record selection requires @Balance >= ?ReportingCurrency.
        decimal minimum = input["parameters"]!["ReportingCurrency"]!.GetValue<decimal>();
        var expected = new List<(string Invoice, string Total)>();
        for (int n = 1; n <= 129; n++)
        {
            var row = example.DeepClone();
            row["invoice.invoice_id"] = n;
            row["invoice.amount_gross"] = n + 0.25m;
            rows.Add(row);
            if (n + 0.25m < minimum) continue;
            balance += n + 0.25m;
            expected.Add(("INV-" + n.ToString("000000", CultureInfo.InvariantCulture), balance.ToString("N2", CultureInfo.InvariantCulture)));
        }
        input["rows"] = rows;

        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(input));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.True(pdf.NumberOfPages > 3);
        var actual = new List<(string Invoice, string Total)>();
        for (int i = 1; i <= pdf.NumberOfPages; i++)
        {
            var lines = PrintedReport.ReadPage(result.Pdf, i).Text
                .Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            for (int j = 0; j < lines.Length; j++)
                if (lines[j].StartsWith("INV-", StringComparison.Ordinal))
                    actual.Add((lines[j].Split(' ')[0], lines[j + 1]));
        }
        Assert.Equal(117, expected.Count);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void SplitOversizedRequestsWithoutDuplicatingErrorsOrReplacingSuppliedValues()
    {
        var layout = ReportDocument.Open(ReportDocument.CreateBlank()).Layout with
        {
            Formulas = new Dictionary<string, ReportFormula> { ["Ratio"] = new("1 / {denominator}") }
        };
        string note = new('a', 72 * 1024);
        var rows = Enumerable.Range(0, 67).Select(i => i switch
        {
            30 => JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["@Ratio"] = null }),
            1 or 34 or 65 => JsonSerializer.SerializeToElement(new { note, denominator = 0 }),
            _ => JsonSerializer.SerializeToElement(new { note, denominator = 2 })
        });
        var errors = new List<int>();
        var projected = RecordFormulas.Project(rows, layout, ["@Ratio"], DateOnly.MinValue, (index, _, _) => errors.Add(index)).ToArray();
        Assert.Equal(new[] { 1, 34, 65 }, errors);
        Assert.Equal(67, projected.Length);
        Assert.Equal(JsonValueKind.Null, projected[30].GetProperty("@Ratio").ValueKind);
        Assert.Equal(0.5m, projected[66].GetProperty("@Ratio").GetDecimal());
    }

    [Fact]
    public void ASingleOversizedRequestStillFails()
    {
        var layout = ReportDocument.Open(ReportDocument.CreateBlank()).Layout;
        var row = JsonSerializer.SerializeToElement(new { note = new string('a', 4 * 1024 * 1024) });
        var error = Assert.Throws<ArgumentException>(() => RecordFormulas.Project([row], layout, ["@Balance"], DateOnly.MinValue).ToArray());
        Assert.Contains("4 MiB", error.Message);
    }

    [Theory]
    [InlineData(2, "174.75")]
    [InlineData(60, "5,242.50")]
    [InlineData(122, "10,659.75")]
    [InlineData(250, "21,843.75")]
    public async Task ALongStatementPrintsEveryInvoiceAndTheFullBalance(int count, string expected)
    {
        var report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt"));
        var data = WithEmptyBreakdown();
        var sample = data["rows"]!;
        data["rows"] = new JsonArray(Enumerable.Range(0, count).Select(i => sample[i % 2]!.DeepClone()).ToArray());
        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text).ToArray();
        Assert.Equal(count / 2, words.Count(w => w == "INV-000015"));
        Assert.Equal(count / 2, words.Count(w => w == "INV-000016"));
        Assert.Contains(expected, words);
        Assert.Contains(pdf.GetPage(pdf.NumberOfPages).GetWords(), w => w.Text == "$" + expected);
    }
}
