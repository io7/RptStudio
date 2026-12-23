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
        Assert.Equal([("2024-01-15", null), ("2024-02-01", null), ("2024-03-01", null)], Rows(Fetch(path, "Date", "opened", null)));
        // A text key keeps the database's spelling of a number.
        Assert.Equal([("10", null), ("20", null), ("30", null)], Rows(Fetch(path, "String", "code", null)));
        Assert.Equal("Enter the value on row 1 as a number, for example 1.5. The list is unchanged.",
            Assert.Throws<ArgumentException>(() => Fetch(path, "Number", "name", null)).Message);
        Assert.Equal("The value \"20\" has two labels: \"2024-01-15\" on row 3 and \"2024-02-01\" on row 4. Give each value one label. The list is unchanged.",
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
        Assert.Equal("""
            SELECT DISTINCT TOP (10001) CONVERT(decimal(19,4), t.[Amount due]) AS [v], t.[Kunde] AS [l]
            FROM [billing].[Open ]]orders] AS t
            ORDER BY [v], [l]
            """, query);
        Assert.EndsWith("ORDER BY [v]", SqlServerReportSource.ValuesQuery([table], table, "Kunde", null));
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
