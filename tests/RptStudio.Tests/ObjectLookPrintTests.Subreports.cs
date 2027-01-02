using System.Text.Json;
using Majorsilence.Crystal.Model;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

// The lines, the fill and the shadow of a subreport when a formula gives them. The invented parent has the records
// R1 to R4 with the amounts 1 to 4, and its subreport prints two lines for each. No print of such a formula
// by Crystal Reports is on file (unmeasured); a formula's result prints like the same fixed setting.
public sealed partial class ObjectLookPrintTests
{
    // The subreport's place in its section, in twips, and its sides on the page in points.
    private static readonly ObjectBounds FrameBounds = new(4000, 60, 3000, 300);
    private const double FrameLeft = Margin + 200, FrameRight = FrameLeft + 150;
    private static PropertyEdit Formula(string property, string text) => new(property, Formula: text, Syntax: "Crystal");
    private static PropertyEdit[] Lines4(string line) => [new("TopLine", line), new("BottomLine", line), new("LeftLine", line), new("RightLine", line)];

    private static readonly Lazy<byte[]> FramedChild = new(() =>
        CrewReport.Place(CrewReport.Open(ReportDocument.CreateFromTable("items", [new("name", TableColumnType.Text)])), "Details", "Item", "items.name", null, 0).SaveDesign(new()));
    private static readonly Lazy<ReportDocument> FramedParent = new(() => CrewReport.Place(CrewReport.Open(ReportDocument.CreateFromTable("sales",
        [new("city", TableColumnType.Text), new("amount", TableColumnType.Number)])), "Details", "City", "sales.city", null, 0));

    private static ReportDocument InsertChild(ReportDocument doc, string section, string name, ObjectBounds bounds) =>
        CrewReport.Open(doc.InsertControl(new("", CrewReport.Section(doc, section), "Subreport", name, bounds) { Report = FramedChild.Value, ReportName = name }));

