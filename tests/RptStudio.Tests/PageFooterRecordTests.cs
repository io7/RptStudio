using System.Globalization;
using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace RptStudio.Tests;

// A page footer that holds a field prints on every page, with the record of the last section
// printed on that page. SP40 shows this for a field in the page footer over an overflow
// (pf_overflow.pdf, review-135-8c27f9e/sap-parity/sap: page 1 ends with row 57 and prints its
// 570.50) and over a New Page After on the details (pf_field.pdf). Groups, New Page settings on
// other sections and several report footers have no SP40 print; the same rule gives their values.
public sealed class PageFooterRecordTests
{
    private const string Label = "FootLabel", Closing = "ClosingLabel";

    public static TheoryData<string, int, string, string, string?> Breaks()
    {
        var cases = new TheoryData<string, int, string, string, string?>();
        foreach (string footer in new[] { "field", "total", "colour" })
            foreach (int groups in new[] { 0, 1, 2 })
            {
                cases.Add(footer, groups, "Report header", "NewPageAfter", null);
                cases.Add(footer, groups, "Report footer", "NewPageBefore", null);
                cases.Add(footer, groups, "Report footer", "NewPageBefore", "PageNumber < 9");
                cases.Add(footer, groups, "Details", "NewPageAfter", "{customer.credit_limit} = 40");
                cases.Add(footer, groups, "Details", "NewPageBefore", "{customer.credit_limit} = 40");
                if (groups == 0) continue;
                cases.Add(footer, groups, "Group footer 0", "NewPageAfter", null);
                cases.Add(footer, groups, "Group footer 0", "NewPageAfter", "Not OnLastRecord");
                cases.Add(footer, groups, "Group header 0", "NewPageBefore", "Not OnFirstRecord");
            }
        return cases;
    }

    [Theory]
    [MemberData(nameof(Breaks))]
    public async Task EveryPagePrintsItsFooterWithItsLastRecord(string footer, int groups, string section, string property, string? formula)
    {
        byte[] report = Report(footer, groups);
        // A report header without objects takes no page of its own.
        if (section == "Report header")
            report = ReportDocument.Open(report).InsertControl(new("", Section(report, section), "Text", "Cover", new(0, 0, 3000, 200), "Cover"));
        await Check(Break(report, section, property, formula), footer, Rows(9), atLeast: 2);
    }

    [Theory]
    [InlineData("field")]
    [InlineData("total")]
    [InlineData("colour")]
    public async Task ABreakAfterTheGroupsAndOneBeforeTheReportFooterKeepBothFooters(string footer)
    {
        byte[] report = Break(Report(footer, 1), "Group footer 0", "NewPageAfter", "Not OnLastRecord");
        await Check(Break(report, "Report footer", "NewPageBefore", null), footer, Rows(9), atLeast: 3);
    }

