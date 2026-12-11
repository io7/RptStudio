using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

/// <summary>
/// RDL and PDF are culture-invariant, so a print must not depend on the machine's culture. nb-NO
/// writes "−" (U+2212) for minus and "," for the decimal point; de-DE writes "," for the decimal
/// point. Most tests replay a scenario of another class in the culture where it once failed.
/// </summary>
public sealed class CultureIndependentPrintTests
{
    // The PDF writer wrote a font's negative descent as "?", and no reader opened the file. The
    // caption decorations write a second PDF of their own.
    [Fact, Culture("nb-NO")]
    public Task NorwegianPrintsAReadablePdf() =>
        new CaptionDecorationPrintTests().OverlappingCaptionsKeepTheirOwnInkAndStrokeExtent();

    // A field's continuation pieces were marked "|−1|", which the pieces' reader rejected.
    [Fact, Culture("nb-NO")]
    public Task NorwegianSplitsAFieldAcrossPages() =>
        new ConditionalObjectLayoutTests().HiddenDuplicateReleasesAllItsContinuationRowsAtThePageBreak();

    // The converter wrote sizes such as "84,1pt", which the group drawing pass could not read.
    [Fact, Culture("de-DE")]
    public Task GermanPrintsGroupDrawingsBelowThePageHeaders() =>
        new GroupDrawingPageBreakTests().EveryPageStartsItsPiecesBelowThePageHeaderSectionsPrintedOnIt(
            "GroupDrawingsTwoPageHeaders.rpt", 99.1, 67.1, 280.1, 288.1, 346.1);

    // A kept group's detail level is -1, written "−1" into the visibility expression.
    [Fact, Culture("nb-NO")]
    public Task NorwegianKeepsAGroupTogether() =>
        new GroupedVisibleRecordTests().MixedHeightKeptGroupWithoutGroupFooterMovesWhenSingleTallDetailOverflows();

    // Rounding to tens has -1 places, written "Rounded(value, −1)".
    [Fact, Culture("nb-NO")]
    public async Task NorwegianPrintsACrossTabSummaryRoundedToTens()
    {
        var invoice = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
        var target = new FormatTarget("", 10) { FormatDialog = true };
        byte[] rounded = ReportDocument.Open(invoice).SetObjectFormat(new(target,
            [new("SystemDefaults", "false"), new("DecimalPlaces", "2"), new("Rounding", "12")]));
        using var data = JsonDocument.Parse("""[{"@AgingBucket":"Current","name":"East","amount_gross":256.98,"invoice_id":1}]""");
        var result = await PrintedReport.RenderAsync(rounded, data.RootElement);
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Single(pdf.GetPage(1).GetWords(), w => Regex.IsMatch(w.Text, @"^260[.,]00$"));
    }

    // The engine reads an HTML font size in the current culture: "14.3pt" was 143 points under
    // de-DE and unreadable under nb-NO.
    [Fact, Culture("nb-NO")]
    public Task NorwegianPrintsEmbeddedFieldsAtTheirOwnSize() =>
        new EmbeddedTextElementTests().PrintedWordsKeepTheirOwnSizeWeightAndBothStrokesAcrossRows();

    [Fact, Culture("de-DE")]
    public Task GermanPrintsEmbeddedFieldsAtTheirOwnSize() =>
        new EmbeddedTextElementTests().PrintedWordsKeepTheirOwnSizeWeightAndBothStrokesAcrossRows();

    [Theory]
    [InlineData(14.3, "143E-1")]
    [InlineData(7.15, "715E-2")]
    [InlineData(10, "10")]
    [InlineData(8.0004, "8")]
    [InlineData(9.1235, "9124E-3")]
    public void AnHtmlFontSizeReadsTheSameInEveryCulture(double points, string written)
    {
        Assert.Equal(written, HtmlFontSize.Points(points));
        foreach (var culture in new[] { "en-US", "nb-NO", "de-DE", "fr-FR", "" })
            Assert.Equal(Math.Round(points, 3), Convert.ToDouble(written, CultureInfo.GetCultureInfo(culture)), 9);
    }

    [Fact]
    public void OnlyTheFontSizesOfHtmlStylesAreRewritten()
    {
        const string rdl = """<Value>="&lt;span style=""font-family:Arial;font-size:14.3pt;color:#000000""&gt;font-size:9.5pt" &amp; "&lt;span style=""font-size:12pt""&gt;"</Value>""";
        Assert.Equal("""<Value>="&lt;span style=""font-family:Arial;font-size:143E-1pt;color:#000000""&gt;font-size:9.5pt" &amp; "&lt;span style=""font-size:12pt""&gt;"</Value>""",
            HtmlFontSize.Rewrite(rdl));
    }

    // The converter's formula translation writes a decimal number with the current culture.
    [Fact, Culture("de-DE")]
    public void GermanSectionFormulaKeepsItsDecimalPoint()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
        var report = RptParser.Parse(new MemoryStream(bytes)).Report!;
        string? condition = PrintSectionPageBreaks.Condition(null, "RecordNumber > 1.5", "SectionNewPageAfter", report);
        Assert.NotNull(condition);
        Assert.Contains("1.5", condition);
        Assert.DoesNotContain("1,5", condition);
    }
}
