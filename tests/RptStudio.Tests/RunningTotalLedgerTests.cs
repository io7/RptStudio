using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Majorsilence.Crystal.Model;
using Microsoft.Data.Sqlite;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

/// <summary>
/// Running totals in io7's invented ledger report print as the Crystal runtime (SP40) prints them.
/// SP40 built <c>ledger/Ledger.rpt</c> from <c>src/RptStudio.Core/BlankReport.rpt</c> and an invented
/// Entry table: a group on Branch, a record sort on EntryId, a page-header formula that reads a
/// print-time variable, and running totals over a double, an 8-bit unsigned integer, a decimal and a
/// string column. RptStudio placed the totals in the group footer, the page footer and the report
/// footer. <c>LedgerRows.json</c> holds 100 invented rows in a shuffled order, so the printed order
/// differs from the data order and more than 64 rows print. Each <c>.sap.txt</c> holds the lines
/// SP40 printed for a variant (R-012 round 3 SP40 probe <c>sap_r012.py print</c>), read as
/// <see cref="RunningTotalPrintTests.Lines"/> reads ours.
/// </summary>
public sealed class RunningTotalLedgerTests : IDisposable
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "ledger");
    private readonly string temp = Directory.CreateTempSubdirectory("rptstudio-ledger-").FullName;

    public void Dispose() => Directory.Delete(temp, true);

    [Theory]
    // A page-footer total that resets per group beside a page-header formula that reads a print-time
    // variable; percentiles over 100 values; string totals over values that differ only by case;
    // totals over an 8-bit integer column. The report footer does not fit on page 4, so page 5
    // prints no record.
    [InlineData("Ledger", "LedgerRows.json")]
    // The same rows in reverse: the group and the record sort fix the printed order.
    [InlineData("Ledger", "LedgerRowsReversed.json")]
    // The last three printed records are suppressed: the last page footer still counts them.
    [InlineData("LedgerTailSuppressed", "LedgerRows.json")]
    // Details always suppressed: the page footers follow the group rows.
    [InlineData("LedgerDetailsSuppressed", "LedgerRows.json")]
    // Record selection, group selection, and a group selection on a group sum: the totals add only
    // the records that print.
    [InlineData("LedgerRecordSelection", "LedgerRows.json")]
    [InlineData("LedgerGroupSelection", "LedgerRows.json")]
    [InlineData("LedgerGroupSumSelection", "LedgerRows.json")]
    // No group or report footer prints after the last record: the last page footer shows the value
    // at the last printed record (97, without the suppressed records after it), and with no Details
    // at all the value at the last group header's record (76).
    [InlineData("LedgerTailOnly", "LedgerRows.json")]
    [InlineData("LedgerHeadersOnly", "LedgerRows.json")]
    // An empty report footer prints after every record, suppressed ones included: the last page
    // footer counts them.
    [InlineData("LedgerHeadersEmptyFooter", "LedgerRows.json")]
    public Task LedgerTotalsPrintAsTheRuntimePrintsThem(string variant, string rows) =>
        VerifyLedger(variant, rows);

    [Fact]
    public async Task ConcurrentPrintsKeepTheirOwnPageTotals()
    {
        // The same hundred rows produce five pages ending at record 100 in one job,
        // and one page whose footer stops at the last visible group header (76) in the other.
        await Task.WhenAll(
            Task.Run(() => VerifyLedger("Ledger", "LedgerRows.json")),
            Task.Run(() => VerifyLedger("LedgerHeadersOnly", "LedgerRows.json")));
    }

    private static async Task VerifyLedger(string variant, string rows)
    {
        var expected = File.ReadAllLines(Path.Combine(Folder, $"{variant}__{Path.GetFileNameWithoutExtension(rows)}.sap.txt"));
        var report = LedgerVariants.Make(variant, Ledger());
        var (printed, warnings) = await Print(report, JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, rows)))!);
        Assert.Empty(warnings);
        Assert.Equal(expected, printed);
    }

    // An on-demand subreport opened from the preview gets the pass. RptStudio prints a subreport's
    // page header once at its start and its page footer once at its end, so the child's lines are
    // SP40's lines of the same report printed as a main report without page numbers, page headers
    // and the page footers before the last page. That the totals agree is an inference: running
    // totals do not depend on pages, and SP40 does not export a subreport on its own ("Not
    // supported within subreports.", R-012 round 3 SP40 probe sap_r012.py subprint).
    [Fact]
    public async Task AnOnDemandSubreportPrintsItsTotalsAsTheReportPrintsThem()
    {
        byte[] ledger = Ledger();
        var doc = ReportDocument.Open(ledger);
        int footer = Section(doc, "Report footer");
        doc = ReportDocument.Open(doc.InsertControl(new("", footer, "Subreport", "LedgerChild", new ObjectBounds(0, 3660, 3000, 200)) { Report = ledger }));
        var placement = Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.Kind == "Subreport");
        byte[] template = doc.SetObjectFormat(new(new("", placement.FormatIndex!.Value), [new("OnDemand", "true")]));
        var rows = Rows("LedgerRows.json");
        var data = new JsonObject { ["rows"] = rows.DeepClone(), ["subreports"] = new JsonObject { ["LedgerChild"] = rows.DeepClone() } };
        var sap = File.ReadAllLines(Path.Combine(Folder, "Ledger__LedgerRows.sap.txt"));
        int last = Page(sap[^1]);
        var expected = sap.Where((line, i) => Page(line) == last || i + 1 < sap.Length && Page(sap[i + 1]) == Page(line))
            .Select(Text).Where(text => text != "[Head0]").ToArray();
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            var element = JsonSerializer.SerializeToElement(data);
            var main = await PrintedReport.RenderAsync(template, element);
            var child = await SubreportPreview.RenderAsync(template, element, [Assert.Single(main.Links).Target]);
            Assert.Empty(child.Warnings);
            Assert.Equal(expected, RunningTotalPrintTests.Lines(child.Pdf).Select(Text).Where(text => text != "[Head0]"));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // Numbers that arrive as text, from JSON strings or from TEXT columns of a SQLite file, plain or
    // with commas between groups of three digits ("1,846.96"), give SP40's totals of the same
    // numbers. The details print the text as it is, so only the report-footer totals are compared.
    [Theory]
    [InlineData("R")]
    [InlineData("#,##0.00")]
    public async Task NumbersStoredAsTextGiveTheRuntimesTotals(string format)
    {
        var expected = Footer(File.ReadAllLines(Path.Combine(Folder, "Ledger__LedgerRows.sap.txt")));
        var rows = (JsonArray)Rows("LedgerRows.json").DeepClone();
        foreach (var row in rows.Cast<JsonObject>())
            foreach (string column in new[] { "Entry.Amount", "Entry.Units", "Entry.Price" })
                row[column] = ((double)row[column]!).ToString(format, CultureInfo.InvariantCulture);
        var (text, textWarnings) = await Print(Ledger(), new JsonObject { ["rows"] = rows });
        Assert.Empty(textWarnings);
        Assert.Equal(expected, Footer(text));

        string database = Path.Combine(temp, "ledger.sqlite");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
        {
            db.Open();
            using var create = db.CreateCommand();
            create.CommandText = "CREATE TABLE Entry(EntryId INTEGER, Branch TEXT, Item TEXT, Amount TEXT, Units TEXT, Price TEXT)";
            create.ExecuteNonQuery();
            foreach (var row in rows.Cast<JsonObject>())
            {
                using var insert = db.CreateCommand();
                insert.CommandText = "INSERT INTO Entry VALUES ($id, $branch, $item, $amount, $units, $price)";
                insert.Parameters.AddWithValue("$id", (int)row["Entry.EntryId"]!);
                insert.Parameters.AddWithValue("$branch", (string)row["Entry.Branch"]!);
                insert.Parameters.AddWithValue("$item", (string)row["Entry.Item"]!);
                insert.Parameters.AddWithValue("$amount", (string)row["Entry.Amount"]!);
                insert.Parameters.AddWithValue("$units", (string)row["Entry.Units"]!);
                insert.Parameters.AddWithValue("$price", (string)row["Entry.Price"]!);
                insert.ExecuteNonQuery();
            }
        }
        var (stored, storedWarnings) = await Print(Ledger(), new JsonArray(), database);
        Assert.Empty(storedWarnings);
        Assert.Equal(expected, Footer(stored));
    }

    // The Ledger's DataSet columns are typed (Amount is a number), so a SQLite TEXT value must read
    // as one. A decimal comma ("832,23") does not: the preview stops and names the column.
    [Fact]
    public async Task TextThatIsNotANumberStopsTheSqlitePreview()
    {
        string database = Path.Combine(temp, "comma.sqlite");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
        {
            db.Open();
            using var create = db.CreateCommand();
            create.CommandText = "CREATE TABLE Entry(EntryId INTEGER, Branch TEXT, Item TEXT, Amount TEXT, Units TEXT, Price TEXT);" +
                                 "INSERT INTO Entry VALUES (37, 'North', 'Bolts', '832,23', '3', '1.50')";
            create.ExecuteNonQuery();
        }
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Print(Ledger(), new JsonArray(), database));
        Assert.Equal("The preview needs a number for 'Entry.Amount'.", error.Message);
    }

    // A total that meets a value no rule reads keeps the converter's expression and warns, and the
    // totals over other fields are still computed (review of PR #137 at a975b24, PM decision on M1
    // and M2). The amounts arrive as text, "1,846.96", and entry 37's as "832,23", where the comma
    // does not separate three digits. BranchSum, AllSum, AllCnt, AmountPct90 and AmountPct10 total
    // Entry.Amount: they warn and print the converter's expressions, which give main's (67f7d5b)
    // values for these rows (R-012 round 5 probe U-ledger-amount-one-unread), in PR #137's count
    // format (AllCnt 26, where 67f7d5b printed 26.00). The expressions read "832,23" as 83,223 and
    // show the next record's value in a page footer. Every other line is SP40's print of the
    // numbers (Ledger__LedgerRows.sap.txt), the Units, Price and Item totals among them.
    [Fact]
    public async Task AValueNoRuleReadsKeepsTheConvertersExpressionAndWarns()
    {
        var rows = (JsonArray)Rows("LedgerRows.json").DeepClone();
        foreach (var row in rows.Cast<JsonObject>())
            row["Entry.Amount"] = (int)row["Entry.EntryId"]! == 37 ? "832,23" : ((double)row["Entry.Amount"]!).ToString("#,##0.00", CultureInfo.InvariantCulture);
        var (lines, warnings) = await Print(Ledger(), new JsonObject { ["rows"] = rows });
        Assert.Equal(new[] { "BranchSum", "AllSum", "AllCnt", "AmountPct90", "AmountPct10" }
            .Select(name => $"#{name}: print preview cannot compute this running total from a value it cannot read or a formula that fails."), warnings);
        var converter = new Dictionary<string, string>
        {
            ["1 34,453.47 34,453.47 25"] = "1 35,745.58 35,745.58 26",
            ["2 22,314.79 63,433.34 50"] = "2 24,421.78 65,540.33 51",
            ["3 37 South Apple 832.23 7 82.17"] = "3 37 South Apple 832,23 7 82.17",
            ["3 24,151.68"] = "3 106,542.45",
            ["3 24,151.68 94,370.24 75"] = "3 1,124.91 177,885.92 76",
            ["4 33,892.39 128,262.63 100"] = "4 33,892.39 210,653.40 100",
            ["5 Amount Pct90 2,270.90"] = "5 Amount Pct90 210,653.40",
            ["5 Amount Pct10 228.91"] = "5 Amount Pct10 210,653.40",
            ["5 33,892.39 128,262.63 100"] = "5 33,892.39 210,653.40 100",
        };
        var sap = File.ReadAllLines(Path.Combine(Folder, "Ledger__LedgerRows.sap.txt"));
        Assert.All(converter.Keys, line => Assert.Single(sap, line));
        Assert.Equal(sap.Select(line => converter.GetValueOrDefault(line, line)), lines);
    }

    // The variable pass keeps its page-header values beside page-footer running totals, whose
    // marks ride on the same tooltips. A Details formula counts the printed records in the shared
    // variable that the ledger's page-header formula prints. The page headers print the same with
    // the page-footer totals as without them, as on main (review of PR #137 at a975b24, M3, probe
    // P1). RptStudio made both reports with its editing API; SP40 printed neither.
    [Fact]
    public async Task PageHeaderVariablesPrintTheSameBesidePageFooterTotals()
    {
        byte[] counting = LedgerVariants.CountingDetails(Ledger());
        byte[] withoutTotals = LedgerVariants.Empty(counting, "Page footer");
        Assert.NotEmpty(ReportDocument.Open(counting).Layout.Sections.Single(s => s.Name == "Page footer").Objects);
        var data = new JsonObject { ["rows"] = Rows("LedgerRows.json").DeepClone() };
        var (with, withWarnings) = await Print(counting, data);
        var (without, withoutWarnings) = await Print(withoutTotals, data);
        Assert.Empty(withWarnings);
        Assert.Empty(withoutWarnings);
        static string[] Headers(string[] lines) => lines.Where(line => line.Contains("[Head", StringComparison.Ordinal)).ToArray();
        Assert.Equal(new[] { "1 [Head0]", "2 [Head26]", "3 [Head51]", "4 [Head75]", "5 [Head100]" }, Headers(without));
        Assert.Equal(Headers(without), Headers(with));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    public async Task ReportFooterBreaksOnceAfterTheLastLedgerEntry(bool empty, bool formula, bool newPage)
    {
        // Local pagination controls from the N-4 ledger variants. No SP40 measurements.
        byte[] report = LedgerVariants.FooterPage(Ledger(), empty, formula, newPage);
        var (lines, warnings) = await Print(report, new JsonObject { ["rows"] = Rows("LedgerRows.json").DeepClone() });
        Assert.Empty(warnings);
        int last = newPage ? 5 : 4;
        Assert.Equal(last, lines.Max(Page));
        Assert.Equal(Enumerable.Range(1, last), lines.Where(l => Text(l) == "[Head0]").Select(Page));
        Assert.Contains(lines, l => Page(l) == 4 && Text(l).StartsWith("100 West ", StringComparison.Ordinal));
        const string totals = "33,892.39 128,262.63 100";
        Assert.Contains($"4 {totals}", lines);
        Assert.Contains($"{last} {totals}", lines);
        if (empty && newPage)
            Assert.Equal(new[] { "5 [Head0]", $"5 {totals}" }, lines.Where(l => Page(l) == 5));
        if (!empty) Assert.Contains("5 Units Sum 630.00", lines);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AnExplicitBreakStillSeparatesAFooterThatWouldFit(bool empty, bool formula)
    {
        var data = new JsonObject { ["rows"] = new JsonArray(Rows("LedgerRows.json")[0]!.DeepClone()) };
        var (without, beforeWarnings) = await Print(LedgerVariants.FooterPage(Ledger(), empty, formula, false), data);
        var (with, afterWarnings) = await Print(LedgerVariants.FooterPage(Ledger(), empty, formula, true), data);
        Assert.Empty(beforeWarnings);
        Assert.Empty(afterWarnings);
        Assert.Equal(1, without.Max(Page));
        Assert.Equal(2, with.Max(Page));
        Assert.Equal(2, with.Count(l => Text(l) == "[Head0]"));
        Assert.Contains("1 " + Text(without[^1]), with);
        Assert.Equal("2 " + Text(without[^1]), with[^1]);
        Assert.Equal(Footer(without).Select(Text), Footer(with).Select(Text));
        Assert.All(Footer(with), line => Assert.Equal(2, Page(line)));
    }

    [Theory]
    [InlineData("Ledger", "LedgerRowsReversed.json")]
    [InlineData("LedgerRecordSelection", "LedgerRows.json")]
    [InlineData("LedgerGroupSelection", "LedgerRows.json")]
    [InlineData("LedgerGroupSumSelection", "LedgerRows.json")]
    public async Task OnlyTheLastSelectedGroupStartsTheReportFooterPage(string variant, string file)
    {
        byte[] report = LedgerVariants.Make(variant, Ledger());
        var data = new JsonObject { ["rows"] = Rows(file).DeepClone() };
        var (before, originalWarnings) = await Print(LedgerVariants.FooterPage(report, true, false, false), data);
        var (after, warnings) = await Print(LedgerVariants.FooterPage(report, true, false, true), data);
        Assert.Empty(originalWarnings);
        Assert.Empty(warnings);
        int last = before.Max(Page) + 1;
        Assert.Equal(before, after.Where(l => Page(l) < last));
        Assert.Equal(new[] { $"{last} [Head0]", $"{last} {Text(before[^1])}" }, after.Where(l => Page(l) >= last));
    }

    [Fact]
    public async Task AnEmptyLedgerKeepsTheExplicitReportFooterBreak()
    {
        byte[] report = LedgerVariants.FooterPage(Ledger(), true, false, true);
        var (lines, warnings) = await Print(report, new JsonObject { ["rows"] = new JsonArray() });
        Assert.Empty(warnings);
        Assert.Equal(2, lines.Max(Page));
        Assert.Contains("1 Ledger", lines);
        Assert.Contains("2 0", lines);
    }

    [Fact]
    public async Task AVisibleGroupFooterStaysWithTheEntriesAndOnlyTheReportTotalsMove()
    {
        var doc = ReportDocument.Open(Ledger());
        var report = doc.SetObjectFormat(new(new("", Section: Section(doc, "Report footer")), [new("NewPageBefore", "true")]));
        var data = new JsonObject { ["rows"] = Rows("LedgerRows.json").DeepClone() };
        var (before, originalWarnings) = await Print(Ledger(), data);
        var (after, warnings) = await Print(report, data);
        Assert.Empty(originalWarnings);
        Assert.Empty(warnings);
        // In this input the report footer already moves to page five on its own.
        Assert.Equal(5, before.Max(Page));
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task AGroupEndBreakAlreadyStartsTheReportFooterPage()
    {
        var doc = ReportDocument.Open(Ledger());
        var grouped = doc.SetObjectFormat(new(new("", Section: Section(doc, "Group footer 0")), [new("NewPageAfter", "true")]));
        doc = ReportDocument.Open(grouped);
        var both = doc.SetObjectFormat(new(new("", Section: Section(doc, "Report footer")), [new("NewPageBefore", "true")]));
        var data = new JsonObject { ["rows"] = new JsonArray(Rows("LedgerRows.json")[0]!.DeepClone()) };
        var (before, firstWarnings) = await Print(grouped, data);
        var (after, warnings) = await Print(both, data);
        Assert.Empty(firstWarnings);
        Assert.Empty(warnings);
        Assert.Equal(2, before.Max(Page));
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task AConditionalFooterBreakCanStayOnTheLastRecordPage()
    {
        var original = LedgerVariants.FooterPage(Ledger(), false, false, false);
        var doc = ReportDocument.Open(original);
        var conditional = doc.SetObjectFormat(new(new("", Section: Section(doc, "Report footer")),
            [new("NewPageBefore", Formula: "{Entry.EntryId} < 0", Syntax: "Crystal")]));
        var data = new JsonObject { ["rows"] = new JsonArray(Rows("LedgerRows.json")[0]!.DeepClone()) };
        var (before, firstWarnings) = await Print(original, data);
        var (after, warnings) = await Print(conditional, data);
        Assert.Empty(firstWarnings);
        Assert.Empty(warnings);
        Assert.Equal(1, before.Max(Page));
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task AHiddenReportFooterDoesNotEndTheLastGroupEarly()
    {
        var doc = ReportDocument.Open(LedgerVariants.FooterPage(Ledger(), false, false, true));
        var report = doc.SetObjectFormat(new(new("", Section: Section(doc, "Report footer")),
            [new("SectionSuppress", Formula: "true", Syntax: "Crystal")]));
        var data = new JsonObject { ["rows"] = new JsonArray(Rows("LedgerRows.json")[0]!.DeepClone()) };
        var (lines, warnings) = await Print(report, data);
        Assert.Empty(warnings);
        Assert.Equal(1, lines.Max(Page));
        Assert.Empty(Footer(lines));
        Assert.Equal("1 832.23 832.23 1", lines[^1]);
    }

    // A running total placed nowhere, in a report with no group and no object (so no data region),
    // computes nothing and warns of nothing. SP40 built LedgerFlat.rpt from the blank report and the
    // invented Entry table with one running total (R-012 round 3 SP40 probe sap_r012.py flat).
    [Fact]
    public async Task AnUnplacedTotalWithoutADataRegionPrintsWithoutWarnings()
    {
        byte[] report = File.ReadAllBytes(Path.Combine(Folder, "LedgerFlat.rpt"));
        Assert.Single(ReportDocument.Open(report).Layout.RunningTotalDefinitions);
        var (_, warnings) = await Print(report, new JsonObject { ["rows"] = Rows("LedgerRows.json").DeepClone() });
        Assert.Empty(warnings);
    }

    // The report-footer lines: each total beside its label.
    private static string[] Footer(IEnumerable<string> lines) => lines
        .Where(line => line.Split(' ') is [_, "Units" or "Amount" or "Price" or "Item", ..]).ToArray();

    private static int Page(string line) => int.Parse(line[..line.IndexOf(' ')], CultureInfo.InvariantCulture);

    private static string Text(string line) => line[(line.IndexOf(' ') + 1)..];

    private static byte[] Ledger() => File.ReadAllBytes(Path.Combine(Folder, "Ledger.rpt"));

    private static JsonNode Rows(string name) => JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, name)))!["rows"]!;

    private static int Section(ReportDocument doc, string name) =>
        doc.Layout.Sections.Select((s, i) => (s, i)).Single(p => p.s.Name == name).i;

    // SP40 printed in en-US; the values the tests assert are that culture's text.
    private static async Task<(string[] Lines, IReadOnlyList<string> Warnings)> Print(byte[] report, JsonNode data, string? sqlite = null)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data), sqlitePath: sqlite);
            return (RunningTotalPrintTests.Lines(result.Pdf), result.Warnings);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}

