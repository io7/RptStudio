using System.Text.Json;
using System.Text.Json.Nodes;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class LinkedRowScopeTests
{
    private static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    private static JsonObject Statement()
    {
        var data = StatementFormulaTests.WithEmptyBreakdown();
        var children = data["subreports"]!["/1"]!.AsArray();
        void Add(int? customer, string label, decimal amount, string status = "OPEN")
        {
            children.Add(new JsonObject
            {
                ["invoice.customer_id"] = customer, ["invoice.invoice_id"] = 100 + children.Count,
                ["invoice.amount_gross"] = amount, ["invoice.currency_code"] = "EUR",
                ["invoice.invoice_date"] = "2025-10-10", ["invoice.due_date"] = "2025-11-20",
                ["payment_status.code"] = status, ["payment_status.name"] = label
            });
        }
        Add(417, "First", 41.17m);
        Add(418, "Second", 41.18m);
        Add(999, "Orphan", 55.55m);
        Add(417, "Paid", 99.99m, "PAID");
        Add(417, "Void", 88.88m, "VOID");
        Add(0, "Zero", 70.07m);
        Add(null, "Absent", 80.08m);
        return data;
    }

    private static string[] Pages(PrintedReport result)
    {
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        return Enumerable.Range(1, first.Count).Select(n => n == 1 ? first.Text : PrintedReport.ReadPage(result.Pdf, n).Text).ToArray();
    }

    private static string[] BreakdownAmounts(string text) =>
        new[] { "41.17", "41.18", "55.55", "99.99", "88.88", "70.07", "80.08" }.Where(text.Contains).ToArray();

    [Theory]
    [InlineData("empty")]
    [InlineData("filtered")]
    [InlineData("groups")]
    [InlineData("null")]
    [InlineData("missing")]
    public async Task NoParentKeyNeverSelectsInvoiceRows(string scenario)
    {
        var data = Statement();
        var template = Read("CustomerStatement.rpt");
        var rows = data["rows"]!.AsArray();
        if (scenario == "empty") rows.Clear();
        else if (scenario == "filtered") data["parameters"]!["Customer"] = 999;
        else if (scenario == "groups")
        {
            var doc = ReportDocument.Open(template);
            var selection = doc.Layout.Scripts.Single(s => s.Kind == "Group selection");
            template = doc.SetScript(new("", selection.Name, "Crystal", "Boolean",
                "Sum({invoice.amount_gross}, {customer.customer_id}) > 500") { Kind = selection.Kind, Ordinal = selection.Ordinal });
        }
        else
        {
            // The invoice table still has a same-named column. It is not the link source.
            foreach (var row in rows)
            {
                if (scenario == "null") row!["customer.customer_id"] = null;
                else row!.AsObject().Remove("customer.customer_id");
            }
        }
        var result = await PrintedReport.RenderAsync(template, JsonSerializer.SerializeToElement(data));
        Assert.Empty(result.Warnings);
        var text = string.Join("\n", Pages(result));
        Assert.Empty(BreakdownAmounts(text));
        Assert.Equal(scenario is "null" or "missing", text.Contains("$174.75"));
    }

    [Theory]
    [InlineData(417, "41.17")]
    [InlineData(0, "70.07")]
    public async Task MatchingCustomerStillRequiresAnOpenInvoice(int customer, string amount)
    {
        var data = Statement();
        data["parameters"]!["Customer"] = customer;
        foreach (var row in data["rows"]!.AsArray())
        {
            row!["customer.customer_id"] = customer;
            row["invoice.customer_id"] = customer;
        }
        var result = await PrintedReport.RenderAsync(Read("CustomerStatement.rpt"), JsonSerializer.SerializeToElement(data));
        Assert.Empty(result.Warnings);
        var text = string.Join("\n", Pages(result));
        Assert.Contains("$174.75", text);
        Assert.Equal([amount], BreakdownAmounts(text));
    }

    [Fact]
    public async Task MixedCustomersKeepTheirOwnInvoiceBreakdowns()
    {
        var data = Statement();
        data["parameters"]!["Customer"] = null;
        var rows = data["rows"]!.AsArray();
        var other = rows[1]!.DeepClone();
        other["customer.customer_id"] = 418;
        other["invoice.customer_id"] = 417;
        other["customer.name"] = "Second buyer";
        rows[1]!["customer.customer_id"] = null;
        rows[1]!["invoice.customer_id"] = null;
        rows.Add(other);
        var result = await PrintedReport.RenderAsync(Read("CustomerStatement.rpt"), JsonSerializer.SerializeToElement(data));
        Assert.Empty(result.Warnings);
        var pages = Pages(result);
        var first = Assert.Single(pages, p => p.Contains("41.17"));
        var second = Assert.Single(pages, p => p.Contains("41.18"));
        Assert.Contains("81.25", first);
        Assert.Equal(["41.17"], BreakdownAmounts(first));
        Assert.Contains("93.50", second);
        Assert.Equal(["41.18"], BreakdownAmounts(second));
        Assert.Equal(["41.17", "41.18"], BreakdownAmounts(string.Join("\n", pages)));
        Assert.Contains("$268.25", pages[^1]);
    }

    [Fact]
    public async Task AnOnDemandChildCannotShowEveryLineWhenItsParentKeyIsNull()
    {
        var report = ReportDocument.Open(Read("LinkedSubreport.rpt"));
        var byName = report.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "ByName");
        var template = report.SetObjectFormat(new(new("", byName.FormatIndex!.Value), [new("OnDemand", "true")]));
        var data = JsonNode.Parse(Read("LinkedSubreport.json"))!;
        data["rows"]![0]!["CustomerName"] = null;
        data["rows"]![1]!["CustomerName"] = "ParentA";
        var input = JsonSerializer.SerializeToElement(data);
        var main = await PrintedReport.RenderAsync(template, input);
        var target = Assert.Single(main.Links, l => l.Target.Parameters["Child key"] == null).Target;
        var detail = await SubreportPreview.RenderAsync(template, input, [target]);
        var text = string.Join("\n", Pages(detail));
        Assert.DoesNotContain("LineOne", text);
        Assert.DoesNotContain("Orphan", text);
        var valid = Assert.Single(main.Links, l => l.Target.Parameters["Child key"] == "ParentA").Target;
        var matching = await SubreportPreview.RenderAsync(template, input, [valid]);
        var lines = string.Join("\n", Pages(matching));
        Assert.Contains("LineOne", lines);
        Assert.DoesNotContain("Orphan", lines);
    }

    [Fact]
    public async Task AnotherUnansweredParameterCannotWaiveThePlacementFilter()
    {
        using var file = new MemoryStream(Read("LinkedSubreport.rpt"));
        var report = RptParser.Parse(file).Report!;
        foreach (var child in report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Select(s => s.Report!).Distinct())
        {
            child.Fields.Add(new ParameterField { Name = "CustomerCountry", DataType = "String" });
            child.RecordSelectionFormula += " And {?CustomerCountry} = \"West\"";
        }
        var data = JsonNode.Parse(Read("LinkedSubreport.json"))!;
        data["rows"]![0]!["CustomerCountry"] = null;
        data["rows"]![1]!["CustomerCountry"] = "West";
        data["rows"]![1]!["CustomerName"] = "ParentA";
        var input = PrintData.Read(JsonSerializer.SerializeToElement(data), report);
        var result = await ModelPrinter.RenderAsync(report, input, new HashSet<string>());
        var text = string.Join("\n", Pages(result));
        Assert.Contains("LineOne", text);
        Assert.DoesNotContain("LineAlt", text);
        Assert.DoesNotContain("Orphan", text);
    }

    [Fact]
    public async Task OnePlacementCanHaveAMissingLinkWhileAnotherHasAMatchingCity()
    {
        var data = JsonNode.Parse(Read("LinkedSubreport.json"))!;
        data["rows"]![0]!["CustomerName"] = null;
        var result = await PrintedReport.RenderAsync(Read("LinkedSubreport.rpt"), JsonSerializer.SerializeToElement(data));
        Assert.Empty(result.Warnings);
        var text = string.Join("\n", Pages(result));
        Assert.DoesNotContain("Orphan", text);
        Assert.DoesNotContain("LineOne", text);
        Assert.Contains("LineAlt", text);
    }
}
