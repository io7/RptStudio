using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

// Page breaks around a hidden record and at both ends of the report, as licensed SAP SP40 prints them. Each case is
// BasicSyntax.rpt with a floating "$" and One symbol per page on DetCreditLimit, the given section edits and the rows
// R1..Rn (account codes A1..An), all in tier A or, grouped on tier, in tiers A, A, B, B, C, C. Its report header and
// report footer are empty and 600 twips tall. The expected text is SAP SP40's PDF of the same design, read as
// OneCurrencySymbolPerPageTests.PrintedRows reads it: rows by " | ", pages by " || ". The page kinds are E (nothing
// printed), H (the page header only) and R (rows). The SAP SP40 file of each case is named next to it, under
// /home/thirdeye/pm-handoffs/rptstudio/evidence/.
public sealed class SectionPageBreakParityTests
{
    private static readonly byte[] Sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private static readonly string[] Amounts = ["100.50", "200.25", "300.75", "400.00", "500.00", "600.00"];

    // A record that its Suppress formula hides still breaks the page after it when its New Page After formula is
    // true. A record that prints keeps its break, and a hidden record's break right after another starts no page.
    [Theory]
    // review-135-fc6abb3/sap-parity/new/sap/secsup_npa_self.pdf
    [InlineData("npaf:A2,hide:A2", 4, "R1: $100.50 100.50 || R3: $300.75 300.75 | R4: 400.00 400.00", "RR")]
    // review-135-8c27f9e/sap-parity/sap/sec_suppress_p2.pdf: the break after the printed R2 stays where it is.
    [InlineData("npaf:A2,hide:A3", 4, "R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00", "RR")]
    // As review-135-fc6abb3/sap-parity/new/sap/det_npa_static_secsup.pdf, where the hidden R2's stored New Page
    // After, right after R1's, starts no page, and R2 uses up the symbol of page 2 (R3 prints 300.75): a formula
    // true on R1 and on the hidden R2 breaks once.
    [InlineData("npaf:A1|A2,hide:A2", 4, "R1: $100.50 100.50 || R3: 300.75 300.75 | R4: 400.00 400.00", "RR")]
    public async Task AHiddenRecordsNewPageAfterBreaksThePage(string design, int count, string sapRows, string sapPages) =>
        await AssertPrints(design, count, sapRows, sapPages);

    // A New Page After on the last record or on the last group footer puts the report footer on a page of its own,
    // under the page header, also when the footer holds nothing. A formula that is false on the last record does not.
    [Theory]
    // review-135-fc6abb3/sap-parity/new/sap/det_npa_static_secsup.pdf: a stored New Page After on Details.
    [InlineData("npa,hide:A2", 4, "R1: $100.50 100.50 || R3: 300.75 300.75 || R4: $400.00 400.00 || ", "RRRH")]
    // review-135-fc6abb3/sap-parity/new/sap/grp_gfnpa_secsup.pdf: a stored New Page After on the group footer.
    [InlineData("group,gfnpa,hide:A3", 5, "R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00 || ", "RRRH")]
    // review-135-a751a4c/range-diff-correctness/sap/gfsup_gfnpa_hide_first_b.pdf: the group footer is suppressed.
    [InlineData("group,gfsup,gfnpa,hide:A3", 6, "R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00 | R6: 600.00 600.00 || ", "RRRH")]
    // review-135-fc6abb3/verify-sap-parity-1/sap/v_gffml_secsup.pdf: "Not OnLastRecord" adds no page.
    [InlineData("group,gfnpaf,hide:A3", 6, "R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00 | R6: 600.00 600.00", "RRR")]
    // Inferred from two SAP SP40 files: review-135-8c27f9e/sap-parity/sap/rf_p2.pdf (a New Page After formula true on
    // the last record starts the report footer's page) and det_npa_static_secsup.pdf above (an empty footer gets it).
    [InlineData("npaf:A4", 4, "R1: $100.50 100.50 | R2: 200.25 200.25 | R3: 300.75 300.75 | R4: 400.00 400.00 || ", "RH")]
    public async Task AFinalNewPageAfterPrintsTheReportFooterOnAPageOfItsOwn(string design, int count, string sapRows, string sapPages) =>
        await AssertPrints(design, count, sapRows, sapPages);

    // A stored New Page Before on the first section after the report header leaves the report header alone on
    // page 1, without the page header. A New Page Before formula that is false on the first group does not.
    [Theory]
    // review-135-fc6abb3/sap-parity/new/sap/grp_ghnpb_secsup.pdf
    [InlineData("group,ghnpb,hide:A3", 5, " || R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00", "ERRR")]
    // R-002/round5/ghsup/sap/ghsup_npb_hide_first_b.pdf: the group header is suppressed.
    [InlineData("group,ghsup,ghnpb,hide:A3", 5, " || R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00", "ERRR")]
    // review-135-a751a4c/sap-parity/limits/sap/dx_detnpb_nohide.pdf: a stored New Page Before on Details, no group.
    [InlineData("npb", 4, " || R1: $100.50 100.50 || R2: $200.25 200.25 || R3: $300.75 300.75 || R4: $400.00 400.00", "ERRRR")]
    // review-135-fc6abb3/verify-sap-parity-1/sap/v_ghfml_secsup.pdf: the formula {customer.tier} <> "A".
    [InlineData("group,ghnpbf,hide:A3", 6, "R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00 | R6: 600.00 600.00", "RRR")]
    public async Task AFirstNewPageBeforeLeavesTheReportHeaderAloneOnPageOne(string design, int count, string sapRows, string sapPages) =>
        await AssertPrints(design, count, sapRows, sapPages);

