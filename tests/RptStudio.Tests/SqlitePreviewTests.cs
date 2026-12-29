using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Microsoft.Data.Sqlite;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class SqlitePreviewTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("rptstudio-sqlite-").FullName;
    private string Database => Path.Combine(folder, "Customer preview.sqlite");
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    public SqlitePreviewTests() => File.WriteAllBytes(Database, Fixture("PreviewCustomers.sqlite"));
    public void Dispose() => Directory.Delete(folder, true);

    private void Change(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var change = db.CreateCommand();
        change.CommandText = sql;
        change.ExecuteNonQuery();
    }

    [Fact]
    public async Task RefreshReadsCurrentRowsAndTotalsAndKeepsTheOriginalFilesAndPrintInputs()
    {
        var group = Fixture("GroupDrawings.rpt");
        using var previous = JsonDocument.Parse("""
            {"rows":[{"stale":1}],"tables":{"obsolete":[]},"subreports":{"old":[]},
             "reportDate":"2026-01-02","reportTime":"15:23:11","parameters":{},"subreportParameters":{},
             "ReportDate":"wrong case","server":"discard"}
            """);
        var first = await PrintedReport.RenderAsync(group, previous.RootElement, sqlitePath: Database);
        Assert.Equal(Fixture("PreviewCustomers.sqlite"), File.ReadAllBytes(Database));
        Assert.EndsWith("75.00", PrintedReport.ReadPage(first.Pdf, 1).Text);
        using var input = JsonDocument.Parse(first.RefreshedData!);
        Assert.Equal(["reportDate", "reportTime", "parameters", "subreportParameters", "dataDate", "dataTime", "tables", "subreports"],
            input.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Empty(input.RootElement.GetProperty("subreportParameters").EnumerateObject());
        Assert.DoesNotContain("obsolete", first.RefreshedData);
        Assert.Empty(input.RootElement.GetProperty("subreports").EnumerateObject());
        Assert.Equal("2026-01-02", input.RootElement.GetProperty("reportDate").GetString());
        Assert.Equal("15:23:11", input.RootElement.GetProperty("reportTime").GetString());
        Assert.Equal(3, input.RootElement.GetProperty("tables").GetProperty("customer").GetArrayLength());
        Change("UPDATE customer SET name='Cedar East', credit_limit=20 WHERE customer_id=3");
        byte[] changed = File.ReadAllBytes(Database);
        var second = await PrintedReport.RenderAsync(group, input.RootElement, sqlitePath: Database);
        string page = PrintedReport.ReadPage(second.Pdf, 1).Text;
        Assert.Contains("Cedar East", page);
        Assert.EndsWith("120.00", page);
        Assert.Equal(changed, File.ReadAllBytes(Database));
        Assert.Equal(group, Fixture("GroupDrawings.rpt"));
    }

    [Fact]
    public async Task RefreshRefusesAnUnreadableChildInsteadOfReturningOnlyTheParent()
    {
        var report = ControlTests.CreateSavedSubreport(Fixture("GroupDrawings.rpt"), Fixture("HeaderDetailSections.rpt"));
        var complete = await PrintedReport.RenderAsync(report, default, sqlitePath: Database);
        using var previous = JsonDocument.Parse(complete.RefreshedData!);
        Assert.Single(previous.RootElement.GetProperty("subreports").EnumerateObject());

        var damaged = NativeReportFixture.ReplaceContents(report, "Subdocument 7", data => { data[0] = 37; return data; });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PrintedReport.RenderAsync(damaged, previous.RootElement, sqlitePath: Database));
        Assert.Contains("/7", error.Message);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public void RefreshUsesTheScopeWhenAPlacementNameAlsoNamesAReport(int secondSlot)
    {
        static ReportDefinition Customers() => new() { DataSources = [new DataSource { Tables = [
            new TableDefinition { Name = "customer", Columns = [new ColumnDefinition { Name = "name", DataType = "String" }] }
        ] }] };
        var report = new ReportDefinition { Sections = [new Section { Objects = [
            new SubreportObject { SubreportName = "Orders", SubdocumentIndex = 7, Report = Customers() },
            new SubreportObject { SubreportName = "More", ReportName = "orders.rpt", SubdocumentIndex = secondSlot, Report = Customers() }
        ] }] };

        using var refreshed = SqlitePreviewData.Read(Database, report, default);
        var data = PrintData.Read(refreshed.RootElement, report);
        Assert.NotEmpty(data.SubreportData["/7"].Rows);
        if (secondSlot == 7) Assert.Single(data.SubreportData);
        else Assert.Equal(data.SubreportData["/7"].Rows.Count, data.SubreportData["More"].Rows.Count);
    }

    [Fact]
    public async Task SuppliesBothLinkedPlacementsUsingTheSameReadTransaction()
    {
        Change("""
            CREATE TABLE CReport_Models_Customer(CustomerID INTEGER,CustomerName TEXT,CustomerEmail TEXT,CustomerCountry TEXT,CustomerCity TEXT);
            INSERT INTO CReport_Models_Customer VALUES (1,'Fjord','fiction','NO','Bergen'),(2,'North','fiction','NO','Fjord')
            """);
        using var previous = JsonDocument.Parse("{}");
        var result = await PrintedReport.RenderAsync(Fixture("LinkedSubreport.rpt"), previous.RootElement, sqlitePath: Database);
        using var data = JsonDocument.Parse(result.RefreshedData!);
        var root = data.RootElement;
        string rows = root.GetProperty("tables").GetProperty("CReport_Models_Customer").GetRawText();
        Assert.All(new[] {"ByName", "ByCity"}, name =>
            Assert.Equal(rows, root.GetProperty("subreports").GetProperty(name).GetProperty("tables")
                .GetProperty("CReport_Models_Customer").GetRawText()));
        Assert.Contains("Fjord", PrintedReport.ReadPage(result.Pdf, 1).Text);
    }

    [Fact]
    public async Task ReadsAScalarTestTableContainingOnlyTheFieldsTheReportUses()
    {
        Change("""
            ALTER TABLE customer RENAME TO seed;
            CREATE TABLE customer AS SELECT name,account_code,tier,credit_limit FROM seed;
            """);
        using var previous = JsonDocument.Parse("[]");
        var result = await PrintedReport.RenderAsync(Fixture("GroupDrawings.rpt"), previous.RootElement, sqlitePath: Database);
        Assert.EndsWith("75.00", PrintedReport.ReadPage(result.Pdf, 1).Text);
        using var snapshot = JsonDocument.Parse(result.RefreshedData!);
        Assert.Equal(4, snapshot.RootElement.GetProperty("tables").GetProperty("customer")[0].GetPropertyCount());
    }

    [Fact]
    public void ReadsTypedMoneyDatesAndFlagsFromSQLiteStorage()
    {
        Change("""
            CREATE TABLE typed(amount TEXT, placed TEXT, active INTEGER);
            INSERT INTO typed VALUES ('120.50', '2026-11-09 14:05:30', 1);
            """);
        var table = new TableDefinition { Name = "typed", Columns = [
            new ColumnDefinition { Name = "amount", DataType = "Currency" },
            new ColumnDefinition { Name = "placed", DataType = "DateTime" },
            new ColumnDefinition { Name = "active", DataType = "Boolean" }
        ] };
        var report = new ReportDefinition { DataSources = [new DataSource { Tables = [table] }] };
        using var previous = JsonDocument.Parse("""{"parameters":{"region":"North"},"subreportParameters":{"/7/3":{"Codes":["A","B"]}}}""");
        using var refreshed = SqlitePreviewData.Read(Database, report, previous.RootElement);
        var row = refreshed.RootElement.GetProperty("tables").GetProperty("typed")[0];
        Assert.Equal(120.50m, row.GetProperty("amount").GetDecimal());
        Assert.Equal(new DateTime(2026, 11, 9, 14, 5, 30), row.GetProperty("placed").GetDateTime());
        Assert.True(row.GetProperty("active").GetBoolean());
        Assert.Equal("North", refreshed.RootElement.GetProperty("parameters").GetProperty("region").GetString());
        var child = refreshed.RootElement.GetProperty("subreportParameters").GetProperty("/7/3");
        Assert.Equal(["A", "B"], child.GetProperty("Codes").EnumerateArray().Select(code => code.GetString()));
    }

    [Fact]
    public async Task OversizedSqliteValuesReportThePreviewLimitBeforeRendering()
    {
        Change($"UPDATE customer SET name=hex(zeroblob({PrintData.MaxJsonBytes / 2 + 1})) WHERE rowid=(SELECT min(rowid) FROM customer)");
        using var empty = JsonDocument.Parse("{}");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PrintedReport.RenderAsync(Fixture("GroupDrawings.rpt"), empty.RootElement, sqlitePath: Database));
        Assert.Contains("8 MiB", error.Message);
        Assert.Equal(SQLitePCL.raw.SQLITE_TOOBIG, Assert.IsType<SqliteException>(error.InnerException).SqliteErrorCode);
    }

    [Fact]
    public async Task MissingDatabaseIncompatibleTableAndViewsCannotProduceAPartialSnapshot()
    {
        byte[] report = Fixture("GroupDrawings.rpt");
        using var empty = JsonDocument.Parse("{}");
        string missing = Path.Combine(folder, "Missing.sqlite");
        await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, empty.RootElement, sqlitePath: missing));
        Assert.False(File.Exists(missing));
        Change("ALTER TABLE customer RENAME COLUMN account_code TO other_code");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(report, empty.RootElement, sqlitePath: Database));
        Assert.Contains("account_code", error.Message);
        Change("ALTER TABLE customer RENAME TO original; CREATE VIEW customer AS SELECT * FROM original");
        await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(report, empty.RootElement, sqlitePath: Database));
        await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(ReportDocument.CreateBlank(), empty.RootElement, sqlitePath: Database));
    }
}
