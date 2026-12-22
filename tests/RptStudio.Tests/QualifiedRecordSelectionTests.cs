using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class QualifiedRecordSelectionTests
{
    private static JsonElement Invoices(bool linked)
    {
        const string reportDate = "2025-10-31";
        var lines = new[]
        {
            new { id = 1, customer = "Amber", city = "Brook", region = "East", date = "2025-11-01", amount = 12.25m },
            new { id = 2, customer = "Birch", city = "Meadow", region = "West", date = "2025-09-16", amount = 70.50m },
            new { id = 3, customer = "Clover", city = "Stream", region = "North", date = "2025-10-20", amount = -2.75m }
        };
        if (linked)
            return JsonSerializer.SerializeToElement(new { reportDate, tables = new {
                invoice = lines.Select(r => new { invoice_id = r.id, customer_id = r.id, due_date = r.date, amount_gross = r.amount }),
                customer = lines.Reverse().Select(r => new { customer_id = r.id, city_id = r.id, name = r.customer }),
                city = lines.Select(r => new { city_id = r.id, province_id = r.id, name = r.city }),
                province = lines.Select(r => new { province_id = r.id, country_id = r.id, name = "Province" }),
                country = lines.Select(r => new { country_id = r.id, region_id = r.id, name = "Country" }),
                region = lines.Select(r => new { region_id = r.id, name = r.region })
            } });
        return JsonSerializer.SerializeToElement(new { reportDate, rows = lines.Select(r => new Dictionary<string, object> {
            ["invoice.invoice_id"] = r.id, ["invoice.due_date"] = r.date, ["invoice.amount_gross"] = r.amount,
            ["customer.name"] = r.customer, ["city.name"] = r.city, ["province.name"] = "Province",
            ["country.name"] = "Country", ["region.name"] = r.region
        }) });
    }

    [Theory]
    [InlineData(false, "{customer.name} <> \"Birch\"", "West", "31-60", "Total 12.25 -2.75 9.50")]
    [InlineData(true, "{customer.name} <> \"Birch\"", "West", "31-60", "Total 12.25 -2.75 9.50")]
    [InlineData(false, "{city.name} <> \"Stream\"", "North", "1-30", "Total 12.25 70.50 82.75")]
    [InlineData(true, "{city.name} <> \"Stream\"", "North", "1-30", "Total 12.25 70.50 82.75")]
    [InlineData(true, "{customer.name} = \"Amber\" Or {city.name} = \"Stream\"", "West", "31-60", "Total 12.25 -2.75 9.50")]
    [InlineData(false, "{city.name} = \"Stream\" Or {@AgingBucket} = \"31-60\"", "East", "Current", "Total -2.75 70.50 67.75")]
    [InlineData(true, "{region.name} <> \"East\"", "East", "Current", "Total -2.75 70.50 67.75")]
    [InlineData(false, "{@AgingBucket} <> \"Current\"", "East", "Current", "Total -2.75 70.50 67.75")]
    [InlineData(true, "{invoice.invoice_id} <> 2", "West", "31-60", "Total 12.25 -2.75 9.50")]
    public async Task PrintedAgingUsesTheSelectedTable(bool linked, string expression, string excludedRegion,
        string excludedBucket, string totals)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt")));
        var slot = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        var bytes = doc.SetScript(new("", slot.Name, "Crystal", "Boolean", expression) { Kind = slot.Kind, Ordinal = slot.Ordinal });
        Assert.Equal(expression, ReportDocument.Open(bytes).Layout.Selections.Record);

        var result = await PrintedReport.RenderAsync(bytes, Invoices(linked));
        Assert.Empty(result.Warnings);
        var page = PrintedReport.ReadPage(result.Pdf, 1);
        Assert.Equal(1, page.Count);
        string text = Regex.Replace(page.Text, @"\s+", " ");
        Assert.DoesNotContain(excludedRegion, text);
        Assert.DoesNotContain(excludedBucket, text);
        // One invoice remains in each surviving region, two distinct invoices overall.
        Assert.Contains(totals + " 1 1 2", text);
    }

    [Theory]
    [InlineData(false, "{city.name}", "Stream", "North", "Total 12.25 70.50 82.75")]
    [InlineData(true, "{city.name}", "Stream", "North", "Total 12.25 70.50 82.75")]
    [InlineData(false, "{customer.name}", "Birch", "West", "Total 12.25 -2.75 9.50")]
    [InlineData(true, "{customer.name}", "Birch", "West", "Total 12.25 -2.75 9.50")]
    public async Task SelectionSurvivesRewritingAFormulaThatReadsTheSameColumn(bool linked, string reference,
        string excludedName, string excludedRegion, string totals)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt")));
        doc = ReportDocument.Open(doc.SetScript(new("", "NameOrDefault", "Crystal", "String", reference)
            { DefaultValuesForNulls = true }));
        var slot = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        var bytes = doc.SetScript(new("", slot.Name, "Crystal", "Boolean", $"{reference} <> \"{excludedName}\"")
            { Kind = slot.Kind, Ordinal = slot.Ordinal });

        var result = await PrintedReport.RenderAsync(bytes, Invoices(linked));
        Assert.Empty(result.Warnings);
        string text = Regex.Replace(PrintedReport.ReadPage(result.Pdf, 1).Text, @"\s+", " ");
        Assert.DoesNotContain(excludedRegion, text);
        Assert.Contains(totals + " 1 1 2", text);
    }
}
