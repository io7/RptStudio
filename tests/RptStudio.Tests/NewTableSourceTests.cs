using System.Text.Json;
using Microsoft.Data.Sqlite;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class NewTableSourceTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("rptstudio-new-table-").FullName;
    private string Database => Path.Combine(folder, "New report's source.sqlite");
    public void Dispose() => Directory.Delete(folder, true);

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Database, Pooling = false }.ToString());
        connection.Open();
        using var query = connection.CreateCommand();
        query.CommandText = sql;
        query.ExecuteNonQuery();
    }

    [Fact]
    public void ShowsOnlyOrdinaryTablesAndColumnsOfSupportedTypes()
    {
        Execute("""
            CREATE TABLE "Order lines" ("Order no" INTEGER, "By" TEXT, UnitPrice DECIMAL(16,2),
                Qty REAL, ProductImage BLOB, Extra, "invalid.field" TEXT,
                Total NUMERIC GENERATED ALWAYS AS (UnitPrice * Qty));
            CREATE VIEW Copy AS SELECT * FROM "Order lines";
            CREATE TABLE Photos (Image BLOB);
            CREATE TABLE "Other.Table" (Id INT);
            CREATE TABLE Items (Code NVARCHAR(50));
            """);
        byte[] original = File.ReadAllBytes(Database);
        var schema = SqliteReportSource.Inspect(Database);
        Assert.Equal(2, schema.Skipped);
        Assert.Equal(new[] { "Items", "Order lines" }, schema.Tables.Select(t => t.Name));
        var table = schema.Tables[1];
        Assert.Equal(4, table.Skipped);
        Assert.Equal(new[] {"Order no", "By", "UnitPrice", "Qty"}, table.Columns.Select(c => c.Name));
        Assert.Equal(new[] {"Integer", "Text", "Decimal", "Number"}, table.Columns.Select(c => c.Type));
        var report = SqliteReportSource.Create(Database, table.Name, [table.Columns[2], table.Columns[1]]);
        Assert.Equal(new[] {"Order lines.By", "Order lines.UnitPrice"}, ReportDocument.Open(report).Layout.DatabaseFields.Order());
        Assert.Equal(original, File.ReadAllBytes(Database));
    }

    [Fact]
    public void TableNamesAreBoundAsValuesAndColumnNamesNeedNoSqlQuoting()
    {
        Execute("""CREATE TABLE "Salg 'Øst'" ("År" INTEGER, "Vare navn" TEXT);""");
        var source = Assert.Single(SqliteReportSource.Inspect(Database).Tables);
        var report = SqliteReportSource.Create(Database, source.Name, source.Columns);
        Assert.Contains("Salg 'Øst'.År", ReportDocument.Open(report).Layout.DatabaseFields);
    }

    [Fact]
    public void DetectsChangedColumnTypesMissingNamesAndAmbiguousChoices()
    {
        Execute("CREATE TABLE Items (Id INTEGER, Cost REAL);");
        var table = Assert.Single(SqliteReportSource.Inspect(Database).Tables);
        Assert.Throws<ArgumentException>(() => SqliteReportSource.Create(Database, table.Name, []));
        var repeated = table.Columns[0];
        Assert.Throws<ArgumentException>(() => SqliteReportSource.Create(Database, table.Name, [repeated, repeated]));
        Assert.Throws<InvalidDataException>(() => SqliteReportSource.Create(Database, "Other", table.Columns));
        Execute("ALTER TABLE Items RENAME TO OldItems; CREATE TABLE Items (Id INTEGER, Cost TEXT);");
        Assert.Throws<InvalidDataException>(() => SqliteReportSource.Create(Database, table.Name, table.Columns));
        Assert.Single(ReportDocument.Open(SqliteReportSource.Create(Database, table.Name, [repeated])).Layout.DatabaseFields);
    }

    [Fact]
    public void NeverCreatesTheSourceFileOrFallsBackToAnotherTable()
    {
        Assert.Throws<ArgumentException>(() => SqliteReportSource.Inspect(Database));
        Assert.False(File.Exists(Database));
        Execute("""
            CREATE TABLE Files (Content BLOB);
            CREATE TABLE "Bær" (Id INTEGER);
            CREATE TABLE "BÆR" (Id INTEGER);
            CREATE TABLE Duplicates (Id INTEGER, "ø" TEXT, "Ø" TEXT);
            """);
        Assert.Throws<InvalidDataException>(() => SqliteReportSource.Inspect(Database));
    }

    [Fact]
    public async Task TheFirstDesignCanStartWithNoRowsAndRefreshAfterSaving()
    {
        Execute("CREATE TABLE Costs (Item TEXT, Amount NUMERIC, Extra TEXT);");
        var table = Assert.Single(SqliteReportSource.Inspect(Database).Tables);
        var bytes = SqliteReportSource.Create(Database, table.Name, table.Columns[..2]);
        for (int i = 0; i < 2; i++)
            bytes = ReportDocument.Open(bytes).InsertControl(new("", 2, "Field", "Value" + i, new(3500 * i, 0, 3260, 240))
                { Binding = "Costs." + table.Columns[i].Name });
        using var request = JsonDocument.Parse("{}");
        var empty = await PrintedReport.RenderAsync(bytes, request.RootElement, sqlitePath: Database);
        Assert.Empty(PrintedReport.ReadPage(empty.Pdf, 1).Text.Trim());
        Execute("INSERT INTO Costs VALUES ('Paper', 1200, 'Not selected'), ('Credit', -25.5, 'Not selected');");
        var first = await PrintedReport.RenderAsync(bytes, request.RootElement, sqlitePath: Database);
        string text = PrintedReport.ReadPage(first.Pdf, 1).Text;
        Assert.Contains("Paper", text);
        Assert.Contains("1,200.00", text);
        Assert.Contains("-25.50", text);
        Assert.DoesNotContain("Not selected", first.RefreshedData);
        Assert.DoesNotContain("Extra", first.RefreshedData);
        Execute("UPDATE Costs SET Amount=1300 WHERE Item='Paper';");
        var refreshed = await PrintedReport.RenderAsync(bytes, request.RootElement, sqlitePath: Database);
        Assert.Contains("1,300.00", PrintedReport.ReadPage(refreshed.Pdf, 1).Text);
        Execute("ALTER TABLE Costs RENAME COLUMN Amount TO Balance;");
        await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(bytes, request.RootElement, sqlitePath: Database));
        Assert.Equal(bytes, ReportDocument.Open(bytes).SaveDesign(new()));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" Orders")]
    [InlineData("id.part")]
    [InlineData("{id}")]
    [InlineData("Id\nPart")]
    public void RejectNamesThatCannotIdentifyOneField(string name)
    {
        Assert.Throws<ArgumentException>(() => ReportDocument.CreateFromTable(name, [new("Id", TableColumnType.Integer)]));
        Assert.Throws<ArgumentException>(() => ReportDocument.CreateFromTable("Orders", [new(name, TableColumnType.Text)]));
    }

    [Fact]
    public void ExcludeTableAliasesThatWouldReadAsFormulasParametersOrTotals()
    {
        Execute("""
            CREATE TABLE "@Result" (Code TEXT);
            CREATE TABLE "?Label" (Code TEXT);
            CREATE TABLE "#Amount" (Code TEXT);
            CREATE TABLE Orders (Code TEXT);
            """);
        var schema = SqliteReportSource.Inspect(Database);
        Assert.Equal("Orders", Assert.Single(schema.Tables).Name);
        Assert.Equal(3, schema.Skipped);
        foreach (var alias in new[] { "@Result", "?Label", "#Amount" })
            Assert.Throws<ArgumentException>(() => ReportDocument.CreateFromTable(alias, [new("Code", TableColumnType.Text)]));
    }

    [Fact]
    public async Task IntegerKeysRemainDistinctOutsideTheSigned32BitRange()
    {
        Execute("CREATE TABLE Ledger (Num INTEGER PRIMARY KEY); INSERT INTO Ledger VALUES (2147483648), (2147483649);");
        var table = Assert.Single(SqliteReportSource.Inspect(Database).Tables);
        var report = SqliteReportSource.Create(Database, table.Name, table.Columns);
        var placed = ReportDocument.Open(report).InsertControl(new("", 2, "Field", "Value", new(0, 0, 3400, 240))
            { Binding = "Ledger.Num" });
        using var request = JsonDocument.Parse("{}");
        var pdf = await PrintedReport.RenderAsync(placed, request.RootElement, sqlitePath: Database);
        var text = PrintedReport.ReadPage(pdf.Pdf, 1).Text.Replace(",", "");
        Assert.Contains("2147483648", text);
        Assert.Contains("2147483649", text);
    }

    [Fact]
    public void AFullSelectionCanBeReopenedAndTheLastColumnPlaced()
    {
        var fields = Enumerable.Range(1, 256).Select(i => new TableColumn("Column" + i, TableColumnType.Text)).ToArray();
        var bytes = ReportDocument.CreateFromTable("Wide", fields);
        var doc = ReportDocument.Open(bytes);
        Assert.Equal(256, doc.Layout.DatabaseFields.Count);
        var placed = doc.InsertControl(new("", 2, "Field", "Last", new(0, 0, 1700, 240)) { Binding = "Wide.Column256" });
        Assert.Equal("Wide.Column256", Assert.Single(ReportDocument.Open(placed).Layout.Sections[2].Objects).Binding);
    }

    [Fact]
    public void ValidateTheEntireSelectionBeforeWriting()
    {
        Assert.Throws<ArgumentException>(() => ReportDocument.CreateFromTable("Orders", []));
        Assert.Throws<ArgumentException>(() => ReportDocument.CreateFromTable("Orders", [new("Id", (TableColumnType)91)]));
        Assert.Throws<ArgumentException>(() => ReportDocument.CreateFromTable("Orders",
            [new("Id", TableColumnType.Integer), new("ID", TableColumnType.Text)]));
        Assert.Throws<ArgumentException>(() => ReportDocument.CreateFromTable("Orders", Enumerable.Range(1, 257)
            .Select(i => new TableColumn("Code" + i, TableColumnType.Text)).ToArray()));
    }
}
