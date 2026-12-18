using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

// Shared Batch 4 acceptance tests (RM-8129, RM-8130, RM-8131, RM-8151):
// Verify page membership, row counts, and first visible coordinates on either side of page breaks,
// including line-endpoint integrity, false-positive guards, and hidden-Details OneCurrencySymbolPerPage rules.
public sealed class PageBreaksBatchTests
{
    private static byte[] Fixture(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    private static byte[] GrowSection(byte[] bytes, string section, int height)
    {
        var doc = ReportDocument.Open(bytes);
        int idx = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith(section, StringComparison.OrdinalIgnoreCase));
        doc = ReportDocument.Open(doc.InsertControl(new("", idx, "Box", "BatchSpacer", new(0, 0, 100, height))));
        return doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "BatchSpacer").Id);
    }

    private static JsonElement GrowingRows()
    {
        var list = new List<Dictionary<string, object>>();
        for (int i = 0; i < 90; i++)
        {
            string name = i % 4 == 3 ? $"K{i + 1:000}\r\nsecond\r\nthird" : $"K{i + 1:000}";
            list.Add(new()
            {
                ["customer.name"] = name,
                ["customer.account_code"] = $"K{i % 7:00}",
                ["customer.tier"] = "Key",
                ["customer.credit_limit"] = 10 + i
            });
        }
        for (int i = 0; i < 3; i++)
        {
            list.Add(new()
            {
                ["customer.name"] = $"S{i + 1:000}",
                ["customer.account_code"] = $"S{i % 7:00}",
                ["customer.tier"] = "Strategic",
                ["customer.credit_limit"] = 10 + i
            });
        }
        return JsonSerializer.SerializeToElement(list);
    }

    [Fact]
    public async Task GrowingDetailOpeningContinuationPageLiftsBodyAndHorizontalLinesByOnePointWhileUngrownPagesStayFixed()
    {
        // Verify unmodified GroupDrawingsGrowing.rpt lifts page 2 by 1.0 pt too.
        var plainPrinted = await PrintedReport.RenderAsync(Fixture("GroupDrawingsGrowing.rpt"), GrowingRows());
        Assert.Empty(plainPrinted.Warnings);
        using (var plainPdf = PdfDocument.Open(plainPrinted.Pdf))
        {
            double plainP2 = plainPdf.GetPage(2).Height - plainPdf.GetPage(2).GetWords().First(w => w.Text == "K040").BoundingBox.Top;
            double plainP3 = plainPdf.GetPage(3).Height - plainPdf.GetPage(3).GetWords().First(w => w.Text == "K081").BoundingBox.Top;
            Assert.True(Math.Abs((plainP3 - plainP2) - 1.0) <= 0.05, $"Unmodified Growing did not lift: plainP2={plainP2:F2}, plainP3={plainP3:F2}, diff={plainP3 - plainP2:F2}");
        }

        // Insert a horizontal separator line inside Details to verify both endpoints (Y and Y2) shift together.
        var doc = ReportDocument.Open(Fixture("GroupDrawingsGrowing.rpt"));
        int det = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        byte[] withLine = doc.InsertControl(new("", det, "Line", "DetRule", new(0, 220, 4000, 0)));

        var printed = await PrintedReport.RenderAsync(withLine, GrowingRows());
        Assert.Empty(printed.Warnings);

        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(3, pdf.NumberOfPages);

        static double TopY(UglyToad.PdfPig.Content.Page page, string word) =>
            page.Height - page.GetWords().First(w => w.Text == word).BoundingBox.Top;

        var p1 = pdf.GetPage(1);
        var p2 = pdf.GetPage(2);
        var p3 = pdf.GetPage(3);

        // Exact page membership and row counts across the two breaks.
        var p1Keys = p1.GetWords().Select(w => w.Text).Where(t => Regex.IsMatch(t, @"^K\d{3}$")).ToArray();
        var p2Keys = p2.GetWords().Select(w => w.Text).Where(t => Regex.IsMatch(t, @"^K\d{3}$")).ToArray();
        var p3Keys = p3.GetWords().Select(w => w.Text).Where(t => Regex.IsMatch(t, @"^[KS]\d{3}$")).ToArray();
        Assert.Equal(39, p1Keys.Length);
        Assert.Equal("K001", p1Keys[0]);
        Assert.Equal("K039", p1Keys[^1]);
        Assert.Equal(41, p2Keys.Length);
        Assert.Equal("K040", p2Keys[0]);
        Assert.Equal("K080", p2Keys[^1]);
        Assert.Equal(13, p3Keys.Length);
        Assert.Equal("K081", p3Keys[0]);
        Assert.Equal("S003", p3Keys[^1]);

        // Page headers on pages 2 and 3 align identically.
        Assert.InRange(Math.Abs(TopY(p2, "Customer") - TopY(p3, "Customer")), 0, 0.05);

        // Page 2 opens with grown KeepTogether row K040 and lifts uniformly by 1.0 pt relative to ungrown page 3 (K081).
        double p2First = TopY(p2, "K040");
        double p3First = TopY(p3, "K081");
        Assert.InRange(p3First - p2First, 0.95, 1.05);

        // Every horizontal separator line inserted into Details on page 2 remains perfectly horizontal (not slanted).
        var p2DetLines = p2.Paths
            .Where(p => p.IsStroked && p.GetBoundingRectangle() is { Width: > 195 and < 205 })
            .Select(p => p.GetBoundingRectangle()!.Value)
            .ToArray();
        Assert.NotEmpty(p2DetLines);
        Assert.All(p2DetLines, rect => Assert.InRange(rect.Height, 0, 0.05));
    }

    [Fact]
    public async Task TallGroupHeaderOpeningPageTwoDoesNotTriggerGrowingLift()
    {
        // A GroupHeader taller than Details opening page 2 must never be mistaken for a grown Details row.
        var doc = ReportDocument.Open(Fixture("GroupDrawingsGrowing.rpt"));
        int gh = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith("Group header", StringComparison.OrdinalIgnoreCase));
        byte[] bytes = doc.SetObjectFormat(new(new("", Section: gh), [new PropertyEdit("NewPageBefore", "true")]));
        bytes = GrowSection(bytes, "Group header", 600);

        var rows = new List<Dictionary<string, object>>();
        for (int i = 0; i < 60; i++)
            rows.Add(new() { ["customer.name"] = $"K{i + 1:000}", ["customer.account_code"] = $"A{i}", ["customer.tier"] = "Key", ["customer.credit_limit"] = 10 + i });
        for (int i = 0; i < 5; i++)
            rows.Add(new() { ["customer.name"] = $"S{i + 1:000}", ["customer.account_code"] = $"B{i}", ["customer.tier"] = "Strategic", ["customer.credit_limit"] = 10 + i });

        var printed = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(rows));
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);

        // Find the page starting with "Strategic" group header and confirm it is NOT shifted up by 1 pt.
        var stratPage = pdf.GetPages().First(p => p.GetWords().Any(w => w.Text == "Strategic"));
        double headerY = stratPage.Height - stratPage.GetWords().First(w => w.Text == "Customer").BoundingBox.Top;
        double stratY = stratPage.Height - stratPage.GetWords().First(w => w.Text == "Strategic").BoundingBox.Top;
        Assert.True(stratY > headerY + 12.0, $"Expected Strategic group header below PageHeader without -1 pt lift; headerY={headerY}, stratY={stratY}");
    }

    [Fact]
    public async Task CarriedOverSingleBorderedSubreportFrameShiftsPageTwoDownByTwoPointsWhileFreshPageThreeAndUnborderedControlStayFixed()
    {
        // Suppress child RH/RF/PF with 9 child rows, 80 pt parent RH, and 55 pt Details design height:
        // Page 1: 4 blocks (Parent01..Parent04), leaving >= 55 pt Details design height -> Parent05 carries over whole onto page 2 (+2 pt).
        // Page 2: 5 blocks (Parent05..Parent09), leaving < 55 pt -> Parent10 starts fresh on page 3 (0 pt).
        // Page 3: 3 blocks (Parent10..Parent12).
        static byte[] BuildParent(bool bordered)
        {
            byte[] child = Fixture("BasicSyntax.rpt");
            var cd = ReportDocument.Open(child);
            int crh = cd.Layout.Sections.ToList().FindIndex(s => s.Name == "Report header");
            int crf = cd.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
            int cpf = cd.Layout.Sections.ToList().FindIndex(s => s.Name == "Page footer");
            child = cd.SetObjectFormat(new(new("", Section: crh), [new PropertyEdit("SectionSuppress", "true")]));
            child = ReportDocument.Open(child).SetObjectFormat(new(new("", Section: crf), [new PropertyEdit("SectionSuppress", "true")]));
            child = ReportDocument.Open(child).SetObjectFormat(new(new("", Section: cpf), [new PropertyEdit("SectionSuppress", "true")]));

            byte[] sized = GrowSection(Fixture("BasicSyntax.rpt"), "Report header", 1600);
            sized = GrowSection(sized, "Details", 1100);
            var d1 = ReportDocument.Open(sized);
            int det1 = d1.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
            sized = d1.SetObjectFormat(new(new("", Section: det1), [new PropertyEdit("KeepSectionTogether", "true")]));
            var d2 = ReportDocument.Open(sized);
            int det2 = d2.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
            byte[] withSub = d2.InsertControl(new("", det2, "Subreport", "ChildFrame", new(0, 260, 10467, 240))
            {
                Report = child,
                ReportName = "ChildFrame"
            });
            var d3 = ReportDocument.Open(withSub);
            var subObj = d3.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "ChildFrame");
            var edits = new List<PropertyEdit> { new("KeepTogether", "true") };
            if (bordered)
            {
                edits.AddRange([
                    new PropertyEdit("LeftLine", "1"),
                    new PropertyEdit("RightLine", "1"),
                    new PropertyEdit("TopLine", "1"),
                    new PropertyEdit("BottomLine", "1"),
                    new PropertyEdit("BorderColor", "#000000")
                ]);
            }
            return d3.SetObjectFormat(new(new("", subObj.FormatIndex!.Value), edits));
        }

        var parentRows = Enumerable.Range(1, 12).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = $"Parent{i:00}",
            ["customer.account_code"] = $"P{i:00}",
            ["customer.tier"] = "A",
            ["customer.credit_limit"] = i
        }).ToArray();
        var childRows = Enumerable.Range(1, 9).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = $"C{i:00}",
            ["customer.account_code"] = $"CA{i}",
            ["customer.tier"] = "B",
            ["customer.credit_limit"] = i * 10
        }).ToArray();
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = parentRows,
            subreports = new Dictionary<string, object> { ["ChildFrame"] = childRows }
        });

        var borderedPrint = await PrintedReport.RenderAsync(BuildParent(bordered: true), data);
        var plainPrint = await PrintedReport.RenderAsync(BuildParent(bordered: false), data);
        Assert.Empty(borderedPrint.Warnings);
        Assert.Empty(plainPrint.Warnings);

        using var borderedPdf = PdfDocument.Open(borderedPrint.Pdf);
        using var plainPdf = PdfDocument.Open(plainPrint.Pdf);
        Assert.Equal(3, borderedPdf.NumberOfPages);
        Assert.Equal(3, plainPdf.NumberOfPages);

        // Exact page membership: Parent01..04 on page 1, Parent05..09 on page 2, Parent10..12 on page 3.
        Assert.Equal(["Parent01", "Parent02", "Parent03", "Parent04"],
            borderedPdf.GetPage(1).GetWords().Select(w => w.Text).Where(t => t.StartsWith("Parent", StringComparison.Ordinal)).ToArray());
        Assert.Equal(["Parent05", "Parent06", "Parent07", "Parent08", "Parent09"],
            borderedPdf.GetPage(2).GetWords().Select(w => w.Text).Where(t => t.StartsWith("Parent", StringComparison.Ordinal)).ToArray());
        Assert.Equal(["Parent10", "Parent11", "Parent12"],
            borderedPdf.GetPage(3).GetWords().Select(w => w.Text).Where(t => t.StartsWith("Parent", StringComparison.Ordinal)).ToArray());

        static double TopY(UglyToad.PdfPig.Content.Page page, string word) =>
            page.Height - page.GetWords().First(w => w.Text == word).BoundingBox.Top;

        // Page headers align identically across pages 2 and 3.
        Assert.InRange(Math.Abs(TopY(borderedPdf.GetPage(2), "Customer") - TopY(borderedPdf.GetPage(3), "Customer")), 0, 0.05);

        // Page 2 (carried over from page 1) shifts +2.0 pt relative to fresh-start page 3 and unbordered page 2.
        double borderedP2Y = TopY(borderedPdf.GetPage(2), "Parent05");
        double borderedP3Y = TopY(borderedPdf.GetPage(3), "Parent10");
        double plainP2Y = TopY(plainPdf.GetPage(2), "Parent05");
        double plainP3Y = TopY(plainPdf.GetPage(3), "Parent10");
        Assert.InRange(borderedP2Y - plainP2Y, 1.95, 2.05);
        Assert.InRange(borderedP2Y - borderedP3Y, 1.95, 2.05);
        Assert.InRange(Math.Abs(borderedP3Y - plainP3Y), 0, 0.05);
        Assert.InRange(Math.Abs(plainP2Y - plainP3Y), 0, 0.05);

        // The first black subreport frame border on page 2 also sits 2.0 pt lower than on fresh-start page 3.
        static double FirstFrameTopY(UglyToad.PdfPig.Content.Page page) =>
            page.Paths.Where(p => p.IsStroked && !p.IsFilled && p.GetBoundingRectangle() is { Width: > 400, Height: > 100 })
                .Select(p => page.Height - p.GetBoundingRectangle()!.Value.Top)
                .Min();
        Assert.InRange(FirstFrameTopY(borderedPdf.GetPage(2)) - FirstFrameTopY(borderedPdf.GetPage(3)), 1.95, 2.05);
    }

    [Fact]
    public async Task ExplicitGroupBreakWithWholeBorderedSubreportDoesNotShiftPageTwoWithoutOverflow()
    {
        // One row in Group A on page 1 (leaving plenty of room for the full grown subreport), followed by an
        // explicit group break before Group B on page 2. Because Group B's subreport did NOT overflow page 1,
        // page 2 must NOT receive the +2 pt carryover shift.
        static byte[] BuildGroupedParent(bool bordered)
        {
            byte[] child = Fixture("BasicSyntax.rpt");
            byte[] bytes = ReportDocument.Open(Fixture("BasicSyntax.rpt")).InsertGroup(new NewGroup("", "customer.tier", "Ascending"));
            var doc = ReportDocument.Open(bytes);
            int gh = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith("Group header", StringComparison.OrdinalIgnoreCase));
            int gf = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith("Group footer", StringComparison.OrdinalIgnoreCase));
            bytes = doc.SetObjectFormat(new(new("", Section: gh), [new PropertyEdit("SectionSuppress", "true")]));
            bytes = ReportDocument.Open(bytes).SetObjectFormat(new(new("", Section: gf), [new PropertyEdit("SectionSuppress", "true"), new PropertyEdit("NewPageAfter", "true")]));
            bytes = GrowSection(bytes, "Details", 760);
            var d2 = ReportDocument.Open(bytes);
            int det = d2.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
            byte[] withSub = d2.InsertControl(new("", det, "Subreport", "ChildFrame", new(0, 260, 10467, 240))
            {
                Report = child,
                ReportName = "ChildFrame"
            });
            if (!bordered) return withSub;
            var d3 = ReportDocument.Open(withSub);
            var subObj = d3.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "ChildFrame");
            return d3.SetObjectFormat(new(new("", subObj.FormatIndex!.Value),
            [
                new PropertyEdit("LeftLine", "1"),
                new PropertyEdit("RightLine", "1"),
                new PropertyEdit("TopLine", "1"),
                new PropertyEdit("BottomLine", "1"),
                new PropertyEdit("BorderColor", "#000000")
            ]));
        }

        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[]
            {
                new Dictionary<string, object> { ["customer.name"] = "ParentA", ["customer.account_code"] = "PA", ["customer.tier"] = "A", ["customer.credit_limit"] = 1 },
                new Dictionary<string, object> { ["customer.name"] = "ParentB", ["customer.account_code"] = "PB", ["customer.tier"] = "B", ["customer.credit_limit"] = 2 }
            },
            subreports = new Dictionary<string, object>
            {
                ["ChildFrame"] = new[]
                {
                    new Dictionary<string, object> { ["customer.name"] = "C1", ["customer.account_code"] = "C1", ["customer.tier"] = "X", ["customer.credit_limit"] = 10 }
                }
            }
        });

        var bordered = await PrintedReport.RenderAsync(BuildGroupedParent(bordered: true), data);
        var plain = await PrintedReport.RenderAsync(BuildGroupedParent(bordered: false), data);
        Assert.Empty(bordered.Warnings);
        Assert.Empty(plain.Warnings);

        using var bPdf = PdfDocument.Open(bordered.Pdf);
        using var pPdf = PdfDocument.Open(plain.Pdf);
        double bP2 = bPdf.GetPage(2).Height - bPdf.GetPage(2).GetWords().First(w => w.Text == "ParentB").BoundingBox.Top;
        double pP2 = pPdf.GetPage(2).Height - pPdf.GetPage(2).GetWords().First(w => w.Text == "ParentB").BoundingBox.Top;
        Assert.InRange(Math.Abs(bP2 - pP2), 0, 0.05);
    }

    [Fact]
    public async Task AllFourHiddenDetailOneCurrencySymbolPerPageVariantsAndEdgeCasesMatchSp40()
    {
        byte[] sample = Fixture("BasicSyntax.rpt");
        static FormatTarget Target(ReportDocument doc, string name) =>
            new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value);
        static int Section(ReportDocument doc, string name) =>
            doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase));

        async Task<string> RenderVariant(string mode, int count, IReadOnlyList<(string Name, string Code, string Tier, string Amount)>? customRows = null)
        {
            var doc = ReportDocument.Open(sample);
            byte[] bytes = doc.SetObjectFormat(new(Target(doc, "DetCreditLimit"),
            [
                new PropertyEdit("SystemDefaults", "false"),
                new PropertyEdit("CurrencySymbolType", "2"),
                new PropertyEdit("CurrencySymbol", "$"),
                new PropertyEdit("CurrencyPosition", "0"),
                new PropertyEdit("OneCurrencySymbolPerPage", "true")
            ]));
            bytes = ReportDocument.Open(bytes).InsertGroup(new NewGroup("", "customer.tier", "Ascending"));
            doc = ReportDocument.Open(bytes);
            bytes = doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "GroupName1").Id);
            bytes = GrowSection(bytes, "Group footer", 300);

            void EditSection(string secName, params PropertyEdit[] edits)
            {
                var d = ReportDocument.Open(bytes);
                bytes = d.SetObjectFormat(new(new("", Section: Section(d, secName)), edits));
            }

            switch (mode)
            {
                case "limit1_tooltip_only":
                    doc = ReportDocument.Open(bytes);
                    bytes = doc.InsertControl(new("", Section(doc, "Group header"), "Text", "GhMarkField", new(0, 0, 1200, 220)) { Text = "G" });
                    doc = ReportDocument.Open(bytes);
                    bytes = doc.SetObjectFormat(new(Target(doc, "GhMarkField"),
                        [new PropertyEdit("Suppress", Value: "false", Formula: "RecordNumber < 0", Syntax: "Crystal")]));
                    EditSection("Group footer", new PropertyEdit("NewPageAfter", Formula: "Not OnLastRecord", Syntax: "Crystal"));
                    EditSection("Details", new PropertyEdit("SectionSuppress", Value: "false", Formula: "{customer.account_code} = \"A3\"", Syntax: "Crystal"));
                    break;
                case "limit2_gffml":
                    EditSection("Group header", new PropertyEdit("SectionSuppress", "true"));
                    EditSection("Group footer", new PropertyEdit("NewPageAfter", Formula: "Not OnLastRecord", Syntax: "Crystal"));
                    EditSection("Details", new PropertyEdit("SectionSuppress", Value: "false", Formula: "{customer.account_code} = \"A3\"", Syntax: "Crystal"));
                    break;
                case "limit2_ghfml":
                    EditSection("Group header", new PropertyEdit("SectionSuppress", "true"), new PropertyEdit("NewPageBefore", Formula: "{customer.tier} <> \"A\"", Syntax: "Crystal"));
                    EditSection("Details", new PropertyEdit("SectionSuppress", Value: "false", Formula: "{customer.account_code} = \"A3\"", Syntax: "Crystal"));
                    break;
                case "limit2_ghfml_first_record_predicate":
                    // Predicate is true on hidden R3 (A3) and false on visible R4 (A4); must evaluate on group's first record R3.
                    EditSection("Group header", new PropertyEdit("SectionSuppress", "true"), new PropertyEdit("NewPageBefore", Formula: "{customer.account_code} = \"A3\"", Syntax: "Crystal"));
                    EditSection("Details", new PropertyEdit("SectionSuppress", Value: "false", Formula: "{customer.account_code} = \"A3\"", Syntax: "Crystal"));
                    break;
                case "limit3_hide_all_a_break":
                    EditSection("Group header", new PropertyEdit("SectionSuppress", "true"));
                    EditSection("Group footer", new PropertyEdit("NewPageAfter", "true"));
                    EditSection("Details", new PropertyEdit("SectionSuppress", Value: "false", Formula: "{customer.tier} = \"A\"", Syntax: "Crystal"));
                    break;
                case "limit3_hide_all_a_nobreak":
                    EditSection("Group header", new PropertyEdit("SectionSuppress", "true"));
                    EditSection("Details", new PropertyEdit("SectionSuppress", Value: "false", Formula: "{customer.tier} = \"A\"", Syntax: "Crystal"));
                    break;
                case "limit4_ghgfsup_npa":
                    EditSection("Group header", new PropertyEdit("SectionSuppress", "true"));
                    EditSection("Group footer", new PropertyEdit("SectionSuppress", "true"), new PropertyEdit("NewPageAfter", "true"));
                    EditSection("Details", new PropertyEdit("SectionSuppress", Value: "false", Formula: "{customer.account_code} = \"A3\"", Syntax: "Crystal"));
                    break;
                case "limit4_ghgfsup_npb":
                    EditSection("Group header", new PropertyEdit("SectionSuppress", "true"), new PropertyEdit("NewPageBefore", "true"));
                    EditSection("Group footer", new PropertyEdit("SectionSuppress", "true"));
                    EditSection("Details", new PropertyEdit("SectionSuppress", Value: "false", Formula: "{customer.account_code} = \"A3\"", Syntax: "Crystal"));
                    break;
                case "limit4_cross_boundary_r2_r3_hidden":
                    // Both R2 (end of group A) and R3 (start of group B) are hidden across a suppressed GH/GF unconditional break.
                    EditSection("Group header", new PropertyEdit("SectionSuppress", "true"));
                    EditSection("Group footer", new PropertyEdit("SectionSuppress", "true"), new PropertyEdit("NewPageAfter", "true"));
                    EditSection("Details", new PropertyEdit("SectionSuppress", Value: "false", Formula: "{customer.account_code} = \"A2\" or {customer.account_code} = \"A3\"", Syntax: "Crystal"));
                    break;
                case "limit2_multipage_group_natural_break":
                    // Group B breaks explicitly onto page 2, then overflows naturally onto page 3; hiding a row at the
                    // natural page 2 -> page 3 boundary must keep that hidden row on page 2 so page 3 still shows "$".
                    EditSection("Group header", new PropertyEdit("SectionSuppress", "true"), new PropertyEdit("NewPageBefore", Formula: "{customer.tier} <> \"A\"", Syntax: "Crystal"));
                    EditSection("Details", new PropertyEdit("SectionSuppress", Value: "false", Formula: "{customer.account_code} = \"B62\"", Syntax: "Crystal"));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(mode));
            }

            string rowsJson;
            if (customRows != null)
            {
                rowsJson = "[" + string.Join(",", customRows.Select(r =>
                    $$"""{"customer.name":"{{r.Name}}","customer.tier":"{{r.Tier}}","customer.credit_limit":{{r.Amount}},"customer.account_code":"{{r.Code}}"}""")) + "]";
            }
            else
            {
                string[] amounts = ["100.50", "200.25", "300.75", "400.00", "500.00", "600.00"];
                rowsJson = "[" + string.Join(",", amounts.Take(count).Select((a, i) =>
                    $$"""{"customer.name":"R{{i + 1}}","customer.tier":"{{(char)('A' + i / 2)}}","customer.credit_limit":{{a}},"customer.account_code":"A{{i + 1}}"}""")) + "]";
            }
            using var input = JsonDocument.Parse(rowsJson);
            var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
            Assert.Empty(printed.Warnings);

            using var pdf = PdfDocument.Open(printed.Pdf);
            var pages = new List<string>();
            foreach (var page in pdf.GetPages())
            {
                var found = Regex.Matches(page.Text, @"R(\d+)\s*[AB]\d+\s*[A-Z]\s*(\$?[\d,.]+)")
                    .Select(m => $"R{m.Groups[1].Value}:{m.Groups[2].Value}")
                    .ToArray();
                if (found.Length > 0) pages.Add(string.Join("|", found));
            }
            return string.Join(" || ", pages);
        }

        Assert.Equal("R1:$100.50|R2:200.25 || R4:400.00 || R5:$500.00|R6:600.00", await RenderVariant("limit1_tooltip_only", 6));
        Assert.Equal("R1:$100.50|R2:200.25 || R4:400.00 || R5:$500.00|R6:600.00", await RenderVariant("limit2_gffml", 6));
        Assert.Equal("R1:$100.50|R2:200.25 || R4:400.00 || R5:$500.00|R6:600.00", await RenderVariant("limit2_ghfml", 6));
        Assert.Equal("R1:$100.50|R2:200.25 || R4:400.00|R5:500.00|R6:600.00", await RenderVariant("limit2_ghfml_first_record_predicate", 6));
        Assert.Equal("R3:$300.75|R4:400.00 || R5:$500.00", await RenderVariant("limit3_hide_all_a_break", 5));
        Assert.Equal("R3:300.75|R4:400.00|R5:500.00", await RenderVariant("limit3_hide_all_a_nobreak", 5));
        Assert.Equal("R1:$100.50|R2:200.25 || R4:400.00 || R5:$500.00", await RenderVariant("limit4_ghgfsup_npa", 5));
        Assert.Equal("R1:$100.50|R2:200.25 || R4:400.00 || R5:$500.00", await RenderVariant("limit4_ghgfsup_npb", 5));
        Assert.Equal("R1:$100.50 || R4:400.00 || R5:$500.00", await RenderVariant("limit4_cross_boundary_r2_r3_hidden", 5));

        // Multi-page group B: 2 rows in Group A on page 1, then 70 rows in Group B starting on page 2 and overflowing
        // naturally onto page 3 (with B62 hidden right at the page 2 -> page 3 natural overflow). Page 3 must still start with "$".
        var longRows = new List<(string, string, string, string)>
        {
            ("R1", "A1", "A", "10.00"),
            ("R2", "A2", "A", "20.00")
        };
        for (int i = 1; i <= 70; i++)
            longRows.Add(($"R{i + 2}", $"B{i}", "B", $"{i}.00"));
        string multiPage = await RenderVariant("limit2_multipage_group_natural_break", longRows.Count, longRows);
        var multiPages = multiPage.Split(" || ");
        Assert.Equal(3, multiPages.Length);
        Assert.StartsWith("R3:$1.00", multiPages[1], StringComparison.Ordinal);
        // First visible row on page 3 (after natural overflow from page 2) must keep "$".
        Assert.Contains(":$", multiPages[2].Split('|')[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task GroupDrawingSpanningFooterSurvivesHiddenDetailsCurrencyTracking()
    {
        // Combined GroupDrawingPrint + hidden-Details OneCurrencySymbolPerPage: appended band marks must be
        // stripped before GroupDrawingPrint.Extend so spanning boxes still resolve their footer endpoints.
        var doc = ReportDocument.Open(Fixture("GroupDrawingsSpan.rpt"));
        var credit = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetCreditLimit");
        byte[] bytes = doc.SetObjectFormat(new(new("", credit.FormatIndex!.Value),
        [
            new PropertyEdit("SystemDefaults", "false"),
            new PropertyEdit("CurrencySymbolType", "2"),
            new PropertyEdit("CurrencySymbol", "$"),
            new PropertyEdit("CurrencyPosition", "0"),
            new PropertyEdit("OneCurrencySymbolPerPage", "true")
        ]));
        var d2 = ReportDocument.Open(bytes);
        int det = d2.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        bytes = d2.SetObjectFormat(new(new("", Section: det),
            [new PropertyEdit("SectionSuppress", Value: "false", Formula: "{customer.account_code} = \"K01\"", Syntax: "Crystal")]));

        var rows = Enumerable.Range(0, 10).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = $"K{i + 1:000}",
            ["customer.account_code"] = $"K{i:00}",
            ["customer.tier"] = "Key",
            ["customer.credit_limit"] = 10 + i
        }).ToArray();

        var printed = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(rows));
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var p1 = pdf.GetPage(1);
        Assert.Contains("$10.00", p1.Text);
        // Spanning group box (#1870B8) must still render vertically across the group.
        Assert.Contains(p1.Paths, p => p.IsStroked && p.StrokeColor != null &&
            p.GetBoundingRectangle() is { Height: > 100 });
    }

    [Fact]
    public async Task NarrowSumSplitPagesCarryExactMembershipAndKeepBodyInsideNarrowClip()
    {
        // RM-8131 (NarrowSumSplit): verify exact 3-page pagination, row counts, footer totals,
        // and that all child body text stays inside the 1700-twip (85 pt) placement clip (x <= 121.5 pt).
        var doc = ReportDocument.Open(Fixture("GroupDrawingsSubreport.rpt"));
        var placement = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "GroupChild");
        var child = Assert.Single(doc.Layout.Subreports);
        int footer = child.Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
        var sum = child.Layout.Sections[footer].Objects.Single(o => o.Name == "GroupSum1");
        byte[] bytes = doc.SaveDesign(new DesignChanges
        {
            Bounds = { [placement.Id] = placement.Bounds with { Width = 1700 }, [sum.Id] = sum.Bounds with { Width = 1600 } },
        });

        var childRows = new List<Dictionary<string, object>>();
        for (int i = 0; i < 100; i++)
            childRows.Add(new() { ["customer.name"] = $"K{i + 1:000}", ["customer.account_code"] = $"K{i % 7:00}", ["customer.tier"] = "Key", ["customer.credit_limit"] = 10 + i });
        for (int i = 0; i < 3; i++)
            childRows.Add(new() { ["customer.name"] = $"S{i + 1:000}", ["customer.account_code"] = $"S{i % 7:00}", ["customer.tier"] = "Strategic", ["customer.credit_limit"] = 10 + i });

        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new Dictionary<string, object> { ["customer.name"] = "Parent", ["customer.account_code"] = "P0", ["customer.tier"] = "Parent", ["customer.credit_limit"] = 1 } },
            subreports = new Dictionary<string, object> { ["GroupChild"] = childRows }
        });

        var printed = await PrintedReport.RenderAsync(bytes, data);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(3, pdf.NumberOfPages);

        var p1 = pdf.GetPage(1);
        var p2 = pdf.GetPage(2);
        var p3 = pdf.GetPage(3);

        var p1Rows = p1.GetWords().Select(w => w.Text).Where(t => Regex.IsMatch(t, @"^[KS]\d{3}$")).ToArray();
        var p2Rows = p2.GetWords().Select(w => w.Text).Where(t => Regex.IsMatch(t, @"^[KS]\d{3}$")).ToArray();
        var p3Rows = p3.GetWords().Select(w => w.Text).Where(t => Regex.IsMatch(t, @"^[KS]\d{3}$")).ToArray();

        Assert.Equal(51, p1Rows.Length);
        Assert.Equal("K001", p1Rows[0]);
        Assert.Equal("K051", p1Rows[^1]);

        Assert.Equal(52, p2Rows.Length);
        Assert.Equal("K052", p2Rows[0]);
        Assert.Equal("S003", p2Rows[^1]);
        Assert.Equal(["5,950.00", "33.00"],
            p2.GetWords().Where(w => Regex.IsMatch(w.Text, @"^[\d,]+\.\d\d$")).OrderByDescending(w => w.BoundingBox.Bottom).Select(w => w.Text).ToArray());

        // Page 3 carries only the repeated parent header above y = 60; no child body rows spill onto it.
        Assert.Empty(p3Rows);
        Assert.DoesNotContain(p3.GetWords(), w => p3.Height - w.BoundingBox.Top > 60);

        // Every visible child body word on pages 1 and 2 stays inside the narrow clip right edge (36 + 85 = 121 pt).
        foreach (var (page, minBodyTop) in new[] { (p1, 120.0), (p2, 60.0) })
        {
            var bodyWords = page.GetWords().Where(w =>
            {
                double top = page.Height - w.BoundingBox.Top;
                return top > minBodyTop && top < 775;
            }).ToArray();
            Assert.NotEmpty(bodyWords);
            Assert.All(bodyWords, w => Assert.True(w.BoundingBox.Right <= 121.5,
                $"Page {page.Number} word '{w.Text}' right edge {w.BoundingBox.Right:F2} exceeds 121.5 pt narrow clip"));
        }
    }
}