/// <summary>The ledger variants SP40 printed (<see cref="Make"/>), and one it did not
/// (<see cref="CountingDetails"/>), made with RptStudio's editing API from <c>ledger/Ledger.rpt</c>.</summary>
internal static class LedgerVariants
{
    internal static byte[] Make(string name, byte[] ledger) => name switch
    {
        "Ledger" => ledger,
        // The West branch prints last and holds the highest EntryIds.
        "LedgerTailSuppressed" => Format(ledger, "Details", new("SectionSuppress", Formula: "{Entry.EntryId} > 97", Syntax: "Crystal")),
        "LedgerDetailsSuppressed" => Format(ledger, "Details", new("SectionSuppress", "true")),
        "LedgerRecordSelection" => Script(ledger, "Record selection", "{Entry.Units} <> 3"),
        "LedgerGroupSelection" => Script(ledger, "Group selection", "{Entry.Branch} <> \"North\""),
        "LedgerGroupSumSelection" => Script(ledger, "Group selection", "Sum({Entry.Amount}, {Entry.Branch}) > 30000"),
        // Without group and report footers, the last printed record is the last page's last item.
        "LedgerTailOnly" => Format(Format(Format(ledger, "Details", new("SectionSuppress", Formula: "{Entry.EntryId} > 97", Syntax: "Crystal")),
            "Group footer 0", new("SectionSuppress", "true")), "Report footer", new("SectionSuppress", "true")),
        "LedgerHeadersOnly" => Format(Format(Format(ledger, "Details", new("SectionSuppress", "true")),
            "Group footer 0", new("SectionSuppress", "true")), "Report footer", new("SectionSuppress", "true")),
        // An empty report footer still prints after every record. One page, so the empty section's
        // height does not move a page break.
        "LedgerHeadersEmptyFooter" => Empty(Format(Format(ledger, "Details", new("SectionSuppress", "true")),
            "Group footer 0", new("SectionSuppress", "true")), "Report footer"),
        _ => throw new ArgumentException(name)
    };

