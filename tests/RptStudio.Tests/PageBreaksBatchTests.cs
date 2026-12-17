using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

// Shared Batch 4 acceptance tests (RM-8129, RM-8130, RM-8131, RM-8151):
// Verify page membership, row counts, and first visible coordinates on either side of page breaks,
// including all four hidden-Details OneCurrencySymbolPerPage variants.
public sealed class PageBreaksBatchTests
{
    private static byte[] Fixture(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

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
    public async Task GrowingDetailOpeningContinuationPageLiftsBodyByOnePointWhileUngrownPagesStayFixed()
    {
        var printed = await PrintedReport.RenderAsync(Fixture("GroupDrawingsGrowing.rpt"), GrowingRows());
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
    }

    private static byte[] GrowSection(byte[] bytes, string section, int height)
    {
        var doc = ReportDocument.Open(bytes);
        int idx = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith(section, StringComparison.OrdinalIgnoreCase));
        doc = ReportDocument.Open(doc.InsertControl(new("", idx, "Box", "BatchSpacer", new(0, 0, 100, height))));
        return doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "BatchSpacer").Id);
    }

    [Fact]
    public async Task CarriedOverSingleBorderedSubreportFrameShiftsPageTwoDownByTwoPointsWhileUnborderedControlDoesNot()
    {
        // Build a parent report with a ReportHeader (so page 1 has 4 blocks and leaves room for the Details
        // design height at the foot of page 1, pushing the 5th grown block whole onto page 2, while page 2's
        // 5 full blocks leave no design-height room so page 3 starts fresh).
        static byte[] BuildParent(bool bordered)
        {
            byte[] child = Fixture("BasicSyntax.rpt");
            byte[] sized = GrowSection(Fixture("BasicSyntax.rpt"), "Details", 760);
            var d1 = ReportDocument.Open(sized);
            int det1 = d1.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
            // Keep Details together so a grown subreport carries over whole onto page 2 when Details design height fits on page 1.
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

        // 12 parent rows and 4 child rows per placement (~140 pt tall each): 4 fit on page 1 (leaving > 38 pt
        // so block 5 carries over whole onto page 2), 5 fill page 2 (leaving < 38 pt so page 3 starts fresh),
        // and 3 print on page 3 for both bordered and unbordered variants.
        var parentRows = Enumerable.Range(1, 12).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = $"Parent{i:00}",
            ["customer.account_code"] = $"P{i:00}",
            ["customer.tier"] = "A",
            ["customer.credit_limit"] = i
        }).ToArray();
        var childRows = Enumerable.Range(1, 4).Select(i => new Dictionary<string, object>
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
        Assert.True(borderedPdf.NumberOfPages >= 3);
        Assert.Equal(borderedPdf.NumberOfPages, plainPdf.NumberOfPages);

        static double TopY(UglyToad.PdfPig.Content.Page page, string word) =>
            page.Height - page.GetWords().First(w => w.Text == word).BoundingBox.Top;

        string p2FirstWord = borderedPdf.GetPage(2).GetWords().First(w => w.Text.StartsWith("Parent", StringComparison.Ordinal)).Text;
        string p3FirstWord = borderedPdf.GetPage(3).GetWords().First(w => w.Text.StartsWith("Parent", StringComparison.Ordinal)).Text;

        // Page headers align across pages 2 and 3.
        Assert.InRange(Math.Abs(TopY(borderedPdf.GetPage(2), "Customer") - TopY(borderedPdf.GetPage(3), "Customer")), 0, 0.05);

        // Bordered carried-over page shifts +2.0 pt relative to the unbordered control and the fresh-start page,
        // while the unbordered control keeps identical body origins on pages 2 and 3.
        double borderedP2Y = TopY(borderedPdf.GetPage(2), p2FirstWord);
        double borderedP3Y = TopY(borderedPdf.GetPage(3), p3FirstWord);
        double plainP2Y = TopY(plainPdf.GetPage(2), p2FirstWord);
        double plainP3Y = TopY(plainPdf.GetPage(3), p3FirstWord);
        Assert.InRange(Math.Abs(plainP2Y - plainP3Y), 0, 0.05);
        Assert.InRange(Math.Abs(borderedP2Y - plainP2Y), 0, 0.05);
        Assert.InRange(borderedP3Y - plainP3Y, 1.95, 2.05);
        Assert.InRange(borderedP3Y - borderedP2Y, 1.95, 2.05);
    }

    [Fact]
    public async Task AllFourHiddenDetailOneCurrencySymbolPerPageVariantsMatchSp40()
    {
        byte[] sample = Fixture("BasicSyntax.rpt");
        static FormatTarget Target(ReportDocument doc, string name) =>
            new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value);
        static int Section(ReportDocument doc, string name) =>
            doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase));

        async Task<string> RenderVariant(string mode, int count)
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
                    // Group header contains a text object with a print-time Suppress formula (never true), giving it a tooltip mark.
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
                default:
                    throw new ArgumentOutOfRangeException(nameof(mode));
            }

            string[] amounts = ["100.50", "200.25", "300.75", "400.00", "500.00", "600.00"];
            string rowsJson = "[" + string.Join(",", amounts.Take(count).Select((a, i) =>
                $$"""{"customer.name":"R{{i + 1}}","customer.tier":"{{(char)('A' + i / 2)}}","customer.credit_limit":{{a}},"customer.account_code":"A{{i + 1}}"}""")) + "]";
            using var input = JsonDocument.Parse(rowsJson);
            var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
            Assert.Empty(printed.Warnings);

            using var pdf = PdfDocument.Open(printed.Pdf);
            var pages = new List<string>();
            foreach (var page in pdf.GetPages())
            {
                var found = Regex.Matches(page.Text, @"R(\d+)\s*A\d+\s*[A-Z]\s*(\$?[\d,.]+)")
                    .Select(m => $"R{m.Groups[1].Value}:{m.Groups[2].Value}")
                    .ToArray();
                if (found.Length > 0) pages.Add(string.Join("|", found));
            }
            return string.Join(" || ", pages);
        }

        Assert.Equal("R1:$100.50|R2:200.25 || R4:400.00 || R5:$500.00|R6:600.00", await RenderVariant("limit1_tooltip_only", 6));
        Assert.Equal("R1:$100.50|R2:200.25 || R4:400.00 || R5:$500.00|R6:600.00", await RenderVariant("limit2_gffml", 6));
        Assert.Equal("R1:$100.50|R2:200.25 || R4:400.00 || R5:$500.00|R6:600.00", await RenderVariant("limit2_ghfml", 6));
        Assert.Equal("R3:$300.75|R4:400.00 || R5:$500.00", await RenderVariant("limit3_hide_all_a_break", 5));
        Assert.Equal("R3:300.75|R4:400.00|R5:500.00", await RenderVariant("limit3_hide_all_a_nobreak", 5));
        Assert.Equal("R1:$100.50|R2:200.25 || R4:400.00 || R5:$500.00", await RenderVariant("limit4_ghgfsup_npa", 5));
        Assert.Equal("R1:$100.50|R2:200.25 || R4:400.00 || R5:$500.00", await RenderVariant("limit4_ghgfsup_npb", 5));
    }
}
