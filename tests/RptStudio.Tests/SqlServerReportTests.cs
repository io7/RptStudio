using System.Data;
using System.Data.Odbc;
using System.Text;
using System.Text.Json;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public class SqlServerReportTests
{
    private static readonly SqlServerDatabase Source = new("example.invalid,1433", "Sample Books");
    private static readonly SqlServerObject Ledger = new(77, "Sales West", "Entries", true, [
        new("Code", "Text", "nvarchar"), new("Region", "Text", "varchar"), new("Credit", "Decimal", "decimal")
    ], 1);

    private static SqlServerSelection Pick(SqlServerObject? source = null) => new(Source, source ?? Ledger, "Code");

    [Fact]
    public void VerifyingASourceUsesTheSameExpandedSchemaLimitAsOpeningTheReport()
    {
        var selection = Pick();
        using var file = new MemoryStream();
        file.Write(SqlServerReportSource.Create(selection, [Ledger]));
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        using (var query = root.OpenStream("QESession"))
        {
            var header = new byte[38];
            query.ReadExactly(header);
            var session = new NativeTableSession("Entries",
                [new("Code", TableColumnType.Text), new("Region", TableColumnType.Text), new("Credit", TableColumnType.Decimal)]);
            // Padding after the schema records makes the expanded data exceed the file
            // limit while the stored report stays small. No database connection is used.
            byte[] payload = session.Encode();
            Array.Resize(ref payload, ReportDocument.MaxFileSize + 1);
            var encoded = ContentsCodec.EncodeQuerySession(payload, header);
            query.SetLength(0);
            query.Position = 0;
            query.Write(encoded);
        }
        var template = file.ToArray();
        Assert.True(template.Length < ReportDocument.MaxFileSize);
        Assert.Equal(["Entries.Code", "Entries.Credit", "Entries.Region"], ReportDocument.Open(template).Layout.DatabaseFields);
        SqlServerReportSource.VerifyReport(template, selection);
        Assert.Throws<InvalidDataException>(() => SqlServerReportSource.VerifyReport(template, Pick(Ledger with { Name = "Other" })));
    }

    [Fact]
    public void WideSingleTablePreviewUsesTheSameCellBudgetAsFlatRows()
    {
        var columns = Enumerable.Range(0, 256)
            .Select(i => new SqlServerColumn($"{(char)('a' + i / 10)}{i % 10}", "Integer", "int")).ToArray();
        var source = new SqlServerObject(22, "dbo", "Metrics", false, columns, 0);
        var choice = new SqlServerSelection(Source, source, "a0");
        var template = SqlServerReportSource.Create(choice, [source]);
        var report = Majorsilence.Crystal.Parser.RptParser.Parse(new MemoryStream(template)).Report!;
        var row = "{" + string.Join(',', columns.Select(c => $"\"{c.Name}\":1")) + "}";
        const int count = 2605;
        using var preview = SqlServerReportSource.PreviewData(
            "[" + string.Join(',', Enumerable.Repeat(row, count)) + "]", source, default);
        var data = PrintData.Read(preview.RootElement, report);
        Assert.Equal(count, data.Data!.Rows.Count);
        Assert.Equal(1m, data.Data.Rows[count - 1]["z5"]);
        Assert.Equal(PrintData.MaxCells - (long)count * columns.Length, PrintData.AvailableCells(data));
    }

    [Theory]
    [InlineData("example.invalid,1433")]
    [InlineData(@"EXAMPLE\EXPRESS")]
    [InlineData(@"localdb\MSSQLLocalDB")]
    [InlineData(@".\MSSQLLocalDB")]
    [InlineData("localhost")]
    [InlineData("localdb.example.invalid")]
    [InlineData("127.0.0.1")]
    public void ConnectionUsesOnlyTheRequestedHostAndIntegratedIdentity(string host)
    {
        var options = new OdbcConnectionStringBuilder(SqlServerReportSource.ConnectionString(Source with { Server = host }));
        Assert.Equal(host, options["Server"]);
        Assert.Equal("Sample Books", options["Database"]);
        Assert.Equal("Yes", options["Trusted_Connection"]);
        Assert.Equal("Yes", options["Encrypt"]);
        Assert.Equal("No", options["TrustServerCertificate"]);
        Assert.Equal("ReadOnly", options["ApplicationIntent"]);
        Assert.False(options.ContainsKey("UID"));
        Assert.False(options.ContainsKey("PWD"));
    }

    [Theory]
    [InlineData(@"(localdb)\MSSQLLocalDB", 18)]
    [InlineData(@"(LocalDB)\Personal", 17)]
    public void OnlyAnExplicitLocalDbInstanceUsesLocalTransport(string host, int driver)
    {
        var database = Source with { Server = host };
        var options = new OdbcConnectionStringBuilder(SqlServerReportSource.ConnectionString(database, driver));
        Assert.Equal(host, options["Server"]);
        Assert.Equal("No", options["Encrypt"]);
        Assert.Equal("No", options["TrustServerCertificate"]);
        Assert.Equal("Yes", options["Trusted_Connection"]);
        Assert.Equal("ReadOnly", options["ApplicationIntent"]);
        if (!OperatingSystem.IsWindows())
            Assert.Throws<InvalidDataException>(() => SqlServerReportSource.Inspect(database));
    }

    [Theory]
    [InlineData(@"(localdb)\Shared,1234", "Books")]
    [InlineData(@"(localdb)\Host\Instance", "Books")]
    [InlineData(@"(localdb)\User;Server=somewhere", "Books")]
    [InlineData("example.invalid;Trusted_Connection=no", "Books")]
    [InlineData("example.invalid", "Books;UID=Someone")]
    [InlineData("example.invalid", "{Books}")]
    [InlineData("example.invalid", "")]
    [InlineData("example.invalid,65536", "Books")]
    [InlineData("example.invalid,0", "Books")]
    [InlineData("example.invalid,xyz", "Books")]
    [InlineData("example.invalid\n", "Books")]
    [InlineData("", "Books")]
    [InlineData(@"\\example.invalid\anything", "Books")]
    [InlineData("file:report", "Books")]
    public void InvalidEndpointsAreRejectedBeforeOpeningAnyConnection(string server, string database) =>
        Assert.Throws<ArgumentException>(() => SqlServerReportSource.ConnectionString(new(server, database)));

    [Fact]
    public void FailedConnectionDistinguishesDriverCodesWithoutDisclosingDriverText()
    {
        var message = SqlServerReportSource.ReadError(false, [
            ("08001", -1), ("08001", -1), ("server=example", 42), ("01000\n", 1234), (null, 9), ("28000", 18456)
        ]);
        Assert.StartsWith("Cannot connect to SQL Server.", message);
        Assert.EndsWith("ODBC 08001 (-1), 28000 (18456).", message);
        Assert.DoesNotContain("example", message);
        Assert.DoesNotContain("1234", message);
    }

    [Fact]
    public void ReadErrorsIdentifyTheOperationAndLimitTheDisplayedCodes()
    {
        var message = SqlServerReportSource.ReadError(true, [("42000", 229), ("42S02", 208), ("S0002", 3), ("S0003", 4)]);
        Assert.StartsWith("Cannot read from SQL Server.", message);
        Assert.EndsWith("ODBC 42000 (229), 42S02 (208), S0002 (3).", message);
        Assert.DoesNotContain("ODBC", SqlServerReportSource.ReadError(true, []));
        Assert.Contains("took too long", SqlServerReportSource.ReadError(true, [("HYT01", 0)]));
    }

    [Fact]
    public void CatalogSeparatesSchemasFiltersUnsupportedColumnsAndRejectsAmbiguousNames()
    {
        using var data = new DataTable();
        foreach (var (name, type) in new (string, Type)[] { ("Id", typeof(int)), ("Schema", typeof(string)),
            ("Name", typeof(string)), ("Kind", typeof(string)), ("Column", typeof(string)),
            ("SqlType", typeof(string)), ("Precision", typeof(int)) })
            data.Columns.Add(name, type);
        data.Rows.Add(77, "Sales West", "Entries", "V", "Code", "nvarchar", 0);
        data.Rows.Add(77, "Sales West", "Entries", "V", "Region", "varchar", 0);
        data.Rows.Add(77, "Sales West", "Entries", "V", "Credit", "decimal", 18);
        data.Rows.Add(77, "Sales West", "Entries", "V", "Document", "varbinary", 0);
        data.Rows.Add(78, "dbo", "Entries", "U", "ID", "bigint", 19);
        data.Rows.Add(78, "dbo", "Entries", "U", "Total", "money", 19);
        data.Rows.Add(78, "dbo", "Entries", "U", "Unsafe", "numeric", 38);
        data.Rows.Add(78, "dbo", "Entries", "U", "Unusable.Name", "nvarchar", 0);
        data.Rows.Add(79, "dbo", "Other", "U", "Part", "int", 10);
        data.Rows.Add(79, "dbo", "Other", "U", "PART", "smallint", 5);
        using var reader = data.CreateDataReader();
        var catalog = SqlServerReportSource.ReadCatalog(reader);
        Assert.Equal(2, catalog.Length);
        Assert.Equal(Ledger.Schema, catalog[0].Schema);
        Assert.True(catalog[0].IsView);
        Assert.Equal(Ledger.Columns, catalog[0].Columns);
        Assert.Equal(1, catalog[0].Skipped);
        Assert.False(catalog[1].IsView);
        Assert.Equal(["ID","Total"], catalog[1].Columns.Select(c => c.Name));
        Assert.Equal(2, catalog[1].Skipped);
    }

    [Fact]
    public void OnlyExistingSelectedFieldsCanBecomeAQuery()
    {
        var column = new SqlServerColumn("Quote] key", "Integer", "int");
        var data = Ledger with { Schema = "North] Zone", Name = "Pay]ments", Columns = [column, Ledger.Columns[2]] };
        var choice = Pick(data with { Columns = [column] }) with { OrderBy = column.Name };
        var query = SqlServerReportSource.RowsQuery(choice, [data]);
        Assert.Contains("[North]] Zone].[Pay]]ments]", query);
        Assert.Contains("ORDER BY t.[Quote]] key]", query);
        Assert.Contains("TOP (10001)", query);
        Assert.DoesNotContain("Credit", query);
        Assert.Contains("FOR JSON PATH, INCLUDE_NULL_VALUES", query);
        Assert.Throws<InvalidDataException>(() => SqlServerReportSource.RowsQuery(choice, [data with { Id = 5 }]));
        Assert.Throws<InvalidDataException>(() => SqlServerReportSource.RowsQuery(choice, [data with { IsView = false }]));
        Assert.Throws<InvalidDataException>(() => SqlServerReportSource.RowsQuery(choice, [data with { Schema = "dbo" }]));
        Assert.Throws<InvalidDataException>(() => SqlServerReportSource.RowsQuery(choice, [data with { Columns = [column with { Type = "Text" }] }]));
        Assert.Throws<InvalidDataException>(() => SqlServerReportSource.RowsQuery(choice with { OrderBy = "Unknown" }, [data]));
        Assert.Throws<InvalidDataException>(() => SqlServerReportSource.RowsQuery(choice with { Table = data with { Columns = [column,column] } }, [data]));
    }

    [Fact]
    public async Task TheReportStoresOnlyTheSelectionAndPrintsFreshRowsWithExactDigits()
    {
        var choice = Pick();
        var bytes = SqlServerReportSource.Create(choice, [Ledger]);
        var model = ReportDocument.Open(bytes);
        Assert.Equal(["Entries.Code","Entries.Credit","Entries.Region"], model.Layout.DatabaseFields);
        Assert.All(model.Layout.Sections, s => Assert.Empty(s.Objects));
        Assert.Equal(5, model.Layout.Sections.Count);
        SqlServerReportSource.VerifyReport(bytes, choice);
        Assert.Throws<InvalidDataException>(() => SqlServerReportSource.VerifyReport(bytes, Pick(Ledger with { Name = "Other" })));
        Assert.Throws<InvalidDataException>(() => SqlServerReportSource.VerifyReport(bytes, Pick(Ledger with { Columns = [Ledger.Columns[0]] })));
        var changedType = Ledger with { Columns = [Ledger.Columns[0], Ledger.Columns[1], new("Credit","Text","varchar")] };
        Assert.Throws<InvalidDataException>(() => SqlServerReportSource.VerifyReport(bytes, Pick(changedType)));
        bytes = model.InsertControl(new("", 2, "Field", "Code", new(0, 0, 3200, 240)) { Binding = "Entries.Code" });
        bytes = ReportDocument.Open(bytes).InsertControl(new("", 2, "Field", "Amount", new(3600, 0, 2100, 240)) { Binding = "Entries.Credit" });
        bytes = ReportDocument.Open(bytes).InsertGroup(new("", "Entries.Region", "Ascending", "Entries.Credit"));
        SqlServerReportSource.VerifyReport(bytes, choice);
        using var previous = JsonDocument.Parse("""
            {"rows":[{"Old":5}],"tables":{"Old":[]},"subreports":{"Old":[]},"reportDate":"2026-10-04",
             "reportTime":"15:23:11","parameters":{},"subreportParameters":{"/7":{"Code":"West"}},"server":"discard"}
            """);
        var first = """[{"Code":"Fictional","Region":"Ås","Credit":-10.42},{"Code":"Other","Region":"Ås","Credit":30.75}]""";
        using var data = SqlServerReportSource.PreviewData(first, Ledger, previous.RootElement);
        Assert.Equal(["reportDate", "reportTime", "parameters", "dataDate", "dataTime", "tables"],
            data.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("15:23:11", data.RootElement.GetProperty("reportTime").GetString());
        Assert.DoesNotContain("Old", data.RootElement.GetRawText());
        Assert.Equal("2026-10-04", data.RootElement.GetProperty("reportDate").GetString());
        var print = await PrintedReport.RenderAsync(bytes, data.RootElement);
        var page = PrintedReport.ReadPage(print.Pdf, 1);
        Assert.Contains("Fictional", page.Text);
        Assert.EndsWith("20.33", page.Text);
        using var next = SqlServerReportSource.PreviewData(first.Replace("30.75","35.76"), Ledger, data.RootElement);
        var reprint = await PrintedReport.RenderAsync(bytes, next.RootElement);
        Assert.EndsWith("25.34", PrintedReport.ReadPage(reprint.Pdf, 1).Text);
        using var empty = SqlServerReportSource.PreviewData("[]", Ledger, data.RootElement);
        Assert.Equal(0, empty.RootElement.GetProperty("tables").GetProperty("Entries").GetArrayLength());
        foreach (var name in new[]{ Source.Server, Source.Database, Ledger.Schema, "Fictional", "30.75" })
        {
            Assert.DoesNotContain(name, Encoding.UTF8.GetString(bytes));
            Assert.DoesNotContain(name, Encoding.Unicode.GetString(bytes));
        }
    }

    [Fact]
    public void JsonReaderReplacesPreviousRowsWhenAViewReturnsNoPhysicalRows()
    {
        using var result = new DataTable();
        result.Columns.Add("Part", typeof(char[]));
        using var reader = result.CreateDataReader();
        using var previous = JsonDocument.Parse("""{"tables":{"Entries":[{"Code":"Old"}]},"reportDate":"2026-10-04"}""");
        using var data = SqlServerReportSource.PreviewData(SqlServerReportSource.ReadJson(reader), Ledger, previous.RootElement);
        Assert.Equal("[]", data.RootElement.GetProperty("tables").GetProperty("Entries").GetRawText());
        Assert.Equal("2026-10-04", data.RootElement.GetProperty("reportDate").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("[")]
    public void JsonReaderDoesNotTreatAnIncompletePhysicalRowAsAnEmptyView(string fragment)
    {
        using var result = new DataTable();
        result.Columns.Add("Part", typeof(char[]));
        result.Rows.Add((object)fragment.ToCharArray());
        using var reader = result.CreateDataReader();
        Assert.Throws<InvalidDataException>(() =>
            SqlServerReportSource.PreviewData(SqlServerReportSource.ReadJson(reader), Ledger, default));
    }

    [Fact]
    public void JsonReaderReassemblesPhysicalRowsWithoutSplittingUnicodeOrDroppingBoundaryCharacters()
    {
        using var table = new DataTable();
        table.Columns.Add("Part", typeof(char[]));
        var expected = "[{\"Code\":\"" + new string('Z', 4085) + "🐟" + new string('Ø', 7142) + "\"}]";
        Assert.True(char.IsHighSurrogate(expected[4095]));
        table.Rows.Add((object)expected[..4096].ToCharArray());
        table.Rows.Add((object)expected[4096..].ToCharArray());
        using var batch = table.CreateDataReader();
        Assert.Equal(expected, SqlServerReportSource.ReadJson(batch));
        using var result = SqlServerReportSource.PreviewData(expected, Ledger with { Columns = [Ledger.Columns[0]] }, default);
        Assert.Equal(expected, result.RootElement.GetProperty("tables").GetProperty("Entries").GetRawText());
    }

    [Fact]
    public void PreviewLimitsCountActualRowsAndUtf8BytesWithoutTruncation()
    {
        var items = Ledger with { Columns = [new("ID","Integer","bigint")] };
        string full = "[" + string.Join(',', Enumerable.Repeat("""{"ID":1}""", 10000)) + "]";
        using var previous = JsonDocument.Parse("""{"parameters":{"code":"Test"},"reportTime":"08:30:00","tables":{"Old":[]}}""");
        using var accepted = SqlServerReportSource.PreviewData(full, items, previous.RootElement);
        Assert.Equal(10000, accepted.RootElement.GetProperty("tables").GetProperty("Entries").GetArrayLength());
        Assert.False(accepted.RootElement.GetProperty("tables").TryGetProperty("Old", out _));
        Assert.Equal("08:30:00", accepted.RootElement.GetProperty("reportTime").GetString());
        Assert.Equal("Test", accepted.RootElement.GetProperty("parameters").GetProperty("code").GetString());
        var large = "[{\"Code\":\"" + new string('Å', 4 * 1024 * 1024) + "\"}]";
        Assert.Throws<InvalidDataException>(() => SqlServerReportSource.PreviewData(large, Ledger with { Columns = [Ledger.Columns[0]] }, default));
        Assert.Throws<InvalidDataException>(() => SqlServerReportSource.PreviewData("[", items, default));
        var wide = Ledger with { Columns = Enumerable.Range(1,256).Select(i => new SqlServerColumn($"Code{i}", "Text", "nvarchar")).ToArray() };
        Assert.Contains("TOP (7813)", SqlServerReportSource.RowsQuery(Pick(wide) with {OrderBy = "Code1"}, [wide]));
        var invalid = wide with { Columns = [.. wide.Columns, new("Extra","Text","nvarchar")] };
        Assert.Throws<InvalidDataException>(() => SqlServerReportSource.Create(Pick(invalid), [invalid]));
    }

    [Fact]
    public void ConversionsPreserveCurrencyFlagsAndTimesAndRejectAnUnselectedSortKey()
    {
        var source = Ledger with { Columns = [
            new("Paid", "Integer", "bit"), new("Amount", "Decimal", "money"), new("Sent", "Text", "datetime2"),
            new("Ratio", "Number", "float"), new("Other", "Integer", "int")
        ] };
        var choice = Pick(source with { Columns = source.Columns[..4] }) with { OrderBy = "Sent" };
        string sql = SqlServerReportSource.RowsQuery(choice, [source]);
        Assert.Contains("CONVERT(int, t.[Paid]) AS [Paid]", sql);
        Assert.Contains("CONVERT(decimal(19,4), t.[Amount]) AS [Amount]", sql);
        Assert.Contains("ORDER BY t.[Sent] ASC", sql);
        Assert.DoesNotContain("Other", sql);
        Assert.Throws<InvalidDataException>(() => SqlServerReportSource.RowsQuery(choice with {OrderBy = "Other"}, [source]));
        var report = SqlServerReportSource.Create(choice, [source]);
        SqlServerReportSource.VerifyReport(report, choice);
        var valid = """[{"Paid":0,"Amount":-50.0002,"Sent":"2026-10-05T12:17:01.12","Ratio":0.002}]""";
        using var data = SqlServerReportSource.PreviewData(valid, choice.Table, default);
        Assert.Contains(valid, data.RootElement.GetRawText());
        foreach (string wrong in new[] { valid.Replace(":0,",":true,"), valid.Replace("0.002", "1e9999"),
            valid.Replace("-50.0002", "\"50.0\""), valid.Replace("\"2026-10-05T12:17:01.12\"", "0") })
            Assert.Throws<InvalidDataException>(() => SqlServerReportSource.PreviewData(wrong, choice.Table, default));
    }

    [Fact]
    public void PreviewRejectsRatesThatWouldRoundOrOverflowInThePrintingEngine()
    {
        var table = Ledger with { Columns = [new("Rate", "Number", "float")] };
        static string Row(string token) => "[{\"Rate\":" + token + "}]";
        foreach (var token in new[] { "0", "0.002", "1.1234567890123457", "1e-28", "-3.6e-20" })
        {
            using var doc = SqlServerReportSource.PreviewData(Row(token), table, default);
            Assert.Contains(Row(token), doc.RootElement.GetRawText());
        }
        foreach (var token in new[] { "1.5e-28", "1e-29", "-1e-32", "1e+40", "1.7976931348623157e+308", "4.9406564584124654e-324" })
        {
            var error = Assert.Throws<InvalidDataException>(() => SqlServerReportSource.PreviewData(Row(token), table, default));
            Assert.Contains("lose precision", error.Message);
            Assert.DoesNotContain(token, error.Message);
        }
    }

    [Fact]
    public void PreviewKeepsBigIntegersAndRejectsWrongOrOversizeResults()
    {
        var items = Ledger with { Columns = [new("ID","Integer","bigint")] };
        const string valid = """[{"ID":9223372036854775807},{"ID":-9223372036854775808},{"ID":null}]""";
        using var result = SqlServerReportSource.PreviewData(valid, items, default);
        var rows = result.RootElement.GetProperty("tables").GetProperty("Entries");
        Assert.Equal(long.MaxValue, rows[0].GetProperty("ID").GetInt64());
        Assert.Equal(long.MinValue, rows[1].GetProperty("ID").GetInt64());
        Assert.Equal(JsonValueKind.Null, rows[2].GetProperty("ID").ValueKind);
        foreach (var bad in new[] { "{}", "[{}]", """[{"Other":3}]""", """[{"ID":1,"ID":2}]""", """[{"ID":1.1}]""",
            """[{"ID":"123"}]""", """[{"ID":3,"other":4}]""", "["+string.Join(',', Enumerable.Repeat("""{"ID":1}""",10001))+"]" })
            Assert.Throws<InvalidDataException>(() => SqlServerReportSource.PreviewData(bad, items, default));
    }
}