    private static byte[] Format(byte[] report, string section, PropertyEdit edit)
    {
        var doc = ReportDocument.Open(report);
        int index = doc.Layout.Sections.Select((s, i) => (s, i)).Single(p => p.s.Name == section).i;
        return doc.SetObjectFormat(new(new("", Section: index), [edit]));
    }

    internal static byte[] FooterPage(byte[] report, bool empty, bool formula, bool newPage)
    {
        report = Format(report, "Group footer 0", new("SectionSuppress", "true"));
        if (empty) report = Empty(report, "Report footer");
        if (newPage) report = Format(report, "Report footer", new("NewPageBefore", "true"));
        if (formula) report = Format(report, "Report footer", new("SectionSuppress", Formula: "false", Syntax: "Crystal"));
        return report;
    }

    // The section without its objects.
    internal static byte[] Empty(byte[] report, string section)
    {
        var doc = ReportDocument.Open(report);
        while (doc.Layout.Sections.Single(s => s.Name == section).Objects.FirstOrDefault() is { } item)
            doc = ReportDocument.Open(report = doc.DeleteControl(item.Id));
        return report;
    }

    // Not printed by SP40: Details also print a formula that adds 1 to the shared variable the
    // page-header formula reads, so each page header shows the records printed before it.
    internal static byte[] CountingDetails(byte[] ledger)
    {
        var doc = ReportDocument.Open(ReportDocument.Open(ledger).SetScript(new("", "Bump", "Crystal", "Auto", "WhilePrintingRecords; Shared NumberVar n := n + 1")));
        int details = doc.Layout.Sections.Select((s, i) => (s, i)).Single(p => p.s.Name == "Details").i;
        int right = doc.Layout.Sections[details].Objects.Max(o => o.Bounds.Left + o.Bounds.Width);
        int left = Math.Min(right + 100, doc.Layout.WidthTwips - 700);
        return doc.InsertControl(new("", details, "Field", "BumpField", new ObjectBounds(left, 0, 600, 200)) { BindingKind = "Formula", Binding = "@Bump" });
    }

    private static byte[] Script(byte[] report, string kind, string text)
    {
        var doc = ReportDocument.Open(report);
        var slot = doc.Layout.Scripts.Single(s => s.Kind == kind);
        return doc.SetScript(new("", slot.Name, "Crystal", "Boolean", text) { Ordinal = slot.Ordinal, Kind = slot.Kind });
    }
}