    // Not SAP SP40's output, which was not measured: with no record, no group header or record starts a page, and the
    // report prints on one page, as it did before the report header's page was added.
    [Fact]
    public async Task WithoutRecordsTheFirstNewPageBeforeBreaksNothing()
    {
        var printed = await Print("group,ghnpb", 0);
        Assert.Empty(printed.Warnings);
        Assert.Equal("H", Kinds(printed.Pdf));
    }

    private static async Task AssertPrints(string design, int count, string sapRows, string sapPages)
    {
        var printed = await Print(design, count);
        Assert.Empty(printed.Warnings);
        Assert.Equal(sapRows, OneCurrencySymbolPerPageTests.PrintedRows(printed.Pdf));
        Assert.Equal(sapPages, Kinds(printed.Pdf));
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        Assert.Equal(sapRows.Count(c => c == '$'), pdf.GetPages().Sum(page => page.Letters.Count(l => l.Value == "$")));
    }

    // E: no letter on the page; H: letters, but no row; R: at least one row.
    private static string Kinds(byte[] pdf) => string.Concat(OneCurrencySymbolPerPageTests.Lines(pdf).Select(page =>
        page.Count == 0 ? 'E' : page.Any(line => line.Text.Length > 1 && line.Text[0] == 'R' && char.IsDigit(line.Text[1])) ? 'R' : 'H'));

    // Section edits, comma separated: group (on tier, with no group name field and a 300-twip footer, as in the SAP
    // probes), npa (stored New Page After on Details), npb (stored New Page Before on Details), npaf:A1|A2 (New Page
    // After formula, true for these account codes), hide:A2 (Details Suppress formula, true for that account code),
    // gfnpa, gfnpaf ("Not OnLastRecord"), gfsup (on the group footer), ghnpb, ghnpbf ({customer.tier} <> "A"), ghsup.
    private static async Task<PrintedReport> Print(string design, int count)
    {
        var doc = ReportDocument.Open(Sample);
        int field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetCreditLimit").FormatIndex!.Value;
        byte[] bytes = doc.SetObjectFormat(new(new("", field), [new("SystemDefaults", "false"), new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"), new("CurrencyPosition", "0"), new("OneCurrencySymbolPerPage", "true")]));
        var edits = design.Split(',');
        bool grouped = edits.Contains("group");
        if (grouped)
        {
            bytes = ReportDocument.Open(bytes).InsertGroup(new NewGroup("", "customer.tier", "Ascending"));
            doc = ReportDocument.Open(bytes);
            bytes = doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "GroupName1").Id);
            doc = ReportDocument.Open(bytes);
            doc = ReportDocument.Open(doc.InsertControl(new("", SectionIndex(doc, "Group footer"), "Box", "Spacer", new(0, 0, 100, 300))));
            bytes = doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Spacer").Id);
        }
        foreach (string edit in edits.Where(e => e != "group"))
        {
            string[] parts = edit.Split(':');
            string Codes() => string.Join(" Or ", parts[1].Split('|').Select(code => $"{{customer.account_code}} = \"{code}\""));
            var (section, change) = parts[0] switch
            {
                "npa" => ("Details", new PropertyEdit("NewPageAfter", "true")),
                "npb" => ("Details", new PropertyEdit("NewPageBefore", "true")),
                "npaf" => ("Details", new PropertyEdit("NewPageAfter", Formula: Codes(), Syntax: "Crystal")),
                "hide" => ("Details", new PropertyEdit("SectionSuppress", Value: "false", Formula: Codes(), Syntax: "Crystal")),
                "gfnpa" => ("Group footer", new PropertyEdit("NewPageAfter", "true")),
                "gfnpaf" => ("Group footer", new PropertyEdit("NewPageAfter", Formula: "Not OnLastRecord", Syntax: "Crystal")),
                "gfsup" => ("Group footer", new PropertyEdit("SectionSuppress", "true")),
                "ghnpb" => ("Group header", new PropertyEdit("NewPageBefore", "true")),
                "ghnpbf" => ("Group header", new PropertyEdit("NewPageBefore", Formula: "{customer.tier} <> \"A\"", Syntax: "Crystal")),
                "ghsup" => ("Group header", new PropertyEdit("SectionSuppress", "true")),
                _ => throw new ArgumentException(edit)
            };
            doc = ReportDocument.Open(bytes);
            bytes = doc.SetObjectFormat(new(new("", Section: SectionIndex(doc, section)), [change]));
        }
        string rows = "[" + string.Join(",", Enumerable.Range(0, count).Select(i =>
            $$"""{"customer.name":"R{{i + 1}}","customer.tier":"{{(grouped ? (char)('A' + i / 2) : 'A')}}","customer.credit_limit":{{Amounts[i]}},"customer.account_code":"A{{i + 1}}"}""")) + "]";
        using var input = JsonDocument.Parse(rows);
        return await PrintedReport.RenderAsync(bytes, input.RootElement);
    }

    private static int SectionIndex(ReportDocument doc, string name) =>
        doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase));
}
