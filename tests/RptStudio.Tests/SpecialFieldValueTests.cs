using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using Microsoft.Data.Sqlite;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.EditorHost;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.SpecialFieldPlacementTests;
using Host = RptStudio.VisualStudio;

namespace RptStudio.Tests;

// The special fields whose value comes from the file, the data source, the selection or the group:
// where each may be placed, that it survives both editors, and what it prints.
[InvariantCulture]
public sealed class SpecialFieldValueTests
{
    private const string FilePath = "/reports/Invented \"Q4\" & more.rpt";
    private const string Selection = "{customer.credit_limit} >= 1 And\r\n{customer.name} <> \"No \"\"one\"\"\"";

    private static readonly (string Source, string Section, byte Code)[] Fields =
    [
        ("Data Date", "Page header", 4), ("Data Time", "Page header", 5), ("Group Number", "Group header 0", 8),
        ("Record Selection Formula", "Report header", 12), ("File Path and Name", "Page footer", 14),
        ("File Author", "Page footer", 15), ("File Creation Date", "Page footer", 16)
    ];

    private static ReportLayout Layout(byte[] report) => ReportDocument.Open(report).Layout;

    // Crystal keeps the author and the creation time in the file's summary information, as properties 4 and 12.
    // Older writers store the author in the code page that property 1 names, and newer ones as UTF-16.
    private static byte[] WithSummary(byte[] report, string? author, DateTime? created, int? codePage = null)
    {
        var values = new List<(int Id, byte[] Value)>();
        byte[] Int(int value) { var b = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, value); return b; }
        if (codePage is { } page && author != null)
        {
            var encoding = CodePagesEncodingProvider.Instance.GetEncoding(page) ?? Encoding.GetEncoding(page);
            byte[] text = encoding.GetBytes(author + "\0");
            values.Add((1, [.. Int(2), .. Int(page)]));
            values.Add((4, [.. Int(0x1e), .. Int(text.Length), .. text, .. new byte[(4 - text.Length % 4) % 4]]));
        }
        else if (author != null)
        {
            byte[] text = Encoding.Unicode.GetBytes(author + "\0");
            values.Add((4, [.. Int(0x1f), .. Int(author.Length + 1), .. text, .. new byte[(4 - text.Length % 4) % 4]]));
        }
        if (created is { } moment)
        {
            var time = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(time, moment.ToFileTimeUtc());
            values.Add((12, [.. Int(0x40), .. time]));
        }
        int at = 8 + 8 * values.Count;
        var directory = new List<byte>();
        foreach (var (id, value) in values)
        {
            directory.AddRange([.. Int(id), .. Int(at)]);
            at += value.Length;
        }
        byte[] set = [0xfe, 0xff, .. new byte[22], .. Int(1), .. new Guid("f29f85e0-4ff9-1068-ab91-08002b27b3d9").ToByteArray(), .. Int(48),
            .. Int(at), .. Int(values.Count), .. directory, .. values.SelectMany(v => v.Value)];
        return WithSummary(report, set);
    }

    private static byte[] WithSummary(byte[] report, byte[] set)
    {
        using var file = new MemoryStream();
        file.Write(report); file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        {
            using var stream = root.TryOpenStream("\u0005SummaryInformation", out var existing) ? existing : root.CreateStream("\u0005SummaryInformation");
            stream.SetLength(set.Length); stream.Position = 0; stream.Write(set);
        }
        return file.ToArray();
    }

    // At noon UTC, the day is the same in nearly every time zone.
    private static readonly DateTime Created = new(2019, 6, 24, 12, 0, 0, DateTimeKind.Utc);
    private static string CreatedText => Created.ToLocalTime().ToString("M/d/yyyy", CultureInfo.InvariantCulture);

    private static byte[] WithSelection(byte[] report, string selection)
    {
        var rule = Layout(report).Scripts.Single(s => s.Kind == "Record selection");
        return ReportDocument.Open(report).SetScript(new("", rule.Name, "Crystal", "Boolean", selection) { Kind = rule.Kind, Ordinal = rule.Ordinal });
    }

    private static byte[] Nested() => WithSummary(Sample("GroupDrawingsNested.rpt"), "Ada \"A\" & Co", Created);

    // Each group on tier holds the same two account codes, so the inner groups repeat their names.
    private static JsonObject Rows(int each, bool fixedData = true)
    {
        var rows = new JsonArray();
        foreach (string tier in new[] { "Gold", "Iron", "Zinc" })
            foreach (string account in new[] { "A", "B" })
                for (int i = 0; i < each; i++)
                    rows.Add(new JsonObject { ["customer.tier"] = tier, ["customer.account_code"] = account, ["customer.name"] = "Row", ["customer.credit_limit"] = 5 });
        var data = new JsonObject { ["reportDate"] = "2025-10-31", ["reportTime"] = "23:04:05", ["rows"] = rows };
        if (fixedData) { data["dataDate"] = "2024-02-29"; data["dataTime"] = "07:08:09"; }
        return data;
    }

    private static async Task<(string[] Pages, IReadOnlyList<string> Warnings)> Print(byte[] report, JsonNode data, string? path = null)
    {
        using var input = JsonDocument.Parse(data.ToJsonString());
        var print = await PrintedReport.RenderAsync(report, input.RootElement, reportPath: path);
        return (Texts(print.Pdf), print.Warnings);
    }

    private static string[] Texts(byte[] pdf)
    {
        int count = PrintedReport.ReadPage(pdf, 1).Count;
        return Enumerable.Range(1, count).Select(n => PrintedReport.ReadPage(pdf, n).Text.ReplaceLineEndings("\n")).ToArray();
    }

    private static async Task<byte[]> Run(string[] command, byte[] file, byte[]? request = null)
    {
        using var input = new MemoryStream();
        await Host.EngineTransport.WriteInputAsync(input, file, request, null);
        input.Position = 0;
        using var output = new MemoryStream();
        using var error = new StringWriter();
        Assert.True(await EditorWorker.Run(command, input, output, error) == 0, error.ToString());
        return output.ToArray();
    }

    // Visual Studio sends its data contracts, and VS Code sends the web form of the same requests.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachFieldSurvivesTheEditorAndPrintsItsValueOnTwoPages(bool code)
    {
        byte[] report = WithSelection(Nested(), Selection);
        for (int i = 0; i < Fields.Length; i++)
        {
            var (source, section, _) = Fields[i];
            var bounds = new ObjectBounds(3400 * (i % 3), 0, source == "Record Selection Formula" ? 9000 : 3300, 240);
            int index = Layout(report).Sections.Select(s => s.Name).ToList().IndexOf(section);
            byte[] request;
            if (code)
            {
                var layout = JsonNode.Parse(await Run(["inspect", "--web"], report))!;
                Assert.Contains(layout["reportFields"]!.AsArray(), f => (string?)f!["kind"] == "Special" && (string?)f["source"] == source);
                request = JsonSerializer.SerializeToUtf8Bytes(new { revision = (string?)layout["revision"], insert = new { scope = "", section = index,
                    kind = "Field", name = "Added" + i, binding = source, bindingKind = "Special",
                    bounds = new { left = bounds.Left, top = bounds.Top, width = bounds.Width, height = bounds.Height } } });
            }
            else
            {
                var layout = Host.EngineJson.Deserialize<Host.TemplateLayout>(await Run(["inspect"], report));
                Assert.Contains(layout.ReportFields!, f => f.Kind == "Special" && f.Source == source);
                request = Host.EngineJson.Serialize(new Host.TemplateWrite { Revision = layout.Revision!,
                    Changes = new() { Revision = layout.Revision, WriteVersion = layout.WriteVersion },
                    Insert = new Host.TemplateInsertion { Section = index, Kind = "Field", Name = "Added" + i, Binding = source, BindingKind = "Special",
                        Bounds = new() { Left = bounds.Left, Top = bounds.Top, Width = bounds.Width, Height = bounds.Height } } });
            }
            report = await Run(code ? ["edit-v1", "--web"] : ["edit-v1"], report, request);
        }
        // Each is stored as Crystal stores it, and an edit elsewhere leaves it alone.
        byte[] reopened = ReportDocument.Open(report).SaveDesign(new());
        for (int i = 0; i < Fields.Length; i++)
        {
            Assert.Equal(Fields[i].Source, Layout(reopened).Sections.Single(s => s.Name == Fields[i].Section).Objects.Single(o => o.Name == "Added" + i).Binding);
            AssertNativePlacement(reopened, "", "Added" + i, Fields[i].Source, Fields[i].Code);
        }

        string data = Rows(8).ToJsonString();
        byte[] pdf;
        if (code)
            pdf = Convert.FromBase64String((string)JsonNode.Parse(await Run(["print-with-ranges", "--web"], reopened,
                Encoding.UTF8.GetBytes($$"""{"ranges":{},"file":{{JsonSerializer.Serialize(FilePath)}},"data":{{data}}}""")))!["pdf"]!);
        else
        {
            var print = Host.PrintRequest.ForReport(data, [], null, false, null, FilePath);
            pdf = Convert.FromBase64String(Host.EngineJson.Deserialize<Host.PrintSnapshot>(await Run([print.Command], reopened, print.Payload)).Pdf);
        }
        var pages = Texts(pdf);
        Assert.True(pages.Length >= 2);
        Assert.All(pages, page =>
        {
            Assert.Contains("2/29/2024", page);
            Assert.Contains("7:08:09AM", page);
            Assert.Contains(FilePath, page);
            Assert.Contains("Ada \"A\" & Co", page);
            Assert.Contains(CreatedText, page);
            Assert.DoesNotContain("10/31/2025", page);
            Assert.DoesNotContain("11:04:05PM", page);
        });
        Assert.Contains("{customer.credit_limit} >= 1 And", pages[0]);
    }

    [Fact]
    public async Task GroupNumberPrintsTheSameNumberAsTheFormulaAtEachPlace()
    {
        byte[] report = Nested();
        string[] sections = ["Group header 0", "Group header 1", "Details", "Group footer 1", "Group footer 0"];
        report = ReportDocument.Open(report).SetScript(new("", "Same", "Crystal", "String", "\"[\" & ToText(GroupNumber, 0, \"\") & \"]\""));
        foreach (string section in sections)
        {
            // The fixture's own objects hide the numbers.
            foreach (var old in Layout(report).Sections.Single(s => s.Name == section).Objects.Select(o => o.Name).ToArray())
                report = ReportDocument.Open(report).DeleteControl(Layout(report).Sections.SelectMany(s => s.Objects).Single(o => o.Name == old).Id);
            report = Place(report, "", section, "Group Number", new(0, 0, 900, 220), section);
            report = ReportDocument.Open(report).InsertControl(new("", Section(Layout(report), section), "Field", section + " formula", new(1000, 0, 900, 220))
                { BindingKind = "Formula", Binding = "@Same" });
        }
        var (pages, warnings) = await Print(report, Rows(1));
        Assert.Empty(warnings);
        var lines = pages.SelectMany(p => p.Split('\n')).Select(l => l.Trim()).Where(l => l.Contains('[')).ToArray();
        // Three outer groups, each with two inner groups of one row.
        Assert.Equal(3 * (1 + 2 * 3 + 1), lines.Length);
        Assert.All(lines, line => Assert.Matches(@"^(\d+) ?\[\1\]$", line));
        // The number is a count of groups of the same level, without decimals.
        Assert.Equal("1 1 1 1 2 2 2 1 2 3 3 3 4 4 4 2 3 5 5 5 6 6 6 3", string.Join(" ", lines.Select(l => l[..l.IndexOf('[')].Trim())));
    }

    [Theory]
    [InlineData("GroupDrawingsNested.rpt", "Page header")]
    [InlineData("GroupDrawingsNested.rpt", "Page footer")]
    [InlineData("GroupDrawingsNested.rpt", "Report header")]
    [InlineData("GroupDrawingsNested.rpt", "Report footer")]
    [InlineData("BasicSyntax.rpt", "Details")]
    public void GroupNumberNeedsAGroup(string report, string section)
    {
        var error = Assert.Throws<ArgumentException>(() => Place(Sample(report), "", section, "group number", new(0, 0, 900, 220)));
        Assert.Contains("Place Group Number in", error.Message);
    }

    [Fact]
    public void AFieldWithoutAStoredExampleIsRefusedByName()
    {
        var doc = ReportDocument.Open(Sample("GroupDrawingsNested.rpt"));
        foreach (var layout in new[] { doc.Layout, Layout(Sample("CustomerStatement.rpt")), Layout(ReportDocument.CreateBlank()) })
        {
            Assert.DoesNotContain("Group Selection Formula", Specials(layout));
            Assert.DoesNotContain("Template Field", Specials(layout));
        }
        foreach (string name in new[] { "Group Selection Formula", "Template Field" })
        {
            var error = Assert.Throws<ArgumentException>(() => doc.InsertControl(new("", 0, "Field", "Refused", new(0, 0, 900, 220))
                { BindingKind = "Special", Binding = name }));
            Assert.Contains("cannot place " + name, error.Message);
        }
    }

    [Fact]
    public void ASubreportOffersTheFieldsThatItHasAValueFor()
    {
        var child = Specials(Assert.Single(Layout(Sample("CustomerStatement.rpt")).Subreports).Layout).ToHashSet();
        Assert.Superset(new HashSet<string> { "Data Date", "Data Time", "Record Selection Formula", "Group Number" }, child);
        // The file's summary information and path belong to the main report.
        Assert.Empty(child.Intersect(["File Author", "File Creation Date", "File Path and Name"]));
    }

    private static byte[] WithDataFields(byte[] report)
    {
        report = Place(report, "", "Report header", "Data Date", new(0, 0, 3000, 240));
        return Place(report, "", "Report header", "Data Time", new(3200, 0, 3000, 240));
    }

    [Fact]
    public async Task TheDataClockIsWhenTheRowsWereReadAndNotThePrintClock()
    {
        byte[] report = WithDataFields(Sample("GroupDrawingsNested.rpt"));
        string before = DateTime.Today.ToString("M/d/yyyy", CultureInfo.InvariantCulture);
        var (pages, warnings) = await Print(report, Rows(1, fixedData: false));
        string after = DateTime.Today.ToString("M/d/yyyy", CultureInfo.InvariantCulture);
        Assert.Empty(warnings);
        Assert.True(pages[0].Contains(before) || pages[0].Contains(after), pages[0]);
        Assert.DoesNotContain("10/31/2025", pages[0]);

        // A date alone leaves the time to the clock.
        var data = Rows(1);
        data.Remove("dataTime");
        (pages, _) = await Print(report, data);
        Assert.Contains("2/29/2024", pages[0]);
        Assert.DoesNotContain("7:08:09AM", pages[0]);
        // No rows, no groups: the report header still knows when the source was read.
        data = Rows(0);
        (pages, _) = await Print(report, data);
        Assert.Contains("2/29/2024", pages[0]);
        Assert.Contains("7:08:09AM", pages[0]);

        foreach (var (key, value, expected) in new[] { ("dataDate", "29.02.2024", "YYYY-MM-DD"), ("dataTime", "7:08", "HH:mm:ss") })
        {
            data = Rows(1);
            data[key] = value;
            Assert.Contains(expected + " for " + key, (await Assert.ThrowsAsync<ArgumentException>(() => Print(report, data))).Message);
        }
    }

    [Fact]
    public async Task ARefreshStampsItsRowsAndALaterPrintKeepsTheStamp()
    {
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".sqlite");
        try
        {
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE customer(name TEXT, tier TEXT, account_code TEXT, credit_limit REAL, currency_code TEXT, is_active INTEGER);
                    INSERT INTO customer VALUES('Alder','Gold','A',5,'EUR',1);
                    """;
                command.ExecuteNonQuery();
            }
            byte[] report = WithDataFields(Sample("GroupDrawingsNested.rpt"));
            // The settings still hold the stamp of an earlier refresh.
            using var settings = JsonDocument.Parse("""{"reportDate":"2025-10-31","dataDate":"2001-01-01","dataTime":"01:01:01"}""");
            var before = DateTime.Now;
            var refreshed = await PrintedReport.RenderAsync(report, settings.RootElement, sqlitePath: file);
            var after = DateTime.Now;
            var stored = JsonNode.Parse(refreshed.RefreshedData!)!;
            var stamp = DateTime.ParseExact($"{stored["dataDate"]} {stored["dataTime"]}", "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            Assert.InRange(stamp, before.AddSeconds(-1), after);
            string text = Texts(refreshed.Pdf)[0];
            Assert.Contains(stamp.ToString("M/d/yyyy", CultureInfo.InvariantCulture), text);
            Assert.Contains(stamp.ToString("h:mm:sstt", CultureInfo.InvariantCulture), text);

            // The editor prints the same rows again on another day.
            stored["dataDate"] = "2024-02-29";
            stored["reportDate"] = "2025-11-01";
            Assert.Contains("2/29/2024", (await Print(report, stored)).Pages[0]);
        }
        finally { File.Delete(file); }
    }

    [SavedOrdersTest]
    public async Task SavedRowsHaveNoKnownReadTimeSoTheFieldsPrintNothing()
    {
        byte[] report = WithDataFields(Sample("SavedOrders.rpt"));
        using var settings = JsonDocument.Parse("""{"dataDate":"2001-01-01","dataTime":"01:01:01"}""");
        var print = await PrintedReport.RenderAsync(report, settings.RootElement, useSavedRows: true);
        Assert.True(print.SavedRowCount > 0);
        string text = Texts(print.Pdf)[0];
        Assert.DoesNotContain("1/1/2001", text);
        Assert.DoesNotContain(DateTime.Today.ToString("M/d/yyyy", CultureInfo.InvariantCulture), text);
        Assert.Contains(print.Warnings, w => w.StartsWith("Data Date prints nothing", StringComparison.Ordinal));
        Assert.Contains(print.Warnings, w => w.StartsWith("Data Time prints nothing", StringComparison.Ordinal));
        // The saved rows stay in the editor, which prints them again without reading the report's own.
        var again = JsonNode.Parse(print.RefreshedData!)!;
        Assert.True(again.AsObject().ContainsKey("dataDate"));
        Assert.Null(again["dataDate"]);
        var (pages, warnings) = await Print(report, again);
        Assert.DoesNotContain(DateTime.Today.ToString("M/d/yyyy", CultureInfo.InvariantCulture), pages[0]);
        Assert.Equal(2, warnings.Count(w => w.Contains(" prints nothing")));
    }

    [Fact]
    public async Task FileFieldsWithoutAValuePrintNothingAndSaySo()
    {
        byte[] report = WithSummary(Sample("GroupDrawingsNested.rpt"), null, null);
        foreach (var (source, left) in new[] { ("File Path and Name", 0), ("File Author", 3400), ("File Creation Date", 6800) })
            report = Place(report, "", "Page footer", source, new(left, 0, 3300, 240));
        var plain = await Print(WithSummary(Sample("GroupDrawingsNested.rpt"), null, null), Rows(1));
        var (pages, warnings) = await Print(report, Rows(1));
        Assert.Equal(plain.Pages.Select(p => p.Trim()), pages.Select(p => p.Trim()));
        // An empty author is the report's own value, as an empty title or comment is.
        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, w => w.StartsWith("File Path and Name prints nothing", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.StartsWith("File Creation Date prints nothing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RecordSelectionFormulaPrintsEveryLineOfItsOwnReport()
    {
        byte[] report = WithSelection(Sample("GroupDrawingsNested.rpt"), Selection);
        report = Place(report, "", "Report header", "Record Selection Formula", new(0, 0, 9000, 560));
        var field = Layout(report).Sections.SelectMany(s => s.Objects).Single(o => o.Binding == "Record Selection Formula");
        report = ReportDocument.Open(report).SetObjectFormat(new(new FormatTarget("", field.FormatIndex!.Value), [new PropertyEdit("CanGrow", "true")]));
        var (pages, _) = await Print(report, Rows(1));
        Assert.Contains("{customer.credit_limit} >= 1 And\n{customer.name} <> \"No \"\"one\"\"\"", pages[0]);

        // A subreport prints its own selection and not its parent's.
        byte[] parent = WithSelection(Sample("GroupDrawingsNested.rpt"), "{customer.credit_limit} >= 0");
        parent = ReportDocument.Open(parent).InsertControl(new("", Section(Layout(parent), "Report footer"), "Subreport", "Inner", new(0, 0, 10000, 580))
            { Report = report, ReportName = "Inner.rpt" });
        var data = Rows(1);
        data["subreports"] = new JsonObject { ["Inner"] = Rows(1)["rows"]!.DeepClone() };
        (pages, _) = await Print(parent, data);
        string text = string.Join("\n", pages);
        Assert.Contains("{customer.credit_limit} >= 1 And", text);
        Assert.DoesNotContain(">= 0", text);
    }

    [Fact]
    public async Task PlacedTextPrintsAsItIsStoredWithoutTheConvertersFormulaEdits()
    {
        // Outside quoted text, these are a formatting call, a number with a trailing point and a column of the print engine.
        const string selection = "{customer.credit_limit} >= 1 And ToText({customer.credit_limit}, 0) <> \"1. kvartal\"";
        const string path = "/reports/2025. Final/Fields!X.Value/CStr({customer.name}).rpt", author = "Ada the 2. of CurrentFieldValue";
        byte[] report = WithSelection(WithSummary(Sample("GroupDrawingsNested.rpt"), author, Created), selection);
        byte[] child = Place(WithSelection(Sample("GroupDrawingsNested.rpt"), selection), "", "Report header", "Record Selection Formula", new(0, 0, 9000, 240), "Child selection");
        report = Place(report, "", "Page header", "Record Selection Formula", new(0, 0, 9000, 240), "Selection");
        report = Place(report, "", "Page footer", "File Path and Name", new(0, 0, 9000, 240), "Path");
        report = Place(report, "", "Report header", "File Author", new(0, 0, 9000, 240), "Author");
        report = ReportDocument.Open(report).InsertControl(new("", Section(Layout(report), "Report footer"), "Subreport", "Inner", new(0, 0, 10000, 580))
            { Report = child, ReportName = "Inner.rpt" });
        var data = Rows(1);
        data["subreports"] = new JsonObject { ["Inner"] = Rows(1)["rows"]!.DeepClone() };
        var (pages, warnings) = await Print(report, data, path);
        Assert.Empty(warnings);
        string text = string.Join("\n", pages);
        Assert.Contains(path, text);
        Assert.Contains(author, text);
        Assert.Equal(pages.Length + 1, text.Split(selection).Length - 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APlacedSelectionLaysOutItsTabsAndLinesAsTheFormulaDoes(bool lastLineBreak)
    {
        byte[] report = WithSelection(Sample("GroupDrawingsNested.rpt"), "{customer.credit_limit} >= 1\r\n\tAnd {customer.name} <> \"x\"\r\n\t\tAnd True" + (lastLineBreak ? "\r\n" : ""));
        report = ReportDocument.Open(report).SetScript(new("", "Same", "Crystal", "String", "RecordSelection"));
        async Task<string[]> Words(string kind, string source)
        {
            byte[] file = ReportDocument.Open(report).InsertControl(new("", Section(Layout(report), "Report header"), "Field", "Shown", new(0, 0, 9000, 240)) { BindingKind = kind, Binding = source });
            int format = Layout(file).Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Shown").FormatIndex!.Value;
            file = ReportDocument.Open(file).SetObjectFormat(new(new FormatTarget("", format), [new("CanGrow", "true")]));
            using var input = JsonDocument.Parse(Rows(1).ToJsonString());
            using var pdf = UglyToad.PdfPig.PdfDocument.Open((await PrintedReport.RenderAsync(file, input.RootElement)).Pdf);
            return pdf.GetPage(1).GetWords().Select(w => FormattableString.Invariant($"{w.Text} {w.BoundingBox.Left:F1} {w.BoundingBox.Bottom:F1}")).ToArray();
        }
        Assert.Equal(await Words("Formula", "@Same"), await Words("Special", "Record Selection Formula"));
    }

    [Theory]
    [InlineData("Data Date", "2/29/2024", "2024/02/29")]
    [InlineData("Print Date", "10/31/2025", "2025/10/31")]
    public async Task ADateThatIsRepeatedInDetailsKeepsEachFormat(string source, string first, string second)
    {
        byte[] report = Sample("BasicSyntax.rpt");
        foreach (var old in Layout(report).Sections.Single(s => s.Name == "Details").Objects.Select(o => o.Name).ToArray())
            report = ReportDocument.Open(report).DeleteControl(Layout(report).Sections.SelectMany(s => s.Objects).Single(o => o.Name == old).Id);
        report = Place(report, "", "Details", source, new(0, 0, 2400, 240), "First");
        report = Place(report, "", "Details", source, new(3000, 0, 2400, 240), "Second");
        int format = Layout(report).Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Second").FormatIndex!.Value;
        report = ReportDocument.Open(report).SetObjectFormat(new(new FormatTarget("", format), YearFirst));
        var (pages, _) = await Print(report, Rows(1));
        Assert.Contains(first, pages[0]);
        Assert.Contains(second, pages[0]);
    }

    // The common and the date format (tags 241 and 243) that follow the placement (tag 159) or the field in text (tag 196) of this name.
    private static (int Tag, int Start, int End)[] FormatRecords(byte[] payload, int owner, string name)
    {
        var records = TslvReader.ReadAll(payload);
        int first = records.FindIndex(r => r.Tag == owner && Encoding.UTF8.GetString(r.Data).Contains(name));
        return new[] { 241, 243 }.Select(tag => records.FindIndex(first, r => r.Tag == tag))
            .Select(i => (records[i].Tag, records[i].StreamOffset, records[i + 1].StreamOffset)).ToArray();
    }

    private static readonly PropertyEdit[] YearFirst = [new("SystemDefaults", "false"), new("DateOrder", "0"), new("Year", "1")];

    [Theory]
    [InlineData("Data Date", "2024/02/29")]
    [InlineData("File Creation Date", "2019/06/24")]
    // The text prints a time in the default format, whatever date format is stored beside it.
    [InlineData("Data Time", "07:08:09")]
    public async Task ADateInTextTakesItsStoredFormat(string source, string shown)
    {
        byte[] report = WithSummary(TextWith(source, "Record Number"), "Ada", Created);
        // The editors do not change this format. Take the two format records of a placed date.
        byte[] placed = Place(Sample("BasicSyntax.rpt"), "", "Page header", "Print Date", new(0, 0, 2400, 240), "Dated");
        placed = ReportDocument.Open(placed).SetObjectFormat(new(new FormatTarget("", Layout(placed).Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Dated").FormatIndex!.Value), YearFirst));
        byte[] from = NativeReportFixture.Payload(placed);
        var formats = FormatRecords(from, 159, "Print Date").ToDictionary(r => r.Tag, r => from[r.Start..r.End]);
        report = NativeReportFixture.ReplaceContents(report, "", contents =>
        {
            byte[] payload = ContentsCodec.Decode(contents);
            return ContentsCodec.Encode(NativeFieldPool.Splice(payload, FormatRecords(payload, 196, source).Select(r => (r.Start, r.End, formats[r.Tag]))), contents);
        });
        var data = JsonNode.Parse("""{"dataDate":"2024-02-29","dataTime":"07:08:09","rows":[{"customer.customer_id":1,"customer.account_code":"AL-1","customer.name":"Marker"}],"parameters":{},"subreports":{"/1":[]}}""")!;
        var (pages, _) = await Print(report, data);
        Assert.Contains(shown, pages[0]);
    }

    [Theory]
    [InlineData("File Author", "Ada")]
    [InlineData("File Path and Name", "/reports/1. x.rpt")]
    [InlineData("Record Selection Formula", "{customer.credit_limit} >= 1")]
    [InlineData("Data Date", "02/29/2024")]
    public async Task APlacementThatItsDeclarationDoesNotMatchStillPrints(string name, string shown)
    {
        byte[] report = WithSelection(WithSummary(Sample("GroupDrawingsNested.rpt"), "Ada", Created), "{customer.credit_limit} >= 1");
        report = Place(report, "", "Details", "Page Number", new(6000, 0, 4400, 240), "Odd");
        // The field pool still declares Page Number.
        report = NativeReportFixture.ReplaceContents(report, "", contents =>
        {
            byte[] payload = ContentsCodec.Decode(contents);
            var placed = TslvReader.ReadAll(payload).Single(r => r.Tag == 159 && Encoding.Latin1.GetString(r.Data).Contains("Page Number\0"));
            var text = TextRecord.AtString(payload, placed, Encoding.Latin1.GetString(placed.Data).IndexOf("Page Number\0", StringComparison.Ordinal) - 4, "")!;
            using var output = new MemoryStream();
            text.Write(output, payload, name);
            return ContentsCodec.Encode(NativeFieldPool.Splice(payload, [(text.Offset, text.End, output.ToArray())]), contents);
        });
        Assert.Null(Layout(report).Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Odd").PlacedFunction);
        var (pages, _) = await Print(report, Rows(1), "/reports/1. x.rpt");
        Assert.Contains(shown, pages[0]);
    }

    [Theory]
    [InlineData(1252, "Šime O’Brien")]
    [InlineData(1250, "Željko Čapek")]
    [InlineData(1251, "Анна")]
    [InlineData(65001, "Анна Šime")]
    public async Task TheAuthorIsReadInTheCodePageOfTheFile(int codePage, string author)
    {
        byte[] report = WithSummary(Sample("GroupDrawingsNested.rpt"), author, Created, codePage);
        Assert.Equal(author, Layout(report).Summary!.Author);
        report = Place(report, "", "Page header", "File Author", new(0, 0, 6000, 240), "Author");
        var (pages, _) = await Print(report, Rows(1));
        Assert.Contains(author, pages[0]);
    }

    [Fact]
    public void AnAuthorInCodePage1200IsUtf16() =>
        Assert.Equal("Анна Šime", Layout(WithSummary(Sample("GroupDrawingsNested.rpt"), "Анна Šime", Created, 1200)).Summary!.Author);

    [Theory]
    [InlineData(0x7ffffff0)]
    [InlineData(-16)]
    [InlineData(int.MinValue)]
    public void ADamagedSummaryDoesNotStopTheReportFromOpening(int offset)
    {
        byte[] set = new byte[48 + 24];
        (set[0], set[1]) = (0xfe, 0xff);
        BinaryPrimitives.WriteInt32LittleEndian(set.AsSpan(24), 1);
        new Guid("f29f85e0-4ff9-1068-ab91-08002b27b3d9").TryWriteBytes(set.AsSpan(28));
        foreach (var (at, value) in new[] { (44, 48), (48, 24), (52, 1), (56, 4), (60, offset) })
            BinaryPrimitives.WriteInt32LittleEndian(set.AsSpan(at), value);
        var layout = Layout(WithSummary(Sample("GroupDrawingsNested.rpt"), set));
        // Null is an author that cannot be read. FilePropertyTests prints such a report.
        Assert.NotNull(layout.Summary);
        Assert.Null(layout.Summary.Author);
    }

    [Fact]
    public async Task AGroupNumberInTextIsLeftOutWhereNoRowsMakeAGroup()
    {
        byte[] report = Nested();
        foreach (string section in new[] { "Group header 0", "Group header 1", "Details", "Group footer 1", "Group footer 0" })
            report = ReportDocument.Open(report).InsertControl(new("", Section(Layout(report), section), "Text", "Number " + section, new(6400, 0, 3000, 240), "No. {Group Number} here"));
        var data = Rows(1);
        data["rows"] = new JsonArray();
        var (pages, _) = await Print(report, data);
        Assert.DoesNotContain("No. ", pages[0]);
    }

    [Fact]
    public async Task TheFieldsPrintInsideTextToo()
    {
        byte[] report = WithSelection(Nested(), "{customer.credit_limit} >= 1");
        report = ReportDocument.Open(report).InsertControl(new("", Section(Layout(report), "Page header"), "Text", "Caption", new(0, 0, 10000, 240),
            "Read {Data Date} at {Data Time} by {File Author} from {File Path and Name} of {File Creation Date} where {Record Selection Formula}."));
        foreach (string section in new[] { "Group header 0", "Group header 1" })
            report = ReportDocument.Open(report).InsertControl(new("", Section(Layout(report), section), "Text", "Number " + section, new(6400, 0, 3000, 240),
                "No. {Group Number} here"));
        var (pages, warnings) = await Print(report, Rows(1), FilePath);
        Assert.Empty(warnings);
        string text = string.Join("\n", pages);
        string created = Created.ToLocalTime().ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);
        Assert.Contains($"Read 02/29/2024 at 07:08:09 by Ada \"A\" & Co from {FilePath} of {created} where {{customer.credit_limit}} >= 1.", text);
        Assert.Equal("1 1 2 2 3 4 3 5 6", string.Join(" ", System.Text.RegularExpressions.Regex.Matches(text, @"No\. (\d+) here").Select(m => m.Groups[1].Value)));
    }

    [Fact]
    public async Task ADataDateTakesItsFormatAndItsConditions()
    {
        byte[] report = WithDataFields(Sample("GroupDrawingsNested.rpt"));
        FormatTarget Target(string source) => new("", Layout(report).Sections.SelectMany(s => s.Objects).Single(o => o.Binding == source).FormatIndex!.Value);
        Assert.Contains(ReportDocument.Open(report).InspectFormat(Target("Data Date")).Properties, e => e.Tab == "Date" && e.Key == "DateOrder");
        report = ReportDocument.Open(report).SetObjectFormat(new(Target("Data Time"), [new("SystemDefaults", "false"), new("TimeBase", "1"),
            new("HourSeparator", "."), new("MinuteSeparator", ".")]));
        report = ReportDocument.Open(report).SetObjectFormat(new(Target("Data Date"), [new("Suppress", Formula: "Year(CurrentFieldValue) = 2023", Syntax: "Crystal")]));
        foreach (var (year, shown) in new[] { ("2024", true), ("2023", false) })
        {
            var data = Rows(1);
            data["dataDate"] = year + "-02-28";
            var (pages, _) = await Print(report, data);
            Assert.Equal(shown, pages[0].Contains("2/28/" + year));
            Assert.Contains("7.08.09", pages[0]);
        }
        // The row preview in the designer uses the same values.
        var preview = ReportDocument.Open(report).PreviewRow("", """{"row":{"customer.tier":"A"},"dataDate":"2024-02-28","dataTime":"07:08:09"}""");
        var header = preview.Sections[Section(Layout(report), "Report header")].Objects;
        Assert.Equal(["2/28/2024", " 7.08.09"], header.Select(o => o.Text));
    }

    [Fact]
    public async Task ASubreportOpenedOnItsOwnKeepsTheMainReportsDataClock()
    {
        byte[] child = WithDataFields(Sample("GroupDrawingsNested.rpt"));
        var parent = ReportDocument.Open(Sample("GroupDrawingsNested.rpt"));
        byte[] report = parent.InsertControl(new("", Section(parent.Layout, "Report footer"), "Subreport", "Inner", new(0, 0, 10000, 580)) { Report = child, ReportName = "Inner.rpt" });
        var placed = Layout(report).Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Inner");
        var data = Rows(1);
        data["subreports"] = new JsonObject { ["Inner"] = Rows(1)["rows"]!.DeepClone() };
        Assert.Contains("2/29/2024", string.Join("\n", (await Print(report, data)).Pages));

        report = ReportDocument.Open(report).SetObjectFormat(new(new FormatTarget("", placed.FormatIndex!.Value), [new PropertyEdit("OnDemand", "true")]));
        using var input = JsonDocument.Parse(data.ToJsonString());
        var main = await PrintedReport.RenderAsync(report, input.RootElement);
        var link = Assert.Single(main.Links);
        var drilled = await SubreportPreview.RenderAsync(report, input.RootElement, [link.Target]);
        Assert.Contains("2/29/2024", Texts(drilled.Pdf)[0]);
        Assert.Contains("7:08:09AM", Texts(drilled.Pdf)[0]);
    }
}
