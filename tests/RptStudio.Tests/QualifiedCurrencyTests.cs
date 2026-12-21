using System.Data;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class QualifiedCurrencyTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AmountAndSymbolUseTheirOwnTableInEitherOrder(bool otherFirst, bool basic)
    {
        var print = await Print(otherFirst, basic);
        Assert.Empty(print.Warnings);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Contains("AA12,34", text);
        Assert.Contains("CC56,78", text);
        Assert.DoesNotContain("BB", text);
        Assert.DoesNotContain("99,99", text);
    }

    [Fact]
    public async Task AFormatCanReadAColumnDeclaredOnlyInTheTableSchema()
    {
        var print = await Print(true, false, schemaOnly: true);
        Assert.Empty(print.Warnings);
        Assert.Contains("AA12,34", PrintedReport.ReadPage(print.Pdf, 1).Text);
    }

    [Theory]
    [InlineData("{Missing.Sign}")]
    [InlineData("{Sign}")]
    public async Task UnresolvedSymbolKeepsThePrintWarning(string expression)
    {
        var print = await Print(false, false, expression);
        Assert.Contains(print.Warnings, w => w.Contains("Cannot resolve") && w.Contains("Sign"));
    }

    private static async Task<PrintedReport> Print(bool otherFirst, bool basic, string? imported = null, bool schemaOnly = false)
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("Orders", [
            new("Amount", TableColumnType.Number), new("Sign", TableColumnType.Text)]));
        doc = ReportDocument.Open(doc.InsertControl(new("", 2, "Field", "Cost", new(0, 0, 2400, 260))
            { Binding = "Orders.Amount" }));
        var target = new FormatTarget("", Assert.Single(doc.Layout.Sections[2].Objects).FormatIndex!.Value);
        var bytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"), new("CurrencySymbolType", "2"), new("CurrencyPosition", "0"),
            new("DecimalPlaces", "2"), new("DecimalSymbol", ","), new("ThousandsSymbol", "."),
            new("CurrencySymbol", Formula: basic ? "Formula = {orders.sign}" : "{Orders.Sign}", Syntax: basic ? "Basic" : "Crystal")
        ]));
        var layout = ReportDocument.OpenForPrint(bytes);
        // An imported format can contain references the authoring UI would reject.
        if (imported != null)
        {
            var cost = layout.Sections[2].Objects.Single() with
            {
                StoredFormatRules = [new("", "CurrencySymbol", "Currency symbol", imported, "Crystal")]
            };
            layout = layout with { Sections = layout.Sections.Select((s, i) => i == 2 ? s with { Objects = [cost] } : s).ToArray() };
        }
        using var input = new MemoryStream(bytes);
        var report = RptParser.Parse(input).Report!;
        // Both aliases supply the same columns. Only the format expression reads Sign.
        var tables = report.DataSources.Single().Tables;
        tables[0] = new TableDefinition { Name = "OrderLines", Alias = "Orders", Columns = tables[0].Columns };
        tables.Insert(otherFirst ? 0 : tables.Count, new TableDefinition
        {
            Name = "OtherPrices", Alias = "Prices", Columns = [
                new() { Name = "Amount", DataType = "Double" }, new() { Name = "Sign", DataType = "String" }]
        });
        report.Fields.Clear();
        foreach (var table in tables)
            foreach (var column in table.Columns)
                report.Fields.Add(new DatabaseField { TableName = table.Alias,
                    Name = column.Name, ColumnName = column.Name, DataType = column.DataType });

        if (schemaOnly)
            report.Fields.RemoveAll(f => f is DatabaseField { TableName: "Orders", ColumnName: "Sign" });

        var rows = JsonSerializer.Deserialize<JsonElement>("""
            [{"Orders.Amount":12.34,"Orders.Sign":"AA","Prices.Amount":99.99,"Prices.Sign":"BB"},
             {"Orders.Amount":56.78,"Orders.Sign":"CC","Prices.Amount":99.99,"Prices.Sign":"BB"}]
            """);
        var originals = new Dictionary<DataRow, JsonElement>();
        var data = PrintData.Read(rows, report, originals);
        PlacedFieldBindings.Apply(report, layout);
        var clock = PrintClock.Read();
        var formats = PrintConditionalFormats.Apply(report, layout, data, originals, clock);
        return await ModelPrinter.RenderAsync(report, data, new HashSet<string>(), formats, clock, layout);
    }
}
