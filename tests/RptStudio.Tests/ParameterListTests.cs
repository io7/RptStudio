using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RptStudio.Core;
using RptStudio.EditorHost;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

// Fetch and Import fill a parameter's static list of values. The value is the key that the report compares; the
// description is its label. Every refused attempt throws, so the dialog keeps the list it had and nothing is saved.
public sealed class ParameterListTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("rptstudio-lists-").FullName;
    public void Dispose() => Directory.Delete(folder, true);

    private static ParameterListResult Import(string type, string csv, bool replace = false, ParameterListValue[]? current = null, string? defaultValue = null) =>
        ParameterListSources.Fill(new(type, current ?? [], replace, defaultValue, new() { Csv = csv, FileName = "/private/folder/regions.csv" }));

    private static string Refused(string type, string csv, ParameterListValue[]? current = null) =>
        Assert.Throws<ArgumentException>(() => Import(type, csv, current: current)).Message;

    private static (string, string?)[] Rows(ParameterListResult result) => result.Values.Select(v => (v.Value, v.Description)).ToArray();

    [Fact]
    public void TwoKeysKeepOneLabelAndTwoRowsOfOneKeyBecomeOne()
    {
        var result = Import("Number", "Value,Description\r\n10,North\r\n20,North\r\n30,\"South, \"\"coast\"\"\"\r\n10,North\r\n1.50,\"Two\nlines\"\r\n");
        Assert.Equal([("10", "North"), ("20", "North"), ("30", "South, \"coast\""), ("1.5", "Two\nlines")], Rows(result));
        Assert.Equal("Added 4 values from regions.csv. 1 repeated row with the same value and label was added once.", result.Message);
        // The type stays the key's: a Number list compares 1.5 and 1.50 as one value.
        Assert.Equal("Every value from regions.csv is in the list already. The list is unchanged.",
            Import("Number", "1.5,\"Two\nlines\"\n10,North", current: [.. result.Values]).Message);
    }

    [Fact]
    public void OneKeyWithTwoLabelsIsRefused()
    {
        Assert.Equal("The value \"7\" has two labels: \"North\" on line 1 and \"South\" on line 3. Give each value one label. The list is unchanged.",
            Refused("Number", "7,North\n8,East\n7,South"));
        Assert.Equal("The value \"A\" has two labels: \"\" on line 1 and \"Alpha\" on line 2. Give each value one label. The list is unchanged.",
            Refused("String", "A\nA,Alpha"));
    }

    [Theory]
    [InlineData("1,\"North\n2,South", "A quoted value that starts on line 1 has no closing quote. The list is unchanged.")]
    [InlineData("1,\"North\" x\n", "There is text after a closing quote on line 1. Put the whole value in quotes. The list is unchanged.")]
    [InlineData("1,Nor\"th", "There is a quote inside a value on line 1. Put the whole value in quotes and double the quote. The list is unchanged.")]
    [InlineData("1,North,x", "There are 3 columns on line 1. Use a value and an optional label on each line. The list is unchanged.")]
    [InlineData("1,North\n,South", "There is a label but no value on line 2. The list is unchanged.")]
    [InlineData("1\nabc", "Enter the value on line 2 as a number, for example 1.5. The list is unchanged.")]
    [InlineData("", "regions.csv has no values. The list is unchanged.")]
    [InlineData("Value,Description\r\n\r\n", "regions.csv has no values. The list is unchanged.")]
    public void AnInvalidFileLeavesTheList(string csv, string message) => Assert.Equal(message, Refused("Number", csv));

    [Fact]
    public void TextKeysAreKeptExactlyAndASemicolonFileIsRead()
    {
        var result = Import("String", "\uFEFFValue;Description\r\n Ost;Øst\r\nost;Øst\r\n\"a;b\";Delt\r\n");
        Assert.Equal([(" Ost", "Øst"), ("ost", "Øst"), ("a;b", "Delt")], Rows(result));
        // A comma on the first line keeps the comma: the semicolon is then part of the value.
        Assert.Equal([("a;b", "c")], Rows(Import("String", "a;b,c")));
        Assert.Equal([("2024-02-29", "Leap")], Rows(Import("Date", "2024-02-29,Leap")));
        Assert.Equal("Enter the value on line 1 as a date, for example 2024-01-15. The list is unchanged.", Refused("Date", "29.02.2024,Leap"));
    }

    [Fact]
    public void AppendKeepsTheListAndItsLabels()
    {
        ParameterListValue[] current = [new("1", "One"), new("2", "Two")];
        var result = Import("Number", "2,Second\n3,Three\n1,One", current: current);
        Assert.Equal([("1", "One"), ("2", "Two"), ("3", "Three")], Rows(result));
        Assert.Equal("Added 1 value from regions.csv. 1 value was in the list already. 1 value in the list already keeps its current label. " +
            "Use Replace the list to take the new labels.", result.Message);
    }

    [Fact]
    public void ReplaceNamesTheValuesThatLeaveTheListAndAMissingDefault()
    {
        ParameterListValue[] current = [new("1"), new("2", "Two"), new("3")];
        var result = Import("Number", "2,Second\n4", replace: true, current: current, defaultValue: "1");
        Assert.Equal([("2", "Second"), ("4", null)], Rows(result));
        Assert.Equal("Replaced the list with 2 values from regions.csv. Removed: \"1\", \"3\". The default value \"1\" is not in the list.", result.Message);
    }

    [Fact]
    public void TheDialogsRowsMustBeValidBeforeMoreAreAdded()
    {
        Assert.Equal("Enter the value in row 2 of the list as a number, for example 1.5. The list is unchanged.",
            Refused("Number", "1", [new("5"), new("five")]));
        Assert.Equal("Enter a value in row 1 of the list before you add more values. The list is unchanged.",
            Refused("Number", "1", [new("", "Label only")]));
        Assert.Equal("The list of values has \"5\" twice. Remove one before you add more values. The list is unchanged.",
            Refused("Number", "1", [new("5"), new("5.0")]));
        // The dialog leaves out a row with neither value nor description, as OK does.
        Assert.Equal([("5", null), ("1", null)], Rows(Import("Number", "1", current: [new("5"), new("", "")])));
    }

    [Fact]
    public void AListHoldsUpToTenThousandValues()
    {
        string Lines(int count) => string.Join("\n", Enumerable.Range(1, count));
        Assert.Equal(ParameterValueLists.MaxValues, Import("Number", Lines(ParameterValueLists.MaxValues)).Values.Count);
        Assert.Equal("A list of values can hold up to 10,000 values. The list is unchanged.", Refused("Number", Lines(ParameterValueLists.MaxValues + 1)));
        Assert.Equal("Choose a file of 1 MiB or less. The list is unchanged.",
            Assert.Throws<ArgumentException>(() => Import("String", new string('x', ParameterValueLists.MaxFileBytes + 1))).Message);
    }

    private string Database(params string[] statements)
    {
        string path = Path.Combine(folder, "regions " + Guid.NewGuid().ToString("N")[..6] + ".sqlite");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        foreach (string sql in statements)
        {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        return path;
    }

    private static ParameterListResult Fetch(string path, string type, string value, string? label, ParameterListValue[]? current = null, bool replace = false) =>
        ParameterListSources.Fill(new(type, current ?? [], replace, null, new() { Sqlite = path, Table = "region", ValueColumn = value, LabelColumn = label }));

    [Fact]
    public void FetchReadsDistinctTypedKeysFromSqlite()
    {
        string path = Database("CREATE TABLE region (code INTEGER, name TEXT, opened TEXT, rate REAL)",
            "INSERT INTO region VALUES (20,'North','2024-01-15',1.5),(10,'North','2024-01-15',2.25),(20,'North','2024-02-01',1.5),(NULL,'Nowhere',NULL,NULL),(30,'South','2024-03-01',NULL)");
        byte[] before = File.ReadAllBytes(path);
        var result = Fetch(path, "Number", "code", "name");
        Assert.Equal([("10", "North"), ("20", "North"), ("30", "South")], Rows(result));
        Assert.Equal("Added 3 values from region.code. Rows without a value were left out.", result.Message);
        Assert.Equal([("1.5", null), ("2.25", null)], Rows(Fetch(path, "Number", "rate", null)));
        Assert.Equal([("North", "North"), ("Nowhere", "Nowhere"), ("South", "South")], Rows(Fetch(path, "String", "name", "name")));
        Assert.Equal([("2024-01-15", null), ("2024-02-01", null), ("2024-03-01", null)], Rows(Fetch(path, "Date", "opened", null)));
        // A text key keeps the database's spelling of a number.
        Assert.Equal([("10", null), ("20", null), ("30", null)], Rows(Fetch(path, "String", "code", null)));
        Assert.Equal("Enter the value on row 1 as a number, for example 1.5. The list is unchanged.",
            Assert.Throws<ArgumentException>(() => Fetch(path, "Number", "name", null)).Message);
        Assert.Equal("The value \"20\" has two labels: \"2024-01-15\" on row 2 and \"2024-02-01\" on row 3. Give each value one label. The list is unchanged.",
            Assert.Throws<ArgumentException>(() => Fetch(path, "Number", "code", "opened")).Message);
        Assert.Equal("The table or its columns have changed. Choose the table again. The list is unchanged.",
            Assert.Throws<InvalidDataException>(() => Fetch(path, "Number", "code", "missing")).Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void AnEmptyTableLeavesTheList()
    {
        string path = Database("CREATE TABLE region (code INTEGER, name TEXT)", "INSERT INTO region VALUES (NULL, 'x')");
        Assert.Equal("region.code has no values. The list is unchanged.",
            Assert.Throws<ArgumentException>(() => Fetch(path, "Number", "code", "name", [new("1")])).Message);
    }

    [Fact]
    public void DatabaseValuesKeepTheirWholeValue()
    {
        Assert.Equal("2024-01-15", ParameterListSources.Text(new DateTime(2024, 1, 15), "Date", "row 1"));
        Assert.Equal("2024-01-15T00:00:00", ParameterListSources.Text(new DateTime(2024, 1, 15), "DateTime", "row 1"));
        Assert.Equal("2024-01-15T08:30:00", ParameterListSources.Text(new DateTime(2024, 1, 15, 8, 30, 0), "Date", "row 1"));
        Assert.Equal("08:30:05", ParameterListSources.Text(new TimeSpan(8, 30, 5), "Time", "row 1"));
        Assert.Equal("true", ParameterListSources.Text(true, "Boolean", "row 1"));
        Assert.Equal("12.3400", ParameterListSources.Text(12.3400m, "Currency", "row 1"));
        Assert.Null(ParameterListSources.Text(DBNull.Value, "Number", "row 1"));
        Assert.Equal("2024-01-15T08:30:00.25", ParameterListSources.Text(new DateTime(2024, 1, 15, 8, 30, 0, 250), "String", "row 1", label: true));
        Assert.Equal("The value on row 4 has fractions of a second. A parameter value keeps whole seconds. The list is unchanged.",
            Assert.Throws<ArgumentException>(() => ParameterListSources.Text(new DateTime(2024, 1, 15, 8, 30, 0, 250), "DateTime", "row 4")).Message);
        Assert.Throws<ArgumentException>(() => ParameterListSources.Text(new byte[] { 1 }, "String", "row 1"));
    }

    [Fact]
    public void SqlServerReadsOneColumnOfAChosenObject()
    {
        SqlServerObject table = new(31, "billing", "Open ]orders", true, [new("Amount due", "Currency", "money"), new("Kunde", "Text", "nvarchar")], 2);
        string query = SqlServerReportSource.ValuesQuery([table], table, "Amount due", "Kunde");
        // Text groups by its exact characters, so a case-insensitive collation keeps "a01" and "A01" and both labels.
        Assert.Equal("""
            SELECT TOP (20001) CONVERT(decimal(19,4), t.[Amount due]) AS [v], MIN(t.[Kunde]) AS [l]
            FROM [billing].[Open ]]orders] AS t
            GROUP BY t.[Amount due], HASHBYTES('SHA2_256', CONVERT(nvarchar(max), t.[Kunde]))
            ORDER BY CASE WHEN CONVERT(decimal(19,4), t.[Amount due]) IS NULL THEN 1 ELSE 0 END, [v], [l]
            """, query);
        Assert.Equal("""
            SELECT TOP (20001) MIN(t.[Kunde]) AS [v]
            FROM [billing].[Open ]]orders] AS t
            GROUP BY HASHBYTES('SHA2_256', CONVERT(nvarchar(max), t.[Kunde]))
            ORDER BY CASE WHEN MIN(t.[Kunde]) IS NULL THEN 1 ELSE 0 END, [v]
            """, SqlServerReportSource.ValuesQuery([table], table, "Kunde", null));
        // One column can be both the values and the labels.
        Assert.EndsWith("""
            GROUP BY t.[Kunde]
            ORDER BY CASE WHEN t.[Kunde] IS NULL THEN 1 ELSE 0 END, [v]
            """, SqlServerReportSource.ValuesQuery([table with { Columns = [new("Kunde", "Integer", "int")] }], table, "Kunde", "Kunde"));
        Assert.Throws<InvalidDataException>(() => SqlServerReportSource.ValuesQuery([table with { Id = 32 }], table, "Kunde", null));
        Assert.Throws<InvalidDataException>(() => SqlServerReportSource.ValuesQuery([table], table, "Kunde", "Missing"));
    }

    [Fact]
    public void ARequestNamesOneSource()
    {
        Assert.Equal("Choose one source for the list of values.", Assert.Throws<ArgumentException>(() =>
            ParameterListSources.Fill(new("Number", [], false, null, new() { Csv = "1", Sqlite = "/x.sqlite" }))).Message);
        Assert.Equal("Choose one source for the list of values.", Assert.Throws<ArgumentException>(() =>
            ParameterListSources.Fill(new("Number", [], false, null, new()))).Message);
    }

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    private static JsonElement Answers(string customers) =>
        JsonDocument.Parse("{\"parameters\":{\"Customers\":" + customers + "}}").RootElement;

    private static string Text(PrintedReport print) =>
        string.Join(" | ", PrintedReport.ReadPage(print.Pdf, 1).Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    // The shared acceptance case: two keys with one label, two rows with one key, and a report that selects rows by
    // the parameter. The printed rows and totals follow the chosen keys after saving and reopening.
    [Fact]
    public async Task ThePrintFollowsTheChosenKeysAfterSaveAndReopen()
    {
        string database = Path.Combine(folder, "customers.sqlite");
        File.WriteAllBytes(database, Fixture("PreviewCustomers.sqlite"));
        // Alpha (A01) and Cedar (C03) share the tier Strategic.
        var fetched = ParameterListSources.Fill(new("String", [], false, null,
            new() { Sqlite = database, Table = "customer", ValueColumn = "account_code", LabelColumn = "tier" }));
        Assert.Equal([("A01", "Strategic"), ("B02", "Key"), ("C03", "Strategic")], Rows(fetched));
        Assert.Equal("Added 3 values from customer.account_code.", fetched.Message);
        var imported = Import("String", "C03,Strategic\nD04,Prospect\nD04,Prospect", current: [.. fetched.Values]);
        Assert.Equal("Added 1 value from regions.csv. 1 value was in the list already. 1 repeated row with the same value and label was added once.",
            imported.Message);

        var doc = ReportDocument.Open(Fixture("GroupDrawings.rpt"));
        var definition = new ParameterDefinition
        {
            Name = "Customers", Type = "String", PromptText = "Choose customers", AllowMultipleValues = true, AllowCustomValues = false,
            Values = imported.Values
        };
        doc = ReportDocument.Open(doc.SetParameter(new("", "Create", Definition: definition)));
        var rule = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        byte[] saved = doc.SetScript(new("", rule.Name, "Crystal", "Boolean", "{customer.account_code} = {?Customers}") { Kind = rule.Kind, Ordinal = rule.Ordinal });

        var reopened = ReportDocument.Open(saved).Layout.ParameterDefinitions!.Single(p => p.Definition.Name == "Customers");
        Assert.True(reopened.CanEdit);
        Assert.Equal([("A01", "Strategic"), ("B02", "Key"), ("C03", "Strategic"), ("D04", "Prospect")], reopened.Definition.Values.Select(v => (v.Value, v.Description)));
        Assert.Equal(["A01", "B02", "C03", "D04"], ReportDocument.Open(saved).Layout.Inputs!.Prompts["Customers"].Choices);

        // The detail rows and the Strategic group's total: 100.00 + -25.00.
        var both = await PrintedReport.RenderAsync(saved, Answers("[\"A01\",\"C03\"]"), sqlitePath: database);
        Assert.Empty(both.Warnings);
        string[] rows = Text(both).Split(" | ");
        Assert.Equal(["Strategic", "Alpha A01 Strategic 100.00Hello from Basic syntax Top tier Low 100.00",
            "Cedar C03 Strategic -25.00Hello from Basic syntax Top tier Low -25.00", "75.00"], rows[1..]);
        var one = await PrintedReport.RenderAsync(saved, Answers("[\"B02\"]"), sqlitePath: database);
        Assert.Empty(one.Warnings);
        Assert.Equal(["Key", "Birch B02 Key 50.00Hello from Basic syntax Key account Low 50.00", "50.00"], Text(one).Split(" | ")[1..]);

        // A refused import leaves the dialog's list, and nothing reaches the report.
        Assert.Throws<ArgumentException>(() => Import("String", "A01,Strategic\nA01,Key", replace: true, current: [.. reopened.Definition.Values]));

        // Replace drops Cedar's key. The earlier answer prints as given, with a warning.
        var replaced = Import("String", "A01,Strategic\nB02,Key", replace: true, current: [.. reopened.Definition.Values]);
        Assert.Equal("Replaced the list with 2 values from regions.csv. Removed: \"C03\", \"D04\".", replaced.Message);
        byte[] edited = ReportDocument.Open(saved).SetParameter(new("", "Edit", "Customers", reopened.Definition with { Values = replaced.Values }));
        var stale = await PrintedReport.RenderAsync(edited, Answers("[\"A01\",\"C03\"]"), sqlitePath: database);
        Assert.Equal(["The answer \"C03\" for 'Customers' is not in its list of values. The report uses it as given."], stale.Warnings);
        Assert.Equal(Text(both), Text(stale));
    }

    [Fact]
    public void SqlServerReadsTimesAndZonedTimesAsText()
    {
        SqlServerObject table = new(5, "dbo", "shift", false, [new("starts", "Text", "time"), new("stamped", "Text", "datetimeoffset")], 0);
        Assert.Contains("SELECT TOP (20001) CONVERT(nvarchar(16), t.[starts]) AS [v], CONVERT(nvarchar(34), t.[stamped]) AS [l]",
            SqlServerReportSource.ValuesQuery([table], table, "starts", "stamped"));
        Assert.Contains("GROUP BY t.[starts], CONVERT(nvarchar(34), t.[stamped])", SqlServerReportSource.ValuesQuery([table], table, "starts", "stamped"));
        Assert.Equal(new TimeSpan(8, 30, 0), SqlServerReportSource.ValueCell("time", "08:30:00.0000000"));
        Assert.Equal(new TimeSpan(8, 30, 0), SqlServerReportSource.ValueCell("time", "08:30:00"));
        Assert.Equal("08:30:00", ParameterListSources.Text(SqlServerReportSource.ValueCell("time", "08:30:00.0000000"), "Time", "row 1"));
        Assert.Equal("The value on row 1 has fractions of a second. A parameter value keeps whole seconds. The list is unchanged.",
            Assert.Throws<ArgumentException>(() => ParameterListSources.Text(SqlServerReportSource.ValueCell("time", "08:30:00.5000000"), "Time", "row 1")).Message);
        Assert.Equal("x", SqlServerReportSource.ValueCell("nvarchar", "x"));
    }

    // A report reads a date as the text of FOR JSON, 2026-10-05T00:00:00 for a datetime2 at midnight. A text parameter gets
    // the same text from FOR JSON. tools/New-SqlServerFixture.ps1 and test/sql-server-worker.cjs compare both on a server.
    [Theory]
    [InlineData("date")]
    [InlineData("datetime2")]
    [InlineData("time")]
    [InlineData("datetimeoffset")]
    public void ATextParameterOffersTheTextThatTheReportReads(string sqlType)
    {
        SqlServerObject table = new(5, "dbo", "shift", false, [new("at]", "Text", sqlType), new("name", "Text", "nvarchar")], 0);
        const string written = "JSON_VALUE((SELECT t.[at]]] AS [v] FOR JSON PATH, WITHOUT_ARRAY_WRAPPER), '$.v')";
        string text = SqlServerReportSource.ValuesQuery([table], table, "at]", null, text: true);
        Assert.Contains($"SELECT TOP (20001) {written} AS [v]", text);
        Assert.Contains(sqlType == "datetimeoffset" ? "GROUP BY t.[at]]], CONVERT(nvarchar(34), t.[at]]])" : "GROUP BY t.[at]]]", text);
        Assert.DoesNotContain("JSON", SqlServerReportSource.ValuesQuery([table], table, "at]", null));
        Assert.Equal(SqlServerReportSource.ValuesQuery([table], table, "name", null), SqlServerReportSource.ValuesQuery([table], table, "name", null, text: true));
    }

    [Fact]
    public void ACollationThatIgnoresCaseOrSpacesKeepsEveryKeyAndLabel()
    {
        string path = Database("CREATE TABLE region (code TEXT COLLATE NOCASE, name TEXT COLLATE NOCASE, tag TEXT COLLATE RTRIM)",
            "INSERT INTO region VALUES ('a01','Alpha','x'),('A01','Alpha','x '),('B02','North','y'),('B02','NORTH','y')");
        Assert.Equal(["A01", "B02", "a01"], Fetch(path, "String", "code", null).Values.Select(v => v.Value).Order(StringComparer.Ordinal));
        Assert.Equal(["x", "x ", "y"], Fetch(path, "String", "tag", null).Values.Select(v => v.Value).Order(StringComparer.Ordinal));
        string refused = Assert.Throws<ArgumentException>(() => Fetch(path, "String", "code", "name")).Message;
        Assert.StartsWith("The value \"B02\" has two labels: ", refused);
        Assert.Contains("\"North\"", refused);
        Assert.Contains("\"NORTH\"", refused);
    }

    [Fact]
    public void RowsWithoutAValueDoNotCountAndTheirLabelIsNotRead()
    {
        string path = Database("CREATE TABLE region (code INTEGER, name TEXT)",
            "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 10000) INSERT INTO region SELECT i, NULL FROM n",
            "INSERT INTO region VALUES (NULL, x'01'), (NULL, 'Nowhere')");
        var result = Fetch(path, "Number", "code", "name");
        Assert.Equal(ParameterValueLists.MaxValues, result.Values.Count);
        Assert.EndsWith("Rows without a value were left out.", result.Message);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open();
            using var more = db.CreateCommand();
            more.CommandText = "INSERT INTO region VALUES (10001, NULL)";
            more.ExecuteNonQuery();
        }
        Assert.Equal("A list of values can hold up to 10,000 values. The list is unchanged.",
            Assert.Throws<ArgumentException>(() => Fetch(path, "Number", "code", "name")).Message);
    }

    [Fact]
    public void TwoSpellingsOfOneNumberCountAsOneValue()
    {
        // A column that ignores trailing spaces holds "1" and "1 ": two texts, one number.
        string path = Database("CREATE TABLE region (code TEXT COLLATE RTRIM)",
            "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 10000) INSERT INTO region SELECT CAST(i AS TEXT) FROM n",
            "INSERT INTO region VALUES ('1 ')");
        var result = Fetch(path, "Number", "code", null);
        Assert.Equal(ParameterValueLists.MaxValues, result.Values.Count);
        Assert.EndsWith("1 repeated row with the same value and label was added once.", result.Message);
        string many = Database("CREATE TABLE region (code INTEGER)",
            "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 20001) INSERT INTO region SELECT i FROM n");
        Assert.Equal("The source gives more than 20,000 different rows. A list of values can hold up to 10,000 values. The list is unchanged.",
            Assert.Throws<ArgumentException>(() => Fetch(many, "Number", "code", null)).Message);
    }

    [Fact]
    public void ANumberKeyThatWouldLoseDigitsIsRefused()
    {
        Assert.Equal("The value \"9007199254740993\" on line 2 has more digits than a number parameter keeps. Use a String parameter for this column. The list is unchanged.",
            Refused("Number", "1\n9007199254740993"));
        string path = Database("CREATE TABLE region (code INTEGER)", "INSERT INTO region VALUES (100000000000000001), (100000000000000002)");
        Assert.Equal("The value \"100000000000000001\" on row 1 has more digits than a number parameter keeps. Use a String parameter for this column. The list is unchanged.",
            Assert.Throws<ArgumentException>(() => Fetch(path, "Number", "code", null)).Message);
        // The same keys stay whole as text.
        Assert.Equal(["100000000000000001", "100000000000000002"], Fetch(path, "String", "code", null).Values.Select(v => v.Value));
        Assert.Equal([("1.5", null), ("100", null), ("1000", null)], Rows(Import("Number", "1.50\n100.0000\n1e3")));
    }

    [Fact]
    public void ANumberKeyMustSurviveTheReportsStorage()
    {
        // The report stores a list number times 100: these two keys would read back as one.
        Assert.StartsWith("The value \"600000000000000", Refused("Number", "6000000000000002\n6000000000000003"));
        // Beyond the range of a decimal, the check still compares the exact value.
        Assert.Equal("The value \"100000000000000000000000000001\" on line 1 has more digits than a number parameter keeps. Use a String parameter for this column. The list is unchanged.",
            Refused("Number", "100000000000000000000000000001\n100000000000000000000000000002"));
        // A row typed before the type changed to Number is checked too; Replace drops it.
        Assert.Equal("The value \"9007199254740993\" on row 1 of the list has more digits than a number parameter keeps. Use a String parameter for this column. The list is unchanged.",
            Refused("Number", "9007199254740992", [new("9007199254740993")]));
        Assert.Equal([("9007199254740992", null)], Rows(Import("Number", "9007199254740992", replace: true, current: [new("9007199254740993")])));
        Assert.Equal([("0.29", null), ("-0", null), ("1E+300", null)], Rows(Import("Number", "0.29\n-0\n1e300")));
        // An exponent with many digits is read in full: leading zeros, and one too small for a double.
        Assert.StartsWith("The value \"1.0000000000000001e0000000000\" on line 2 has more digits", Refused("Number", "1\n1.0000000000000001e0000000000"));
        Assert.StartsWith("The value \"1e-1000000000\" on line 1 has more digits", Refused("Number", "1e-1000000000"));
        Assert.Equal([("5", null)], Rows(Import("Number", "5e0000000000")));
        // A number text with a character the type check skips is refused, not rounded.
        Assert.StartsWith("The value \"1.0000000000000001\0\" on line 2 has more digits", Refused("Number", "1\n1.0000000000000001\0"));
    }

    private static ParameterListResult Limited(string type, string csv, string? min = null, string? max = null, int? shortest = null, int? longest = null) =>
        ParameterListSources.Fill(new(type, [new("2"), new("3")], true, null, new() { Csv = csv }) { MinValue = min, MaxValue = max, MinLength = shortest, MaxLength = longest });

    [Fact]
    public void NewValuesMeetTheDialogsLimits()
    {
        Assert.Equal("The value \"20\" on line 2 is outside the minimum and maximum values. The list is unchanged.",
            Assert.Throws<ArgumentException>(() => Limited("Number", "5\n20", "1", "10")).Message);
        Assert.Equal([("5", null), ("10", null)], Rows(Limited("Number", "5\n10", "1", "10")));
        Assert.Equal("The value \"2023-12-31\" on line 1 is outside the minimum and maximum values. The list is unchanged.",
            Assert.Throws<ArgumentException>(() => Limited("Date", "2023-12-31", "2024-01-01", "2024-12-31")).Message);
        Assert.Equal("The value \"abcd\" on line 1 must have at most 3 characters. The list is unchanged.",
            Assert.Throws<ArgumentException>(() => Limited("String", "abcd", shortest: 2, longest: 3)).Message);
        Assert.Equal("The value \"a\" on line 1 must have at least 2 characters. The list is unchanged.",
            Assert.Throws<ArgumentException>(() => Limited("String", "a", shortest: 2, longest: 3)).Message);
        Assert.Equal("Enter the minimum value as a number, for example 1.5. The list is unchanged.",
            Assert.Throws<ArgumentException>(() => Limited("Number", "5", "one", "10")).Message);
    }

    [Fact]
    public void ReplaceDropsRowsThatNoLongerFitTheType()
    {
        // The rows were typed for a String parameter before the type changed to Number.
        var result = Import("Number", "1\n2", replace: true, current: [new("North"), new("South"), new("", "Label only"), new("5"), new("5.0")]);
        Assert.Equal([("1", null), ("2", null)], Rows(result));
        Assert.Equal("Replaced the list with 2 values from regions.csv. Removed: \"5\", \"North\", \"South\".", result.Message);
        Assert.Equal("Enter the value in row 1 of the list as a number, for example 1.5. The list is unchanged.",
            Refused("Number", "1", [new("North")]));
    }

    [Fact]
    public void TheListStaysInsideTheSizeTheDialogCanSendBack()
    {
        string label = new('x', 60_000);
        var current = Enumerable.Range(1, 18).Select(i => new ParameterListValue(i.ToString(System.Globalization.CultureInfo.InvariantCulture), label)).ToArray();
        Assert.Equal("A list of values can hold up to 1 MiB of values and labels. The list is unchanged.", Refused("Number", "100", current));
        Assert.Equal([("100", null)], Rows(Import("Number", "100", replace: true, current: current)));
        var full = Enumerable.Range(1, ParameterValueLists.MaxValues + 1).Select(i => new ParameterListValue(i.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray();
        Assert.Equal("A list of values can hold up to 10,000 values. The list is unchanged.", Refused("Number", "0", full));
    }

    private static byte[] CityList(string kind = "Discrete", string type = "String", params string[] values)
    {
        var doc = ReportDocument.Open(Fixture("ReportCustomer.rpt"));
        return doc.SetParameter(new("", "Create", Definition: new()
        {
            Name = "City", Type = type, AllowCustomValues = false, AllowMultipleValues = kind != "Discrete", ValueKind = kind,
            Values = (values.Length == 0 ? ["NORTH", "SOUTH"] : values).Select(v => new ParameterListValue(v)).ToArray()
        }));
    }

    private static JsonElement Customers(string? answers = null) => JsonDocument.Parse(
        "{\"rows\":[{\"CustomerID\":1,\"CustomerName\":\"Alder\",\"CustomerCity\":\"NORTH\"}]" + (answers == null ? "" : ",\"parameters\":" + answers) + "}").RootElement;

    private const string LimaWarning = "The answer \"LIMA\" for 'City' is not in its list of values. The report uses it as given.";

    [Fact]
    public async Task AnAnswerSavedInTheReportIsCheckedAgainstItsList()
    {
        byte[] file = CityList();
        int id = ReportDocument.Open(file).Layout.Inputs!.Prompts["City"].Id;
        byte[] saved = SubreportImportTests.WithSavedCity(file, id);
        Assert.Equal([LimaWarning], (await PrintedReport.RenderAsync(saved, Customers())).Warnings);
        // A given answer and a preview edit come before the saved one.
        Assert.Empty((await PrintedReport.RenderAsync(saved, Customers("{\"city\":\"NORTH\"}"))).Warnings);
        Assert.Empty((await PrintedReport.RenderAsync(saved, Customers("{\"City\":\"LIMA\"}"), JsonDocument.Parse("{\"City\":\"SOUTH\"}").RootElement)).Warnings);
        Assert.Equal([LimaWarning], (await PrintedReport.RenderAsync(file, Customers("{\"City\":\"NORTH\"}"), JsonDocument.Parse("{\"City\":\"LIMA\"}").RootElement)).Warnings);
    }

    [Fact]
    public async Task AnAnswerToASubreportIsCheckedAgainstItsOwnList()
    {
        var parent = ReportDocument.Open(Fixture("ReportCustomer.rpt"));
        int details = parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        byte[] report = parent.InsertControl(new("", details, "Subreport", "Child", new(0, 600, 9000, 600)) { Report = CityList(), ReportName = "Cities.rpt" });
        JsonElement Input(string city) => JsonDocument.Parse(
            "{\"rows\":[{\"CustomerID\":1,\"CustomerName\":\"Alder\",\"CustomerCity\":\"NORTH\"}],\"subreports\":{\"Child\":[{\"CustomerID\":2,\"CustomerName\":\"Birch\",\"CustomerCity\":\"SOUTH\"}]}," +
            "\"subreportParameters\":{\"Child\":{\"City\":\"" + city + "\"}}}").RootElement;
        Assert.Equal(["The answer \"LIMA\" for 'City' in 'Child' is not in its list of values. The report uses it as given."],
            (await PrintedReport.RenderAsync(report, Input("LIMA"))).Warnings);
        Assert.Empty((await PrintedReport.RenderAsync(report, Input("SOUTH"))).Warnings);
    }

    [Fact]
    public async Task ANumberAnswerComparesByItsExactValue()
    {
        byte[] numbers = CityList("DiscreteAndRange", "Number", "1", "2");
        string Warning(string value) => $"The answer \"{value}\" for 'City' is not in its list of values. The report uses it as given.";
        Assert.Equal([Warning("5")], (await PrintedReport.RenderAsync(numbers, Customers("{\"City\":[{\"lower\":5,\"upper\":5.0}]}"))).Warnings);
        Assert.Empty((await PrintedReport.RenderAsync(numbers, Customers("{\"City\":[{\"lower\":1.0,\"upper\":1}, 2.00]}"))).Warnings);
        Assert.Equal([Warning("1.0000000000000000000000000001")],
            (await PrintedReport.RenderAsync(numbers, Customers("{\"City\":[{\"lower\":1.0000000000000000000000000001,\"upper\":1.0000000000000000000000000001}]}"))).Warnings);
        // A range that leaves out its only value selects nothing, so it is no answer to warn about.
        Assert.Empty((await PrintedReport.RenderAsync(numbers, Customers("{\"City\":[{\"lower\":5,\"upper\":5,\"includeUpper\":false}]}"))).Warnings);
        byte[] one = CityList("Discrete", "Number", "1");
        Assert.Equal([Warning("1.0000000000000000000000000001")],
            (await PrintedReport.RenderAsync(one, Customers("{\"City\":1.0000000000000000000000000001}"))).Warnings);
        Assert.Empty((await PrintedReport.RenderAsync(one, Customers("{\"City\":1.000}"))).Warnings);
        // The print binds a decimal, which rounds this answer to the listed 1.
        Assert.Empty((await PrintedReport.RenderAsync(one, Customers("{\"City\":1.00000000000000000000000000001}"))).Warnings);
        // A long exponent is compared in full and shown as given.
        Assert.Equal([Warning("5e0000000000")], (await PrintedReport.RenderAsync(numbers, Customers("{\"City\":\"5e0000000000\"}"))).Warnings);
        Assert.Equal([Warning("1e-70000000")], (await PrintedReport.RenderAsync(one, Customers("{\"City\":\"1e-70000000\"}"))).Warnings);
        // A listed value is not rounded to a decimal, and a quoted answer is not either: the print keeps the text.
        byte[] tiny = CityList("Discrete", "Number", "1E-29");
        Assert.Equal([Warning("0")], (await PrintedReport.RenderAsync(tiny, Customers("{\"City\":0}"))).Warnings);
        // A JSON number is read as the print binds it, and the warning shows that value.
        Assert.True(JsonDocument.Parse("1e-29").RootElement.TryGetDecimal(out decimal underflow));
        Assert.Equal([Warning(underflow.ToString(CultureInfo.InvariantCulture))],
            (await PrintedReport.RenderAsync(tiny, Customers("{\"City\":1e-29}"))).Warnings);
        decimal rounded = JsonDocument.Parse("1.00000000000000000000000000005").RootElement.GetDecimal();
        Assert.NotEqual(1m, rounded);
        Assert.Equal([Warning(rounded.ToString(CultureInfo.InvariantCulture))],
            (await PrintedReport.RenderAsync(one, Customers("{\"City\":1.00000000000000000000000000005}"))).Warnings);
        // A quoted number with a character that the number check skips counts as its exact number, in a range too.
        Assert.Empty((await PrintedReport.RenderAsync(one, Customers("{\"City\":\"1\\u0000\"}"))).Warnings);
        Assert.Equal([Warning("1.0000000000000001e0")], (await PrintedReport.RenderAsync(numbers,
            Customers("{\"City\":[{\"lower\":\"1.0000000000000001e0\\u0000\",\"upper\":\"1.0000000000000001e0\\u0000\"}]}"))).Warnings);
        Assert.Equal([Warning("1.00000000000000005")], (await PrintedReport.RenderAsync(one, Customers("{\"City\":\"1.00000000000000005 \\u0000\"}"))).Warnings);
        byte[] zero = CityList("Discrete", "Number", "0");
        Assert.Equal([Warning("1e-29")], (await PrintedReport.RenderAsync(zero, Customers("{\"City\":\"1e-29\"}"))).Warnings);
        // A long answer is cut without splitting a character.
        byte[] names = CityList("Discrete", "String", "NORTH");
        string longName = new string('A', 63) + "\U0001F600";
        Assert.Equal([$"The answer \"{new string('A', 63)}…\" for 'City' is not in its list of values. The report uses it as given."],
            (await PrintedReport.RenderAsync(names, Customers("{\"City\":\"" + longName + "\"}"))).Warnings);
    }

    [Fact]
    public async Task APointInARangeAnswerAndAZonedTimeAreCheckedToo()
    {
        byte[] both = CityList("DiscreteAndRange");
        Assert.Equal([LimaWarning], (await PrintedReport.RenderAsync(both, Customers("{\"City\":[{\"lower\":\"LIMA\",\"upper\":\"LIMA\"}]}"))).Warnings);
        Assert.Empty((await PrintedReport.RenderAsync(both, Customers("{\"City\":[{\"lower\":\"A\",\"upper\":\"Z\"}]}"))).Warnings);
        byte[] moments = CityList("Discrete", "DateTime", "2024-01-15T08:30:00");
        Assert.Equal(["The answer \"2024-01-16T08:30:00\" for 'City' is not in its list of values. The report uses it as given."],
            (await PrintedReport.RenderAsync(moments, Customers("{\"City\":\"2024-01-16T08:30:00Z\"}"))).Warnings);
        Assert.Empty((await PrintedReport.RenderAsync(moments, Customers("{\"City\":\"2024-01-15T08:30:00.000Z\"}"))).Warnings);
    }

    // The VS Code host sends camelCase JSON to the worker with --web and reads camelCase back.
    [Fact]
    public async Task TheEngineCommandAnswersWithTheListAndChangesNothing()
    {
        var request = """{"type":"String","current":[{"value":"A","description":"Alpha"}],"replace":false,"defaultValue":null,"source":{"csv":"B,Beta\nA,Alpha","fileName":"list.csv"}}""";
        var (exit, output, error) = await Run(request);
        Assert.True(exit == 0, error);
        using var reply = JsonDocument.Parse(output);
        Assert.Equal("""[{"value":"A","description":"Alpha"},{"value":"B","description":"Beta"}]""", reply.RootElement.GetProperty("values").GetRawText());
        Assert.Equal("Added 1 value from list.csv. 1 value was in the list already.", reply.RootElement.GetProperty("message").GetString());
        var refused = await Run("""{"type":"String","current":[],"replace":false,"source":{"csv":"A,x\nA,y"},"server":"x"}""");
        Assert.Equal(1, refused.Exit);
        Assert.Contains("server", refused.Error);
        // The web dialog sends its limits in camelCase.
        refused = await Run("""{"type":"Number","current":[],"replace":false,"minValue":"1","maxValue":"10","minLength":null,"maxLength":null,"source":{"csv":"20"}}""");
        Assert.Equal((1, "The value \"20\" on line 1 is outside the minimum and maximum values. The list is unchanged."), (refused.Exit, refused.Error));
        refused = await Run("""{"type":"String","current":[],"replace":false,"source":{"csv":"A,x\nA,y"}}""");
        Assert.Equal((1, "The value \"A\" has two labels: \"x\" on line 1 and \"y\" on line 2. Give each value one label. The list is unchanged."),
            (refused.Exit, refused.Error));

        static async Task<(int Exit, string Output, string Error)> Run(string json)
        {
            byte[] body = Encoding.UTF8.GetBytes(json);
            using var input = new MemoryStream();
            input.Write(BitConverter.GetBytes(body.Length));
            input.Write(body);
            input.Position = 0;
            using var output = new MemoryStream();
            using var error = new StringWriter();
            int exit = await EditorWorker.Run(["parameter-list", "--web"], input, output, error);
            return (exit, Encoding.UTF8.GetString(output.ToArray()), error.ToString().Trim());
        }
    }
}
