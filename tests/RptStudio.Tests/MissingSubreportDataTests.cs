using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class MissingSubreportDataTests
{
    [Fact]
    public async Task AStatementWithOnlyMainRowsIdentifiesTheMissingInvoiceBreakdown()
    {
        var report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt"));
        var input = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "StatementFields.json")));
        var missing = await PrintedReport.RenderAsync(report, input);
        Assert.StartsWith("Subreport Subreport1 (/1) has no preview data.", Assert.Single(missing.Warnings));

        var empty = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(StatementFormulaTests.WithEmptyBreakdown()));
        Assert.Empty(empty.Warnings);
        Assert.Equal(3, PrintedReport.ReadPage(missing.Pdf, 1).Count);
        for (int i = 1; i <= 3; i++)
            Assert.Equal(PrintedReport.ReadPage(empty.Pdf, i).Text, PrintedReport.ReadPage(missing.Pdf, i).Text);
    }

    [Fact]
    public async Task OmittingInvoiceRowsWarnsWithoutChangingOrFillingTheBlankGrid()
    {
        var blank = ReportDocument.Open(ReportDocument.CreateBlank());
        byte[] file = blank.InsertControl(new("", 0, "Subreport", "Invoices", new(0, 0, 9000, 1500))
        {
            Report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt")),
            ReportName = "Aging.rpt"
        });
        var id = Assert.Single(ReportDocument.Open(file).Layout.Subreports).Id;
        var rows = new[] { new { invoice_id = 45, amount_gross = 193.21m } };
        var missing = await PrintedReport.RenderAsync(file, JsonSerializer.SerializeToElement(new { rows }));
        var empty = await PrintedReport.RenderAsync(file, JsonSerializer.SerializeToElement(new
        {
            rows, subreports = new Dictionary<string, object> { [id] = Array.Empty<object>() }
        }));

        Assert.Empty(empty.Warnings);
        string text = PrintedReport.ReadPage(empty.Pdf, 1).Text;
        Assert.DoesNotContain("193.21", text);
        Assert.Equal(text, PrintedReport.ReadPage(missing.Pdf, 1).Text);
        string warning = Assert.Single(missing.Warnings);
        Assert.Contains(id, warning);
        Assert.Contains("Invoices", warning);
        Assert.Contains("subreports", warning);
        Assert.Contains("[]", warning);
    }

    [Fact]
    public async Task RepeatedPlacementsWithCollidingFileNamesIdentifyOnlyTheMissingChild()
    {
        var report = Rows();
        var shared = Rows();
        Place(report, shared, 7, "Qty-Day");
        Place(report, shared, 7, "Qty_Day", 900);
        var result = await Print(report, """{"rows":[{"Item":"A"},{"Item":"B"}],"subreports":{"Qty-Day":[]}}""");
        string message = Assert.Single(result.Warnings);
        Assert.Contains("/7", message);
        Assert.Contains("Qty_Day", message);
        Assert.DoesNotContain("Qty-Day", message);
    }

    [Fact]
    public void ASharedAliasCanAddressTwoPlacementsOfOneDesign()
    {
        var parent = Rows();
        var child = Rows();
        child.Fields.Add(new ParameterField { Name = "Region", DataType = "String" });
        Place(parent, child, 7, "Outbound");
        Place(parent, child, 7, "Inbound", 900);
        var shared = JsonSerializer.Deserialize<JsonElement>("""
            {"subreports":{"Shipping.rpt":[{"Item":"Bag"}]},
             "subreportParameters":{"shipping":{"Region":"West"}}}
            """);
        var data = PrintData.Read(shared, parent);
        Assert.Single(data.SubreportData);
        foreach (var placement in parent.Sections.Single().Objects.OfType<SubreportObject>())
            Assert.Equal("West", placement.ParameterValueOverrides["Region"]);
    }

    [Fact]
    public void ASharedAliasCannotCrossIntoANestedDesign()
    {
        var parent = Rows();
        var child = Rows();
        child.Fields.Add(new ParameterField { Name = "Region", DataType = "String" });
        Place(parent, child, 7, "Outbound");
        var nested = Rows();
        nested.Fields.Add(new ParameterField { Name = "Region", DataType = "String" });
        Place(child, nested, 8, "International");
        var values = JsonSerializer.Deserialize<JsonElement>("""{"shipping":{"Region":"North"}}""");
        var choices = Assert.Throws<ArgumentException>(() => PrintSubreportParameters.Read(parent, values));
        Assert.Contains("multiple subreports", choices.Message);
        Assert.Contains("/7/8", choices.Message);
        var data = JsonSerializer.Deserialize<JsonElement>("""{"subreports":{"shipping":[]}}""");
        var rows = Assert.Throws<ArgumentException>(() => PrintData.Read(data, parent));
        Assert.Contains("multiple subreports", rows.Message);
        Assert.Contains("/7/8", rows.Message);
    }

    [Fact]
    public void ARepeatedParentReusesOneNestedPlacement()
    {
        var parent = Rows();
        var child = Rows();
        var nested = Rows();
        nested.Fields.Add(new ParameterField { Name = "Region", DataType = "String" });
        Place(parent, child, 7, "Outbound");
        Place(parent, child, 7, "Inbound", 900);
        Place(child, nested, 8, "International");
        var data = PrintData.Read(JsonSerializer.Deserialize<JsonElement>("""
            {"subreports":{"/7/8":[{"Item":"Bag"}]},
             "subreportParameters":{"/7/8":{"Region":"North"}}}
            """), parent);
        Assert.Equal("Bag", data.SubreportData["/7/8"].Rows[0]["Item"]);
        var inner = child.Sections.Single().Objects.OfType<SubreportObject>().Single();
        Assert.Equal("North", inner.ParameterValueOverrides["Region"]);
    }

    [Fact]
    public async Task AChildInsideAChildUsesTheCompleteScope()
    {
        var parent = Rows();
        var middle = Rows();
        Place(parent, middle, 7, "Dispatch");
        Place(middle, Rows(), 8, "Lines");
        var result = await Print(parent, """{"rows":[{"Item":"Box"}],"subreports":{"/7":[{"Item":"Parcel"}]}}""");
        string message = Assert.Single(result.Warnings);
        Assert.Contains("/7/8", message);
        Assert.Contains("Lines", message);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"rows":[]}""")]
    [InlineData("""{"rows":[{"Item":"A"}],"subreports":{"/7":[]}}""")]
    [InlineData("""{"rows":[{"Item":"A"}],"subreports":{"lines":[]}}""")]
    [InlineData("""{"rows":[{"Item":"A"}],"subreports":{"shipping.RPT":[]}}""")]
    [InlineData("""{"rows":[{"Item":"A"}],"subreports":{"/7":{"tables":{"Stock":[]}}}}""")]
    [InlineData("""{"rows":[{"Item":"A"}],"subreports":{"/7":[{"Item":"B"}]}}""")]
    public async Task AnInitialPreviewOrAnExplicitChoiceNeedsNoWarning(string json)
    {
        var report = Rows();
        Place(report, Rows(), 7, "Lines");
        Assert.Empty((await Print(report, json)).Warnings);
    }

    [Theory]
    [InlineData("static")]
    [InlineData("on demand")]
    [InlineData("suppressed")]
    [InlineData("unreached")]
    public async Task AChildThatNeedsNoRowsDoesNotWarn(string mode)
    {
        var report = Rows();
        var child = Rows();
        if (mode == "static")
        {
            child.DataSources.Clear();
            child.Fields.Clear();
            child.Sections[0].Objects.Clear();
        }
        if (mode == "unreached")
            report.Sections.Add(new Section { Type = SectionType.ReportFooter, HeightTwips = 900, Suppress = true });
        Place(report, child, 7, "Lines", mode: mode);
        Assert.Empty((await Print(report, """{"rows":[{"Item":"A"}]}""")).Warnings);
    }

    private static Task<PrintedReport> Print(ReportDefinition report, string json) =>
        ModelPrinter.RenderAsync(report, PrintData.Read(JsonSerializer.Deserialize<JsonElement>(json), report),
            new HashSet<string>());

    private static void Place(ReportDefinition report, ReportDefinition child, int index, string name, int y = 300, string mode = "")
    {
        var section = report.Sections.Last();
        section.HeightTwips = y + 600;
        section.Objects.Add(new SubreportObject
        {
            Name = name, SubreportName = name, ReportName = "Shipping.rpt", Report = child, SubdocumentIndex = index,
            Bounds = new(0, y, 8000, 600), OnDemand = mode == "on demand", SuppressOverride = mode == "suppressed"
        });
    }

    private static ReportDefinition Rows()
    {
        using var input = new MemoryStream(ReportDocument.CreateBlank());
        var report = RptParser.Parse(input).Report!;
        report.DataSources.Add(new DataSource
        {
            Name = "Stock", Tables = [new() { Name = "Stock", Columns = [new() { Name = "Item", DataType = "String" }] }]
        });
        report.Fields.Add(new DatabaseField { Name = "Item", TableName = "Stock", ColumnName = "Item", DataType = "String" });
        report.Sections.Clear();
        report.Sections.Add(new Section
        {
            Type = SectionType.Details, HeightTwips = 240,
            Objects = [new FieldObject { Name = "ItemField", FieldName = "Item", Bounds = new(0, 0, 2000, 240) }]
        });
        return report;
    }
}
