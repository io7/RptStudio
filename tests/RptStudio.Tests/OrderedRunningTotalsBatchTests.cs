using System.Globalization;
using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

// Shared acceptance test for Batch 2 (RM-8144, RM-8135, RM-8134):
// One grouped invoice/ledger report: confirm RM-8144 baseline is unchanged, reverse a database
// record sort, rename a running total used in a formatted field and verify every row and group
// reset, then verify in-use deletion refusal, edit, delete, and byte-identical open+save.
public sealed class OrderedRunningTotalsBatchTests
{
    private static byte[] LoadLedger() =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ledger", "Ledger.rpt"));

    private static JsonElement LoadLedgerRows() =>
        JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ledger", "LedgerRows.json")));

    [Fact]
    public async Task GroupedLedgerMatchesBaselineReversesSortRenamesFormattedTotalAndGuardsDelete()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "ledger");
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var original = LoadLedger();
            var rows = LoadLedgerRows();

            // 1. Baseline matches archived SAP output identically (RM-8144 unchanged).
            var baselinePrint = await PrintedReport.RenderAsync(original, rows);
            Assert.Empty(baselinePrint.Warnings);
            var expectedBaseline = File.ReadAllLines(Path.Combine(folder, "Ledger__LedgerRows.sap.txt"));
            Assert.Equal(expectedBaseline, RunningTotalPrintTests.Lines(baselinePrint.Pdf));
            Assert.Equal(original, ReportDocument.Open(original).SaveDesign(new()));

            // 2. Reverse the existing database record sort (Entry.EntryId: Ascending -> Descending).
            var doc = ReportDocument.Open(original);
            var sort = doc.Layout.RecordSorts!.Keys.Single(k => k.Kind == "Database" && k.CanEditDirection);
            Assert.Equal("Ascending", sort.Direction);
            var reversedBytes = doc.SaveDesign(new() { RecordSortOrders = { [sort.Id!] = "Descending" } });
            Assert.Equal(1, NativeReportFixture.Payload(original).Zip(NativeReportFixture.Payload(reversedBytes)).Count(p => p.First != p.Second));

            // 3. Attach conditional formatting referencing {#BranchSum} to a detail field, then rename BranchSum -> BranchTotal.
            var reversedDoc = ReportDocument.Open(reversedBytes);
            var amountObj = reversedDoc.Layout.Sections.SelectMany(s => s.Objects)
                .First(o => o.Binding == "Entry.Amount" && o.FormatIndex != null);
            var formattedBytes = reversedDoc.SetObjectFormat(new(new("", amountObj.FormatIndex!.Value), [
                new("FontColor", Formula: "If {#BranchSum} > 1500 Then crRed Else crBlack", Syntax: "Crystal")
            ]));
            var formattedDoc = ReportDocument.Open(formattedBytes);
            var renamedBytes = formattedDoc.SetRunningTotal(new("", "Rename", "BranchSum", NewName: "BranchTotal"));
            var renamedDoc = ReportDocument.Open(renamedBytes);

            // Verify renamed total is reflected in layout, placements, and formatting formula.
            Assert.Contains(renamedDoc.Layout.RunningTotals, t => t.Name == "BranchTotal");
            Assert.DoesNotContain(renamedDoc.Layout.RunningTotals, t => t.Name == "BranchSum");
            var formattedRule = renamedDoc.Layout.Sections.SelectMany(s => s.Objects)
                .First(o => o.Name == amountObj.Name).FormatRules!.Single(r => r.Property == "FontColor");
            Assert.Equal("If {#BranchTotal} > 1500 Then crRed Else crBlack", formattedRule.Formula);

            // Print reversed + renamed report and verify row order and branch reset totals.
            var printed = await PrintedReport.RenderAsync(renamedBytes, rows);
            Assert.Empty(printed.Warnings);
            var lines = RunningTotalPrintTests.Lines(printed.Pdf);
            int row6 = Array.FindIndex(lines, l => l.Contains(" 6 East Date ", StringComparison.Ordinal));
            int row4 = Array.FindIndex(lines, l => l.Contains(" 4 East apple ", StringComparison.Ordinal));
            Assert.True(row6 >= 0 && row4 > row6, "Descending EntryId prints row 6 before row 4 inside East.");
            // Page 1 footer running total changes because the first 25 rows of East are reversed,
            // while the East group footer running total after all 30 East rows remains 41,118.55 and resets cleanly at North.
            Assert.DoesNotContain(lines, l => l.Contains("34,453.47", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.Contains("41,118.55", StringComparison.Ordinal));

            // 4. Deleting BranchTotal while used by the conditional formatting formula fails with "Field is in use."
            var inUseError = Assert.Throws<ArgumentException>(() => renamedDoc.SetRunningTotal(new("", "Delete", "BranchTotal")));
            Assert.StartsWith("Field is in use.", inUseError.Message);

            // 5. Create, edit, delete a scratch total cleanly, and confirm open+save stays byte-identical.
            var withScratch = renamedDoc.InsertRunningTotal(new("", "ScratchCount", "Entry.Item", "Count", Reset: new(Group: 1)));
            var editedScratch = ReportDocument.Open(withScratch).SetRunningTotal(new("", "Edit", "ScratchCount",
                new NewRunningTotal("", "ScratchCount", "Entry.Item", "DistinctCount", Reset: new(Group: 1))));
            Assert.Equal("DistinctCount", ReportDocument.Open(editedScratch).Layout.RunningTotals.Single(t => t.Name == "ScratchCount").Function);
            var afterDelete = ReportDocument.Open(editedScratch).SetRunningTotal(new("", "Delete", "ScratchCount"));
            Assert.DoesNotContain(ReportDocument.Open(afterDelete).Layout.RunningTotals, t => t.Name == "ScratchCount");
            Assert.Equal(afterDelete, ReportDocument.Open(afterDelete).SaveDesign(new()));
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }
}