    private static ReportDocument Format(ReportDocument doc, string name, params PropertyEdit[] edits) => edits.Length == 0 ? doc :
        CrewReport.Open(doc.SetObjectFormat(new(new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value), edits)));

    private static ReportDocument Framed(string section, params PropertyEdit[] edits) => Format(InsertChild(FramedParent.Value, section, "Inner", FrameBounds), "Inner", edits);

    private static async Task<(byte[] Pdf, IReadOnlyList<string> Warnings)> PrintFramed(ReportDocument doc, int records = 4, int items = 2)
    {
        var print = await RenderFramed(doc, records, items);
        return (print.Pdf, print.Warnings);
    }

    private static async Task<PrintedReport> RenderFramed(ReportDocument doc, int records = 4, int items = 2)
    {
        static Dictionary<string, object?>[] Items(int count) => [.. Enumerable.Range(1, count).Select(i => new Dictionary<string, object?> { ["items.name"] = "item" + i })];
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = Enumerable.Range(1, records).Select(i => new Dictionary<string, object?> { ["sales.city"] = "R" + i, ["sales.amount"] = i }),
            subreports = doc.Layout.Subreports.ToDictionary(s => s.Name, _ => Items(items))
        });
        return await PrintedReport.RenderAsync(doc.SaveDesign(new()), data);
    }

    // The lines and fills beside one record: the frame starts 3 points below the top of its section.
    private static Ink[] FrameOf(byte[] pdf, string record)
    {
        var label = Assert.Single(Lines(pdf), l => l.Text == record);
        double top = label.Y - Baseline + 3;
        var next = Lines(pdf).Where(l => l.Page == label.Page && l.Text.StartsWith('R') && l.Y > label.Y).Select(l => l.Y - Baseline).DefaultIfEmpty(792).Min();
        return Inks(pdf).Where(i => i.Page == label.Page && i.Left >= FrameLeft - 5 && i.Right <= FrameRight + 8 && i.Top >= top - 2 && i.Top < next).ToArray();
    }

    [Theory]
    [InlineData("{sales.amount} > 2")]
    [InlineData("RecordNumber > 2")]
    [InlineData("WhilePrintingRecords; NumberVar n; n := n + 1; n > 2")]
    public async Task EachOccurrenceOfASubreportHasTheFrameOfItsFormulas(string condition)
    {
        // A variable counts the evaluations, so it stands in one formula alone.
        bool counts = condition.Contains(":=", StringComparison.Ordinal);
        string If(string yes, string no) => condition.Contains(';') ? condition[..(condition.LastIndexOf(';') + 1)] + $" If {condition[(condition.LastIndexOf(';') + 1)..]} Then {yes} Else {no}" : $"If {condition} Then {yes} Else {no}";
        PropertyEdit[] rules = counts ? [Formula("BackColor", If("crYellow", "crSilver"))] :
            [Formula("TopLine", If("crDashedLine", "crNoLine")), Formula("BottomLine", If("crNoLine", "crSingleLine")), Formula("BorderColor", If("crRed", "crBlue")),
             Formula("BackColor", If("crYellow", "crSilver")), Formula("DropShadow", condition)];
        var (pdf, warnings) = await PrintFramed(Framed("Details", [new("LeftLine", "1"), .. rules]));
        Assert.Empty(warnings);
        for (int i = 1; i <= 4; i++)
        {
            var frame = FrameOf(pdf, "R" + i);
            var fill = Assert.Single(frame, f => f.Fill is "FFFF00" or "C0C0C0");
            Assert.Equal(i > 2 ? "FFFF00" : "C0C0C0", fill.Fill);
            Assert.InRange(fill.Left, FrameLeft - 0.1, FrameLeft + 0.1);
            Assert.InRange(fill.Right, FrameRight - 0.1, FrameRight + 0.1);
            // It is as high as the two lines that the subreport prints, and not as high as its box in the design.
            Assert.True(fill.Bottom - fill.Top > 100);
            string color = counts ? "000000" : i > 2 ? "FF0000" : "0000FF";
            var strokes = frame.Where(f => f.Stroke != null).ToArray();
            Assert.All(strokes, s => Assert.Equal(color, s.Stroke));
            Assert.Single(strokes, s => s.Right - s.Left < 0.1 && Math.Abs(s.Left - FrameLeft) < 0.1);
            if (counts) { Assert.Single(strokes); continue; }
            var level = Assert.Single(strokes, s => s.Bottom - s.Top < 0.1);
            Assert.InRange(level.Top - (i > 2 ? fill.Top : fill.Bottom), -0.1, 0.1);
            Assert.Equal(i > 2 ? 2 : 0, frame.Count(f => f.Fill == "000000"));
        }
    }

    public static TheoryData<string, string> FramedPlaces
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (string section in new[] { "Report header", "Page header", "Details", "Report footer", "Page footer" })
                foreach (string shape in new[] { "two lines", "45 lines", "on demand" }) data.Add(section, shape);
            return data;
        }
    }

    // Fixed lines, colors, fills and shadows are the measure: at every place, and where the subreport runs over a page.
    [Theory]
    [MemberData(nameof(FramedPlaces))]
    public async Task AFormulaFramesASubreportLikeTheFixedSetting(string section, string shape)
    {
        PropertyEdit[] Always(PropertyEdit[] settings, string on) => [.. settings.Select(s => Formula(s.Key, on + s.Key switch
        {
            "BorderColor" => "crRed", "BackColor" => "crYellow", "DropShadow" => "True", _ => "crSingleLine"
        }))];
        async Task<string> Print(PropertyEdit[] edits)
        {
            var doc = Framed(section, edits);
            if (shape == "on demand") doc = Format(doc, "Inner", new PropertyEdit("OnDemand", "true"));
            // The converter writes the two sides of a fixed shadow in the other order.
            return string.Join('\n', Drawn((await PrintFramed(doc, 2, shape == "45 lines" ? 45 : 2)).Pdf).Split('\n').Order(StringComparer.Ordinal));
        }
        string plain = await Print([]);
        foreach (var settings in new PropertyEdit[][] { Lines4("1"), [new("TopLine", "1"), new("BottomLine", "1"), new("BorderColor", "#FF0000")], [new("BackColor", "#FFFF00")], [new("DropShadow", "true")] })
        {
            string expected = await Print(settings);
            Assert.NotEqual(plain, expected);
            Assert.Equal(expected, await Print(Always(settings, "")));
            // With print state the formula runs while the pages print. A new page then keeps the place of a plain subreport.
            if (settings[0].Key is "BackColor" or "DropShadow") Assert.Equal(expected, await Print(Always(settings, "WhilePrintingRecords; ")));
        }
    }

    [Theory]
    [InlineData("Report header", "DeltaX", 0)]
    [InlineData("Report footer", "DeltaWidth", 0)]
    [InlineData("Report header", "DeltaX", 4)]
    [InlineData("Report footer", "DeltaWidth", 4)]
    public async Task AnEmptyReportKeepsTheShadowOfAnOnDemandCaption(string section, string property, int rows)
    {
        PropertyEdit[] frame = [new("OnDemand", "true"), .. Lines4("1"), new("BorderColor", "#FF0000"), new("DropShadow", "true")];
        async Task<int> Shadows(params PropertyEdit[] edits)
        {
            var doc = Framed(section, [.. frame, .. edits]);
            if (rows > 0) doc = CrewReport.Select(doc, "{sales.amount} > 100");
            var (pdf, _) = await PrintFramed(doc, rows);
            Assert.Contains(Lines(pdf), l => l.Text == "Inner");
            return Inks(pdf).Count(i => i.Fill == "000000");
        }
        Assert.Equal(2, await Shadows());
        Assert.Equal(2, await Shadows(Formula(property, "If PageNumber > 1 Then 200 Else 0")));
    }

    // The caption beside one record with its lines, fill and shadow. The shadow reaches below its frame, so a record ends just above the next frame.
    private static (string Look, double[] Place)[] CaptionOf(byte[] pdf, string record)
    {
        var lines = Lines(pdf);
        var label = Assert.Single(lines, l => l.Text == record);
        double top = label.Y - Baseline + 2;
        double next = lines.Where(l => l.Page == label.Page && l.Text.StartsWith('R') && l.Y > label.Y).Select(l => l.Y - Baseline + 2).DefaultIfEmpty(792).Min();
        bool Beside(int page, double y) => page == label.Page && y >= top && y < next;
        return [.. lines.Where(l => l.Text == "Inner" && Beside(l.Page, l.Y)).Select(l => (l.Text, new[] { l.X, l.Y, l.EndX, l.EndY })),
            .. Inks(pdf).Where(i => Beside(i.Page, i.Top)).Select(i => ($"line {i.Stroke} fill {i.Fill}", new[] { i.Left, i.Top, i.Right, i.Bottom }))];
    }

    // The measure is the same caption with a fixed frame, stored in the place and with the width that the formulas give.
    // Each adjustment changes the last two records. "record" reads the record's own amount. The others have a result only
    // while the pages print: "page" reads the page number, with those two records on page 2, and "count" counts its own
    // evaluations, so it also fails when the caption and its frame each run the formula.
    [Theory]
    [InlineData(0, false, "record", "record")]
    [InlineData(300, false, "record", "record")]
    [InlineData(0, true, "record", "record")]
    [InlineData(300, true, "record", "record")]
    [InlineData(0, false, "page", "page")]
    [InlineData(300, false, "page", "page")]
    [InlineData(0, true, "page", "page")]
    [InlineData(300, true, "page", "page")]
    [InlineData(0, false, "count", "count")]
    [InlineData(300, false, "count", "count")]
    [InlineData(0, true, "count", "count")]
    [InlineData(300, true, "count", "count")]
    [InlineData(300, false, "page", "record")]
    [InlineData(300, true, "record", "page")]
    [InlineData(300, true, "count", "record")]
    [InlineData(300, false, "record", "count")]
    public async Task AFormulaMovesACaptionOnDemandWithItsFrame(int wider, bool framedByFormula, string moved, string widened)
    {
        const int shift = 200;
        bool paged = moved == "page" || widened == "page";
        // Each formula that counts has a variable of its own.
        static string Adjust(string when, string variable, int twips) => when switch
        {
            "page" => $"If PageNumber > 1 Then {twips} Else 0",
            "count" => $"WhilePrintingRecords; NumberVar {variable}; {variable} := {variable} + 1; If {variable} > 2 Then {twips} Else 0",
            _ => $"If {{sales.amount}} > 2 Then {twips} Else 0"
        };
        PropertyEdit[] settings = [.. Lines4("1"), new("BorderColor", "#FF0000"), new("BackColor", "#FFFF00"), new("DropShadow", "true")];
        PropertyEdit[] rules = [.. Lines4("If {sales.amount} > 0 Then crSingleLine Else crNoLine").Select(line => Formula(line.Key, line.Value!)),
            Formula("BorderColor", "If {sales.amount} > 0 Then crRed Else crBlue"), Formula("BackColor", "If {sales.amount} > 0 Then crYellow Else crSilver"),
            Formula("DropShadow", "{sales.amount} > 0")];
        PropertyEdit[] moves = [Formula("DeltaX", Adjust(moved, "moves", shift))];
        if (wider > 0) moves = [.. moves, Formula("DeltaWidth", Adjust(widened, "widths", wider))];
        // The print, and the place of the caption of each record in points: left, top, width and height. The PDF has no width
        // of a caption, only its text. The place that opens the subreport in the preview has it.
        async Task<(byte[] Pdf, double[][] Captions)> Print(ObjectBounds bounds, PropertyEdit[] edits)
        {
            var doc = InsertChild(FramedParent.Value, "Details", "Inner", bounds);
            if (paged) doc = CrewReport.Open(doc.SetObjectFormat(new(new("", Section: CrewReport.Section(doc, "Details")), [Formula("NewPageAfter", "{sales.amount} = 2")])));
            var print = await RenderFramed(Format(doc, "Inner", [new("OnDemand", "true"), .. edits]));
            Assert.Empty(print.Warnings);
            var lines = Lines(print.Pdf);
            Assert.DoesNotContain(lines, l => l.Text.StartsWith("item", StringComparison.Ordinal));
            var links = print.Links.OrderBy(l => l.Page).ThenBy(l => l.Y).ToArray();
            Assert.Equal(4, links.Length);
            for (int i = 1; i <= 4; i++)
            {
                int page = paged && i > 2 ? 2 : 1;
                Assert.Equal(page, Assert.Single(lines, l => l.Text == "R" + i).Page);
                Assert.Equal(page, links[i - 1].Page);
            }
            using var file = UglyToad.PdfPig.PdfDocument.Open(print.Pdf);
            var (width, height) = (file.GetPage(1).Width, file.GetPage(1).Height);
            return (print.Pdf, links.Select(l => new[] { l.X * width, l.Y * height, l.Width * width, l.Height * height }).ToArray());
        }
        var still = await Print(FrameBounds, settings);
        var shifted = await Print(FrameBounds with { Left = FrameBounds.Left + shift, Width = FrameBounds.Width + wider }, settings);
        var actual = await Print(FrameBounds, [.. framedByFormula ? rules : settings, .. moves]);
        for (int i = 1; i <= 4; i++)
        {
            double left = FrameLeft + (i > 2 ? shift / 20d : 0), right = FrameRight + (i > 2 ? (shift + wider) / 20d : 0);
            var measure = i > 2 ? shifted : still;
            double[] caption = measure.Captions[i - 1], before = still.Captions[i - 1];
            Assert.InRange(caption[0] - before[0] - (left - FrameLeft), -0.1, 0.1);
            Assert.InRange(caption[2] - before[2] - (right - left - (FrameRight - FrameLeft)), -0.1, 0.1);
            Assert.All(caption.Zip(actual.Captions[i - 1]), at => Assert.InRange(at.Second - at.First, -0.1, 0.1));

            var expected = CaptionOf(measure.Pdf, "R" + i);
            // The measure itself has all the parts, at the place that the formulas ask for.
            Assert.Single(expected, p => p.Look == "Inner");
            Assert.Contains(expected, p => p.Look == "line FF0000 fill ");
            Assert.Equal(2, expected.Count(p => p.Look == "line  fill 000000"));
            var fill = Assert.Single(expected, p => p.Look == "line  fill FFFF00").Place;
            Assert.InRange(fill[0], left - 0.1, left + 0.1);
            Assert.InRange(fill[2], right - 0.1, right + 0.1);

            var printed = CaptionOf(actual.Pdf, "R" + i);
            Assert.Equal(expected.Select(p => p.Look).Order(StringComparer.Ordinal), printed.Select(p => p.Look).Order(StringComparer.Ordinal));
            Assert.All(expected, part => Assert.Single(printed, p => p.Look == part.Look && p.Place.Zip(part.Place).All(at => Math.Abs(at.First - at.Second) < 0.1)));
        }
    }

    // A frame over several pages is one object: its formulas run once, it opens on its first page and closes on its last.
    [Fact]
    public async Task AFormulaRunsOnceForASubreportOverSeveralPages()
    {
        var (pdf, warnings) = await PrintFramed(Framed("Details", Formula("BackColor", "WhilePrintingRecords; NumberVar n; n := n + 1; If n > 2 Then crYellow Else crSilver")), 4, 45);
        Assert.Empty(warnings);
        var fills = Inks(pdf).Where(i => i.Fill is "FFFF00" or "C0C0C0").ToArray();
        Assert.True(fills.Length > 4, $"{fills.Length} pieces");
        int record = 0;
        foreach (var line in Lines(pdf).Where(l => l.Text.StartsWith("item", StringComparison.Ordinal)).OrderBy(l => l.Page).ThenBy(l => l.Y))
        {
            if (line.Text == "item1") record++;
            var behind = Assert.Single(fills, f => f.Page == line.Page && f.Top < line.Y && f.Bottom > line.Y);
            Assert.Equal(record > 2 ? "FFFF00" : "C0C0C0", behind.Fill);
        }
        Assert.Equal(4, record);
    }

    [Fact]
    public async Task ALineOfThePrintIsAtTheTopAndTheBottomOfTheWholeSubreport()
    {
        var (pdf, warnings) = await PrintFramed(Framed("Details", new("BackColor", "#FFFF00"), Formula("TopLine", "WhilePrintingRecords; If RecordNumber > 0 Then crSingleLine Else crNoLine"),
            Formula("BottomLine", "WhilePrintingRecords; If RecordNumber > 0 Then crSingleLine Else crNoLine")), 1, 45);
        Assert.Empty(warnings);
        var fills = Inks(pdf).Where(i => i.Fill == "FFFF00").OrderBy(i => i.Page).ToArray();
        Assert.Equal(2, fills.Length);
        var lines = Inks(pdf).Where(i => i.Stroke != null).OrderBy(i => i.Page).ToArray();
        Assert.Equal([1, 2], lines.Select(l => l.Page));
        Assert.InRange(lines[0].Top - fills[0].Top, -0.1, 0.1);
        Assert.InRange(lines[1].Top - fills[1].Bottom, -0.1, 0.1);
    }

    // The room below a fixed bottom line is in every record. A line that only some records have moves nothing.
    [Theory]
    [InlineData("If {sales.amount} > 2 Then crSingleLine Else crNoLine")]
    [InlineData("WhilePrintingRecords; If RecordNumber > 2 Then crSingleLine Else crNoLine")]
    [InlineData("crNoLine")]
    public async Task ABottomLineOfSomeRecordsMovesNothing(string rule)
    {
        async Task<string[]> Places(params PropertyEdit[] edits) => Lines((await PrintFramed(Framed("Details", edits))).Pdf).Select(l => $"{l.Page} {l.Text} {l.Y:0.00}").ToArray();
        Assert.Equal(await Places(), await Places(Formula("BottomLine", rule)));
        Assert.NotEqual(await Places(), await Places(new PropertyEdit("BottomLine", "1")));
    }

    // The stored line has its room already, and loses it with its line. A record that the selection leaves out does not count.
    [Theory]
    [InlineData("crNoLine", "1", null, "0")]
    [InlineData("If {sales.amount} > 2 Then crNoLine Else crSingleLine", "1", "{sales.amount} > 2", "0")]
    [InlineData("crSingleLine", "1", null)]
    [InlineData("If {sales.amount} > 1000 Then crDoubleLine Else crSingleLine", "1", null)]
    [InlineData("If {sales.amount} > 2 Then crSingleLine Else crNoLine", null, "{sales.amount} > 2")]
    public async Task ABottomLineOfEveryPrintedRecordHasTheRoomOfTheFixedSetting(string rule, string? stored, string? selection, string same = "1")
    {
        async Task<string[]> Places(PropertyEdit edit)
        {
            var doc = Framed("Details", edit);
            return Lines((await PrintFramed(selection == null ? doc : CrewReport.Select(doc, selection))).Pdf).Select(l => $"{l.Page} {l.Text} {l.Y:0.00}").ToArray();
        }
        Assert.Equal(await Places(new("BottomLine", same)), await Places(Formula("BottomLine", rule) with { Value = stored }));
    }

    // When a selection keeps no record, the section prints without one. Then a formula that reads a record leaves the stored
    // setting, and one that reads none has its result all the same.
    [Theory]
    [InlineData("Report header", false)]
    [InlineData("Report footer", false)]
    [InlineData("Report footer", true)]
    [InlineData("Report footer", false, "Sum({sales.amount}, {sales.city}) < 0", "Group selection")]
    public async Task AFrameWithoutAPrintedRecordHasItsStoredSettings(string section, bool onDemand, string selection = "{sales.amount} < 0", string kind = "Record selection")
    {
        async Task<string> Print(params PropertyEdit[] edits)
        {
            if (onDemand) edits = [.. edits, new("OnDemand", "true")];
            var doc = Framed(section, edits);
            if (kind == "Group selection") doc = CrewReport.Open(doc.InsertGroup(new("", "sales.city", "Ascending")));
            var (pdf, warnings) = await PrintFramed(CrewReport.Select(doc, selection, kind));
            Assert.Empty(warnings);
            Assert.DoesNotContain(Lines(pdf), l => l.Text.StartsWith('R'));
            return string.Join('\n', Drawn(pdf).Split('\n').Order()); // A shadow beside its frame can be drawn before or after it.
        }
        PropertyEdit[] stored = [new("LeftLine", "1"), new("BorderColor", "#FF0000"), new("BackColor", "#FFFF00"), new("DropShadow", "true")];
        PropertyEdit[] Stored(params PropertyEdit[] rules) => [.. rules.Select(r => r with { Value = stored.SingleOrDefault(s => s.Key == r.Key)?.Value })];
        string plain = await Print(), framed = await Print(stored);
        Assert.NotEqual(plain, framed);
        foreach (string rule in new[] { "{sales.amount} > 0", "{sales.amount} > 2" })
        {
            PropertyEdit[] rules = [Formula("LeftLine", $"If {rule} Then crNoLine Else crDoubleLine"), Formula("BottomLine", $"If {rule} Then crSingleLine Else crNoLine"),
                Formula("BorderColor", $"If {rule} Then crBlue Else crGreen"), Formula("BackColor", $"If {rule} Then crSilver Else crAqua"), Formula("DropShadow", $"Not ({rule})")];
            Assert.Equal(plain, await Print(rules));
            Assert.Equal(framed, await Print(Stored(rules)));
        }

        PropertyEdit[] constants = [Formula("LeftLine", "crNoLine"), Formula("BottomLine", "crSingleLine"), Formula("BorderColor", "crBlue"), Formula("BackColor", "crAqua"), Formula("DropShadow", "False")];
        string fixedSettings = await Print(new("BottomLine", "1"), new("BorderColor", "#0000FF"), new("BackColor", "#00FFFF"));
        Assert.Equal(fixedSettings, await Print(constants));
        Assert.Equal(fixedSettings, await Print(Stored(constants)));
        Assert.Equal(plain, await Print(Formula("BottomLine", "crNoLine") with { Value = "1" }));
    }

    [Theory]
    [InlineData("If {sales.amount} > 0 Then crSingleLine Else crNoLine")]
    [InlineData("If PageNumber > 0 Then crSingleLine Else crNoLine")]
    public async Task ALineByFormulaHasTheStoredColor(string rule)
    {
        var (pdf, _) = await PrintFramed(Framed("Details", new PropertyEdit("BorderColor", "#FF0000"), new("BackColor", "#FFFF00"), Formula("LeftLine", rule), Formula("BottomLine", rule)), 1);
        Assert.Equal(["FF0000", "FF0000"], FrameOf(pdf, "R1").Where(i => i.Stroke != null).Select(i => i.Stroke));
    }

    // A frame with four lines that starts a page stands 2 points lower there, also when a formula takes a line from another record.
    [Fact]
    public async Task ALineThatOneRecordLosesLeavesThePlaceOfTheOthers()
    {
        foreach (int items in new[] { 12, 16, 20, 24 })
        {
            async Task<string[]> Places(PropertyEdit left) => Lines((await PrintFramed(Framed("Details", [.. Lines4("1").Where(line => line.Key != "LeftLine"), left]), 6, items)).Pdf)
                .Where(l => l.Page > 1).Select(l => $"{l.Page} {l.Text} {l.Y:0.00}").ToArray();
            Assert.Equal(await Places(new("LeftLine", "1")), await Places(Formula("LeftLine", "If {sales.amount} = 1 Then crNoLine Else crSingleLine") with { Value = "1" }));
        }
    }

    [Fact]
    public async Task AShadowConditionWithoutAResultLeavesTheStoredShadow()
    {
        async Task<(int, IReadOnlyList<string>)> Print(PropertyEdit edit)
        {
            var doc = Format(FramedParent.Value, "City", edit);
            var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object?> { ["sales.city"] = "R1", ["sales.amount"] = null } } }));
            return (Inks(print.Pdf).Count(i => i.Fill == "000000"), print.Warnings);
        }
        var (expected, none) = await Print(new("DropShadow", "true"));
        Assert.Equal(2, expected);
        var (shadow, warnings) = await Print(Formula("DropShadow", "{sales.amount} > PageNumber") with { Value = "true" });
        Assert.Equal(expected, shadow);
        Assert.Equal(none, warnings);
    }

    // The converter draws a shadow at the size of the design. A subreport grows with its lines, on each page that it reaches.
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    [InlineData(false, 45)]
    [InlineData(true, 45)]
    public async Task TheShadowOfASubreportFollowsItsFrame(bool formula, int items)
    {
        var (pdf, _) = await PrintFramed(Framed("Details", new("BackColor", "#FFFF00"), formula ? Formula("DropShadow", "{sales.amount} = 1") : new("DropShadow", "true")), 1, items);
        var fills = Inks(pdf).Where(i => i.Fill == "FFFF00").ToArray();
        Assert.Equal(items == 2 ? 1 : 2, fills.Length);
        foreach (var fill in fills)
        {
            var shadow = Inks(pdf).Where(i => i.Page == fill.Page && i.Fill == "000000").ToArray();
            Assert.Equal(2, shadow.Length);
            // 3.1 points wide, 1.5 points outside the subreport, below it and to its right.
            var below = Assert.Single(shadow, s => s.Right - s.Left > 10);
            var beside = Assert.Single(shadow, s => s.Right - s.Left < 10);
            Assert.InRange(below.Top - fill.Bottom, 1.4, 1.6);
            Assert.InRange(below.Bottom - below.Top, 3, 3.2);
            Assert.InRange(beside.Left - fill.Right, 1.4, 1.6);
            Assert.InRange(beside.Bottom - fill.Bottom, 4.5, 4.7);
        }
    }

    // A plain subreport that must stay together starts on a new page. One with a shadow has its own frame, which stays with its record.
    [Fact]
    public async Task AShadowDoesNotMoveASubreportToTheNextPage()
    {
        async Task<string[]> Texts(params PropertyEdit[] edits) => Lines((await PrintFramed(Framed("Details", edits), 2, 45)).Pdf).Select(l => $"{l.Page} {l.Text} {l.Y:0.0}").ToArray();
        var filled = await Texts(new PropertyEdit("BackColor", "#FFFF00"));
        Assert.Contains(filled, l => l.StartsWith("1 item1 ", StringComparison.Ordinal));
        Assert.Equal(filled, await Texts(new PropertyEdit("DropShadow", "true")));
    }

    [Fact]
    public async Task EachOfTwoSubreportsHasItsOwnFrame()
    {
        var doc = Format(InsertChild(Framed("Details", Formula("BackColor", "If {sales.amount} > 1 Then crRed Else crGreen")), "Details", "Second", new(8000, 60, 2500, 300)),
            "Second", Formula("BackColor", "If RecordNumber > 3 Then crBlue Else crYellow"));
        var (pdf, warnings) = await PrintFramed(doc);
        Assert.Empty(warnings);
        var fills = Inks(pdf).Where(i => i.Fill != null).OrderBy(i => i.Page).ThenBy(i => i.Top).ThenBy(i => i.Left).Select(i => i.Fill).ToArray();
        Assert.Equal(["008000", "FFFF00", "FF0000", "FFFF00", "FF0000", "FFFF00", "FF0000", "0000FF"], fills);
    }

    // No color leaves the color of the section behind the subreport visible.
    [Theory]
    [InlineData("If {sales.amount} > 2 Then crYellow Else crNoColor")]
    [InlineData("If RecordNumber > 2 Then crYellow Else crNoColor")]
    public async Task AFillWithoutAColorPaintsNothing(string rule)
    {
        var (pdf, warnings) = await PrintFramed(Framed("Details", Formula("BackColor", rule)));
        Assert.Empty(warnings);
        for (int i = 1; i <= 4; i++) Assert.Equal(i > 2 ? ["FFFF00"] : [], FrameOf(pdf, "R" + i).Select(f => f.Fill));
    }

    // Without records the copy of the section has the stored frame, and a formula has no record to read.
    [Fact]
    public async Task ASectionWithoutRecordsKeepsTheStoredFrame()
    {
        var (pdf, warnings) = await PrintFramed(Framed("Details", new("BackColor", "#FFFF00"), new("LeftLine", "1"), Formula("BottomLine", "If {sales.amount} > 2 Then crSingleLine Else crDoubleLine")), 0);
        Assert.Empty(warnings);
        Assert.Single(Inks(pdf), i => i.Fill == "FFFF00");
        var line = Assert.Single(Inks(pdf), i => i.Stroke != null);
        Assert.InRange(line.Right - line.Left, 0, 0.1);
    }

    // A result that is no line keeps the stored line and does not stop the report. As on a picture, only a formula that
    // waits for the print is named.
    [Theory]
    [InlineData("{sales.amount} + 98", false)]
    [InlineData("PageNumber + 98", true)]
    public async Task ALineFormulaWithoutALineKeepsTheStoredOne(string rule, bool named)
    {
        var (pdf, warnings) = await PrintFramed(Framed("Details", Formula("TopLine", rule) with { Value = "1" }), 1);
        if (named) Assert.Contains("Inner", Assert.Single(warnings), StringComparison.Ordinal);
        else Assert.Empty(warnings);
        Assert.Single(FrameOf(pdf, "R1"), i => i.Stroke == "000000");
    }
}
