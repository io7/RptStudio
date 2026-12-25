using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;

namespace RptStudio.Tests;

public sealed class PageSectionVisibilityTests
{
    private static byte[] InventedReport(
        string? pageHeaderSuppress = null,
        string? pageFooterSuppress = null,
        string syntax = "Crystal",
        bool defaultNulls = false,
        bool headerContent = true,
        bool footerContent = true,
        string? helperName = null,
        string? helperFormula = null,
        string helperSyntax = "Crystal",
        bool sharedWriter = false)
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("Ledger", [
            new("Code", TableColumnType.Text),
            new("Status", TableColumnType.Text)
        ]));
        int Section(string name) => doc.Layout.Sections.ToList().FindIndex(s => s.Name == name);
        int ph = Section("Page header");
        int det = Section("Details");
        int pf = Section("Page footer");

        doc = ReportDocument.Open(doc.InsertControl(new("", det, "Field", "RowCode", new(0, 0, 2400, 220)) { Binding = "Ledger.Code" }));
        doc = ReportDocument.Open(doc.InsertControl(new("", det, "Field", "RowStatus", new(2600, 0, 1200, 220)) { Binding = "Ledger.Status" }));

        if (sharedWriter)
        {
            doc = ReportDocument.Open(doc.SetScript(new("", "SetFlag", "Crystal", "String",
                "WhilePrintingRecords; Shared BooleanVar hideIt := ({Ledger.Status} = \"X\"); \"\"")));
            doc = ReportDocument.Open(doc.InsertControl(new("", det, "Field", "SetFlagObj", new(4000, 0, 1000, 220))
            {
                BindingKind = "Formula",
                Binding = "@SetFlag"
            }));
        }

        if (headerContent)
            doc = ReportDocument.Open(doc.InsertControl(new("", ph, "Text", "HeaderMark", new(0, 0, 2400, 220), "HEADER_MARK")));
        if (footerContent)
            doc = ReportDocument.Open(doc.InsertControl(new("", pf, "Text", "FooterMark", new(0, 0, 2400, 220), "FOOTER_MARK")));

        if (helperName != null && helperFormula != null)
            doc = ReportDocument.Open(doc.SetScript(new("", helperName, helperSyntax, "Boolean", helperFormula)));

        if (pageHeaderSuppress != null)
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: ph),
                [new("SectionSuppress", Value: "false", Formula: pageHeaderSuppress, Syntax: syntax) { DefaultValuesForNulls = defaultNulls }])));
        if (pageFooterSuppress != null)
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: pf),
                [new("SectionSuppress", Value: "false", Formula: pageFooterSuppress, Syntax: syntax) { DefaultValuesForNulls = defaultNulls }])));

        return doc.SaveDesign(new());
    }

    private static JsonElement Rows(Func<int, string> statusFor, int count = 90) =>
        JsonSerializer.SerializeToElement(new
        {
            rows = Enumerable.Range(1, count).Select(i => new { Code = $"R{i:000}", Status = statusFor(i) })
        });

    private static async Task<(bool[] Shown, IReadOnlyList<string> Warnings)> PrintVisibility(byte[] report, JsonElement data, string marker)
    {
        var printed = await PrintedReport.RenderAsync(report, data);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var shown = pdf.GetPages().Select(p => ContentOrderTextExtractor.GetText(p).Contains(marker, StringComparison.Ordinal)).ToArray();
        return (shown, printed.Warnings);
    }

    [Theory]
    [InlineData("Page footer", "PageNumber = 1", new[] { false, true, true, true })]
    [InlineData("Page footer", "PageNumber > 1", new[] { true, false, false, false })]
    [InlineData("Page footer", "PageNumber = TotalPageCount", new[] { true, true, true, false })]
    [InlineData("Page footer", "TotalPageCount = 1", new[] { true, true, true, true })]
    [InlineData("Page header", "PageNumber = 1", new[] { false, true, true, true })]
    [InlineData("Page header", "PageNumber > 1", new[] { true, false, false, false })]
    [InlineData("Page footer", "Formula = PageNumber = 1 ' first", new[] { false, true, true, true }, "Basic")]
    [InlineData("Page header", "Formula = PageNumber = _\n 1", new[] { false, true, true, true }, "Basic")]
    [InlineData("Page footer", "Formula = {Ledger.Status} = \"X\" And PageNumber > 1", new[] { true, false, false, false }, "Basic")]
    [InlineData("Page header", "Formula = {Ledger.Status} = \"X\" And PageNumber > 1", new[] { true, false, false, false }, "Basic")]
    [InlineData("Page footer", "{Ledger.Status} > \"W\" And PageNumber > 1", new[] { true, false, false, false })]
    [InlineData("Page header", "{Ledger.Status} > \"W\" And PageNumber > 1", new[] { true, false, false, false })]
    [InlineData("Page footer", "{Ledger.Status} StartsWith \"X\" And PageNumber > 1", new[] { true, false, false, false })]
    [InlineData("Page header", "Formula = {Ledger.Status} StartsWith \"X\" And PageNumber > 1 ' not the first", new[] { true, false, false, false }, "Basic")]
    [InlineData("Page footer", "If {Ledger.Status} = \"X\" Then\nFormula = PageNumber > 1\nElse\nFormula = False\nEnd If", new[] { true, false, false, false }, "Basic")]
    public async Task HandledPageOnlyConditionsPreserveMultiPageOutputWithoutWarnings(string band, string formula, bool[] expected, string syntax = "Crystal")
    {
        byte[] report = band == "Page footer"
            ? InventedReport(pageFooterSuppress: formula, syntax: syntax)
            : InventedReport(pageHeaderSuppress: formula, syntax: syntax);
        string marker = band == "Page footer" ? "FOOTER_MARK" : "HEADER_MARK";

        var (shown, warnings) = await PrintVisibility(report, Rows(_ => "X"), marker);
        Assert.Equal(expected, shown);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("Page footer", "Crystal", "{Ledger.Status} = \"X\"")]
    [InlineData("Page footer", "Basic", "Formula = {Ledger.Status} = \"X\"")]
    [InlineData("Page header", "Crystal", "{Ledger.Status} = \"X\"")]
    [InlineData("Page header", "Basic", "Formula = {Ledger.Status} = \"X\"")]
    public async Task FieldOnlySuppressionWorksAcrossPagesWithoutWarnings(string band, string syntax, string formula)
    {
        byte[] report = band == "Page footer"
            ? InventedReport(pageFooterSuppress: formula, syntax: syntax)
            : InventedReport(pageHeaderSuppress: formula, syntax: syntax);
        string marker = band == "Page footer" ? "FOOTER_MARK" : "HEADER_MARK";
        var data = Rows(i => i <= 28 ? "Y" : i <= 56 ? "X" : "Y");

        var (shown, warnings) = await PrintVisibility(report, data, marker);
        Assert.True(shown.Length >= 3);
        Assert.Contains(true, shown);
        Assert.Contains(false, shown);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("Page footer", false)]
    [InlineData("Page footer", true)]
    [InlineData("Page header", false)]
    [InlineData("Page header", true)]
    public async Task HandledCrystalFieldAndPageNumberConditionEvaluatesPerPageWithoutWarnings(string band, bool viaFormula)
    {
        string expr = "{Ledger.Status} = \"X\" And PageNumber > 1";
        byte[] report = band == "Page footer"
            ? InventedReport(
                pageFooterSuppress: viaFormula ? "{@HideBand}" : expr,
                helperName: viaFormula ? "HideBand" : null,
                helperFormula: viaFormula ? expr : null)
            : InventedReport(
                pageHeaderSuppress: viaFormula ? "{@HideBand}" : expr,
                helperName: viaFormula ? "HideBand" : null,
                helperFormula: viaFormula ? expr : null);
        string marker = band == "Page footer" ? "FOOTER_MARK" : "HEADER_MARK";

        // Rows 1..28 = X, 29..56 = Y, 57..90 = X. Page 1 is always shown (PageNumber = 1);
        // page 2's footer sees row 55 (Y -> shown) while pages 3-4 see X (> 1 -> hidden).
        var xyx = Rows(i => i <= 28 ? "X" : i <= 56 ? "Y" : "X");
        var (shownXyx, warningsXyx) = await PrintVisibility(report, xyx, marker);
        Assert.Empty(warningsXyx);
        Assert.Equal(4, shownXyx.Length);
        Assert.True(shownXyx[0]);
        if (band == "Page footer")
            Assert.Equal([true, true, false, false], shownXyx);
        else
            Assert.False(shownXyx[1]);

        // Rows 1..28 = Y, 29..56 = X, 57..90 = Y. Page 2's footer sees row 55 (X -> hidden),
        // while pages 1, 3 and 4 show the footer.
        var yxy = Rows(i => i <= 28 ? "Y" : i <= 56 ? "X" : "Y");
        var (shownYxy, warningsYxy) = await PrintVisibility(report, yxy, marker);
        Assert.Empty(warningsYxy);
        if (band == "Page footer")
            Assert.Equal([true, false, true, true], shownYxy);
        else
            Assert.Equal([true, true, false, true], shownYxy);
    }

    [Theory]
    [InlineData("Page footer", "Basic", "Formula = If {Ledger.Status} = \"X\" Then PageNumber > 1 Else False", false)]
    [InlineData("Page footer", "Crystal", "{Ledger.Status} = \"X\" And PageNumber > 1", true)]
    [InlineData("Page header", "Crystal", "{Ledger.Status} = \"X\" And PageNumber > 1", true)]
    [InlineData("Page footer", "Crystal", "PrintDate > Date(2000,1,1) And PageNumber > 1", false)]
    [InlineData("Page header", "Crystal", "PrintDate > Date(2000,1,1) And PageNumber > 1", false)]
    public async Task UnresolvedConditionalPageSectionSuppressionEmitsOneExplicitWarning(
        string band, string syntax, string formula, bool defaultNulls)
    {
        byte[] report = band == "Page footer"
            ? InventedReport(pageFooterSuppress: formula, syntax: syntax, defaultNulls: defaultNulls)
            : InventedReport(pageHeaderSuppress: formula, syntax: syntax, defaultNulls: defaultNulls);
        string marker = band == "Page footer" ? "FOOTER_MARK" : "HEADER_MARK";
        var data = Rows(i => i <= 28 ? "Y" : "X");

        var (shown, warnings) = await PrintVisibility(report, data, marker);
        Assert.Equal(4, shown.Length);
        Assert.All(shown, Assert.True);
        string warning = Assert.Single(warnings);
        Assert.StartsWith(band, warning, StringComparison.Ordinal);
        Assert.Contains("suppress condition", warning, StringComparison.OrdinalIgnoreCase);
    }

    // The report engine adds the days to the date, and that is no reason for a warning.
    [Theory]
    [InlineData("Page footer")]
    [InlineData("Page header")]
    public async Task APageBandFollowsASumOfADateAndDays(string band)
    {
        const string formula = "Date(2000,1,1) + 30 < Date(2000,3,1) And PageNumber > 1";
        byte[] report = band == "Page footer" ? InventedReport(pageFooterSuppress: formula) : InventedReport(pageHeaderSuppress: formula);
        var (shown, warnings) = await PrintVisibility(report, Rows(i => i <= 28 ? "Y" : "X"), band == "Page footer" ? "FOOTER_MARK" : "HEADER_MARK");
        Assert.Equal([true, false, false, false], shown);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("Page footer", "{Ledger.Status} = \"X\" And PageNumber = TotalPageCount", false)]
    [InlineData("Page footer", "{Ledger.Status} = \"X\" And TotalPageCount = 1", false)]
    [InlineData("Page footer", "{Ledger.Status} = \"X\" And TotalPageCount = 1", true)]
    [InlineData("Page header", "{Ledger.Status} = \"X\" And PageNumber = TotalPageCount", false)]
    [InlineData("Page header", "PageNumber = TotalPageCount", false)]
    public async Task TotalPageCountInTableBoundPageBandEmitsOneExplicitWarning(string band, string expr, bool viaFormula)
    {
        byte[] report = band == "Page footer"
            ? InventedReport(
                pageFooterSuppress: viaFormula ? "{@HideBand}" : expr,
                helperName: viaFormula ? "HideBand" : null,
                helperFormula: viaFormula ? expr : null)
            : InventedReport(
                pageHeaderSuppress: viaFormula ? "{@HideBand}" : expr,
                helperName: viaFormula ? "HideBand" : null,
                helperFormula: viaFormula ? expr : null);
        string marker = band == "Page footer" ? "FOOTER_MARK" : "HEADER_MARK";

        var (shown, warnings) = await PrintVisibility(report, Rows(_ => "X"), marker);
        Assert.Equal(4, shown.Length);
        string warning = Assert.Single(warnings);
        Assert.StartsWith(band, warning, StringComparison.Ordinal);
        Assert.Contains("total page count", warning, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Page footer", "WhilePrintingRecords; Shared BooleanVar hideIt; hideIt And PageNumber > 1", true, "variable")]
    [InlineData("Page header", "WhilePrintingRecords; Shared BooleanVar hideIt; hideIt And PageNumber > 1", true, "variable")]
    [InlineData("Page footer", "OnLastRecord And PageNumber > 1", false, "record position")]
    [InlineData("Page header", "OnLastRecord And PageNumber > 1", false, "record position")]
    public async Task UnsupportedVariableOrRecordPositionWithPageNumberWarnsExplicitly(
        string band, string formula, bool sharedWriter, string expectedPhrase)
    {
        byte[] report = band == "Page footer"
            ? InventedReport(pageFooterSuppress: formula, sharedWriter: sharedWriter)
            : InventedReport(pageHeaderSuppress: formula, sharedWriter: sharedWriter);
        string marker = band == "Page footer" ? "FOOTER_MARK" : "HEADER_MARK";

        var (shown, warnings) = await PrintVisibility(report, Rows(_ => "X"), marker);
        Assert.Equal(4, shown.Length);
        Assert.All(shown, Assert.True);
        string warning = Assert.Single(warnings);
        Assert.StartsWith(band, warning, StringComparison.Ordinal);
        Assert.Contains(expectedPhrase, warning, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EmptyPageFooterWithMixedFieldAndPageConditionWarnsWhilePageOnlyControlDoesNot()
    {
        var baseBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawingsSpan.rpt"));
        var doc = ReportDocument.Open(baseBytes);
        int pf = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Page footer");
        byte[] pageOnly = doc.SetObjectFormat(new(new("", Section: pf),
            [new("SectionSuppress", Value: "false", Formula: "PageNumber = 1", Syntax: "Crystal")]));
        byte[] mixed = doc.SetObjectFormat(new(new("", Section: pf),
            [new("SectionSuppress", Value: "false", Formula: "PageNumber = 1 And {customer.credit_limit} > 0", Syntax: "Crystal")]));
        var rows = JsonSerializer.SerializeToElement(new
        {
            rows = Enumerable.Range(1, 130).Select(i => new Dictionary<string, object>
            {
                ["customer.tier"] = "Key",
                ["customer.account_code"] = $"K{i:000}",
                ["customer.name"] = $"Name{i}",
                ["customer.credit_limit"] = 100
            })
        });

        var control = await PrintedReport.RenderAsync(pageOnly, rows);
        Assert.Empty(control.Warnings);
        using (var pdf = PdfDocument.Open(control.Pdf))
        {
            Assert.Equal(3, pdf.NumberOfPages);
            Assert.Contains(pdf.GetPage(1).GetWords(), w => w.Text == "K056");
            Assert.DoesNotContain(pdf.GetPage(1).GetWords(), w => w.Text == "K057");
        }

        var unsupported = await PrintedReport.RenderAsync(mixed, rows);
        string warning = Assert.Single(unsupported.Warnings);
        Assert.StartsWith("Page footer", warning, StringComparison.Ordinal);
        Assert.Contains("empty page footer", warning, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BothUnsupportedPageHeaderAndPageFooterWarnOnceEachWithNoDuplicates()
    {
        byte[] report = InventedReport(
            pageHeaderSuppress: "Formula = If {Ledger.Status} = \"X\" Then PageNumber > 1 Else False",
            pageFooterSuppress: "{Ledger.Status} = \"X\" And TotalPageCount = 1",
            syntax: "Basic");
        // Set Page footer back to Crystal so both code paths run in one report.
        var doc = ReportDocument.Open(report);
        int pf = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Page footer");
        report = doc.SetObjectFormat(new(new("", Section: pf),
            [new("SectionSuppress", Value: "false", Formula: "{Ledger.Status} = \"X\" And TotalPageCount = 1", Syntax: "Crystal")]));

        var printed = await PrintedReport.RenderAsync(report, Rows(_ => "X"));
        Assert.Equal(2, printed.Warnings.Count);
        Assert.Single(printed.Warnings, w => w.StartsWith("Page header", StringComparison.Ordinal));
        Assert.Single(printed.Warnings, w => w.StartsWith("Page footer", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Page footer", "Crystal", "// PageNumber = 1", false)]
    [InlineData("Page header", "Crystal", "// PageNumber = 1", false)]
    [InlineData("Page footer", "Crystal", "{Ledger.Status} = \"X\"", true)]
    [InlineData("Page header", "Crystal", "{Ledger.Status} = \"X\"", true)]
    [InlineData("Page footer", "Crystal", "PrintDate > Date(2000,1,1)", false)]
    public async Task CommentsStaticDefaultNullsAndConstantClocksDoNotProduceFalseWarnings(
        string band, string syntax, string formula, bool defaultNulls)
    {
        byte[] report = band == "Page footer"
            ? InventedReport(pageFooterSuppress: formula, syntax: syntax, defaultNulls: defaultNulls)
            : InventedReport(pageHeaderSuppress: formula, syntax: syntax, defaultNulls: defaultNulls);

        var printed = await PrintedReport.RenderAsync(report, Rows(i => i <= 28 ? "Y" : "X"));
        Assert.Empty(printed.Warnings);
    }

    private static JsonElement EmptyRows() =>
        JsonSerializer.SerializeToElement(new { rows = Array.Empty<object>() });

    [Theory]
    [InlineData("Page footer", "Basic", "Formula = If {Ledger.Status} = \"X\" Then PageNumber > 1 Else False", false)]
    [InlineData("Page header", "Basic", "Formula = If {Ledger.Status} = \"X\" Then PageNumber > 1 Else False", false)]
    [InlineData("Page footer", "Crystal", "{Ledger.Status} = \"X\" And PageNumber > 1", true)]
    [InlineData("Page header", "Crystal", "{Ledger.Status} = \"X\" And PageNumber > 1", true)]
    [InlineData("Page footer", "Crystal", "PrintDate > Date(2000,1,1) And PageNumber > 1", false)]
    [InlineData("Page header", "Crystal", "PrintDate > Date(2000,1,1) And PageNumber > 1", false)]
    public async Task EmptyDatasetUnresolvedPageSectionSuppressionEmitsOneExplicitWarning(
        string band, string syntax, string formula, bool defaultNulls)
    {
        byte[] report = band == "Page footer"
            ? InventedReport(pageFooterSuppress: formula, syntax: syntax, defaultNulls: defaultNulls)
            : InventedReport(pageHeaderSuppress: formula, syntax: syntax, defaultNulls: defaultNulls);
        string marker = band == "Page footer" ? "FOOTER_MARK" : "HEADER_MARK";

        var (shown, warnings) = await PrintVisibility(report, EmptyRows(), marker);
        Assert.Single(shown);
        Assert.True(shown[0]);
        string warning = Assert.Single(warnings);
        Assert.StartsWith(band, warning, StringComparison.Ordinal);
        Assert.Contains("suppress condition", warning, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EmptyDatasetBothUnsupportedPageHeaderAndPageFooterWarnOnceEachWithNoDuplicates()
    {
        byte[] report = InventedReport(
            pageHeaderSuppress: "Formula = If {Ledger.Status} = \"X\" Then PageNumber > 1 Else False",
            pageFooterSuppress: "{Ledger.Status} = \"X\" And PageNumber > 1",
            syntax: "Basic");
        var doc = ReportDocument.Open(report);
        int pf = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Page footer");
        report = doc.SetObjectFormat(new(new("", Section: pf),
            [new("SectionSuppress", Value: "false", Formula: "{Ledger.Status} = \"X\" And PageNumber > 1", Syntax: "Crystal") { DefaultValuesForNulls = true }]));

        var printed = await PrintedReport.RenderAsync(report, EmptyRows());
        Assert.Equal(2, printed.Warnings.Count);
        Assert.Single(printed.Warnings, w => w.StartsWith("Page header", StringComparison.Ordinal));
        Assert.Single(printed.Warnings, w => w.StartsWith("Page footer", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Page footer", "Crystal", "PageNumber = 1", false, false)]
    [InlineData("Page header", "Crystal", "PageNumber = 1", false, false)]
    [InlineData("Page footer", "Crystal", "PageNumber > 1", false, true)]
    [InlineData("Page header", "Crystal", "PageNumber > 1", false, true)]
    [InlineData("Page footer", "Crystal", "{Ledger.Status} = \"X\" And PageNumber > 1", false, true)]
    [InlineData("Page header", "Crystal", "{Ledger.Status} = \"X\" And PageNumber > 1", false, true)]
    [InlineData("Page footer", "Basic", "Formula = PageNumber = 1", false, false)]
    [InlineData("Page header", "Basic", "Formula = PageNumber = 1", false, false)]
    [InlineData("Page footer", "Basic", "Formula = {Ledger.Status} = \"X\" And PageNumber > 1", false, true)]
    [InlineData("Page header", "Basic", "Formula = {Ledger.Status} = \"X\" And PageNumber > 1", false, true)]
    [InlineData("Page footer", "Basic", "If {Ledger.Status} = \"X\" Then\nFormula = PageNumber > 1\nElse\nFormula = False\nEnd If", false, true)]
    [InlineData("Page footer", "Basic", "Formula = {Ledger.Status} = \"X\"", false, true)]
    [InlineData("Page header", "Basic", "Formula = {Ledger.Status} = \"X\"", false, true)]
    [InlineData("Page footer", "Crystal", "{Ledger.Status} = \"X\"", true, true)]
    [InlineData("Page header", "Crystal", "{Ledger.Status} = \"X\"", true, true)]
    [InlineData("Page footer", "Crystal", "PrintDate > Date(2000,1,1)", false, false)]
    [InlineData("Page footer", "Crystal", "// PageNumber = 1", false, true)]
    [InlineData("Page header", "Basic", "' PageNumber = 1", false, true)]
    public async Task EmptyDatasetSupportedOrNonPageSuppressionDoesNotProduceFalseWarnings(
        string band, string syntax, string formula, bool defaultNulls, bool expectedShown)
    {
        byte[] report = band == "Page footer"
            ? InventedReport(pageFooterSuppress: formula, syntax: syntax, defaultNulls: defaultNulls)
            : InventedReport(pageHeaderSuppress: formula, syntax: syntax, defaultNulls: defaultNulls);
        string marker = band == "Page footer" ? "FOOTER_MARK" : "HEADER_MARK";

        var (shown, warnings) = await PrintVisibility(report, EmptyRows(), marker);
        Assert.Single(shown);
        Assert.Equal(expectedShown, shown[0]);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("Page footer", "WhilePrintingRecords; Shared NumberVar n; n := n + 1; PageNumber > 1", true)]
    [InlineData("Page header", "WhilePrintingRecords; Shared NumberVar n; n := n + 1; PageNumber > 1", true)]
    [InlineData("Page footer", "WhilePrintingRecords; Global NumberVar n; n := n + 1; PageNumber > 1", true)]
    [InlineData("Page header", "WhilePrintingRecords; Global NumberVar n; n := n + 1; PageNumber > 1", true)]
    [InlineData("Page footer", "WhilePrintingRecords; Global NumberVar n := 1; n > 0 And PageNumber > 1", false)]
    [InlineData("Page header", "WhilePrintingRecords; Shared BooleanVar hideIt := True; hideIt And PageNumber > 1", false)]
    public async Task WrittenSharedOrGlobalVariableWithPageNumberWarnsExplicitly(string band, string formula, bool expectAllShown)
    {
        byte[] report = band == "Page footer"
            ? InventedReport(pageFooterSuppress: formula)
            : InventedReport(pageHeaderSuppress: formula);
        string marker = band == "Page footer" ? "FOOTER_MARK" : "HEADER_MARK";

        var (shown, warnings) = await PrintVisibility(report, Rows(_ => "X"), marker);
        Assert.Equal(4, shown.Length);
        if (expectAllShown)
            Assert.All(shown, Assert.True);
        else
            Assert.Equal([true, false, false, false], shown);
        string warning = Assert.Single(warnings);
        Assert.StartsWith(band, warning, StringComparison.Ordinal);
        Assert.Contains("variable", warning, StringComparison.OrdinalIgnoreCase);

        // Also warn once on empty datasets without duplicates.
        var (_, emptyWarnings) = await PrintVisibility(report, EmptyRows(), marker);
        string emptyWarning = Assert.Single(emptyWarnings);
        Assert.StartsWith(band, emptyWarning, StringComparison.Ordinal);
        Assert.Contains("variable", emptyWarning, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Page footer")]
    [InlineData("Page header")]
    public async Task LocalVariableWithPageNumberSuppressesWithoutFalseWarning(string band)
    {
        const string formula = "Local BooleanVar hideIt := ({Ledger.Status} = \"X\"); hideIt And PageNumber > 1";
        byte[] report = band == "Page footer"
            ? InventedReport(pageFooterSuppress: formula)
            : InventedReport(pageHeaderSuppress: formula);
        string marker = band == "Page footer" ? "FOOTER_MARK" : "HEADER_MARK";

        var (shown, warnings) = await PrintVisibility(report, Rows(_ => "X"), marker);
        Assert.Equal([true, false, false, false], shown);
        Assert.Empty(warnings);
    }

    [Fact]
    public void DirectApplyWarnsOnEmptyFooterWithFieldAndPageConditionAndSkipsCommentOnly()
    {
        var report = new ReportDefinition
        {
            Sections =
            [
                new Section { Type = SectionType.PageFooter, HeightTwips = 600, SuppressFormula = "PageNumber = 1 And {Ledger.Status} = \"X\"" }
            ]
        };
        const string original = "<Report><Body /></Report>";
        string rdl = original;
        var warnings = new List<string>();
        Assert.Null(PrintPageFooter.Apply(report, ref rdl, warnings));
        Assert.Equal(original, rdl);
        Assert.Single(warnings);

        var commentOnly = new ReportDefinition
        {
            Sections =
            [
                new Section { Type = SectionType.PageFooter, HeightTwips = 600, SuppressFormula = "// PageNumber = 1" }
            ]
        };
        var noWarnings = new List<string>();
        Assert.Null(PrintPageFooter.Apply(commentOnly, ref rdl, noWarnings));
        Assert.Empty(noWarnings);
    }

    [Theory]
    [InlineData("PageNumber")]
    [InlineData("TotalPageCount")]
    public void NonTablePageRulesKeepTheirDialectAndNullModeWarnings(string pageField)
    {
        string rdl = "<Report><Body /></Report>";
        string basic = $"Formula = If {{Ledger.Status}} = \"X\" Then {pageField} > 1 Else False";
        byte[] basicReport = InventedReport(pageFooterSuppress: basic, syntax: "Basic");
        var basicDoc = ReportDocument.Open(basicReport);
        int basicPf = basicDoc.Layout.Sections.Single(s => s.Name == "Page footer").FileIndex;
        var basicDef = new ReportDefinition
        {
            Sections = Enumerable.Range(0, basicDoc.Layout.Sections.Max(s => s.FileIndex) + 1).Select(i => new Section
            {
                Type = i == basicPf ? SectionType.PageFooter : SectionType.Details,
                HeightTwips = 600,
                SuppressFormula = i == basicPf ? basic : null,
                Objects = { new TextObject { Name = "Mark", Text = "FOOTER_MARK" } }
            }).ToList()
        };
        var basicWarnings = new List<string>();
        Assert.Null(PrintPageFooter.Apply(basicDef, ref rdl, basicWarnings, basicDoc.Layout));
        Assert.Single(basicWarnings);

        string crystal = $"{{Ledger.Status}} = \"X\" And {pageField} > 1";
        byte[] nullModeReport = InventedReport(
            pageHeaderSuppress: crystal,
            syntax: "Crystal",
            defaultNulls: true);
        var nullModeDoc = ReportDocument.Open(nullModeReport);
        int nullModePh = nullModeDoc.Layout.Sections.Single(s => s.Name == "Page header").FileIndex;
        var nullModeDef = new ReportDefinition
        {
            Sections = Enumerable.Range(0, nullModeDoc.Layout.Sections.Max(s => s.FileIndex) + 1).Select(i => new Section
            {
                Type = i == nullModePh ? SectionType.PageHeader : SectionType.Details,
                HeightTwips = 600,
                SuppressFormula = i == nullModePh ? crystal : null,
                Objects = { new TextObject { Name = "Mark", Text = "HEADER_MARK" } }
            }).ToList()
        };
        var nullModeWarnings = new List<string>();
        Assert.Null(PrintPageFooter.Apply(nullModeDef, ref rdl, nullModeWarnings, nullModeDoc.Layout));
        Assert.Single(nullModeWarnings);
    }
}
