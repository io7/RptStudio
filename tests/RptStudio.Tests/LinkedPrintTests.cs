using System.Data;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class LinkedPrintTests
{
    private static JsonElement Json(string input) => JsonSerializer.Deserialize<JsonElement>(input);
    private static ReportDefinition Orders(TableJoinType join = TableJoinType.Inner) => new()
    {
        DataSources = [new() { Tables = [
            new() { Name = "Customer", Alias = "Buyers", Columns = [new() { Name = "Stamp", DataType = "DateTime" }] },
            new() { Name = "Lines", Columns = [new() { Name = "Stamp", DataType = "String" }] }
        ] }],
        TableLinks = [new() { SourceTable = "Buyers", SourceColumn = "Id", TargetTable = "Lines", TargetColumn = "Buyer", JoinType = join }]
    };

    [Fact]
    public async Task SavedFiveLinkCatalogPrintsTheMatchingSuppliersAndDropsAnOrphan()
    {
        var file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt"));
        var report = RptParser.Parse(new MemoryStream(file)).Report!;
        var input = Json(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedProducts.json")));
        var table = PrintData.Read(input, report).Data!;
        Assert.Equal(5, report.TableLinks.Count);
        Assert.Equal(new[] { "Fir Desk:Birch Works", "Linen Chair:Cedar Supply" },
            table.Rows.Cast<DataRow>().Select(r => $"{r["product.name"]}:{r["supplier.name"]}"));
        var pdf = await PrintedReport.RenderAsync(file, input);
        using var pages = PdfDocument.Open(pdf.Pdf);
        var text = string.Join(" ", pages.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text));
        Assert.Contains("Birch Works", text);
        Assert.Contains("Cedar Supply", text);
        Assert.Contains("product.supplier_id = supplier.supplier_id (Inner)", pdf.TableGuide);
        // Associate fields by their baseline on the rendered page. A swapped supplier would pass a text-only search.
        var words = pages.GetPage(1).GetWords().ToList();
        string PrintedRow(string sku)
        {
            var anchor = words.Single(w => w.Text == sku);
            return string.Join(" ", words.Where(w => Math.Abs(w.BoundingBox.Bottom - anchor.BoundingBox.Bottom) < 2)
                .OrderBy(w => w.BoundingBox.Left).Select(w => w.Text));
        }
        Assert.Contains("Birch Works", PrintedRow("DESK-A"));
        Assert.Contains("Cedar Supply", PrintedRow("CHAIR-B"));
        Assert.Contains("Fir Desk", text);
        Assert.Contains("Linen Chair", text);
        Assert.DoesNotContain("Unmatched Stool", text);
    }

    [Theory]
    [InlineData(TableJoinType.Inner, 2)]
    [InlineData(TableJoinType.LeftOuter, 4)]
    [InlineData(TableJoinType.RightOuter, 3)]
    [InlineData(TableJoinType.FullOuter, 5)]
    public void MainAndChildUseTheStoredJoinAndTableScopedTypes(TableJoinType kind, int count)
    {
        var report = Orders(kind);
        var child = new SubreportObject { SubreportName = "Orders.rpt", Report = report };
        var parent = new ReportDefinition { Sections = [new Section { Objects = [child] }] };
        const string set = """{"tables":{"buyers":[{"Id":"ABC","Stamp":"2020-01-02"},{"Id":"Q"},{"Id":null}],"Lines":[{"Buyer":"abc","Stamp":"2020-01-02"},{"Buyer":"ABC"},{"Buyer":"Z"}]}}""";
        foreach (var table in new[] { PrintData.Read(Json(set),report).Data!,
            PrintData.Read(Json("{\"subreports\":{\"Orders.rpt\":" + set + "}}"),parent).SubreportData["Orders.rpt"] })
        {
            Assert.Equal(count, table.Rows.Count);
            Assert.Equal(new DateTime(2020,1,2), table.Rows[0]["Buyers.Stamp"]);
            Assert.Equal("2020-01-02", table.Rows[0]["Lines.Stamp"]);
            Assert.Equal("ABC", table.Rows[1]["Buyers.Id"]);
        }
    }

    [Fact]
    public void BothOuterJoinKeysMustMatchBeforeEitherSideIsConsumed()
    {
        var report = Orders(TableJoinType.FullOuter);
        report.TableLinks.Add(new() { SourceTable = "Buyers", SourceColumn = "Region", TargetTable = "Lines",
            TargetColumn = "Region", JoinType = TableJoinType.FullOuter });
        var input = Json("""{"tables":{"Buyers":[{"Id":7,"Region":"East"}],"Lines":[{"Buyer":7,"Region":"West"}]}}""");
        var rows = PrintData.Read(input,report).Data!.Rows;
        Assert.Equal(2, rows.Count);
        Assert.Equal(DBNull.Value, rows[0]["Lines.Region"]);
        Assert.Equal(DBNull.Value, rows[1]["Buyers.Region"]);
    }

    [Theory]
    [InlineData(LinkOperator.GreaterThan, 3)]
    [InlineData(LinkOperator.GreaterOrEqual, 4)]
    [InlineData(LinkOperator.LessThan, 0)]
    [InlineData(LinkOperator.LessOrEqual, 1)]
    [InlineData(LinkOperator.NotEqual, 3)]
    public void ReverseTraversalRetainsTheStoredDirection(LinkOperator op, int count)
    {
        var report = Orders();
        report.TableLinks.Clear();
        report.TableLinks.Add(new() { SourceTable = "Lines", SourceColumn = "Buyer", TargetTable = "Buyers", TargetColumn = "Id", Operator = op });
        var input = Json("""{"tables":{"Buyers":[{"Id":1},{"Id":2}],"Lines":[{"Buyer":2},{"Buyer":3}]}}""");
        Assert.Equal(count, PrintData.Read(input, report).Data!.Rows.Count);
    }

    [Fact]
    public void UnlinkedNamedTablesShareOneBudgetAcrossParentAndChild()
    {
        static ReportDefinition Metrics() => new() { DataSources = [new() { Tables = [new() { Name = "Metrics" }] }] };
        var report = Metrics();
        report.Sections.Add(new Section { Objects = [new SubreportObject { SubreportName = "Child", Report = Metrics() }] });
        var row = Enumerable.Range(0, 1000).ToDictionary(i => "Value" + i, i => i);
        object Scope(int count) => new { Metrics = Enumerable.Repeat(new Dictionary<string, int>(), count - 1).Prepend(row) };
        JsonElement Input(int count) => JsonSerializer.SerializeToElement(new
        {
            tables = Scope(1000), subreports = new { Child = new { tables = Scope(count) } }
        });
        var data = PrintData.Read(Input(1000), report);
        Assert.Equal(0L, PrintData.AvailableCells(data));
        Assert.Equal(999m, data.SubreportData["Child"].Rows[0]["Value999"]);
        Assert.Equal(DBNull.Value, data.Data!.Rows[999]["Value999"]);
        var error = Assert.Throws<ArgumentException>(() => PrintData.Read(Input(1001), report));
        Assert.Contains("two million cells", error.Message);
    }

    [Fact]
    public void SingleTablePreservesDottedColumnsAndStillAppliesLinksWithinTheTable()
    {
        var report = new ReportDefinition
        {
            DataSources = [new() { Tables = [new() { Name = "Items" }] }]
        };
        var dotted = Json("""{"tables":{"Items":[{"Id":3,"Items.Id":8}]}}""");
        var row = PrintData.Read(dotted, report).Data!.Rows[0];
        Assert.Equal(3m, row["Items.Id"]);
        Assert.Equal(8m, row["Items.Items.Id"]);

        report.TableLinks.Add(new() { SourceTable = "Items", TargetTable = "Items",
            SourceColumn = "Id", TargetColumn = "Parent", JoinType = TableJoinType.Inner });
        var linked = Json("""{"tables":{"Items":[{"Id":1,"Parent":1},{"Id":2,"Parent":1}]}}""");
        var matches = PrintData.Read(linked, report).Data!;
        Assert.Equal(1m, Assert.Single(matches.Rows.Cast<DataRow>())["Items.Id"]);
    }

    [Fact]
    public void JoinBudgetCountsRealMatchesAndUnambiguousBareAliases()
    {
        var tables = new Dictionary<string, DataTable>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in new[] {"Left", "Right"})
        {
            var table = tables[name] = new DataTable();
            table.Columns.Add("Id", typeof(decimal));
            table.Columns.Add("Only" + name, typeof(string));
            for (int i = 0; i < 100; i++) table.Rows.Add(i, i.ToString());
        }
        var link = new TableLink { SourceTable = "Left", SourceColumn = "Id", TargetTable = "Right", TargetColumn = "Id" };
        var matches = LinkedTables.Join([link], ["Left","Right"], tables, 600);
        Assert.Equal(100, matches.Rows.Count);
        Assert.Equal(6, matches.Columns.Count);
        Assert.Throws<ArgumentException>(() => LinkedTables.Join([link], ["Left","Right"], tables, 599));
        Assert.Throws<ArgumentException>(() => LinkedTables.Join([], ["Left","Right"], tables, 600));
    }

    [Theory]
    [InlineData("""{"rows":[],"tables":{}}""")]
    [InlineData("""{"tables":{"Customer":[],"Lines":[]}}""")]
    [InlineData("""{"tables":{"Buyers":[],"buyers":[],"Lines":[]}}""")]
    [InlineData("""{"tables":{"Buyers":[]}}""")]
    [InlineData("""{"tables":{"Buyers":[{"Name":"A"}],"Lines":[]}}""")]
    public void MixedOrMisspelledDataFailsWithAnActionableError(string data) =>
        Assert.Throws<ArgumentException>(() => PrintData.Read(Json(data), Orders()));

    [Fact]
    public void SparseNamedRowsDoNotInventNullValuedFieldsOmittedFromEveryTable()
    {
        var input = Json("""{"tables":{"Buyers":[{"Id":1}],"Lines":[{"Buyer":1}]}}""");
        var table = PrintData.Read(input, Orders()).Data!;
        Assert.False(table.Columns.Contains("Buyers.Stamp"));
        Assert.False(table.Columns.Contains("Lines.Stamp"));
    }

    [Fact]
    public void AnExplicitEmptyTablePreservesTheUnmatchedLeftRow()
    {
        var input = Json("""{"tables":{"Buyers":[{"Id":1,"Stamp":"2024-04-03"}],"Lines":[]}}""");
        var table = PrintData.Read(input, Orders(TableJoinType.LeftOuter)).Data!;
        var row = Assert.Single(table.Rows.Cast<DataRow>());
        Assert.Equal(1m, row["Buyers.Id"]);
        Assert.Equal(DBNull.Value, row["Lines.Stamp"]);
        Assert.False(table.Columns.Contains("Stamp"));
    }
}
