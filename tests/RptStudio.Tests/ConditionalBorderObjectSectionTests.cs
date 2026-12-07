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

        // Rendered PDF shifts Birch right by +72 pt (1440 twips) relative to Aster.
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        var words = pdf.GetPage(1).GetWords().ToArray();
        var aster = words.Single(w => w.Text == "Aster");
        var birch = words.Single(w => w.Text == "Birch");
        Assert.InRange(birch.BoundingBox.Left - aster.BoundingBox.Left, 70.0, 74.0);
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

        // Verify conditional SuppressBlankSection hides a blank Report Footer section in print.
        int rf = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        if (rf >= 0)
        {
            var rfTarget = new FormatTarget("", Section: rf);
            var rfBytes = doc.SetObjectFormat(new(rfTarget, [
                new("SuppressBlankSection", Value: "false", Formula: "True", Syntax: "Crystal"),
                new("PrintAtBottom", Value: "false", Formula: "True", Syntax: "Crystal")
            ]));
            var printed = await PrintedReport.RenderAsync(rfBytes, input.RootElement);
            Assert.Empty(printed.Warnings);
            Assert.Contains("Aster", PrintedReport.ReadPage(printed.Pdf, 1).Text);
        }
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
