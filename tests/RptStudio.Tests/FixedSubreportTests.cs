using System.Reflection;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class FixedSubreportTests
{
    private static byte[] Report(string band, int height, bool suppressHeader = false, bool split = false, bool breakAfter = false, bool title = false, Func<byte[], byte[]>? edit = null)
    {
        var basic = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        int Index(string name) => basic.Layout.Sections.ToList().FindIndex(s => s.Name == name);
        var child = basic.InsertControl(new("", Index("Report footer"), "Text", "End", new(0, 60, 2000, 240), "RFMARK"));
        child = ReportDocument.Open(child).InsertControl(new("", Index("Page footer"), "Text", "PageEnd", new(0, 60, 2000, 240), "PFMARK"));
        if (title)
            child = ReportDocument.Open(child).InsertControl(new("", Index("Report header"), "Text", "Title", new(0, 60, 2000, 240), "RHMARK"));
        if (split)
            foreach (string name in new[] { "Report header", "Page header", "Details", "Report footer", "Page footer" })
                child = ReportDocument.Open(child).SetObjectFormat(new(new("", Section: Index(name)), [new("KeepSectionTogether", "false")]));
        if (breakAfter)
            child = ReportDocument.Open(child).SetObjectFormat(new(new("", Section: Index("Details")), [new("NewPageAfter", "true")]));
        if (edit != null) child = edit(child);
        if (suppressHeader)
            child = ReportDocument.Open(child).SetObjectFormat(new(new("", Section: Index("Report header")), [new("SectionSuppress", "true")]));
        var file = basic.InsertControl(new("", Index(band), "Subreport", "Sub1", new(0, band == "Details" ? 240 : 0, 9000, height))
            { Report = child, ReportName = "Sub1" });
        // Reproduce the stored switch in reports saved before inserts defaulted to Can Grow.
        return NativeReportFixture.ReplaceContents(file, "", envelope =>
        {
            var bytes = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(bytes);
            var common = records.Skip(records.FindIndex(r => r.Tag == 163) + 1).TakeWhile(r => r.Tag != 164).Single(r => r.Tag == 253);
            var flags = common.ParseChildren().Single(r => r.Tag == 252);
            Assert.Equal(1, flags.Data[9]);
            bytes[common.StreamOffset + 8 + flags.StreamOffset + 8 + 9] ^= 1;
            return ContentsCodec.Encode(bytes, envelope);
        });
    }

    private static JsonElement Data(int count)
    {
        static Dictionary<string, object> Row(string name) => new()
        {
            ["customer.name"] = name, ["customer.account_code"] = (name[0] == 'M' ? "B" : "C") + name[1],
            ["customer.tier"] = name[0] == 'M' ? "A" : "B", ["customer.credit_limit"] = (name[1] - '0') * (name[0] == 'M' ? 1 : 11)
        };
        return JsonSerializer.SerializeToElement(new
        {
            rows = new[] { Row("M1"), Row("M2") },
            subreports = new Dictionary<string, object> { ["/1"] = Enumerable.Range(1, count).Select(i => Row("S" + i)).ToArray() }
        });
    }

    private static async Task<PrintedReport> RenderPrinted(byte[] file, int count)
    {
        var printed = await PrintedReport.RenderAsync(file, Data(count));
        Assert.Empty(printed.Warnings);
        return printed;
    }

    private static async Task<PdfDocument> Render(byte[] file, int count) =>
        PdfDocument.Open((await RenderPrinted(file, count)).Pdf);

    private static async Task<string[]> Words(byte[] file, int count)
    {
        using var pdf = await Render(file, count);
        return Assert.Single(pdf.GetPages()).GetWords().Where(w => w.BoundingBox.Left < 40)
            .OrderByDescending(w => w.BoundingBox.Bottom).Select(w => w.Text).ToArray();
    }

    // The report engine drops an error while it opens a subreport, and the subreport with it. The print stops instead.
    [Theory]
    [InlineData("1 / (Sum({Crew.Units}, {Crew.Low}) - 9) > 0", "Division by zero")]
    [InlineData("Sum({Crew.Units}, {Crew.Low}) > 0 And \"ADA\" In {?Names}", "Supply 'Names'")]
    [InlineData("Sum({Crew.Units}, {Crew.Low}) > 0", null)]
    // The answer of the first parameter leaves the list out.
    [InlineData("If HasValue({?Least}) Then Sum({Crew.Units}, {Crew.Low}) > {?Least} Else \"ADA\" In {?Names}", null)]
    // The list is in a formula that the selection reads, beside a formula of the read pass.
    [InlineData("{@Keep}", null, "If HasValue({?Least}) Then {?Least} > 0 Else \"ADA\" In {?Names}")]
    [InlineData("{@Keep}", "Supply 'Names'", "If HasValue({?Least}) Then \"ADA\" In {?Names} Else {?Least} > 0")]
    public async Task AGroupSelectionThatFailsInASubreportStopsThePrint(string selection, string? message, string? keep = null)
    {
        var child = CrewReport.Parameter(CrewReport.New, new() { Name = "Names", Type = "String", AllowMultipleValues = true });
        child = CrewReport.Parameter(child, new() { Name = "Least", Type = "Number", Optional = true });
        if (keep != null)
        {
            child = CrewReport.Open(child.SetScript(new("", "Keep", "Crystal", "Boolean", keep)));
            child = CrewReport.Formula(child, "Number", "WhileReadingRecords; NumberVar n; n := n + 1");
        }
        child = CrewReport.Select(CrewReport.Open(child.InsertGroup(new("", "Crew.Low", "Ascending", "Crew.Units"))), selection, "Group selection");
        var doc = CrewReport.Open(CrewReport.New.InsertControl(new("", CrewReport.Section(CrewReport.New, "Report footer"), "Subreport", "Crews", new(0, 0, 11000, 400))
            { ReportName = "Crews.rpt", Report = child.SaveDesign(new()) }));
        var rows = CrewReport.Rows();
        var data = JsonSerializer.SerializeToElement(new { rows, subreports = new { Crews = rows }, subreportParameters = new { Crews = new { Least = 1 } }, parameters = CrewReport.Answers });
        if (message != null) Assert.Contains(message, (await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(doc.SaveDesign(new()), data))).Message);
        // The sums of the three groups.
        else Assert.Matches(@"9\.00[\s\S]*18\.00[\s\S]*36\.00", PrintedReport.ReadPage((await PrintedReport.RenderAsync(doc.SaveDesign(new()), data)).Pdf, 1).Text);
    }

    // Nobody answers the optional list or the range of the subreport, so a formula of the read pass has no value for it.
    [Theory]
    [InlineData(true, false, "If Not HasValue({?Names}) Or \"ADA\" In {?Names} Then \"all\" Else \"some\"", "all")]
    [InlineData(false, true, "WhileReadingRecords; If \"ADA\" In {?Names} Then \"some\" Else \"none\"", "none")]
    public async Task AFormulaReadsAnOptionalListWithoutAnAnswerAsNoValue(bool list, bool range, string formula, string expected)
    {
        var child = CrewReport.Parameter(CrewReport.New, new() { Name = "Names", Type = "String", AllowMultipleValues = list, ValueKind = range ? "Range" : "Discrete", Optional = true });
        child = CrewReport.Formula(child, "String", formula);
        var doc = CrewReport.Open(CrewReport.New.InsertControl(new("", CrewReport.Section(CrewReport.New, "Report footer"), "Subreport", "Crews", new(0, 0, 11000, 400))
            { ReportName = "Crews.rpt", Report = child.SaveDesign(new()) }));
        var rows = CrewReport.Rows();
        var data = JsonSerializer.SerializeToElement(new { rows, subreports = new { Crews = rows }, parameters = CrewReport.Answers });
        string text = PrintedReport.ReadPage((await PrintedReport.RenderAsync(doc.SaveDesign(new()), data)).Pdf, 1).Text;
        Assert.Equal(6, System.Text.RegularExpressions.Regex.Matches(text, expected).Count);
    }

    // The headers fill the box, so no group prints. A selection, a top N or a rule that hides a field has none to read, and the box still prints.
    // The parameters of the subreport include a list, which the report engine does not hold.
    [Theory]
    [InlineData("selection", "false")]
    [InlineData("selection", "true")]
    [InlineData("top N", "false")]
    [InlineData("rule", "false")]
    public async Task ABoxThatItsHeadersFillPrintsWithoutItsGroups(string choice, string grows)
    {
        var child = CrewReport.Open(CrewReport.New.SetScript(new("", "Band", "Crystal", "Number", "{Crew.Low} * 2")));
        child = CrewReport.Open(child.InsertGroup(new("", "@Band", "Ascending", "Crew.Units")));
        if (choice == "selection") child = CrewReport.Select(child, "Sum({Crew.Units}, {@Band}) > 0", "Group selection");
        else if (choice == "top N") child = CrewReport.Open(TopNPrintTests.Rank(child.SaveDesign(new()), 1, field: "Crew.Units"));
        child = CrewReport.Formula(child, "Number", "Sum({Crew.Units})", section: "Report header");
        if (choice == "rule")
            child = CrewReport.Open(child.SetObjectFormat(new(new("", child.Layout.Sections.First(s => s.Name == "Report header").Objects.Last().FormatIndex!.Value),
                [new("Suppress", Formula: "Sum({Crew.Units}, {@Band}) > 1000"), new("DecimalPlaces", Formula: "2", Syntax: "Crystal")])));
        int height = child.Layout.Sections.First(s => s.Name == "Report header").HeightTwips;
        var doc = CrewReport.Open(CrewReport.New.InsertControl(new("", CrewReport.Section(CrewReport.New, "Report footer"), "Subreport", "Crews", new(0, 0, 11000, height))
            { ReportName = "Crews.rpt", Report = child.SaveDesign(new()) }));
        doc = CrewReport.Open(doc.SetObjectFormat(new(new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Crews").FormatIndex!.Value), [new("CanGrow", grows)])));
        var rows = CrewReport.Rows();
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows, subreports = new { Crews = rows }, parameters = CrewReport.Answers }));
        Assert.Equal([], print.Warnings);
        Assert.Contains("63.00", PrintedReport.ReadPage(print.Pdf, 1).Text, StringComparison.Ordinal);
    }

    // The 600-twip blank header fills these fixed boxes. SP40 R-014/sap/rs-details-before.pdf
    // and rs-footer-before.pdf show only the parent, even with three child rows. R-005/fixtures/
    // page-sub/RtSub3-placed-sap.pdf likewise has no child totals. Check zero rows separately.
    [Theory]
    [InlineData("Details", 300, 3)]
    [InlineData("Report footer", 400, 3)]
    [InlineData("Report footer", 400, 0)]
    // R-025/sap/clip/clip-C1-900.pdf. The 340-twip second header must fit as a whole.
    [InlineData("Report footer", 900, 6)]
    public async Task TheChildCannotPrintPastItsFixedBox(string band, int height, int count)
    {
        Assert.Equal(["Customer", "M1", "M2"], await Words(Report(band, height), count));
    }

    // The fixed box cuts the rows with their picture, whose formula has nothing to change then.
    // Only a formula that shares its variable waits for what it would write.
    [Theory]
    [InlineData("TopLine", "crSingleLine", "NumberVar", false)]
    [InlineData("Suppress", "False", "NumberVar", false)]
    [InlineData("Suppress", "False", "Shared NumberVar", true)]
    [InlineData("Suppress", "Length({@BasicHello}) = 0", "Shared NumberVar", true)]
    public async Task APictureThatTheBoxCutsLeavesTheOtherFormulasAlone(string property, string result, string variable, bool shares)
    {
        byte[] Format(byte[] file, string name, string key, string formula)
        {
            var doc = ReportDocument.Open(file);
            int index = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value;
            return doc.SetObjectFormat(new(new("", index), [new(key, Formula: $"WhilePrintingRecords; {variable} n; n := n + 1; " + formula, Syntax: "Crystal")]));
        }
        var report = Report("Report footer", 940, edit: child =>
        {
            var doc = ReportDocument.Open(child);
            child = doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Picture", "Mark", new(8000, 0, 400, 240))
                { Image = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PictureMark.png")) });
            return Format(child, "Mark", property, result);
        });
        report = Format(report, "DetName", "Suppress", "{customer.name} = \"M2\"");
        if (shares) LeavesOut((await PrintedReport.RenderAsync(report, Data(6))).Warnings, "@Mark.Suppress", "DetName.Suppress");
        else Assert.Equal(["Customer", "M1", "Customer"], await Words(report, 6));
    }

    // The formula of the picture has a warning, and so has the one that reads its variable.
    private static void LeavesOut(IEnumerable<string> warnings, string cut, string reader) =>
        Assert.Collection(warnings, w => Assert.Contains(cut, w, StringComparison.Ordinal), w => Assert.StartsWith($"Print variables: {reader} (", w, StringComparison.Ordinal));

    // The picture would set one variable and only read the other, which the main report keeps on its own.
    [Fact]
    public async Task APictureThatTheBoxCutsKeepsTheFormulasOfAVariableThatItOnlyReads()
    {
        static byte[] Suppress(byte[] file, string name, string formula)
        {
            var doc = ReportDocument.Open(file);
            int index = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value;
            return doc.SetObjectFormat(new(new("", index), [new("Suppress", Formula: "WhilePrintingRecords; " + formula, Syntax: "Crystal")]));
        }
        var report = Report("Report footer", 940, edit: child =>
        {
            var doc = ReportDocument.Open(child);
            child = doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Picture", "Mark", new(8000, 0, 400, 240))
                { Image = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PictureMark.png")) });
            return Suppress(child, "Mark", "Shared NumberVar rate; Shared NumberVar total; total := rate; False");
        });
        var main = ReportDocument.Open(report);
        report = main.InsertControl(new("", main.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Text", "Total", new(7000, 0, 900, 240), "Total"));
        report = Suppress(report, "Total", "Shared NumberVar total; total > 5");
        report = Suppress(report, "DetName", "Shared NumberVar rate; rate := 1; {customer.name} = \"M2\"");
        var printed = await PrintedReport.RenderAsync(report, Data(6));
        LeavesOut(printed.Warnings, "@Mark.Suppress", "Total.Suppress");
        using var pdf = PdfDocument.Open(printed.Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text).ToArray();
        Assert.Contains("M1", words);
        Assert.DoesNotContain("M2", words);
    }

    private static byte[] Rule(byte[] file, string name, string property, string formula)
    {
        var doc = ReportDocument.Open(file);
        int index = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value;
        return doc.SetObjectFormat(new(new("", index), [new(property, Formula: formula, Syntax: "Crystal")]));
    }

    // The editor refuses a name that another object has, but a report from elsewhere can hold one.
    private static byte[] Namesake(byte[] file, string name, string other)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var doc = ReportDocument.Open(file);
        var (part, _) = ((ReportDefinitionPart, ReportLayout))typeof(ReportDocument).GetMethod("WritableScope", hidden)!.Invoke(doc, [""])!;
        var placement = part.Controls.Single(c => c.Name == name);
        file = (byte[])typeof(ReportDocument).GetMethod("WriteContents", hidden, [typeof(ReportDefinitionPart), typeof(byte[])])!
            .Invoke(doc, [part, placement.ObjectName!.Rename(part, placement.Start, other, field: false)])!;
        Assert.Equal(2, ReportDocument.Open(file).Layout.Sections.SelectMany(s => s.Objects).Count(o => o.Name == other));
        return file;
    }

    private static byte[] Picture(byte[] file, string section, string name)
    {
        var doc = ReportDocument.Open(file);
        return doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == section), "Picture", name, new(8000, 0, 400, 240))
            { Image = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PictureMark.png")) });
    }

    // The cut picture comes first and sets nothing. The text beside it has the same name and calls a writer.
    [Fact]
    public async Task APictureThatTheBoxCutsDoesNotHideAFormulaOfItsNamesake()
    {
        var report = Report("Report footer", 940, edit: child =>
        {
            child = ReportDocument.Open(child).SetScript(new("", "Writer", "Crystal", "String", "WhilePrintingRecords; Shared NumberVar n; n := n + 1; \"https://example.com\""));
            child = Rule(Picture(child, "Details", "Mark"), "Mark", "Hyperlink", "\"https://example.com\"");
            var doc = ReportDocument.Open(child);
            child = doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Text", "Text", new(7000, 0, 900, 240), "Text"));
            return Namesake(Rule(child, "Text", "Hyperlink", "{@Writer}"), "Text", "Mark");
        });
        report = Rule(report, "DetName", "Suppress", "WhilePrintingRecords; Shared NumberVar n; n > 99");
        LeavesOut((await PrintedReport.RenderAsync(report, Data(6))).Warnings, "@Mark.Hyperlink", "DetName.Suppress");
    }

    // The header prints its picture. The one with the same name and place in Details is cut, and would set a variable.
    [Fact]
    public async Task APictureThatTheBoxCutsIsNotTakenForItsNamesake()
    {
        var report = Report("Report footer", 940, edit: child =>
        {
            child = Picture(Picture(child, "Report header", "Mark"), "Details", "Cut");
            child = Rule(child, "Mark", "Suppress", "WhilePrintingRecords; NumberVar own; own := 1; False");
            child = Rule(child, "Cut", "Suppress", "WhilePrintingRecords; Shared NumberVar n; n := n + 1; False");
            return Namesake(child, "Cut", "Mark");
        });
        report = Rule(report, "DetName", "Suppress", "WhilePrintingRecords; Shared NumberVar n; n > 99");
        LeavesOut((await PrintedReport.RenderAsync(report, Data(6))).Warnings, "@Mark.Suppress", "DetName.Suppress");
    }

    // A box that reaches past the subreport has the child converted again, at its full width.
    [Fact]
    public async Task ATurnedPlacementKeepsItsValueBesideABoxThatTheFrameCuts()
    {
        var report = Report("Report footer", 5000, edit: child =>
        {
            var doc = ReportDocument.Open(child);
            var details = doc.Layout.Sections.Single(s => s.Name == "Details");
            int band = doc.Layout.Sections.ToList().IndexOf(details);
            var name = details.Objects.Single(o => o.Name == "DetName");
            child = doc.InsertControl(new("", band, "Field", "Again", name.Bounds with { Left = 7000, Width = 900 }) { Binding = name.Binding });
            child = ReportDocument.Open(child).InsertControl(new("", band, "Box", "Edge", new(8200, 0, 1500, 240)));
            doc = ReportDocument.Open(child);
            return doc.SetObjectFormat(new(new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Again").FormatIndex!.Value), [new("Rotation", "90")]));
        });
        using var pdf = await Render(report, 1);
        Assert.Equal(3, string.Concat(pdf.GetPages().Select(p => p.Text)).Split("S1").Length);
    }

    // R-025/sap/clip/clip-C1-940.pdf and clip-C2-340.pdf. The page header
    // appears as soon as it fits. A suppressed report header uses no space.
    [Theory]
    // The other heights use the matching clip-C1 and clip-C2 PDFs in that directory,
    // and R-025/sap/clip2/clip2-C4 and clip2-C6 for split sections and page breaks.
    [InlineData("C1", 940, "Customer")]
    [InlineData("C1", 1160, "Customer")]
    [InlineData("C1", 1180, "Customer S1")]
    [InlineData("C1", 2380, "Customer S1 S2 S3 S4 S5 S6")]
    [InlineData("C1", 2980, "Customer S1 S2 S3 S4 S5 S6 RFMARK")]
    [InlineData("C1", 3580, "Customer S1 S2 S3 S4 S5 S6 RFMARK PFMARK")]
    [InlineData("C2", 340, "Customer")]
    [InlineData("C2", 580, "Customer S1")]
    [InlineData("C3", 600, "RHMARK")]
    [InlineData("C3", 1180, "RHMARK Customer S1")]
    [InlineData("C4", 900, "Customer")]
    [InlineData("C4", 1160, "Customer S1")]
    [InlineData("C6", 5000, "Customer S1")]
    public async Task AFixedBoxStopsAtTheLastLineOnItsFirstPage(string variant, int height, string expected)
    {
        var report = Report("Report footer", height, variant == "C2", variant == "C4", variant == "C6", variant == "C3");
        Assert.Equal("Customer M1 M2 " + expected, string.Join(" ", await Words(report, 6)));
    }

    // Stored clip2-C4-700.pdf: the blank first header uses 30 pt. The next
    // header starts with 3 pt of background above the first line, which cannot
    // fit in the remaining 5 pt. A header kept together contributes nothing.
    [Theory]
    [InlineData(true, 700, 3)]
    [InlineData(true, 900, 15)]
    [InlineData(false, 900, 0)]
    public async Task FixedChildShowsTheBackgroundOnlyUpToItsFirstUnprintedLine(bool split, int height, int ink)
    {
        var rendered = await RenderPrinted(Report("Report footer", height, split: split), 6);
        using var pdf = PdfDocument.Open(rendered.Pdf);
        var page = Assert.Single(pdf.GetPages());
        Assert.DoesNotContain(page.GetWords(), w => w.Text == "S1");
        Assert.Equal(ink == 15 ? 2 : 1, page.GetWords().Count(w => w.Text == "Customer"));
        var backgrounds = page.Paths.Where(p => p.IsFilled && p.FillColor != null)
            .Select(p => (Rect: p.GetBoundingRectangle()!.Value, Color: p.FillColor!.ToRGBValues()))
            .Where(p => page.Height - p.Rect.Top > 100).ToArray();
        if (ink == 0)
        {
            Assert.Empty(backgrounds);
            return;
        }
        var (rect, (red, green, blue)) = Assert.Single(backgrounds);
        Assert.InRange(red * 255, 94, 96);
        Assert.InRange(green * 255, 57, 59);
        Assert.InRange(blue * 255, 30, 32);
        Assert.InRange(rect.Left, 35.9, 36.1);
        Assert.InRange(rect.Right, 559.2, 559.5);
        Assert.InRange(page.Height - rect.Top, 136, 136.2);
        Assert.InRange(rect.Height, ink - 0.1, ink + 0.1);
        // The full child background box stays in the PDF path like SP40, while PDF clipping stops visible ink at the 486 pt frame edge.
        using var raster = SkiaSharp.SKBitmap.Decode(PrintedReport.ReadPage(rendered.Pdf, 1).Image);
        double scale = raster.Width / page.Width;
        int y = (int)Math.Round(137.5 * scale);
        var inside = raster.GetPixel((int)Math.Round(480 * scale), y);
        Assert.InRange(inside.Red, 90, 105);
        for (int x = (int)Math.Ceiling(487 * scale); x < Math.Min(raster.Width, (int)Math.Floor(559 * scale)); x++)
        {
            var outside = raster.GetPixel(x, y);
            Assert.True(outside.Red > 245 && outside.Green > 245 && outside.Blue > 245,
                $"Expected clipped white pixel past 486 pt at x={x}, got {outside}");
        }
    }

    [Fact]
    public async Task EachParentRowHasItsOwnSpace()
    {
        // SP40 R-025/sap/clip/clip-det-C1-1180.pdf has one child row per parent.
        Assert.Equal(["Customer", "M1", "Customer", "S1", "M2", "Customer", "S1"],
            await Words(Report("Details", 1180), 6));
    }

    [Fact]
    public async Task CanGrowRestoresTheChildAfterSavingAndReopening()
    {
        var original = Report("Report footer", 400);
        var doc = ReportDocument.Open(original);
        var sub = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Kind == "Subreport");
        var target = new FormatTarget("", sub.FormatIndex!.Value) { FormatDialog = true };
        FormatProperty Grow(ReportDocument report) => report.InspectFormat(target).Properties.Single(p => p.Key == "CanGrow");
        Assert.Equal(("boolean", "false", "Common"), (Grow(doc).Input, Grow(doc).Value, Grow(doc).Tab));
        Assert.Null(Grow(doc).ResultType);
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("CanGrow", Formula: "true", Syntax: "Crystal")])));
        var saved = doc.SetObjectFormat(new(target, [new("CanGrow", "true")]));
        var reopened = ReportDocument.Open(saved);
        Assert.Equal("true", Grow(reopened).Value);
        Assert.Equal(saved, reopened.SaveDesign(new()));
        Assert.Equal(NativeReportFixture.StreamBytes(original, "Subdocument 1"), NativeReportFixture.StreamBytes(saved, "Subdocument 1"));
        // SP40 R-014/sap/rs-footer-before-grow.pdf prints S1 through S3 once.
        Assert.Equal(["Customer", "M1", "M2", "Customer", "S1", "S2", "S3", "RFMARK", "PFMARK"], await Words(saved, 3));
        Assert.Contains("RFMARK", await Words(saved, 0));
        var fixedAgain = reopened.SetObjectFormat(new(target, [new("CanGrow", "false")]));
        Assert.Equal(NativeReportFixture.Payload(original), NativeReportFixture.Payload(fixedAgain));
    }
}
