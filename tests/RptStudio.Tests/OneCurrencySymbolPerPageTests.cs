using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class OneCurrencySymbolPerPageTests
{
    private static readonly byte[] Sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private const string ThreeRows = """
        [{"customer.name":"R1","customer.tier":"A","customer.credit_limit":100.50,"customer.account_code":"A1"},
         {"customer.name":"R2","customer.tier":"A","customer.credit_limit":200.25,"customer.account_code":"A2"},
         {"customer.name":"R3","customer.tier":"A","customer.credit_limit":300.75,"customer.account_code":"A3"}]
        """;

    private static FormatTarget Target(ReportDocument doc, string name) => new("",
        doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value);

    // SP40's 55 pt DetCreditLimit has room for 13 Tahoma digits. Its PDF puts real
    // spaces between the fixed symbol and the right-aligned amount, all in one run.
    [Theory]
    [InlineData("1", true, "$      100.50", "200.25")]
    [InlineData("1", false, "$      100.50", "$      200.25")]
    [InlineData("2", true, "$100.50", "200.25")]
    public async Task FixedSymbolPadsOnlyTheAmountsThatShowIt(string type, bool once, string first, string second)
    {
        var doc = ReportDocument.Open(Sample);
        var bytes = doc.SetObjectFormat(new(Target(doc, "DetCreditLimit"), [
            new("SystemDefaults", "false"), new("CurrencySymbolType", type),
            new("CurrencySymbol", "$"), new("CurrencyPosition", "0"),
            new("OneCurrencySymbolPerPage", once ? "true" : "false")
        ]));
        using var input = JsonDocument.Parse(ThreeRows);
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        var runs = pdf.GetPage(1).Letters.Where(l => l.StartBaseLine.X is >= 220 and < 275.9)
            .GroupBy(l => Math.Round(l.StartBaseLine.Y, 1)).OrderByDescending(g => g.Key)
            .TakeLast(3).Select(g => g.OrderBy(l => l.StartBaseLine.X).ToArray()).ToArray();
        Assert.Equal(3, runs.Length);
        Assert.Equal(first, string.Concat(runs[0].Select(l => l.Value)));
        Assert.Equal(second, string.Concat(runs[1].Select(l => l.Value)));
        // First digit stays in the same column on the row with no symbol.
        Assert.InRange(Math.Abs(runs[0][^6].StartBaseLine.X - runs[1][^6].StartBaseLine.X), 0, 0.5);
    }

    [Theory]
    [InlineData("$", "$   -1,234.57")]
    [InlineData("kr ", "kr  -1,234.57")]
    public async Task FixedSymbolFormulaUsesTheDisplayedDigits(string symbol, string expected)
    {
        var doc = ReportDocument.Open(Sample);
        var bytes = doc.SetObjectFormat(new(Target(doc, "DetCreditLimit"), [
            new("SystemDefaults", "false"), new("CurrencySymbol", symbol),
            new("CurrencySymbolType", Value: "2", Formula: "If CurrentFieldValue < 0 Then 1 Else 2", Syntax: "Crystal"),
            new("CurrencyPosition", "0"),
            new("DecimalPlaces", Value: "2", Formula: "If CurrentFieldValue < 0 Then 2 Else 0", Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(Rows("R", "-1234.567", 2));
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        string glyphs = string.Concat(pdf.GetPage(1).Letters.Select(l => l.Value));
        Assert.Contains(expected, glyphs);
        Assert.Contains(symbol + "200", glyphs);
    }

    [Fact]
    public async Task FixedSymbolUsesTheFinalWidthAndLeavesDisplayStringsAlone()
    {
        var doc = ReportDocument.Open(Sample);
        var bytes = doc.SetObjectFormat(new(Target(doc, "DetCreditLimit"), [
            new("SystemDefaults", "false"), new("CurrencySymbolType", "1"),
            new("CurrencySymbol", "$"), new("CurrencyPosition", "0"),
            new("DeltaWidth", Formula: "If RecordNumber = 2 Then -400 Else DefaultAttribute", Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(ThreeRows);
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        string glyphs = string.Concat(pdf.GetPage(1).Letters.Select(l => l.Value));
        Assert.Contains("$      100.50", glyphs);
        Assert.Contains("$ 200.25", glyphs);
        // Display strings take precedence over numeric formatting. DefaultAttribute prints blank.
        var changed = ReportDocument.Open(bytes);
        var caption = changed.SetObjectFormat(new(Target(changed, "DetCreditLimit"), [
            new("DisplayString", Formula: "If CurrentFieldValue > 300 Then \"$limit\" Else DefaultAttribute", Syntax: "Crystal")
        ]));
        var replaced = await PrintedReport.RenderAsync(caption, input.RootElement);
        Assert.Empty(replaced.Warnings);
        using var captionPdf = UglyToad.PdfPig.PdfDocument.Open(replaced.Pdf);
        string text = string.Concat(captionPdf.GetPage(1).Letters.Select(l => l.Value));
        Assert.Contains("$limit", text);
        Assert.Equal(1, text.Count(c => c == '$'));
    }

    [Fact]
    public async Task StaticAndSystemDefaultsOneCurrencySymbolPerPageMatchSap()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        using var input = JsonDocument.Parse(ThreeRows);

        foreach (bool sysDef in new[] { false, true })
        {
            var bytes = doc.SetObjectFormat(new(target, [
                new("SystemDefaults", sysDef ? "true" : "false"),
                new("CurrencySymbolType", "2"),
                new("CurrencySymbol", "$"),
                new("CurrencyPosition", "0"),
                new("OneCurrencySymbolPerPage", "true")
            ]));
            var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
            Assert.Empty(printed.Warnings);
            string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
            Assert.Contains("$100.50", text);
            Assert.DoesNotContain("$200.25", text);
            Assert.Contains("200.25", text);
            Assert.DoesNotContain("$300.75", text);
            Assert.Contains("300.75", text);
        }
    }

    [Fact]
    public async Task ConditionalOneCurrencySymbolPerPageWritesSapSlot7AndEvaluatesPerRowAndPerPage()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");

        // Exact SAP SP40 Case float_cond_row: R1=$100.50, R2=200.25 (suppressed), R3=$300.75 (false -> kept).
        var condBytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", "0"),
            new("OneCurrencySymbolPerPage", Value: "false", Formula: "If {customer.account_code} = \"A2\" Then\n  Formula = True\nElse\n  Formula = False\nEnd If", Syntax: "Basic")
        ]));

        var records = TslvReader.ReadAll(NativeReportFixture.Payload(condBytes));
        var hooks = records.Where(r => r.Tag == 249).SelectMany(r => NativeConditions.Hooks(r, 248, formulaPoolOnly: true)).ToArray();
        Assert.Equal(7, Assert.Single(hooks, h => h.Name == "Use_One_Currency_Symbol_Per_Page").Entry);

        var reopened = ReportDocument.Open(condBytes);
        Assert.Equal("Basic", reopened.InspectFormat(target).Properties.Single(p => p.Key == "OneCurrencySymbolPerPage").Syntax);

        using var input = JsonDocument.Parse(ThreeRows);
        var printed = await PrintedReport.RenderAsync(condBytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains("$100.50", text);
        Assert.DoesNotContain("$200.25", text);
        Assert.Contains("200.25", text);
        Assert.Contains("$300.75", text);

        // Multi-page reset: break after row 2 -> Page 1 has $100.50 & 200.25; Page 2 resets and shows $300.75 & 400.00.
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var pagedBytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", "0"),
            new("OneCurrencySymbolPerPage", "true")
        ]));
        pagedBytes = ReportDocument.Open(pagedBytes).SetObjectFormat(new(new("", Section: details), [
            new("NewPageAfter", Formula: "{customer.account_code} = \"A2\"", Syntax: "Crystal")
        ]));
        const string fourRows = """
            [{"customer.name":"R1","customer.tier":"A","customer.credit_limit":100.50,"customer.account_code":"A1"},
             {"customer.name":"R2","customer.tier":"A","customer.credit_limit":200.25,"customer.account_code":"A2"},
             {"customer.name":"R3","customer.tier":"A","customer.credit_limit":300.75,"customer.account_code":"A3"},
             {"customer.name":"R4","customer.tier":"A","customer.credit_limit":400.00,"customer.account_code":"A4"}]
            """;
        using var fourInput = JsonDocument.Parse(fourRows);
        var paged = await PrintedReport.RenderAsync(pagedBytes, fourInput.RootElement);
        Assert.Empty(paged.Warnings);
        string p1 = PrintedReport.ReadPage(paged.Pdf, 1).Text;
        string p2 = PrintedReport.ReadPage(paged.Pdf, 2).Text;
        Assert.Contains("$100.50", p1);
        Assert.DoesNotContain("$200.25", p1);
        Assert.Contains("200.25", p1);
        Assert.Contains("$300.75", p2);
        Assert.DoesNotContain("$400.00", p2);
        Assert.Contains("400.00", p2);
    }

    // What licensed SAP SP40 prints (case names of the SAP probes). BasicSyntax.rpt gets a floating "$" in front of
    // DetCreditLimit, "Use system defaults" off and One symbol per page on, plus one change per case. The expected text is
    // SAP's PDF: each row's name and the amounts on that row (DetCreditLimit, then DetBasicDoubleFn).
    // The first value on a page uses up the page's symbol even when it shows none: zero suppressed, suppressed, null or
    // symbol type None. Two fields with the option each print their own symbol. A fixed symbol is used up as a floating
    // one is. With the option on and a formula, False prints the symbol and DefaultAttribute keeps the option.
    // A record that the Details section's Suppress formula hides prints nothing but uses up the symbol of the page it
    // would print on: the page of the record before it, or after New Page After the next page. storednpa_sec_suppress
    // (SAP probe of the fc6abb3 review's suites sweep) has a stored New Page After on Details: R2 is hidden after R1's
    // break, on page 2, so R3 prints no symbol there, and the report footer gets a fourth page of its own.
    // detnpb_sec_suppress (SAP probe dx_detnpb_hide_a2 of the a751a4c review) has a stored New Page Before on Details:
    // every record starts a page, so the hidden R2 uses up the symbol of R3's page; the report header is alone on page 1.
    [Theory]
    [InlineData("base_static", "R1: $100.50 100.50 | R2: 200.25 200.25 | R3: 300.75 300.75")]
    [InlineData("newpage_static", "R1: $100.50 100.50 | R2: 200.25 200.25 || R3: $300.75 300.75 | R4: 400.00 400.00")]
    [InlineData("two_fields", "R1: $100.50 $100.50 | R2: 200.25 200.25 | R3: 300.75 300.75")]
    [InlineData("zero_suppress_first", "R1: 0.00 | R2: 200.25 200.25 | R3: 300.75 300.75")]
    [InlineData("obj_suppress_first", "R1: 100.50 | R2: 200.25 200.25 | R3: 300.75 300.75")]
    [InlineData("zero_string_first", "R1: $- 0.00 | R2: 200.25 200.25 | R3: 300.75 300.75")]
    [InlineData("null_first", "R1: | R2: 200.25 200.25 | R3: 300.75 300.75")]
    [InlineData("cond_row", "R1: $100.50 100.50 | R2: 200.25 200.25 | R3: $300.75 300.75")]
    [InlineData("symtype_none_first", "R1: 100.50 100.50 | R2: 200.25 200.25 | R3: 300.75 300.75")]
    [InlineData("fixed_static", "R1: $100.50 100.50 | R2: 200.25 200.25 | R3: 300.75 300.75")]
    [InlineData("st_formula_false", "R1: $100.50 100.50 | R2: 200.25 200.25 | R3: $300.75 300.75")]
    [InlineData("st_formula_false_default", "R1: $100.50 100.50 | R2: $200.25 200.25 | R3: 300.75 300.75")]
    [InlineData("sec_suppress_first", "R2: 200.25 200.25 | R3: 300.75 300.75")]
    [InlineData("sec_suppress_mid", "R1: $100.50 100.50 | R3: 300.75 300.75")]
    [InlineData("sec_suppress_p2", "R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00")]
    [InlineData("storednpa_sec_suppress", "R1: $100.50 100.50 || R3: 300.75 300.75 || R4: $400.00 400.00 || ")]
    [InlineData("detnpb_sec_suppress", " || R1: $100.50 100.50 || R3: 300.75 300.75 || R4: $400.00 400.00")]
    public async Task DetailsRowsPrintWhatSapSp40Prints(string sapCase, string sapRows)
    {
        string symbolType = sapCase == "fixed_static" ? "1" : "2";
        PropertyEdit typeEdit = sapCase == "symtype_none_first"
            ? new("CurrencySymbolType", Value: "2", Formula: "if {customer.account_code} = \"A1\" then crNoCurrencySymbol else crFloatingCurrencySymbol", Syntax: "Crystal")
            : new("CurrencySymbolType", symbolType);
        PropertyEdit onePerPage = sapCase switch
        {
            "cond_row" => new("OneCurrencySymbolPerPage", Value: "false", Formula: "if {customer.account_code} = \"A2\" then true else false", Syntax: "Crystal"),
            "st_formula_false" => new("OneCurrencySymbolPerPage", Value: "true", Formula: "if {customer.account_code} = \"A3\" then false else true", Syntax: "Crystal"),
            "st_formula_false_default" => new("OneCurrencySymbolPerPage", Value: "true", Formula: "if {customer.account_code} = \"A2\" then false else DefaultAttribute", Syntax: "Crystal"),
            _ => new("OneCurrencySymbolPerPage", "true")
        };
        List<PropertyEdit> edits = [new("SystemDefaults", "false"), typeEdit, new("CurrencySymbol", "$"), new("CurrencyPosition", "0"), onePerPage];
        if (sapCase == "zero_suppress_first") edits.Add(new("Zero", "true"));
        if (sapCase == "zero_string_first") edits.Add(new("ZeroValueString", "-"));
        if (sapCase == "obj_suppress_first") edits.Add(new("Suppress", Value: "false", Formula: "{customer.account_code} = \"A1\"", Syntax: "Crystal"));

        byte[] bytes = Sample;
        foreach (string field in sapCase == "two_fields" ? new[] { "DetCreditLimit", "DetBasicDoubleFn" } : ["DetCreditLimit"])
        {
            var doc = ReportDocument.Open(bytes);
            bytes = doc.SetObjectFormat(new(Target(doc, field), edits));
        }
        List<PropertyEdit> section = [];
        if (sapCase is "newpage_static" or "sec_suppress_p2")
            section.Add(new("NewPageAfter", Formula: "{customer.account_code} = \"A2\"", Syntax: "Crystal"));
        if (sapCase == "storednpa_sec_suppress") section.Add(new("NewPageAfter", "true"));
        if (sapCase == "detnpb_sec_suppress") section.Add(new("NewPageBefore", "true"));
        if (sapCase.Contains("sec_suppress", StringComparison.Ordinal))
            section.Add(new("SectionSuppress", Value: "false", Formula: sapCase switch
            {
                "sec_suppress_first" => "{customer.account_code} = \"A1\"",
                "sec_suppress_mid" or "storednpa_sec_suppress" or "detnpb_sec_suppress" => "{customer.account_code} = \"A2\"",
                _ => "{customer.account_code} = \"A3\""
            }, Syntax: "Crystal"));
        if (section.Count > 0) bytes = DetailsFormat(bytes, section);
        string first = sapCase switch { "zero_suppress_first" or "zero_string_first" => "0", "null_first" => "null", _ => "100.50" };
        using var input = JsonDocument.Parse(Rows("R", first, sapCase is "newpage_static" or "sec_suppress_p2" or "storednpa_sec_suppress" or "detnpb_sec_suppress" ? 4 : 3));
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        Assert.Equal(sapRows, PrintedRows(printed.Pdf));
        // Every "$" glyph of the document is one of the row symbols, also a fixed symbol printed apart from its value.
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        Assert.Equal(sapRows.Count(c => c == '$'), pdf.GetPages().Sum(page => page.Letters.Count(l => l.Value == "$")));
    }

    // SAP probe overflow_sec_suppress: 70 records, the Details section's Suppress formula hides N58, and a page holds 57.
    // The hidden record still fits on page 1, where it uses up nothing new, so N59 starts page 2 with the symbol.
    [Fact]
    public async Task ARecordHiddenAtANaturalPageBreakCountsOnTheEarlierPage()
    {
        var doc = ReportDocument.Open(Sample);
        byte[] bytes = DetailsFormat(doc.SetObjectFormat(new(Target(doc, "DetCreditLimit"), Floating(new("OneCurrencySymbolPerPage", "true")))),
            [new("SectionSuppress", Value: "false", Formula: "{customer.account_code} = \"A58\"", Syntax: "Crystal")]);
        string rows = "[" + string.Join(",", Enumerable.Range(1, 70).Select(i =>
            $$"""{"customer.name":"N{{i:00}}","customer.tier":"A","customer.credit_limit":{{i * 10}}.5,"customer.account_code":"A{{i:00}}"}""")) + "]";
        using var input = JsonDocument.Parse(rows);
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        static string Row(int i) => $"N{i:00}: {(i is 1 or 59 ? "$" : "")}{i * 10}.50 {i * 10}.50";
        Assert.Equal(string.Join(" | ", Enumerable.Range(1, 57).Select(Row)) + " || " + string.Join(" | ", Enumerable.Range(59, 12).Select(Row)),
            PrintedRows(printed.Pdf));
    }

    // What licensed SAP SP40 prints for the grouped SAP probes of the fc6abb3 review (range-diff, verify-range-diff-1 and
    // verify-sap-parity-1) and of R-002 round 5 (ghsup: a suppressed group header); case names below. BasicSyntax.rpt is
    // grouped on tier with an empty group header and footer of 300 twips (a 6900-twip header in grp_gh6900_hide_all_a),
    // DetCreditLimit gets a floating "$" with One symbol per page, and each case adds a page break and a Suppress formula
    // on Details. A hidden record uses up the symbol of the page of the last section printed before it: a group header or
    // footer, or an earlier record. grp_npa_hide_first_b hides R3 after group B's header on page 2, so R4 prints no
    // symbol. grp_npa_hide_all_a hides group A on page 1, after its group header, so R3 keeps the symbol on page 2. With
    // the group header suppressed (ghsup_), the section before R3 is group A's footer, and the group's page break after it
    // puts R3 on page 2. Only pages with rows are compared: SAP also prints a blank first page before a group header's New
    // Page Before and a last page after a group footer's New Page After.
    [Theory]
    [InlineData("grp_npa_nohide", "gfnpa", "R1: $100.50 100.50 | R2: 200.25 200.25 || R3: $300.75 300.75 | R4: 400.00 400.00 || R5: $500.00 500.00")]
    [InlineData("grp_hide_all_a_nobreak", "hidetier", "R3: 300.75 300.75 | R4: 400.00 400.00 | R5: 500.00 500.00")]
    [InlineData("grp_npa_hide_first_b", "gfnpa,hide", "R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00")]
    [InlineData("grp_npb_hide_first_b", "ghnpb,hide", "R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00")]
    [InlineData("grp_npa_hide_all_a", "gfnpa,hidetier", "R3: $300.75 300.75 | R4: 400.00 400.00 || R5: $500.00 500.00")]
    [InlineData("grp_gh6900_hide_all_a", "gh6900,hidetier", "R3: $300.75 300.75 | R4: 400.00 400.00 || R5: $500.00 500.00")]
    [InlineData("v_gffml_secsup", "gfnpaf,hide", "R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00 | R6: 600.00 600.00")]
    [InlineData("v_ghfml_secsup", "ghnpbf,hide", "R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00 | R6: 600.00 600.00")]
    [InlineData("ghsup_npa_hide_first_b", "ghsup,gfnpa,hide", "R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00")]
    [InlineData("ghsup_npb_hide_first_b", "ghsup,ghnpb,hide", "R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00")]
    [InlineData("lb_ghsup_gffml", "ghsup,gfnpaf,hide", "R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00 | R6: 600.00 600.00")]
    [InlineData("lb_ghsup_ghfml", "ghsup,ghnpbf,hide", "R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00 | R6: 600.00 600.00")]
    [InlineData("lc_ghsup_npa_hide_all_a", "ghsup,gfnpa,hidetier", "R3: $300.75 300.75 | R4: 400.00 400.00 || R5: $500.00 500.00")]
    [InlineData("ghsup_hide_all_a_nobreak", "ghsup,hidetier", "R3: 300.75 300.75 | R4: 400.00 400.00 | R5: 500.00 500.00")]
    [InlineData("gx_ghgfsup_npa_hide_first_b", "ghsup,gfsup,gfnpa,hide", "R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00")]
    [InlineData("gx_ghgfsup_npb_hide_first_b", "ghsup,gfsup,ghnpb,hide", "R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00")]
    public async Task AHiddenRecordUsesUpTheSymbolOfThePageOfTheSectionBeforeIt(string sapCase, string design, string sapRows)
    {
        var printed = await PrintGrouped(design, sapCase.StartsWith("v_", StringComparison.Ordinal) || sapCase.StartsWith("lb_", StringComparison.Ordinal) ? 6 : 5);
        Assert.Empty(printed.Warnings);
        Assert.Equal(sapRows, RowsOnPrintedPages(printed.Pdf));
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        Assert.Equal(sapRows.Count(c => c == '$'), pdf.GetPages().Sum(page => page.Letters.Count(l => l.Value == "$")));
    }

    // Stored SP40 probes (review-135-a751a4c/sap-parity/limits): with both group header and group footer suppressed,
    // an unconditional group page break still places the hidden first record of group B on page 2, so R4 prints
    // without the currency symbol ("R4: 400.00").
    [Theory]
    [InlineData("ghsup,gfsup,gfnpa,hide")]
    [InlineData("ghsup,gfsup,ghnpb,hide")]
    public async Task BothGroupBandsSuppressedCarryTheHiddenRecordAcrossTheGroupBreak(string design)
    {
        var printed = await PrintGrouped(design, 6);
        Assert.Empty(printed.Warnings);
        Assert.Equal("R1: $100.50 100.50 | R2: 200.25 200.25 || R4: 400.00 400.00 || R5: $500.00 500.00 | R6: 600.00 600.00",
            RowsOnPrintedPages(printed.Pdf));
    }

    private static string RowsOnPrintedPages(byte[] pdf) => string.Join(" || ", PrintedRows(pdf).Split(" || ").Where(page => page.Length > 0));

    // BasicSyntax.rpt grouped on tier as in the SAP probes, the given design edits, and rows R1..Rn in tiers A, A, B, B, ...
    private static async Task<PrintedReport> PrintGrouped(string design, int count)
    {
        var doc = ReportDocument.Open(Sample);
        byte[] bytes = doc.SetObjectFormat(new(Target(doc, "DetCreditLimit"), Floating(new("OneCurrencySymbolPerPage", "true"))));
        // The SAP probes' group has no group name field and a footer as tall as its header.
        bytes = ReportDocument.Open(bytes).InsertGroup(new NewGroup("", "customer.tier", "Ascending"));
        doc = ReportDocument.Open(bytes);
        bytes = Grow(doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "GroupName1").Id), "Group footer", 300);
        foreach (string edit in design.Split(','))
        {
            if (edit == "gh6900")
            {
                bytes = Grow(bytes, "Group header", 6900);
                continue;
            }
            var (section, change) = edit switch
            {
                "ghsup" => ("Group header", new PropertyEdit("SectionSuppress", "true")),
                "gfsup" => ("Group footer", new PropertyEdit("SectionSuppress", "true")),
                "gfnpa" => ("Group footer", new PropertyEdit("NewPageAfter", "true")),
                "ghnpb" => ("Group header", new PropertyEdit("NewPageBefore", "true")),
                "gfnpaf" => ("Group footer", new PropertyEdit("NewPageAfter", Formula: "Not OnLastRecord", Syntax: "Crystal")),
                "ghnpbf" => ("Group header", new PropertyEdit("NewPageBefore", Formula: "{customer.tier} <> \"A\"", Syntax: "Crystal")),
                "hide" => ("Details", new PropertyEdit("SectionSuppress", Value: "false", Formula: "{customer.account_code} = \"A3\"", Syntax: "Crystal")),
                "hidetier" => ("Details", new PropertyEdit("SectionSuppress", Value: "false", Formula: "{customer.tier} = \"A\"", Syntax: "Crystal")),
                _ => throw new ArgumentException(edit)
            };
            doc = ReportDocument.Open(bytes);
            bytes = doc.SetObjectFormat(new(new("", Section: SectionIndex(doc, section)), [change]));
        }
        string[] amounts = ["100.50", "200.25", "300.75", "400.00", "500.00", "600.00"];
        string rows = "[" + string.Join(",", amounts.Take(count).Select((amount, i) =>
            $$"""{"customer.name":"R{{i + 1}}","customer.tier":"{{(char)('A' + i / 2)}}","customer.credit_limit":{{amount}},"customer.account_code":"A{{i + 1}}"}""")) + "]";
        using var input = JsonDocument.Parse(rows);
        return await PrintedReport.RenderAsync(bytes, input.RootElement);
    }

    private static int SectionIndex(ReportDocument doc, string name) =>
        doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase));

    // A section grows to the bottom of an inserted object and keeps that height when the object is deleted.
    private static byte[] Grow(byte[] bytes, string section, int height)
    {
        var doc = ReportDocument.Open(bytes);
        doc = ReportDocument.Open(doc.InsertControl(new("", SectionIndex(doc, section), "Box", "Spacer", new(0, 0, 100, height))));
        return doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Spacer").Id);
    }

    // The stored option is applied without the formula engine. With three flagged columns on a long report, every other
    // print-time format still applies: here a print-time Suppress formula hides every second name.
    [Fact]
    public async Task TheStoredOptionKeepsOtherPrintTimeFormatsOnALongReport()
    {
        const int count = 4000;
        var doc = ReportDocument.Open(Sample);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(Target(doc, "DetName"),
            [new("Suppress", Value: "false", Formula: "RecordNumber Mod 2 = 0", Syntax: "Crystal")])));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        string[] columns = ["DetCreditLimit", "DetAmount2", "DetAmount3"];
        foreach (var (name, left) in columns.Skip(1).Zip([7400, 8800]))
            doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", name, new(left, 20, 1300, 200)) { Binding = "customer.credit_limit" }));
        byte[] bytes = [];
        foreach (string name in columns)
        {
            bytes = doc.SetObjectFormat(new(Target(doc, name), Floating(new("OneCurrencySymbolPerPage", "true"))));
            doc = ReportDocument.Open(bytes);
        }
        string rows = "[" + string.Join(",", Enumerable.Range(1, count).Select(i =>
            $$"""{"customer.name":"R{{i}}","customer.tier":"A","customer.credit_limit":{{i}}.25,"customer.account_code":"A{{i}}"}""")) + "]";
        using var input = JsonDocument.Parse(rows);
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        var names = pdf.GetPages().SelectMany(page => page.GetWords()).Select(w => w.Text).Where(w => NameWord.IsMatch(w)).ToArray();
        Assert.Equal(Enumerable.Range(0, count / 2).Select(i => "R" + (2 * i + 1)), names);
        Assert.True(pdf.NumberOfPages > 40);
        Assert.All(pdf.GetPages(), page => Assert.Equal(3, page.Letters.Count(l => l.Value == "$")));
    }

    // A conditional symbol, a page-footer clock and optional Suppress once exhausted
    // the fuel for a single request. Each page now prints the conditional symbol.
    [Theory]
    [InlineData(4000, true)]
    [InlineData(7500, false)]
    public async Task AOneSymbolFormulaPastTheEngineLimitsKeepsTheOtherPrintFormats(int count, bool hideEvenNames)
    {
        var doc = ReportDocument.Open(Sample);
        if (hideEvenNames)
            doc = ReportDocument.Open(doc.SetObjectFormat(new(Target(doc, "DetName"),
                [new("Suppress", Value: "false", Formula: "RecordNumber Mod 2 = 0", Syntax: "Crystal")])));
        doc = ReportDocument.Open(doc.SetScript(new("", "PrintClk", "Crystal", "String", "WhilePrintingRecords; \"Q\" & ToText(PrintDate, \"yyyyMMdd\")")));
        doc = ReportDocument.Open(doc.InsertControl(new("", SectionIndex(doc, "Page footer"), "Field", "PfClock", new(0, 0, 1800, 240))
            { BindingKind = "Formula", Binding = "@PrintClk" }));
        byte[] bytes = doc.SetObjectFormat(new(Target(doc, "DetCreditLimit"),
            Floating(new("OneCurrencySymbolPerPage", Value: "false", Formula: "True", Syntax: "Crystal"))));
        string rows = "[" + string.Join(",", Enumerable.Range(1, count).Select(i =>
            $$"""{"customer.name":"R{{i}}","customer.tier":"A","customer.credit_limit":{{i}}.25,"customer.account_code":"A{{i}}"}""")) + "]";
        using var input = JsonDocument.Parse(rows);
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        Assert.All(pdf.GetPages(), page => Assert.Single(page.Letters, l => l.Value == "$"));
        var names = pdf.GetPages().SelectMany(page => page.GetWords()).Select(w => w.Text).Where(w => NameWord.IsMatch(w)).ToArray();
        Assert.Equal(hideEvenNames ? Enumerable.Range(0, count / 2).Select(i => "R" + (2 * i + 1)) : Enumerable.Range(1, count).Select(i => "R" + i), names);
        var clocks = pdf.GetPages().Select(page => page.GetWords().Select(w => w.Text).Where(w => Clock.IsMatch(w)).ToArray()).ToArray();
        Assert.All(clocks, page => Assert.Single(page));
        Assert.Single(clocks.SelectMany(page => page).Distinct());
    }

    private static readonly Regex Clock = new(@"^Q\d{8}$");

    // A One symbol per page formula that fails (here a division by zero) does not drop the report's other print-time
    // formats. Print preview prints the report with the saved setting,
    // and the warning keeps the error. Every second name stays hidden, and every value prints its "$" (stored off).
    [Fact]
    public async Task AFailingOneSymbolFormulaKeepsTheOtherPrintFormats()
    {
        var (printed, _) = await PrintWatched(HideEvenNames(Floating(new("OneCurrencySymbolPerPage", Value: "false", Formula: "1/0 > 0", Syntax: "Crystal"))), 4);
        var warning = Assert.Single(printed.Warnings);
        Assert.StartsWith("DetCreditLimit: print preview uses the saved One symbol per page setting, because the print-time formulas fail with its formula: ", warning);
        Assert.EndsWith("Division by zero.", warning);
        Assert.Equal(["R1", "R3"], Names(printed.Pdf));
        Assert.Equal(4, Dollars(printed.Pdf));
    }

    // The engine gets no script without an event in the same request: not the script of the stored option (the a751a4c
    // review's B2: a static report reached main's engine limits 2 rows earlier), and on the saved-setting pass not the One
    // symbol per page formula (B1). Every event names a script of its own request.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheEngineGetsNoOptionScriptWithoutEvents(bool savedSettingPass)
    {
        var (printed, requests) = await PrintWatched(HideEvenNames(Floating(savedSettingPass
            ? new("OneCurrencySymbolPerPage", Value: "false", Formula: "1/0 > 0", Syntax: "Crystal")
            : new("OneCurrencySymbolPerPage", "true"))), 4);
        Assert.Equal(savedSettingPass ? 2 : 1, requests.Count);
        foreach (var (scripts, events) in requests)
        {
            Assert.All(events, e => Assert.InRange(e.Script, 0, scripts.Length - 1));
            var run = events.Select(e => e.Script).ToHashSet();
            Assert.All(scripts.Where((_, id) => !run.Contains(id)), script =>
            {
                Assert.NotEqual("OneCurrencySymbolPerPage", script.Property);
                Assert.NotEqual("DisplayReverseSign", script.Property);
            });
        }
        if (savedSettingPass)
        {
            Assert.Contains(requests[0].Scripts, script => script.Property == "OneCurrencySymbolPerPage");
            Assert.DoesNotContain(requests[1].Scripts, script => script.Property == "OneCurrencySymbolPerPage");
        }
        Assert.Equal(["R1", "R3"], Names(printed.Pdf));
        Assert.Equal(savedSettingPass ? 4 : 1, Dollars(printed.Pdf));
    }

    // The saved-setting pass starts from an empty print state (the a751a4c review's B4): with a named print-time formula
    // that a Suppress formula calls, or with a BeforeReadingRecords initializer and a running WhilePrintingRecords
    // variable, the report prints what it prints without the option.
    [Theory]
    [InlineData("called")]
    [InlineData("accum")]
    public async Task TheSavedSettingPassPrintsWhatTheReportPrintsWithoutTheOption(string design)
    {
        var doc = ReportDocument.Open(Sample);
        if (design == "called")
        {
            doc = ReportDocument.Open(doc.SetScript(new("", "Even", "Crystal", "Boolean", "WhilePrintingRecords; RecordNumber Mod 2 = 0")));
            doc = ReportDocument.Open(doc.SetObjectFormat(new(Target(doc, "DetName"), [new("Suppress", Value: "false", Formula: "{@Even}", Syntax: "Crystal")])));
        }
        else
        {
            doc = ReportDocument.Open(doc.SetScript(new("", "Init", "Crystal", "Number", "BeforeReadingRecords; NumberVar t := 1000; 0")));
            doc = ReportDocument.Open(doc.SetScript(new("", "Accum", "Crystal", "Number", "WhilePrintingRecords; NumberVar t := t + 1; t")));
            doc = ReportDocument.Open(doc.InsertControl(new("", SectionIndex(doc, "Report header"), "Field", "RhInit", new(0, 0, 1200, 220)) { BindingKind = "Formula", Binding = "@Init" }));
            doc = ReportDocument.Open(doc.InsertControl(new("", SectionIndex(doc, "Details"), "Field", "DetAccum", new(7400, 20, 1300, 200)) { BindingKind = "Formula", Binding = "@Accum" }));
            doc = ReportDocument.Open(doc.SetObjectFormat(new(Target(doc, "DetName"), [new("Suppress", Value: "false", Formula: "RecordNumber Mod 2 = 0", Syntax: "Crystal")])));
        }
        var (with, _) = await PrintWatched(doc.SetObjectFormat(new(Target(doc, "DetCreditLimit"),
            Floating(new("OneCurrencySymbolPerPage", Value: "false", Formula: "1/0 > 0", Syntax: "Crystal")))), 6);
        var (without, _) = await PrintWatched(doc.SetObjectFormat(new(Target(doc, "DetCreditLimit"), Floating(new("OneCurrencySymbolPerPage", "false")))), 6);
        Assert.Single(with.Warnings);
        Assert.Empty(without.Warnings);
        Assert.Equal(["R1", "R3", "R5"], Names(without.Pdf));
        Assert.Equal(PageTexts(without.Pdf), PageTexts(with.Pdf));
    }

    // BasicSyntax.rpt with the Suppress formula "RecordNumber Mod 2 = 0" on DetName and the given edits on DetCreditLimit.
    private static byte[] HideEvenNames(List<PropertyEdit> edits)
    {
        var doc = ReportDocument.Open(Sample);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(Target(doc, "DetName"),
            [new("Suppress", Value: "false", Formula: "RecordNumber Mod 2 = 0", Syntax: "Crystal")])));
        return doc.SetObjectFormat(new(Target(doc, "DetCreditLimit"), edits));
    }

    // Print rows R1..Rn and keep the scripts and events of each request that the print pass sends to the formula engine.
    private static async Task<(PrintedReport Printed, List<(FormulaEngine.PrintScript[] Scripts, FormulaEngine.PrintEvent[] Events)> Requests)> PrintWatched(byte[] bytes, int count)
    {
        var requests = new List<(FormulaEngine.PrintScript[] Scripts, FormulaEngine.PrintEvent[] Events)>();
        FormulaEngine.PrintRequestSent.Value = (scripts, events) => { lock (requests) requests.Add((scripts.ToArray(), events.ToArray())); };
        try
        {
            string rows = "[" + string.Join(",", Enumerable.Range(1, count).Select(i =>
                $$"""{"customer.name":"R{{i}}","customer.tier":"A","customer.credit_limit":{{i}}.25,"customer.account_code":"A{{i}}"}""")) + "]";
            using var input = JsonDocument.Parse(rows);
            return (await PrintedReport.RenderAsync(bytes, input.RootElement), requests);
        }
        finally
        {
            FormulaEngine.PrintRequestSent.Value = null;
        }
    }

    private static string[] Names(byte[] pdf)
    {
        using var document = UglyToad.PdfPig.PdfDocument.Open(pdf);
        return document.GetPages().SelectMany(page => page.GetWords()).Select(w => w.Text).Where(w => NameWord.IsMatch(w)).ToArray();
    }

    private static int Dollars(byte[] pdf)
    {
        using var document = UglyToad.PdfPig.PdfDocument.Open(pdf);
        return document.GetPages().Sum(page => page.Letters.Count(l => l.Value == "$"));
    }

    private static string[] PageTexts(byte[] pdf)
    {
        using var document = UglyToad.PdfPig.PdfDocument.Open(pdf);
        return document.GetPages().Select(page => string.Join(" ", page.GetWords().Select(w => w.Text))).ToArray();
    }

    // What licensed SAP SP40 prints for the SAP probes "subreport" and "subreport_formula": subreport Sub1 is BasicSyntax.rpt
    // with One symbol per page on DetCreditLimit, stored or as the formula True, placed in the Details section of an
    // unchanged BasicSyntax.rpt. Two main rows give two instances on one page. SAP starts each instance with its own symbol.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachSubreportInstanceStartsItsOwnRunAsInSapSp40(bool formulaOnly)
    {
        var child = ReportDocument.Open(Sample);
        byte[] inner = child.SetObjectFormat(new(Target(child, "DetCreditLimit"), Floating(formulaOnly
            ? new("OneCurrencySymbolPerPage", Value: "false", Formula: "true", Syntax: "Crystal")
            : new("OneCurrencySymbolPerPage", "true"))));
        var parent = ReportDocument.Open(Sample);
        int details = parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        byte[] bytes = parent.InsertControl(new("", details, "Subreport", "Sub1", new(0, 240, 10400, 300)) { Report = inner, ReportName = "Sub1" });
        // SAP printed the main rows in each instance too, so both reports get the same two rows.
        string rows = Rows("M", "1.00", 2);
        using var input = JsonDocument.Parse("{\"rows\":" + rows + ",\"subreports\":{\"Sub1\":" + rows + "}}");
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        Assert.Equal("M1: 1.00 1.00 | M1: $1.00 1.00 | M2: 2.00 2.00 | M2: 2.00 2.00 | M1: $1.00 1.00 | M2: 2.00 2.00", PrintedRows(printed.Pdf));
    }

    // An invented report that licensed SAP SP40 made and saved (evidence/R-002/round5/lic/make_fixture.py): io7's blank
    // report with an invented Ledger table, Details fields for the name and the amount, a group on the code, and an amount
    // field in the group header with a floating "$" and One symbol per page on. The option is read from SAP's own bytes.
    // The run of a page does not start again in each group: SAP's PDF of these five rows prints the group header values
    // "$100.50", "300.75" and "500.00" on one page, and the Details amounts without a symbol.
    [Fact]
    public async Task ASapSavedGroupedReportKeepsOneRunPerPage()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "OneSymbolPerPageGroups.rpt"));
        var doc = ReportDocument.Open(bytes);
        var header = doc.Layout.Sections.Single(s => s.Name.StartsWith("Group header", StringComparison.OrdinalIgnoreCase)).Objects
            .Single(o => o.NumberDisplay != null);
        Assert.Equal("true", doc.InspectFormat(new("", header.FormatIndex!.Value)).Properties.Single(p => p.Key == "OneCurrencySymbolPerPage").Value);
        string rows = "[" + string.Join(",", new[] { ("A", "100.50"), ("A", "200.25"), ("B", "300.75"), ("B", "400.00"), ("C", "500.00") }.Select((r, i) =>
            $$"""{"Ledger.Name":"R{{i + 1}}","Ledger.Code":"{{r.Item1}}","Ledger.Amount":{{r.Item2}}}""")) + "]";
        using var input = JsonDocument.Parse(rows);
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        Assert.Equal("R1: 100.50 | R2: 200.25 | R3: 300.75 | R4: 400.00 | R5: 500.00", PrintedRows(printed.Pdf));
        // A group header value is the amount line just above the group's first row.
        var lines = Lines(printed.Pdf).Single().Select(l => l.Text).Where(t => RowLine.IsMatch(t) || SingleAmount.IsMatch(t)).ToArray();
        var headerValues = lines.Where((t, i) => SingleAmount.IsMatch(t) && i + 1 < lines.Length && RowLine.IsMatch(lines[i + 1]));
        Assert.Equal(["$100.50", "300.75", "500.00"], headerValues);
    }

    private static readonly Regex SingleAmount = new(@"^\$?-?[\d,]*\d\.\d\d$");

    // The row preview evaluates the option's formula like the other True or False number options. A previewed row is the
    // only value on its page, so it keeps the symbol.
    [Fact]
    public void PreviewRowAcceptsTheOptionFormula()
    {
        var doc = ReportDocument.Open(Sample);
        var reopened = ReportDocument.Open(doc.SetObjectFormat(new(Target(doc, "DetCreditLimit"),
            Floating(new("OneCurrencySymbolPerPage", Value: "false", Formula: "{customer.account_code} = \"A2\"", Syntax: "Crystal")))));
        var (band, index) = reopened.Layout.Sections.SelectMany((s, b) => s.Objects.Select((o, i) => (o, b, i)))
            .Where(x => x.o.Name == "DetCreditLimit").Select(x => (x.b, x.i)).Single();
        using var input = JsonDocument.Parse(Rows("R", "100.50", 3));
        foreach (var (row, amount) in input.RootElement.EnumerateArray().Zip(Amounts))
        {
            var preview = reopened.PreviewRow("", row.GetRawText());
            Assert.Empty(preview.Diagnostics);
            Assert.Equal("$" + amount, preview.Sections[band].Objects[index].Text);
        }
    }

    // A floating "$" in front of the value, "Use system defaults" off, and the given One symbol per page edit.
    private static List<PropertyEdit> Floating(PropertyEdit option) =>
        [new("SystemDefaults", "false"), new("CurrencySymbolType", "2"), new("CurrencySymbol", "$"), new("CurrencyPosition", "0"), option];

    private static byte[] DetailsFormat(byte[] bytes, List<PropertyEdit> edits)
    {
        var doc = ReportDocument.Open(bytes);
        return doc.SetObjectFormat(new(new("", Section: doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details")), edits));
    }

    private static readonly Regex NameWord = new(@"^R\d+$");
    private static readonly string[] Amounts = ["100.50", "200.25", "300.75", "400.00"];

    // Rows R1..Rn (account codes A1..An) or M1..Mn (B1..Bn, amounts 1.00, 2.00, ...) as in the SAP probes.
    private static string Rows(string prefix, string firstAmount, int count) => "[" + string.Join(",", Enumerable.Range(1, count).Select(i =>
    {
        string amount = prefix == "R" ? Amounts[i - 1] : $"{i}.00";
        if (i == 1) amount = firstAmount;
        string code = (prefix == "R" ? "A" : "B") + i;
        return $$"""{"customer.name":"{{prefix}}{{i}}","customer.tier":"A","customer.credit_limit":{{amount}},"customer.account_code":"{{code}}"}""";
    })) + "]";

    private static readonly Regex RowLine = new(@"^([RMN]\d+) ");
    // The amount pattern used to read SAP's PDFs. A "$" apart from the digits, as a fixed symbol prints, is read with the
    // amount after it, and any other "$" on the line is read alone, so a row line shows every symbol it prints.
    private static readonly Regex Amount = new(@"\$?\s?-?[\d,]*\d\.\d\d|\$-|(?<!\S)-(?!\S)|\$");

    // One line of text per baseline, top to bottom, with the left edge of its first letter. Letters of one text run touch:
    // a gap wider than 1 pt separates two words or two fields.
    internal static List<List<(double Left, string Text)>> Lines(byte[] pdf)
    {
        using var document = UglyToad.PdfPig.PdfDocument.Open(pdf);
        return document.GetPages().Select(page =>
        {
            var lines = new List<List<UglyToad.PdfPig.Content.Letter>>();
            foreach (var letter in page.Letters.Where(l => !string.IsNullOrWhiteSpace(l.Value)).OrderByDescending(l => l.StartBaseLine.Y))
            {
                if (lines.Count == 0 || Math.Abs(lines[^1][0].StartBaseLine.Y - letter.StartBaseLine.Y) > 2) lines.Add([]);
                lines[^1].Add(letter);
            }
            return lines.Select(line =>
            {
                var text = new StringBuilder();
                double end = double.NegativeInfinity;
                var ordered = line.OrderBy(l => l.StartBaseLine.X).ToArray();
                foreach (var letter in ordered)
                {
                    if (letter.StartBaseLine.X - end > 1) text.Append(' ');
                    text.Append(letter.Value);
                    end = letter.EndBaseLine.X;
                }
                return (ordered[0].StartBaseLine.X, text.ToString().TrimStart());
            }).ToList();
        }).ToList();
    }

    // Read the PDF as SAP's PDFs were read: for each line that starts with a row name, the amounts on it from left to
    // right. Rows are separated by " | " and pages by " || ".
    internal static string PrintedRows(byte[] pdf) => string.Join(" || ", Lines(pdf).Select(page => string.Join(" | ", page
        .Select(line => (Row: RowLine.Match(line.Text), line.Text)).Where(line => line.Row.Success)
        .Select(line => line.Row.Groups[1].Value + ":" + string.Concat(Amount.Matches(line.Text).Select(m => " " + m.Value.Replace(" ", "")))))));
}
