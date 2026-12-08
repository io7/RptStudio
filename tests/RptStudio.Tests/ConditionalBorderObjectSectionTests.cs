using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class ConditionalBorderObjectSectionTests
{
    private static readonly byte[] Sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private const string Rows = """
        [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":100,"customer.account_code":"A1"},
         {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":200,"customer.account_code":"A2"}]
        """;

    private static FormatTarget Target(ReportDocument doc, string name) => new("",
        doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value);

    private static FormatProperty Prop(ReportDocument doc, FormatTarget target, string key) =>
        doc.InspectFormat(target).Properties.Single(p => p.Key == key);

    [Fact]
    public async Task BorderAndObjectHooksWriteExactSapSlotsAndApplyGeometryInPrint()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetName");

        // Verify SAP SP40 inverse CloseAtPageBreak default (stored 0 => true) and toggle roundtrip.
        Assert.Equal("true", Prop(doc, target, "CloseAtPageBreak").Value);
        var closedFalse = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("CloseAtPageBreak", "false")])));
        Assert.Equal("false", Prop(closedFalse, target, "CloseAtPageBreak").Value);

        var bytes = doc.SetObjectFormat(new(target, [
            new("CloseAtPageBreak", Value: "true", Formula: "If {customer.account_code} = \"A2\" Then False Else True", Syntax: "Crystal"),
            new("CssClass", Value: "highlight-name"),
            new("DeltaX", Formula: "If {customer.account_code} = \"A2\" Then 1440 Else 0", Syntax: "Crystal"),
            new("DeltaWidth", Formula: "If {customer.account_code} = \"A2\" Then 720 Else DefaultAttribute", Syntax: "Crystal"),
            new("LeftLine", "1"),
            new("RightLine", "1"),
            new("TopLine", "1"),
            new("BottomLine", "1"),
            new("TightHorizontal", Value: "true", Formula: "If {customer.account_code} = \"A2\" Then True Else False", Syntax: "Crystal"),
            new("DropShadow", Value: "false", Formula: "If {customer.account_code} = \"A2\" Then\n  Formula = True\nElse\n  Formula = False\nEnd If", Syntax: "Basic")
        ]));

        // Verify exact SAP SP40 slots on tag 253 and tag 237.
        var records = TslvReader.ReadAll(NativeReportFixture.Payload(bytes));
        var objHooks = records.Where(r => r.Tag == 253).SelectMany(r => NativeConditions.Hooks(r, 252, formulaPoolOnly: true)).ToArray();
        Assert.Equal(4, Assert.Single(objHooks, h => h.Name == "Split_Adornment").Entry);
        Assert.Equal(11, Assert.Single(objHooks, h => h.Name == "DeltaX_Value_Formula").Entry);
        Assert.Equal(12, Assert.Single(objHooks, h => h.Name == "DeltaWidth_Value_Formula").Entry);

        var borderHooks = records.Where(r => r.Tag == 237).SelectMany(r => NativeConditions.Hooks(r, 236, formulaPoolOnly: true)).ToArray();
        Assert.Equal(4, Assert.Single(borderHooks, h => h.Name == "Tight_Horizontal").Entry);
        Assert.Equal(6, Assert.Single(borderHooks, h => h.Name == "Drop_Shadow").Entry);

        var reopened = ReportDocument.Open(bytes);
        Assert.Equal("highlight-name", Prop(reopened, target, "CssClass").Value);
        Assert.Equal("Basic", Prop(reopened, target, "DropShadow").Syntax);
        Assert.Equal(bytes, reopened.SetObjectFormat(new(target, [new("CssClass", Value: "highlight-name")])));

        // Preview row styles & diagnostics.
        using var input = JsonDocument.Parse(Rows);
        int details = reopened.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        int idx = reopened.Layout.Sections[details].Objects.ToList().FindIndex(o => o.Name == "DetName");
        var p1 = reopened.PreviewRow("", input.RootElement[0].GetRawText()).Sections[details].Objects[idx];
        var p2 = reopened.PreviewRow("", input.RootElement[1].GetRawText()).Sections[details].Objects[idx];
        Assert.Equal("0", p1.Styles!["DeltaX"]);
        Assert.Equal("1440", p2.Styles!["DeltaX"]);
        Assert.Equal("720", p2.Styles!["DeltaWidth"]);
        Assert.Equal("false", p1.Styles!["DropShadow"]);
        Assert.Equal("true", p2.Styles!["DropShadow"]);

        // Rendered PDF shifts Birch right by +72 pt (1440 twips) relative to Aster
        // and draws Birch's two conditional drop-shadow strips flush against Birch's box (not Aster's).
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        var page1 = pdf.GetPage(1);
        var words = page1.GetWords().ToArray();
        var aster = words.Single(w => w.Text == "Aster");
        var birch = words.Single(w => w.Text == "Birch");
        Assert.InRange(birch.BoundingBox.Left - aster.BoundingBox.Left, 70.0, 74.0);

        var filledBlack = page1.Paths
            .Where(p => p.IsFilled && p.FillColor != null && p.FillColor.ToRGBValues() is (0, 0, 0) && p.GetBoundingRectangle() is not null)
            .Select(p => p.GetBoundingRectangle()!.Value)
            .ToArray();
        // Bottom strip sits immediately below Birch's box (y within ~4 pt below Birch's baseline, width > 30 pt, height ~3.1 pt).
        var bottomShadow = Assert.Single(filledBlack, r => r.Height is > 2.0 and < 4.5 && r.Width > 30.0);
        Assert.InRange(bottomShadow.Top, birch.BoundingBox.Bottom - 6.0, birch.BoundingBox.Bottom + 2.0);
        Assert.InRange(bottomShadow.Left, birch.BoundingBox.Left, birch.BoundingBox.Left + 8.0);
        // Right strip sits immediately to the right of Birch's box (width ~3.1 pt, vertically aligned with Birch).
        var rightShadow = Assert.Single(filledBlack, r => r.Width is > 2.0 and < 4.5 && r.Height > 8.0);
        Assert.InRange(rightShadow.Top, birch.BoundingBox.Bottom - 2.0, birch.BoundingBox.Top + 4.0);
        Assert.True(rightShadow.Left > birch.BoundingBox.Right, $"Expected right shadow left ({rightShadow.Left}) > Birch right ({birch.BoundingBox.Right}).");
    }

    [Fact]
    public async Task StaticDropShadowPrintTimeDeltaXAndJustifiedFontDeltaXAllRenderCleanly()
    {
        using var input = JsonDocument.Parse(Rows);

        // 1. Static DropShadow=true (no formula) on a tabular Details field renders shadow strips beside both rows.
        var docStatic = ReportDocument.Open(Sample);
        var detNameStatic = Target(docStatic, "DetName");
        var staticBytes = docStatic.SetObjectFormat(new(detNameStatic, [new("DropShadow", Value: "true")]));
        var staticPrinted = await PrintedReport.RenderAsync(staticBytes, input.RootElement);
        Assert.Empty(staticPrinted.Warnings);
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(staticPrinted.Pdf))
        {
            var page1 = pdf.GetPage(1);
            var aster = page1.GetWords().Single(w => w.Text == "Aster");
            var birch = page1.GetWords().Single(w => w.Text == "Birch");
            var bottomStrips = page1.Paths
                .Where(p => p.IsFilled && p.FillColor != null && p.FillColor.ToRGBValues() is (0, 0, 0) && p.GetBoundingRectangle() is { } r && r.Height is > 2.0 and < 4.5 && r.Width > 30.0)
                .Select(p => p.GetBoundingRectangle()!.Value)
                .ToArray();
            Assert.Equal(2, bottomStrips.Length);
            Assert.Contains(bottomStrips, r => Math.Abs(r.Top - aster.BoundingBox.Bottom) < 8.0);
            Assert.Contains(bottomStrips, r => Math.Abs(r.Top - birch.BoundingBox.Bottom) < 8.0);
        }

        // 2. Print-time DeltaX (RecordNumber = 2) coexists with print-time Suppress (RecordNumber = 1) with zero warnings.
        var docPrintTime = ReportDocument.Open(Sample);
        var ptBytes = docPrintTime.SetObjectFormat(new(Target(docPrintTime, "DetCreditLimit"), [
            new("Suppress", Formula: "RecordNumber = 1", Syntax: "Crystal")
        ]));
        docPrintTime = ReportDocument.Open(ptBytes);
        ptBytes = docPrintTime.SetObjectFormat(new(Target(docPrintTime, "DetName"), [
            new("DeltaX", Formula: "If RecordNumber = 2 Then 1440 Else 0", Syntax: "Crystal"),
            new("TightHorizontal", Formula: "RecordNumber = 2", Syntax: "Crystal"),
            new("CloseAtPageBreak", Formula: "RecordNumber = 1", Syntax: "Crystal")
        ]));
        var ptPrinted = await PrintedReport.RenderAsync(ptBytes, input.RootElement);
        Assert.Empty(ptPrinted.Warnings);
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(ptPrinted.Pdf))
        {
            var page1 = pdf.GetPage(1);
            var words = page1.GetWords().ToArray();
            // BasicSyntax.rpt prints credit_limit in both DetCreditLimit and a Basic Function column.
            // Suppressing DetCreditLimit on row 1 leaves 1 occurrence of 100.00 (vs 2 for row 2's 200.00).
            Assert.Equal(1, words.Count(w => w.Text.Contains("100.00", StringComparison.Ordinal)));
            Assert.Equal(2, words.Count(w => w.Text.Contains("200.00", StringComparison.Ordinal)));
            var aster = words.Single(w => w.Text == "Aster");
            var birch = words.Single(w => w.Text == "Birch");
            Assert.InRange(birch.BoundingBox.Left - aster.BoundingBox.Left, 70.0, 74.0);
        }

        // 3. Justified + CanGrow + conditional FontSize + DeltaX preserves the +72 pt horizontal shift.
        var docJustified = ReportDocument.Open(Sample);
        var justBytes = docJustified.SetObjectFormat(new(Target(docJustified, "DetName"), [
            new("Alignment", Value: "4"),
            new("CanGrow", Value: "true"),
            new("FontSize", Formula: "If {customer.account_code} = \"A2\" Then 11 Else 9", Syntax: "Crystal"),
            new("DeltaX", Formula: "If {customer.account_code} = \"A2\" Then 1440 Else 0", Syntax: "Crystal")
        ]));
        var justPrinted = await PrintedReport.RenderAsync(justBytes, input.RootElement);
        Assert.Empty(justPrinted.Warnings);
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(justPrinted.Pdf))
        {
            var words = pdf.GetPage(1).GetWords().ToArray();
            var aster = words.Single(w => w.Text == "Aster");
            var birch = words.Single(w => w.Text == "Birch");
            Assert.InRange(birch.BoundingBox.Left - aster.BoundingBox.Left, 70.0, 74.0);
        }

        // 4. Static DropShadow + Suppress If Duplicated leaves no ghost shadow on the suppressed duplicate row.
        const string duplicateRows = """
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":100,"customer.account_code":"A1"},
             {"customer.name":"Aster","customer.tier":"B","customer.credit_limit":200,"customer.account_code":"A2"}]
            """;
        using var dupInput = JsonDocument.Parse(duplicateRows);
        var docDup = ReportDocument.Open(Sample);
        var dupBytes = docDup.SetObjectFormat(new(Target(docDup, "DetName"), [
            new("DropShadow", Value: "true"),
            new("SuppressDuplicate", Value: "true")
        ]));
        var dupPrinted = await PrintedReport.RenderAsync(dupBytes, dupInput.RootElement);
        Assert.Empty(dupPrinted.Warnings);
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(dupPrinted.Pdf))
        {
            var page1 = pdf.GetPage(1);
            Assert.Single(page1.GetWords(), w => w.Text == "Aster");
            var bottomStrips = page1.Paths
                .Where(p => p.IsFilled && p.FillColor != null && p.FillColor.ToRGBValues() is (0, 0, 0) && p.GetBoundingRectangle() is { } r && r.Height is > 2.0 and < 4.5 && r.Width > 30.0)
                .ToArray();
            Assert.Single(bottomStrips);
        }

        // 5. Record-level DropShadow + print-time DeltaX draws the shadow at the shifted position (not the old X).
        var docShiftedShadow = ReportDocument.Open(Sample);
        var shiftedShadowBytes = docShiftedShadow.SetObjectFormat(new(Target(docShiftedShadow, "DetName"), [
            new("DropShadow", Value: "false", Formula: "{customer.account_code} = \"A2\"", Syntax: "Crystal"),
            new("DeltaX", Formula: "If RecordNumber = 2 Then 1440 Else 0", Syntax: "Crystal")
        ]));
        var shiftedShadowPrinted = await PrintedReport.RenderAsync(shiftedShadowBytes, input.RootElement);
        Assert.Empty(shiftedShadowPrinted.Warnings);
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(shiftedShadowPrinted.Pdf))
        {
            var page1 = pdf.GetPage(1);
            var birch = page1.GetWords().Single(w => w.Text == "Birch");
            var bottomStrip = Assert.Single(page1.Paths
                .Where(p => p.IsFilled && p.FillColor != null && p.FillColor.ToRGBValues() is (0, 0, 0) && p.GetBoundingRectangle() is { } r && r.Height is > 2.0 and < 4.5 && r.Width > 30.0)
                .Select(p => p.GetBoundingRectangle()!.Value));
            Assert.InRange(bottomStrip.Left, birch.BoundingBox.Left, birch.BoundingBox.Left + 8.0);
        }

        // 6. Static DropShadow=true + print-time DeltaX + print-time DropShadow returning DefaultAttribute shadows both rows.
        var docDefaultShadow = ReportDocument.Open(Sample);
        var defaultShadowBytes = docDefaultShadow.SetObjectFormat(new(Target(docDefaultShadow, "DetName"), [
            new("DropShadow", Value: "true", Formula: "If RecordNumber = 99 Then False Else DefaultAttribute", Syntax: "Crystal"),
            new("DeltaX", Formula: "If RecordNumber = 2 Then 1440 Else 0", Syntax: "Crystal")
        ]));
        var defaultShadowPrinted = await PrintedReport.RenderAsync(defaultShadowBytes, input.RootElement);
        Assert.Empty(defaultShadowPrinted.Warnings);
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(defaultShadowPrinted.Pdf))
        {
            var page1 = pdf.GetPage(1);
            var bottomStrips = page1.Paths
                .Where(p => p.IsFilled && p.FillColor != null && p.FillColor.ToRGBValues() is (0, 0, 0) && p.GetBoundingRectangle() is { } r && r.Height is > 2.0 and < 4.5 && r.Width > 30.0)
                .ToArray();
            Assert.Equal(2, bottomStrips.Length);
        }
    }

    // Static DropShadow=true plus a record-level DropShadow formula: the formula decides which rows have a shadow.
    // A print-time DeltaX or DeltaWidth (RecordNumber = 2) only moves or widens the field and must not change that.
    // A row whose formula returns DefaultAttribute keeps the static shadow, also when the formula never resolves, and
    // also without any print-time rule (SAP SP40 probe ds_default_nodelta: one shadow, under Aster).
    [Theory]
    [InlineData("{customer.account_code} = \"A2\"", "DeltaX", "Birch")]
    [InlineData("{customer.account_code} = \"A1\"", "DeltaWidth", "Aster")]
    [InlineData("{customer.account_code} = \"A2\"", null, "Birch")]
    [InlineData("If {customer.account_code} = \"A2\" Then True Else DefaultAttribute", "DeltaX", "Aster,Birch")]
    [InlineData("If {customer.account_code} = \"ZZ\" Then False Else DefaultAttribute", "DeltaX", "Aster,Birch")]
    [InlineData("If {customer.account_code} = \"A2\" Then False Else DefaultAttribute", null, "Aster")]
    public async Task RecordLevelDropShadowFormulaDecidesTheShadowWithPrintTimeDeltaXOrDeltaWidth(string shadowFormula, string? printTimeDelta, string shadowedNames)
    {
        var doc = ReportDocument.Open(Sample);
        List<PropertyEdit> edits = [new("DropShadow", Value: "true", Formula: shadowFormula, Syntax: "Crystal")];
        if (printTimeDelta != null)
            edits.Add(new(printTimeDelta, Formula: printTimeDelta == "DeltaX" ? "If RecordNumber = 2 Then 1440 Else 0" : "If RecordNumber = 2 Then 720 Else 0", Syntax: "Crystal"));
        var bytes = doc.SetObjectFormat(new(Target(doc, "DetName"), edits));
        using var input = JsonDocument.Parse(Rows);
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        var page1 = pdf.GetPage(1);
        var words = page1.GetWords().ToArray();
        var aster = words.Single(w => w.Text == "Aster");
        var birch = words.Single(w => w.Text == "Birch");
        Assert.InRange(birch.BoundingBox.Left - aster.BoundingBox.Left, printTimeDelta == "DeltaX" ? 70.0 : -1.0, printTimeDelta == "DeltaX" ? 74.0 : 1.0);
        var black = page1.Paths
            .Where(p => p.IsFilled && p.FillColor != null && p.FillColor.ToRGBValues() is (0, 0, 0) && p.GetBoundingRectangle() is not null)
            .Select(p => p.GetBoundingRectangle()!.Value)
            .ToArray();
        var bottomStrips = black.Where(r => r.Height is > 2.0 and < 4.5 && r.Width > 30.0).ToArray();
        var rightStrips = black.Where(r => r.Width is > 2.0 and < 4.5 && r.Height > 8.0).ToArray();
        var shadowed = shadowedNames.Split(',');
        string Strips() => string.Join("; ", bottomStrips.Concat(rightStrips).Select(r => $"x {r.Left:0.0}-{r.Right:0.0} y {r.Bottom:0.0}-{r.Top:0.0}"));
        // Exactly one strip pair under each shadowed row and none under the others.
        Assert.True(bottomStrips.Length == shadowed.Length && rightStrips.Length == shadowed.Length,
            $"Expected {shadowed.Length} strip pair(s) for {shadowedNames}; found {Strips()}");
        foreach (var word in new[] { aster, birch })
        {
            var below = bottomStrips.Where(r => r.Top >= word.BoundingBox.Bottom - 6.0 && r.Top <= word.BoundingBox.Bottom + 2.0).ToArray();
            Assert.True(below.Length == (shadowed.Contains(word.Text) ? 1 : 0), $"{word.Text}: found {below.Length} bottom strip(s); strips {Strips()}");
            foreach (var strip in below)
            {
                // The pair starts at the final (shifted) box, and its right strip closes the same corner.
                Assert.InRange(strip.Left, word.BoundingBox.Left, word.BoundingBox.Left + 8.0);
                Assert.Single(rightStrips, r => Math.Abs(r.Bottom - strip.Bottom) < 0.5 && Math.Abs(r.Right - strip.Right) < 0.5);
            }
        }
    }

    [Fact]
    public async Task SectionExpertConditionalHooksWriteExactSapTag255SlotsAndEvaluateInPreviewAndPrint()
    {
        var doc = ReportDocument.Open(Sample);
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var secTarget = new FormatTarget("", Section: details);

        var bytes = doc.SetObjectFormat(new(secTarget, [
            new("KeepSectionTogether", Formula: "True", Syntax: "Crystal"),
            new("SuppressBlankSection", Formula: "False", Syntax: "Crystal"),
            new("ResetPageNumberAfter", Formula: "Formula = False", Syntax: "Basic"),
            new("PrintAtBottom", Formula: "False", Syntax: "Crystal"),
            new("Underlay", Formula: "False", Syntax: "Crystal")
        ]));

        // Verify exact SAP SP40 slots 4..8 on tag 255.
        var records = TslvReader.ReadAll(NativeReportFixture.Payload(bytes));
        var hooks = records.Where(r => r.Tag == 255).SelectMany(r => NativeConditions.Hooks(r, 254, formulaPoolOnly: true)).ToArray();
        Assert.Equal(4, Assert.Single(hooks, h => h.Name == "Keep_Area_Or_Section_Together").Entry);
        Assert.Equal(5, Assert.Single(hooks, h => h.Name == "Suppress_Blank_Section").Entry);
        Assert.Equal(6, Assert.Single(hooks, h => h.Name == "Reset_Page_N_After").Entry);
        Assert.Equal(7, Assert.Single(hooks, h => h.Name == "Print_At_Bottom_Of_Page").Entry);
        Assert.Equal(8, Assert.Single(hooks, h => h.Name == "Underlay_Section").Entry);

        var reopened = ReportDocument.Open(bytes);
        Assert.Equal("Basic", Prop(reopened, secTarget, "ResetPageNumberAfter").Syntax);
        Assert.Equal(bytes, reopened.SetObjectFormat(new(secTarget, [new("KeepSectionTogether", Formula: "True", Syntax: "Crystal")])));

        // Non-Boolean formula is rejected at save time with a clear result-type error.
        var badEx = Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(secTarget, [new("Underlay", Formula: "\"not-a-bool\"", Syntax: "Crystal")])));
        Assert.Contains("Boolean", badEx.Message, StringComparison.Ordinal);

        using var input = JsonDocument.Parse(Rows);

        // Verify a real conditional Section Expert print effect: PrintAtBottom=True on Report Footer
        // moves the footer text down to the bottom of the page compared to PrintAtBottom=False.
        int rf = doc.Layout.Sections.ToList().FindIndex(s => s.Name.Equals("Report Footer", StringComparison.OrdinalIgnoreCase));
        Assert.True(rf >= 0, "Sample report must have a Report Footer section.");
        var withFooterText = doc.InsertControl(new("", rf, "Text", "FooterAnchor", new(720, 60, 2880, 240), "FooterAnchor"));
        var docWithFooter = ReportDocument.Open(withFooterText);
        var rfTarget = new FormatTarget("", Section: rf);

        var bottomFalse = await PrintedReport.RenderAsync(
            docWithFooter.SetObjectFormat(new(rfTarget, [new("PrintAtBottom", Value: "false", Formula: "False", Syntax: "Crystal")])),
            input.RootElement);
        var bottomTrue = await PrintedReport.RenderAsync(
            docWithFooter.SetObjectFormat(new(rfTarget, [new("PrintAtBottom", Value: "false", Formula: "True", Syntax: "Crystal")])),
            input.RootElement);
        Assert.Empty(bottomFalse.Warnings);
        Assert.Empty(bottomTrue.Warnings);
        double yFalse, yTrue;
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(bottomFalse.Pdf))
            yFalse = pdf.GetPage(1).GetWords().Single(w => w.Text == "FooterAnchor").BoundingBox.Bottom;
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(bottomTrue.Pdf))
            yTrue = pdf.GetPage(1).GetWords().Single(w => w.Text == "FooterAnchor").BoundingBox.Bottom;
        Assert.True(yFalse - yTrue > 400.0, $"Expected PrintAtBottom=True to push FooterAnchor down > 400 pt (false={yFalse:F1}, true={yTrue:F1}).");

        // Record-varying and print-state Section Expert formulas warn instead of silently collapsing or dropping.
        var varyingBytes = doc.SetObjectFormat(new(secTarget, [
            new("ResetPageNumberAfter", Value: "false", Formula: "{customer.tier} = \"B\"", Syntax: "Crystal"),
            new("KeepSectionTogether", Value: "false", Formula: "PageNumber = 1", Syntax: "Crystal")
        ]));
        var varyingPrinted = await PrintedReport.RenderAsync(varyingBytes, input.RootElement);
        Assert.Contains(varyingPrinted.Warnings, w => w.Contains("varies by record", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(varyingPrinted.Warnings, w => w.Contains("depends on print or group state", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ZeroValueStringKeepsCurrencySymbolWhenSymbolEnabledOnlyByFormula()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var bytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("Zero", "false"),
            new("ZeroValueString", "NIL"),
            new("CurrencySymbolType", Value: "0", Formula: "crFloatingCurrencySymbol", Syntax: "Crystal"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", "0")
        ]));
        var reopened = ReportDocument.Open(bytes);
        const string zeroRows = """
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":0,"customer.account_code":"A1"},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":1234.5,"customer.account_code":"A2"}]
            """;
        using var input = JsonDocument.Parse(zeroRows);
        int details = reopened.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        int idx = reopened.Layout.Sections[details].Objects.ToList().FindIndex(o => o.Name == "DetCreditLimit");
        Assert.Equal("$NIL", reopened.PreviewRow("", input.RootElement[0].GetRawText()).Sections[details].Objects[idx].Text);
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        Assert.Contains("$NIL", PrintedReport.ReadPage(printed.Pdf, 1).Text);
    }
}
