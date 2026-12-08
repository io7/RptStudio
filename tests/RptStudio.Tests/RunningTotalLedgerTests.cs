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
    // No group or report footer prints: the last page footer still counts the suppressed records
    // after the last printed one, and with no Details at all it is still the final value.
    [InlineData("LedgerTailOnly", "LedgerRows.json")]
    [InlineData("LedgerHeadersOnly", "LedgerRows.json")]
    // An empty report footer prints after every record, suppressed ones included: the last page
    // footer counts them.
    [InlineData("LedgerHeadersEmptyFooter", "LedgerRows.json")]
    public async Task LedgerTotalsPrintAsTheRuntimePrintsThem(string variant, string rows)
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

    // Numbers that arrive as text, from JSON strings or from TEXT columns of a SQLite file, give
    // SP40's totals of the same numbers. The details print the text as it is, so only the
    // report-footer totals are compared.
    [Fact]
    public async Task NumbersStoredAsTextGiveTheRuntimesTotals()
    {
        var expected = Footer(File.ReadAllLines(Path.Combine(Folder, "Ledger__LedgerRows.sap.txt")));
        var rows = (JsonArray)Rows("LedgerRows.json").DeepClone();
        foreach (var row in rows.Cast<JsonObject>())
            foreach (string column in new[] { "Entry.Amount", "Entry.Units", "Entry.Price" })
                row[column] = ((double)row[column]!).ToString(CultureInfo.InvariantCulture);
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

/// <summary>The ledger variants SP40 printed, made with RptStudio's editing API from
/// <c>ledger/Ledger.rpt</c>.</summary>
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

    private static byte[] Empty(byte[] report, string section)
    {
        var doc = ReportDocument.Open(report);
        while (doc.Layout.Sections.Single(s => s.Name == section).Objects.FirstOrDefault() is { } item)
            doc = ReportDocument.Open(report = doc.DeleteControl(item.Id));
        return report;
    }

    private static byte[] Script(byte[] report, string kind, string text)
    {
        var doc = ReportDocument.Open(report);
        var slot = doc.Layout.Scripts.Single(s => s.Kind == kind);
        return doc.SetScript(new("", slot.Name, "Crystal", "Boolean", text) { Ordinal = slot.Ordinal, Kind = slot.Kind });
    }
}
