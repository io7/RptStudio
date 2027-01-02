using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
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
    // The last record of the page and the number of pages, which is known only after the last page.
    [InlineData("{customer.credit_limit} * 1000 + TotalPageCount", "40,002.00", "90,002.00")]
    [InlineData("ToText({customer.credit_limit}, 0) & \"av\" & ToText(TotalPageCount, 0)", "40av2", "90av2", "String")]
    // The print looks for a division by zero in it.
    [InlineData("Sum({customer.credit_limit}) / Count({customer.credit_limit})", "50.00", "50.00")]
    public async Task ABreakKeepsAFooterWithAFormulaThatIsKnownForItsPage(string formula, string first, string second, string type = "Number")
    {
        byte[] report = WithFormula(Report("label", 0), type, formula);
        // The converter groups the rows for a New Page After, and writes a break row for a New Page Before.
        foreach (var (property, credit) in new[] { ("NewPageAfter", 40), ("NewPageBefore", 50) })
        {
            byte[] broken = Break(report, "Details", property, FormattableString.Invariant($"{{customer.credit_limit}} = {credit}"));
            Assert.Equal([first, second], await Amounts(broken, 9));
        }
    }

    [Theory]
    [InlineData(null)]
    // The rule and the amount share one mark, which holds the names of two records.
    [InlineData("if Previous({customer.name}) = \"none\" then crRed else crBlue")]
    public async Task AFullPageShowsTheRecordAndThePageOfItsOwnFooter(string? colour)
    {
        byte[] report = WithFormula(Report("label", 0), "Number", "{customer.credit_limit} * 1000 + PageNumber");
        if (colour != null) report = Format(report, "FootAmount", new PropertyEdit("FontColor", Formula: colour, Syntax: "Crystal"));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, Rows(70))).Pdf);
        int last = pdf.GetPage(1).GetWords().Where(w => w.Text.StartsWith("Row", StringComparison.Ordinal)).Max(w => int.Parse(w.Text.AsSpan(3), CultureInfo.InvariantCulture));
        Assert.Equal([FormattableString.Invariant($"{last * 10000 + 1:#,##0}.00"), "700,002.00"], (await Amounts(report, 70)));
    }

    [Theory]
    // SP40 saved this text in the details, with the same formula twice. Here it prints in the page footer,
    // below a field. The page number of the first page comes from a copy in the page header, which has no fields.
    [InlineData("WhilePrintingRecords; PageNumber", false)]
    [InlineData("WhilePrintingRecords; {customer.customer_id}", false)]
    [InlineData("PageNumber", false)]
    // Without the conditional colour of the second formula, and with a height that grows.
    [InlineData("PageNumber", true)]
    public async Task ABreakKeepsATextObjectWithAFormulaInside(string formula, bool plain) =>
        Assert.Equal(["1 SEQLEFT 1.00 SEQMIDDLE 1.00 SEQEND", "2 SEQLEFT 2.00 SEQMIDDLE 2.00 SEQEND"], await SavedText(formula, plain, field: true, pages: 2));

    // Without a field the page footer prints outside the records, and so does the page header.
    [Theory]
    [InlineData("PageNumber", false, 2, "1.00", "2.00")]
    [InlineData("PageNumber", true, 2, "1.00", "2.00")]
    [InlineData("WhilePrintingRecords; PageNumber", false, 2, "1.00", "2.00")]
    [InlineData("TotalPageCount", true, 2, "2.00", "2.00")]
    [InlineData("PageNofM", true, 2, "Page 1 of 2", "Page 2 of 2")]
    [InlineData("PageNumber", true, 1, "1.00", null)]
    [InlineData("PageNumber", false, 0, "1.00", null)]
    [InlineData("PageNumber", true, 2, "1.00", "2.00", "Page header")]
    public async Task ATextObjectWithAPageNumberNeedsNoFieldBesideIt(string formula, bool plain, int pages, string first, string? second, string band = "Page footer") =>
        Assert.Equal(new[] { first, second }.OfType<string>().Select((number, i) => $"{i + 1} SEQLEFT {number} SEQMIDDLE {number} SEQEND"),
            await SavedText(formula, plain, field: false, pages, band));

    // A style that a formula gives is in the records, which such a page footer does not have. It takes that of the last record on its page.
    [Theory]
    [InlineData("If 1 = 1 Then crRed Else crBlue", "red 2.00")]
    [InlineData("If 1 = 1 Then crRed Else crBlue", "red 2.00", true)]
    [InlineData("If {customer.customer_id} = 1 Then crRed Else crBlue", "red ")]
    public async Task ATextObjectWithoutAFieldBesideItTakesTheColourOfItsPart(string colour, string second, bool converts = false)
    {
        string[] lines = await SavedText("PageNumber", false, field: false, 2, colour: colour, converts: converts);
        Assert.Equal(["1 SEQLEFT 1.00 SEQMIDDLE 1.00 SEQEND", "2 SEQLEFT 2.00 SEQMIDDLE 2.00 SEQEND", "red 1.00", second], lines);
    }

    // The text that SP40 saved, in a page band, with one record on each page. No page is a report without records.
    private static async Task<string[]> SavedText(string formula, bool plain, bool field, int pages, string band = "Page footer", string? colour = null, bool converts = false)
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "EmbeddedPrintCounter.rpt"));
        var script = ReportDocument.Open(bytes).Layout.Scripts.Single(s => s.Name == "SelectedSequence");
        bytes = ReportDocument.Open(bytes).SetScript(new("", script.Name, "Crystal", formula == "PageNofM" ? "String" : "Number", formula) { Ordinal = script.Ordinal });
        if (plain)
        {
            int index = ReportDocument.Open(bytes).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SizeProbe").FormatIndex!.Value;
            bytes = ReportDocument.Open(bytes).SetObjectFormat(new(new FormatTarget("", index) { TextElement = 3 }, [new("FontColor", Formula: "")]));
            bytes = ReportDocument.Open(bytes).SetObjectFormat(new(new FormatTarget("", index), [new("CanGrow", "true")]));
        }
        if (colour != null)
        {
            int index = ReportDocument.Open(bytes).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SizeProbe").FormatIndex!.Value;
            bytes = ReportDocument.Open(bytes).SetObjectFormat(new(new FormatTarget("", index) { TextElement = 3 }, [new("FontColor", Formula: colour, Syntax: "Crystal")]));
        }
        if (field) bytes = ReportDocument.Open(bytes).InsertControl(new("", Section(bytes, band), "Field", "FootField", new(0, 0, 1600, 220)) { Binding = "customer.customer_id" });
        bytes = Break(bytes, "Details", "NewPageAfter", "Not OnLastRecord");
        if (converts) bytes = GroupOrderPrintTests.ConvertNulls(bytes);
        var report = RptParser.Parse(new MemoryStream(bytes)).Report!;
        var details = report.Sections.Single(s => s.Type == SectionType.Details);
        var target = report.Sections.Single(s => s.Type == (band == "Page footer" ? SectionType.PageFooter : SectionType.PageHeader));
        var text = details.Objects.Single(o => o.Name == "SizeProbe");
        details.Objects.Remove(text);
        target.Objects.Add(text);
        target.HeightTwips = Math.Max(target.HeightTwips, details.HeightTwips);
        var layout = ReportDocument.Open(bytes).Layout;
        var moved = layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SizeProbe");
        layout = layout with { Sections = [.. layout.Sections.Select(s => s with { Objects = s.FileIndex == report.Sections.IndexOf(target) ? [.. s.Objects, moved] : [.. s.Objects.Where(o => o != moved)] })] };
        var rows = new JsonObject
        {
            ["rows"] = new JsonArray([.. Enumerable.Range(1, pages).Select(i => new JsonObject { ["customer.customer_id"] = i, ["customer.account_code"] = "A" })]),
            ["subreports"] = new JsonObject { ["/1"] = new JsonArray() },         };
        var (pdf, warnings) = await RunningTotalPageFooterTests.RenderPipelineAsync(report, layout, rows);
        var lines = RunningTotalPrintTests.Lines(pdf).Where(l => l.Contains("SEQLEFT", StringComparison.Ordinal) || l.Contains("not found", StringComparison.Ordinal));
        if (colour != null)
        {
            using var file = UglyToad.PdfPig.PdfDocument.Open(pdf);
            return [.. lines, .. warnings, .. file.GetPages().Select(page => "red " + string.Concat(page.Letters.Where(l => l.Color.ToRGBValues() == (1, 0, 0)).Select(l => l.Value)).Trim())];
        }
        Assert.Empty(warnings);
        return lines.ToArray();
    }

    [Fact]
    public async Task ABreakKeepsTheOwnPageNumberInAGrowingTextInTwoFonts()
    {
        // The engine lays out such a text when it measures it, on the page that the copy comes from.
        byte[] bytes = Break(Report("field", 0), "Details", "NewPageAfter", "Not OnLastRecord");
        var report = RptParser.Parse(new MemoryStream(bytes)).Report!;
        var footer = report.Sections.Single(s => s.Type == SectionType.PageFooter);
        footer.HeightTwips = 900;
        footer.Objects.Add(new TextObject
        {
            Name = "Mixed", Bounds = new(0, 400, 4000, 300), Text = "Side {Page Number}", Format = new() { FontName = "Arial", FontSize = 9, CanGrow = true },
            Runs = [new("Side ", "Arial", 9, true, false, false), new("{Page Number}", "Arial", 9, false, true, false)]
        });
        var rows = new JsonObject { ["rows"] = JsonNode.Parse(Rows(3).GetRawText()) };
        var (lines, warnings) = await RunningTotalPageFooterTests.PrintPipelineAsync(report, ReportDocument.Open(bytes).Layout, rows);
        Assert.Empty(warnings);
        Assert.Equal(["1 Side 1", "2 Side 2", "3 Side 3"], lines.Where(l => l.Contains("Side", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ACoverPageShowsATotalOfAllRecords()
    {
        byte[] report = WithFormula(Report("label", 0), "Number", "Sum({customer.credit_limit})");
        report = ReportDocument.Open(report).InsertControl(new("", Section(report, "Report header"), "Text", "Cover", new(0, 0, 3000, 200), "Cover"));
        Assert.Equal(["450.00", "450.00"], await Amounts(Break(report, "Report header", "NewPageAfter", null), 9));
    }

    [Fact]
    public async Task AColourThatReadsTheGroupLeavesTheAmountOnItsRecord()
    {
        // Tier A has rows 1 to 5. The first page ends inside tier B, or after row 5.
        foreach (int rows in new[] { 9, 70 })
        {
            byte[] report = Format(Report("field", 1), "FootAmount",
                new PropertyEdit("FontColor", Formula: "WhilePrintingRecords; if GroupNumber = 1 then crRed else crBlue", Syntax: "Crystal"));
            if (rows == 9) report = Break(report, "Group footer 0", "NewPageAfter", "Not OnLastRecord");
            using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, Rows(rows))).Pdf);
            Assert.True(pdf.NumberOfPages >= 2);
            foreach (var page in pdf.GetPages())
            {
                var words = page.GetWords().ToArray();
                var label = Assert.Single(words, w => w.Text == Label);
                var amount = Assert.Single(words, w => w != label && Math.Abs(w.Letters[0].StartBaseLine.Y - label.Letters[0].StartBaseLine.Y) < 2);
                int last = words.Where(w => w.Text.StartsWith("Row", StringComparison.Ordinal)).Select(w => int.Parse(w.Text.AsSpan(3), CultureInfo.InvariantCulture)).DefaultIfEmpty(rows).Max();
                Assert.Equal($"{last * 10}.00", amount.Text);
                Assert.Equal(last <= 5 ? (1, 0, 0) : (0, 0, 1), Colour(amount));
            }
        }
    }

    [Fact]
    public async Task ALinkOnAPictureInTheFooterFollowsTheRecordOfItsPage()
    {
        byte[] report = Report("field", 0);
        report = ReportDocument.Open(report).InsertControl(new("", Section(report, "Page footer"), "Picture", "Logo1", new(4000, 0, 0, 0))
            { Image = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PictureMark.png")) });
        report = Format(report, "Logo1", new PropertyEdit("HyperlinkType", "0"),
            new PropertyEdit("Hyperlink", Formula: "\"https://example.invalid/\" & {customer.name}", Syntax: "Crystal"));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, Rows(70))).Pdf);
        Assert.True(pdf.NumberOfPages >= 2);
        foreach (var page in pdf.GetPages())
        {
            string last = page.GetWords().Last(w => w.Text.StartsWith("Row", StringComparison.Ordinal)).Text;
            Assert.Equal("https://example.invalid/" + last, Assert.Single(page.GetHyperlinks()).Uri);
        }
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

    [Fact]
    public async Task AHiddenFirstDetailSectionDoesNotMoveTheFooterToItsRecord()
    {
        // Row 4 prints only its second section, which starts a page. The first page ends with row 3.
        byte[] report = SectionAreaPagingTests.WithAreaNewPage(Report("field", 0), "", sectionTag: 149, duplicateSectionCount: 2);
        int[] details = ReportDocument.Open(report).Layout.Sections.Select((s, i) => (s.Name, Index: i))
            .Where(s => s.Name.StartsWith("Details", StringComparison.Ordinal)).Select(s => s.Index).ToArray();
        Assert.Equal(2, details.Length);
        void Rule(int section, string property, string formula) => report = ReportDocument.Open(report).SetObjectFormat(
            new(new FormatTarget("", Section: section), [new PropertyEdit(property, Formula: formula, Syntax: "Crystal")]));
        Rule(details[0], "SectionSuppress", "{customer.credit_limit} >= 40");
        Rule(details[1], "SectionSuppress", "{customer.credit_limit} < 40");
        Rule(details[1], "NewPageBefore", "{customer.credit_limit} = 40");
        Assert.Equal(["30.00", "90.00"], await Amounts(report, 9));
    }

    [Fact]
    public async Task AFooterLinkFollowsTheRecordItShows()
    {
        byte[] report = Format(Report("field", 0), "FootAmount", new PropertyEdit("HyperlinkType", "0"),
            new PropertyEdit("Hyperlink", Formula: "\"https://example.invalid/\" & {customer.name}", Syntax: "Crystal"));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(Break(report, "Details", "NewPageAfter", "{customer.credit_limit} = 40"), Rows(70))).Pdf);
        foreach (var page in pdf.GetPages())
        {
            string last = page.GetWords().Last(w => w.Text.StartsWith("Row", StringComparison.Ordinal)).Text;
            Assert.Equal("https://example.invalid/" + last, Assert.Single(page.GetHyperlinks()).Uri);
        }
        Assert.True(pdf.NumberOfPages >= 3);
    }

    [Fact]
    public async Task AFooterReportsTheErrorOfTheRecordItShows()
    {
        byte[] With(string subscript) => WithFormula(Report("label", 0), "Number", $"Len({{customer.name}}[{subscript}])");
        // The first page is full after its last row, and the engine prints its footer with the next one.
        using var whole = PdfDocument.Open((await PrintedReport.RenderAsync(With("1"), Rows(70))).Pdf);
        Assert.Equal(2, whole.NumberOfPages);
        int last = whole.GetPage(1).GetWords().Where(w => w.Text.StartsWith("Row", StringComparison.Ordinal)).Max(w => int.Parse(w.Text.AsSpan(3), CultureInfo.InvariantCulture));
        string Fails(int row) => FormattableString.Invariant($"If {{customer.credit_limit}} = {row * 10} Then 0 Else 1");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(With(Fails(last)), Rows(70)));
        Assert.StartsWith(FormattableString.Invariant($"@FootValue on row {last}:"), error.Message);
        using var next = PdfDocument.Open((await PrintedReport.RenderAsync(With(Fails(last + 1)), Rows(70))).Pdf);
        Assert.Equal(2, next.NumberOfPages);
    }

    [Fact]
    public async Task AFooterReportsTheDivisionByZeroOfTheRecordItShows()
    {
        byte[] With(int row) => WithFormula(Report("label", 0), "Number", FormattableString.Invariant($"Sum({{customer.credit_limit}}) / ({{customer.credit_limit}} - {row * 10})"));
        using var whole = PdfDocument.Open((await PrintedReport.RenderAsync(With(-1), Rows(70))).Pdf);
        int last = whole.GetPage(1).GetWords().Where(w => w.Text.StartsWith("Row", StringComparison.Ordinal)).Max(w => int.Parse(w.Text.AsSpan(3), CultureInfo.InvariantCulture));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(With(last), Rows(70)));
        Assert.Equal("@FootValue: Division by zero.", error.Message);
        // The engine prints the first footer with the record after it, which prints no footer of its own.
        using var next = PdfDocument.Open((await PrintedReport.RenderAsync(With(last + 1), Rows(70))).Pdf);
        Assert.Equal(2, next.NumberOfPages);
    }

    [Theory]
    // A label that prints on the last record only, and one that prints on record 4 only.
    [InlineData("Not OnLastRecord", "", Label)]
    [InlineData("RecordNumber <> 4", Label, "")]
    public async Task ALabelHiddenByThePositionOfTheRecordFollowsItsPage(string hidden, string first, string second)
    {
        byte[] report = Format(Report("field", 0), Label, new PropertyEdit("Suppress", Formula: hidden, Syntax: "Crystal"));
        report = Break(report, "Details", "NewPageAfter", "{customer.credit_limit} = 40");
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, Rows(9))).Pdf);
        Assert.Equal([first, second], pdf.GetPages().Select(p => string.Concat(p.GetWords().Where(w => w.Text == Label).Select(w => w.Text))));
        Assert.Equal(["40.00", "90.00"], pdf.GetPages().Select(p => p.GetWords().Last(w => w.Text.EndsWith(".00", StringComparison.Ordinal)).Text));
    }

    // A rule with the same answer for every record has to print as the fixed setting does, with the same rows on
    // each page. SP40 is not measured here: the expected pages are those of the setting in the same report.
    [Theory]
    [InlineData("count", true)]
    [InlineData("count", false)]
    [InlineData("growing count", true)]
    [InlineData("growing count", false)]
    [InlineData("text with room", true)]
    [InlineData("text with room", false)]
    [InlineData("text that grows", true)]
    [InlineData("text that grows", false)]
    public async Task ARecordRuleWithOneAnswerLeavesTheFullPagesOfTheFixedSetting(string probe, bool hides)
    {
        byte[] shown = WithProbe(probe), hidden = Format(shown, "FootProbe", new PropertyEdit("Suppress", "true"));
        byte[] setting = hides ? hidden : shown;
        byte[] rule = Format(shown, "FootProbe", new PropertyEdit("Suppress", Formula: hides ? "{customer.credit_limit} > 0" : "{customer.credit_limit} < 0", Syntax: "Crystal"));
        var pages = await Feet(setting, 125);
        Assert.NotEqual(pages, await Feet(hides ? shown : hidden, 125));
        int last = pages[0].Last;
        Assert.InRange(last, 2, 124);
        // The rows that fill the first page, one more, and enough for a page between the first and the last.
        foreach (int count in new[] { last, last + 1, 125 })
            Assert.Equal(await Feet(setting, count), await Feet(rule, count));
    }

    // These objects never grow past their own height, so hiding one on a page cannot move a row.
    [Theory]
    [InlineData("count")]
    [InlineData("growing count")]
    [InlineData("pages")]
    [InlineData("text that grows")]
    [InlineData("text with room")]
    public async Task AFooterObjectHiddenByARecordFollowsEachFullPage(string probe)
    {
        byte[] report = WithProbe(probe);
        var shown = await Feet(report, 125);
        var hidden = await Feet(Format(report, "FootProbe", new PropertyEdit("Suppress", "true")), 125);
        Assert.True(shown.Length >= 3, $"{shown.Length} pages");
        Assert.Equal(hidden.Select(f => (f.First, f.Last)), shown.Select(f => (f.First, f.Last)));
        for (int i = 0; i < shown.Length; i++)
        {
            string amount = (shown[i].Last * 10).ToString("#,##0.00", CultureInfo.InvariantCulture);
            Assert.Equal($"{Label} {amount}", hidden[i].Text);
            if (probe is "text with room" or "text that grows") Assert.Equal($"{Label} Notice1 {amount} Notice2 Notice3", shown[i].Text);
            else if (probe == "pages") Assert.Equal($"{Label} Page {i + 1} of {shown.Length} {amount}", shown[i].Text);
            else Assert.Contains(shown[i].Text, new[] { $"{Label} {shown.Length} {amount}", $"{Label} {shown.Length}.00 {amount}" });
        }
        for (int page = 0; page < shown.Length; page++)
            foreach (string comparison in new[] { "=", "<>" })
            {
                byte[] rule = Format(report, "FootProbe", new PropertyEdit("Suppress",
                    Formula: FormattableString.Invariant($"{{customer.credit_limit}} {comparison} {shown[page].Last * 10}"), Syntax: "Crystal"));
                Assert.Equal(shown.Select((f, i) => i == page == (comparison == "=") ? hidden[i] : f), await Feet(rule, 125));
            }
    }

    [Theory]
    [InlineData("pages", "=")]
    [InlineData("pages", "<>")]
    [InlineData("text that grows", "=")]
    [InlineData("text that grows", "<>")]
    public async Task AFieldControlsTheFooterAtAForcedBreak(string kind, string comparison)
    {
        byte[] plain = Break(WithProbe(kind), "Details", "NewPageAfter", "{customer.credit_limit} = 40");
        var shown = await Feet(plain, 9);
        var hidden = await Feet(Format(plain, "FootProbe", new PropertyEdit("Suppress", "true")), 9);
        Assert.Equal(2, shown.Length);
        Assert.Equal(2, hidden.Length);
        Assert.All(shown, f => Assert.Contains(kind == "pages" ? "of 2" : "Notice3", f.Text));
        Assert.All(hidden, f => Assert.DoesNotContain(kind == "pages" ? "of 2" : "Notice3", f.Text));
        byte[] conditional = Format(plain, "FootProbe", new PropertyEdit("Suppress", Formula: $"{{customer.credit_limit}} {comparison} 40", Syntax: "Crystal"));
        Assert.Equal(comparison == "=" ? new[] { hidden[0], shown[1] } : [shown[0], hidden[1]], await Feet(conditional, 9));
    }

    [Theory]
    [InlineData("count")]
    [InlineData("pages")]
    public async Task APageBeforeTheFirstDetailStillKnowsTheFinalPageCount(string kind)
    {
        byte[] report = WithProbe(kind);
        report = ReportDocument.Open(report).InsertControl(new("", Section(report, "Report header"), "Text", "Title", new(0, 0, 3400, 12400), "Title"));
        report = ReportDocument.Open(report).InsertControl(new("", Section(report, "Details"), "Text", "Block", new(0, 0, 2000, 4500), "Block"));
        var plain = await Feet(report, 3);
        Assert.True(plain.Length > 1);
        Assert.Equal(0, plain[0].First);
        Assert.Contains(Label, plain[0].Text);
        Assert.StartsWith(kind == "pages" ? $"{Label} Page 1 of {plain.Length} " : $"{Label} {plain.Length} ", plain[0].Text);
        var conditional = Format(report, "FootProbe", new PropertyEdit("Suppress", Formula: "{customer.credit_limit} < 0", Syntax: "Crystal"));
        Assert.Equal(plain, await Feet(conditional, 3));
    }

    // The first and last row of a page, and its footer: the words on the line of the label, then those below it.
    private sealed record Foot(int First, int Last, string Text);

    private static async Task<Foot[]> Feet(byte[] report, int rows)
    {
        var printed = await PrintedReport.RenderAsync(report, Rows(rows));
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        return pdf.GetPages().Select(page =>
        {
            static double Baseline(Word word) => word.Letters[0].StartBaseLine.Y;
            var words = page.GetWords().ToArray();
            int[] records = [.. words.Where(w => w.Text.StartsWith("Row", StringComparison.Ordinal)).Select(w => int.Parse(w.Text.AsSpan(3), CultureInfo.InvariantCulture))];
            var label = words.SingleOrDefault(w => w.Text == Label);
            string text = label == null ? "no footer" : string.Join(' ', words.Where(w => Math.Abs(Baseline(w) - Baseline(label)) < 2).OrderBy(w => w.Letters[0].StartBaseLine.X)
                .Concat(words.Where(w => Baseline(w) <= Baseline(label) - 2).OrderByDescending(Baseline)).Select(w => w.Text));
            return new Foot(records.DefaultIfEmpty(0).Min(), records.DefaultIfEmpty(0).Max(), text);
        }).ToArray();
    }

    // One more object between the label and the amount. The width of the text holds one of its three words on a line.
    private static byte[] WithProbe(string probe)
    {
        byte[] report = Report("field", 0);
        int band = Section(report, "Page footer");
        if (probe == "pages")
            return ReportDocument.Open(report).InsertControl(new("", band, "Field", "FootProbe", new(4000, 0, 2200, 200))
                { BindingKind = "Special", Binding = "Page N of M" });
        report = ReportDocument.Open(report).InsertControl(probe.EndsWith("count", StringComparison.Ordinal)
            ? new("", band, "Field", "FootProbe", new(4000, 0, 1400, 200)) { BindingKind = "Special", Binding = "Total Page Count" }
            : new("", band, "Text", "FootProbe", new(4000, 0, 1000, probe == "text with room" ? 800 : 200), "Notice1 Notice2 Notice3"));
        return probe == "count" ? report : Format(report, "FootProbe", new PropertyEdit("CanGrow", "true"));
    }

    // A label that a field of the record hides, beside an amount that always prints. SP40 is not measured
    // here: the label follows the record that the amount shows.
    [Theory]
    [InlineData("{customer.credit_limit} = 40", "Row4: 40.00", "Row9: FootLabel 90.00")]
    [InlineData("{customer.credit_limit} <> 40", "Row4: FootLabel 40.00", "Row9: 90.00")]
    public async Task ALabelHiddenByAFieldFollowsTheRecordOfItsPageAtABreak(string hidden, string first, string second)
    {
        byte[] report = Format(Report("field", 0), Label, new PropertyEdit("Suppress", Formula: hidden, Syntax: "Crystal"));
        Assert.Equal([first, second], await FooterLines(Break(report, "Details", "NewPageAfter", "{customer.credit_limit} = 40"), 9));
    }

    [Theory]
    [InlineData("=", "", "FootLabel ")]
    [InlineData("<>", "FootLabel ", "")]
    public async Task ALabelHiddenByAFieldFollowsTheRecordOfItsPageOnAFullPage(string comparison, string first, string second)
    {
        // The row that ends the first page comes from a print without the condition.
        byte[] report = Report("field", 0);
        string[] plain = await FooterLines(report, 70);
        Assert.Equal(2, plain.Length);
        int last = int.Parse(plain[0].AsSpan(3, plain[0].IndexOf(':') - 3), CultureInfo.InvariantCulture);
        Assert.InRange(last, 2, 69);
        Assert.Equal([$"Row{last}: FootLabel {last * 10}.00", "Row70: FootLabel 700.00"], plain);
        report = Format(report, Label, new PropertyEdit("Suppress", Formula: FormattableString.Invariant($"{{customer.credit_limit}} {comparison} {last * 10}"), Syntax: "Crystal"));
        Assert.Equal([$"Row{last}: {first}{last * 10}.00", $"Row70: {second}700.00"], await FooterLines(report, 70));
    }

    // The converter can put the footer in the table of the groups. The tiers have 150 and 300.
    [Theory]
    [InlineData("Sum({customer.credit_limit}, {customer.tier}) < 150")]
    [InlineData("Sum({customer.credit_limit}) < 400")]
    public async Task ARuleWithATotalKeepsTheFooterOfItsPage(string hidden)
    {
        byte[] report = Format(Report("field", 1), "FootAmount", new PropertyEdit("Suppress", Formula: hidden, Syntax: "Crystal"), new PropertyEdit("DecimalPlaces", Formula: "2", Syntax: "Crystal"));
        report = Break(report, "Details", "NewPageAfter", "{customer.credit_limit} = 40");
        Assert.Equal(["40.00", "90.00"], await Amounts(report, 9));
        Assert.Equal(["40.00", "90.00"], await Amounts(TopNPrintTests.Select(report, "Group selection", "Sum({customer.credit_limit}, {customer.tier}) > 0"), 9));
    }

    // The tiers have 150 and 300. The total counts both, also when only the second prints, with a break after 70.
    [Theory]
    [InlineData(0, 40)]
    [InlineData(200, 70)]
    public async Task EveryFooterHasTheTotalOfTheReportBesideAGroupSelection(int least, int after)
    {
        byte[] report = Break(WithFormula(Report("label", 1), "Number", "Sum({customer.credit_limit})"), "Details", "NewPageAfter", $"{{customer.credit_limit}} = {after}");
        Assert.Equal(["450.00", "450.00"], await Amounts(TopNPrintTests.Select(report, "Group selection", $"Sum({{customer.credit_limit}}, {{customer.tier}}) > {least}"), 9));
    }

    [Fact]
    public async Task ARecordNumberInTheFooterIsThatOfTheLastRecordOnThePage()
    {
        byte[] report = WithFormula(Report("label", 0), "Number", "RecordNumber");
        Assert.Equal(["4.00", "9.00"], await Amounts(Break(report, "Details", "NewPageAfter", "{customer.credit_limit} = 40"), 9));
    }

    [Theory]
    // A formula that runs while the report prints, and a condition on the footer's label.
    [InlineData("FootAmount", "FontColor", "if RecordNumber = 1 then crRed else crBlue")]
    [InlineData(Label, "Suppress", "{customer.credit_limit} = 90")]
    public async Task ACoverPageHasNoFooterThatDependsOnACondition(string name, string property, string formula)
    {
        byte[] report = Format(Report("field", 0), name, new PropertyEdit(property, Formula: formula, Syntax: "Crystal"));
        report = ReportDocument.Open(report).InsertControl(new("", Section(report, "Report header"), "Text", "Cover", new(0, 0, 3000, 200), "Cover"));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(Break(report, "Report header", "NewPageAfter", null), Rows(9))).Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        Assert.Equal(["Cover"], pdf.GetPage(1).GetWords().Select(w => w.Text));
        Assert.Contains(pdf.GetPage(2).GetWords(), w => w.Text == "90.00");
    }

    [Fact]
    public async Task ACoverPageDoesNotShowALaterRecordWhenTheFirstIsHidden()
    {
        byte[] report = Report("field", 0);
        report = ReportDocument.Open(report).InsertControl(new("", Section(report, "Report header"), "Text", "Cover", new(0, 0, 3000, 200), "Cover"));
        report = Break(Break(report, "Report header", "NewPageAfter", null), "Details", "SectionSuppress", "{customer.credit_limit} = 10");
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, Rows(9))).Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        Assert.DoesNotContain(pdf.GetPage(1).GetWords(), w => w.Text == "20.00");
        Assert.Contains(pdf.GetPage(2).GetWords(), w => w.Text == Label);
    }

    [Theory]
    // The tall row has a row below it, or is the last one, with only the report footer below it.
    [InlineData(2)]
    [InlineData(3)]
    public async Task ARowThatStartsOnAPageAndEndsOnTheNextCountsOnBoth(int tall)
    {
        // One row is taller than a page. Each page that shows a part of it has its amount in the footer.
        string[] lines = [.. Enumerable.Range(1, 90).Select(n => $"Line{n}")];
        byte[] report = Report("field", 0);
        report = Format(report, ReportDocument.Open(report).Layout.Sections.SelectMany(s => s.Objects).First(o => o.Binding == "customer.name").Name,
            new PropertyEdit("CanGrow", "true"));
        var rows = JsonSerializer.SerializeToElement(Enumerable.Range(1, 3).Select(i => new Dictionary<string, object?>
        {
            ["customer.name"] = i == tall ? string.Join("\r\n", lines) : $"Row{i}",
            ["customer.account_code"] = $"A{i}", ["customer.tier"] = "A", ["customer.credit_limit"] = i * 10m
        }));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, rows)).Pdf);
        Assert.True(pdf.NumberOfPages >= 2);
        var printed = new List<string>();
        int last = 0;
        foreach (var page in pdf.GetPages())
        {
            var words = page.GetWords().ToArray();
            var label = Assert.Single(words, w => w.Text == Label);
            // From the top of the page down, whatever the order in the file.
            var body = words.Where(w => w.Text == Closing || w.Text.StartsWith("Row", StringComparison.Ordinal) || w.Text.StartsWith("Line", StringComparison.Ordinal))
                .OrderByDescending(w => w.Letters[0].StartBaseLine.Y).ToArray();
            Assert.True(body.Length > 0, $"Page {page.Number} has only its footer.");
            Assert.All(body, w => Assert.True(w.Letters[0].StartBaseLine.Y >= label.BoundingBox.Top, $"{w.Text} on page {page.Number} is not above the footer."));
            printed.AddRange(body.Select(w => w.Text));
            foreach (string text in body.Select(w => w.Text).Where(t => t != Closing))
                last = text.StartsWith("Line", StringComparison.Ordinal) ? tall : int.Parse(text.AsSpan(3), CultureInfo.InvariantCulture);
            Assert.Equal($"{last * 10}.00", Assert.Single(words, w => w != label && Math.Abs(w.Letters[0].StartBaseLine.Y - label.Letters[0].StartBaseLine.Y) < 2).Text);
        }
        // Every line prints once and in order, between the rows around it.
        Assert.Equal([.. Enumerable.Range(1, 3).SelectMany(i => i == tall ? lines : [$"Row{i}"]), Closing], printed);
    }

    [Theory]
    [InlineData("\"Side\" & ToText(PageNumber, 0) & \"av\" & ToText(TotalPageCount, 0)", "Side1av2", "Side2av2")]
    // A page number inside a formula that hides the text: the first page has no label.
    [InlineData("If PageNumber = 1 Then \"\" Else \"Later\"", "", "Later")]
    public async Task APageNumberInTheFooterIsThatOfItsOwnPage(string formula, string first, string second)
    {
        byte[] report = ReportDocument.Open(Report("field", 0)).SetScript(new("", "FootPage", "Crystal", "String", formula));
        report = ReportDocument.Open(report).InsertControl(new("", Section(report, "Page footer"), "Field", "FootNumber", new(4000, 0, 3000, 200))
            { BindingKind = "Formula", Binding = "@FootPage" });
        report = Break(report, "Report footer", "NewPageBefore", null);
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, Rows(9))).Pdf);
        Assert.Equal([first, second], pdf.GetPages().Select(p => string.Concat(p.GetWords().Select(w => w.Text)
            .Where(t => t.StartsWith("Side", StringComparison.Ordinal) || t == "Later"))));
        Assert.All(pdf.GetPages(), p => Assert.Contains(p.GetWords(), w => w.Text == Label));
    }

    [Fact]
    public async Task PageNOfMRepeatsWithItsFooter()
    {
        byte[] report = Report("field", 0);
        report = ReportDocument.Open(report).InsertControl(new("", Section(report, "Page footer"), "Field", "FootPages", new(4000, 0, 3000, 200))
            { BindingKind = "Special", Binding = "Page N of M" });
        report = Break(report, "Report footer", "NewPageBefore", null);
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, Rows(9))).Pdf);
        Assert.Equal(["Page1of2", "Page2of2"], pdf.GetPages().Select(p => string.Concat(p.GetWords()
            .SkipWhile(w => w.Text != "Page").Take(4).Select(w => w.Text))));
    }

    [Fact]
    public void ALabelsPageNumberMarkIsCopiedWithoutTheFootersOwnMark()
    {
        // PrintVariables and PrintCaptionDecorations find their marks at the start of a bookmark.
        const string mark = "\"Label|\" & Globals!PageNumber";
        var copy = Assert.Single(HeaderCopies("=\"Side \" & Globals!PageNumber", "=" + mark));
        Assert.EndsWith($"|\" & ({mark})", copy.Element("Bookmark")!.Value);
    }

    [Fact]
    public void APageNumberCopyWritesOutFormulasButNotAQuotedText()
    {
        var copy = Assert.Single(HeaderCopies("=\"See Fields!Side.Value \"\"on\"\" \" & Fields!Side.Value & Fields!Note.Value", null,
            ("Side", "=IIf(Globals!PageNumber = 1, \"First\", \"Later\")"), ("Note", "a \"b\"")));
        Assert.Equal("=\"See Fields!Side.Value \"\"on\"\" \" & (IIf(Globals!PageNumber = 1, \"First\", \"Later\")) & (\"a \"\"b\"\"\")", copy.Element("Value")!.Value);
    }

    [Fact]
    public void FormulasThatMultiplyAreNotWrittenOut()
    {
        // Eight levels, each with the one before it five times, would give 390,625 copies of the first.
        var levels = Enumerable.Range(1, 8).Select(i => ($"L{i}", "=" + string.Join(" & ", Enumerable.Repeat($"Fields!L{i - 1}.Value", 5))));
        Assert.Empty(HeaderCopies("=Fields!L7.Value", null, [("L0", "=CStr(Globals!PageNumber)"), .. levels]));
    }

    [Fact]
    public void AFormulaIsReadOnceAlsoWhenItsTextNamesItManyTimes()
    {
        // Followed again each time, these names would give 25 billion steps.
        string text = "\"" + string.Concat(Enumerable.Repeat("Fields!Self.Value ", 20)) + "\"";
        var copy = Assert.Single(HeaderCopies("=Fields!Self.Value", null, ("Self", $"={text} & Globals!PageNumber")));
        Assert.Equal($"=({text} & Globals!PageNumber)", copy.Element("Value")!.Value);
    }

    // No section prints, so the page has no last section for the label to follow. SP40 is not measured here:
    // the label follows the record of the amount beside it, which comes from a print without the condition.
    [Theory]
    [InlineData(null)]
    [InlineData("{customer.credit_limit} > 0")]
    public async Task ALabelHiddenByAFieldFollowsTheAmountWhenEverySectionIsSuppressed(string? suppress)
    {
        byte[] report = WithoutSections(Report("field", 0), suppress);
        string[] plain = await OnlyPage(report, 9);
        AssertOnlyTheFooterPrints(plain);
        string amount = Assert.Single(plain, w => w.EndsWith(".00", StringComparison.Ordinal));
        decimal credit = decimal.Parse(amount, NumberStyles.Number, CultureInfo.InvariantCulture);
        foreach (var (comparison, shown) in new[] { ("=", false), ("<>", true) })
        {
            string hidden = FormattableString.Invariant($"{{customer.credit_limit}} {comparison} {credit:0}");
            Assert.Equal(shown ? plain : plain.Where(w => w != Label), await OnlyPage(HideLabel(report, hidden), 9));
        }
    }

    // Without records a comparison with a field does not hide the label, and the count of no records does.
    // SP40 is not measured here. The rest of the page is that of a print without the condition.
    [Theory]
    [InlineData("field", false)]
    [InlineData("field", true)]
    [InlineData("label", false)]
    [InlineData("label", true)]
    public async Task ALabelWithAConditionNeedsNoRecord(string footer, bool suppressed)
    {
        byte[] report = Report(footer, 0);
        if (suppressed) report = WithoutSections(report, null);
        string[] plain = await OnlyPage(report, 0);
        Assert.Single(plain, w => w == Label);
        if (suppressed) AssertOnlyTheFooterPrints(plain);
        Assert.Equal(plain, await OnlyPage(HideLabel(report, "{customer.credit_limit} = 40"), 0));
        Assert.Equal(plain.Where(w => w != Label), await OnlyPage(HideLabel(report, "Count({customer.credit_limit}) = 0 Or {customer.credit_limit} = 40"), 0));
    }

    private static byte[] HideLabel(byte[] report, string formula) =>
        Format(report, Label, new PropertyEdit("Suppress", Formula: formula, Syntax: "Crystal"));

    // The sections that could give the footer a record, suppressed by the checkbox or by a formula.
    private static byte[] WithoutSections(byte[] report, string? formula) =>
        Break(Break(report, "Details", "SectionSuppress", formula), "Report footer", "SectionSuppress", formula);

    private static void AssertOnlyTheFooterPrints(string[] words)
    {
        Assert.Single(words, w => w == Label);
        Assert.DoesNotContain(words, w => w == Closing || w.StartsWith("Row", StringComparison.Ordinal));
    }

    // The words of a print with one page, in an order that does not depend on their places.
    private static async Task<string[]> OnlyPage(byte[] report, int rows)
    {
        var printed = await PrintedReport.RenderAsync(report, Rows(rows));
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        return [.. Assert.Single(pdf.GetPages()).GetWords().Select(w => w.Text).Order(StringComparer.Ordinal)];
    }

    // The copies that the pass makes in the page header of a label with this value and bookmark.
    private static XElement[] HeaderCopies(string value, string? bookmark, params (string Name, string Value)[] formulas)
    {
        XElement Cell(params XElement[] items) => new("TableRow", new XElement("Height", "12pt"), new XElement("TableCells", new XElement("TableCell", new XElement("ReportItems", items))));
        XElement Box(string name, string value) => new("Textbox", new XAttribute("Name", name), new XElement("Value", value));
        var label = Box("Label", value);
        if (bookmark != null) label.Add(new XElement("Bookmark", bookmark));
        var rdl = new XElement("Report",
            new XElement("DataSets", new XElement("DataSet", new XAttribute("Name", "DataSet1"), new XElement("Fields",
                new XElement("Field", new XAttribute("Name", "Amount"), new XElement("DataField", "Amount")),
                formulas.Select(f => new XElement("Field", new XAttribute("Name", f.Name), new XElement("Value", f.Value)))))),
            new XElement("Body", new XElement("ReportItems", new XElement("Table", new XAttribute("Name", "Table1"),
                new XElement("Custom", new XElement("FooterRowsAtBottomOfPage", "2")), new XElement("DataSetName", "DataSet1"),
                new XElement("TableColumns", new XElement("TableColumn", new XElement("Width", "100pt"))),
                new XElement("Details", new XElement("TableRows", Cell(Box("Row", "=Fields!Amount.Value")),
                    Cell(new XElement("Rectangle", new XAttribute("Name", "Break"), new XElement("PageBreakAtEnd", "true"))))),
                new XElement("Footer", new XElement("TableRows", Cell(label), Cell(Box("Amount", "=Fields!Amount.Value"))))))));
        return XElement.Parse(new PrintPageFooterRecords().Rewrite(rdl.ToString())).Elements("PageHeader").Descendants("Textbox").ToArray();
    }

    // The amount beside the label in each page's footer.
    private static async Task<string[]> Amounts(byte[] report, int rows)
    {
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, Rows(rows))).Pdf);
        return pdf.GetPages().Select(page =>
        {
            var words = page.GetWords().ToArray();
            var label = Assert.Single(words, w => w.Text == Label);
            return Assert.Single(words, w => w != label && Math.Abs(w.Letters[0].StartBaseLine.Y - label.Letters[0].StartBaseLine.Y) < 2).Text;
        }).ToArray();
    }

    // The last row of each page and the words on its lowest line. The details print the amount as well, so a
    // page without its footer gives the whole line of a row here.
    private static async Task<string[]> FooterLines(byte[] report, int rows)
    {
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, Rows(rows))).Pdf);
        return pdf.GetPages().Select(page =>
        {
            var words = page.GetWords().ToArray();
            int last = words.Where(w => w.Text.StartsWith("Row", StringComparison.Ordinal)).Max(w => int.Parse(w.Text.AsSpan(3), CultureInfo.InvariantCulture));
            double lowest = words.Min(w => w.Letters[0].StartBaseLine.Y);
            return $"Row{last}: " + string.Join(' ', words.Where(w => w.Letters[0].StartBaseLine.Y - lowest < 2)
                .OrderBy(w => w.Letters[0].StartBaseLine.X).Select(w => w.Text));
        }).ToArray();
    }

    private static byte[] WithFormula(byte[] report, string type, string formula)
    {
        report = ReportDocument.Open(report).SetScript(new("", "FootValue", "Crystal", type, formula));
        return ReportDocument.Open(report).InsertControl(new("", Section(report, "Page footer"), "Field", "FootAmount", new(8000, 0, 2400, 200))
            { BindingKind = "Formula", Binding = "@FootValue" });
    }

    private static byte[] Format(byte[] report, string name, params PropertyEdit[] edits)
    {
        var doc = ReportDocument.Open(report);
        var item = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);
        return doc.SetObjectFormat(new(new FormatTarget("", item.FormatIndex!.Value), edits));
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