    [Theory]
    // A total of all records, 450 for nine rows, is the same on every page. The label and the total
    // then print although no other page has the same last record.
    [InlineData("Sum({customer.credit_limit})", "450.00", "450.00")]
    // The last record and the number of the page itself.
    [InlineData("{customer.credit_limit} * 1000 + PageNumber", "40,001.00", "90,002.00")]
    public async Task ABreakKeepsAFooterWithAFormulaThatIsKnownForItsPage(string formula, string first, string second)
    {
        byte[] report = ReportDocument.Open(Report("label", 0)).SetScript(new("", "FootValue", "Crystal", "Number", formula));
        report = ReportDocument.Open(report).InsertControl(new("", Section(report, "Page footer"), "Field", "FootAmount", new(8000, 0, 2400, 200))
            { BindingKind = "Formula", Binding = "@FootValue" });
        report = Break(report, "Details", "NewPageAfter", "{customer.credit_limit} = 40");
        report = Break(report, "Report footer", "NewPageBefore", "PageNumber < 2");
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, Rows(9))).Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        string[] shown = pdf.GetPages().Select(page =>
        {
            var words = page.GetWords().ToArray();
            var label = Assert.Single(words, w => w.Text == Label);
            return words.Single(w => w != label && Math.Abs(w.Letters[0].StartBaseLine.Y - label.Letters[0].StartBaseLine.Y) < 2).Text;
        }).ToArray();
        Assert.Equal([first, second], shown);
    }

    [Theory]
    [InlineData("field", 0)]
    [InlineData("field", 1)]
    [InlineData("total", 0)]
    [InlineData("colour", 0)]
    public async Task AFooterAtAnOverflowShowsTheLastRowOfItsPage(string footer, int groups)
    {
        // The last row moves from the first page to the second and on, with the report footer.
        foreach (int count in new[] { 55, 56, 57, 58, 59, 70, 125 })
            await Check(Report(footer, groups), footer, Rows(count), atLeast: 1);
    }

    private static async Task Check(byte[] report, string footer, JsonElement rows, int atLeast)
    {
        var printed = await PrintedReport.RenderAsync(report, rows);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.True(pdf.NumberOfPages >= atLeast, $"{pdf.NumberOfPages} pages");
        int last = 0, seen = 0;
        foreach (var page in pdf.GetPages())
        {
            var words = page.GetWords().ToArray();
            var records = words.Where(w => w.Text.StartsWith("Row", StringComparison.Ordinal)).Select(w => int.Parse(w.Text.AsSpan(3), CultureInfo.InvariantCulture)).ToArray();
            seen += records.Length;
            if (records.Length > 0) last = records.Max();
            var label = Assert.Single(words, w => w.Text == Label);
            var amounts = words.Where(w => w.Text != Label && Math.Abs(w.Letters[0].StartBaseLine.Y - label.Letters[0].StartBaseLine.Y) < 2).ToArray();
            // The page of the report header comes before the first record. A running total is blank until
            // a number contributes, and a field reads record 1.
            if (footer == "total" && last == 0)
            {
                Assert.Empty(amounts);
                continue;
            }
            int record = Math.Max(last, 1);
            var amount = Assert.Single(amounts);
            Assert.Equal(footer == "total" ? record * (record + 1) * 5 : record * 10, double.Parse(amount.Text, NumberStyles.Number, CultureInfo.InvariantCulture));
            if (footer == "colour") Assert.Equal(record % 2 == 0 ? (1, 0, 0) : (0, 0, 1), Colour(amount));
        }
        Assert.Equal(rows.GetArrayLength(), seen);
        Assert.Contains(pdf.GetPage(pdf.NumberOfPages).GetWords(), w => w.Text == Closing);
    }

    private static (double, double, double) Colour(Word word)
    {
        var (r, g, b) = word.Letters[0].Color!.ToRGBValues();
        return (Math.Round((double)r), Math.Round((double)g), Math.Round((double)b));
    }

    private static int Section(byte[] report, string name) =>
        ReportDocument.Open(report).Layout.Sections.ToList().FindIndex(s => s.Name == name);

    private static byte[] Break(byte[] report, string section, string property, string? formula) =>
        ReportDocument.Open(report).SetObjectFormat(new(new FormatTarget("", Section: Section(report, section)),
            [formula == null ? new PropertyEdit(property, "true") : new PropertyEdit(property, Formula: formula, Syntax: "Crystal")]));

    // Rows in the details, a label and an amount in the page footer, a label in the report footer.
    private static byte[] Report(string footer, int groups)
    {
        byte[] report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        if (groups > 0) report = ReportDocument.Open(report).InsertGroup(new("", "customer.tier", "Ascending"));
        if (groups > 1) report = ReportDocument.Open(report).InsertGroup(new("", "customer.account_code", "Ascending"));
        report = ReportDocument.Open(report).InsertControl(new("", Section(report, "Report footer"), "Text", Closing, new(0, 0, 3000, 200), Closing));
        int band = Section(report, "Page footer");
        report = ReportDocument.Open(report).InsertControl(new("", band, "Text", Label, new(0, 0, 3000, 200), Label));
        if (footer == "label") return report;
        if (footer == "total")
        {
            report = ReportDocument.Open(report).InsertRunningTotal(new("", "PageSum", "customer.credit_limit", "Sum"));
            return ReportDocument.Open(report).InsertControl(new("", band, "Field", "FootAmount", new(8000, 0, 2400, 200)) { BindingKind = "Running total", Binding = "#PageSum" });
        }
        report = ReportDocument.Open(report).InsertControl(new("", band, "Field", "FootAmount", new(8000, 0, 2400, 200)) { Binding = "customer.credit_limit" });
        if (footer != "colour") return report;
        var doc = ReportDocument.Open(report);
        var amount = doc.Layout.Sections[band].Objects.Single(o => o.Name == "FootAmount");
        return doc.SetObjectFormat(new(new FormatTarget("", amount.FormatIndex!.Value),
            [new PropertyEdit("FontColor", Formula: "WhilePrintingRecords; if {customer.credit_limit} mod 20 = 0 then crRed else crBlue", Syntax: "Crystal")]));
    }

    private static JsonElement Rows(int count) => JsonSerializer.SerializeToElement(Enumerable.Range(1, count).Select(i => new Dictionary<string, object?>
    {
        ["customer.name"] = $"Row{i}", ["customer.account_code"] = $"A{(i - 1) / 2:000}", ["customer.tier"] = i <= 5 ? "A" : "B", ["customer.credit_limit"] = i * 10m
    }));
}
