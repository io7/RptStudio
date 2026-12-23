using System.Text.Json;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace RptStudio.Tests;

// Two group levels whose lines and boxes run from the group header to the group footer over at
// least three pages, in a main report and in a subreport. The fixtures were saved by SAP, which
// printed them with fixed footers (cases Nested and NestedRepeatOuter). SAP was not measured for
// nested footers that are hidden or can grow. There the expected ends follow the rules that SP40
// shows for one group with a fixed footer: a drawing ends at its stored offset below the footer's
// printed top, or at the printed bottom of the last row where the footer is hidden.
//
// The expected pieces come from the text printed on each page, not from the drawing code.
public sealed class NestedGroupDrawingTests
{
    // Heights of the fixture's sections, and where its page body starts and ends, in points.
    private const double OuterHeader = 15, InnerHeader = 12.5, Row = 12, Footer = 12.5, Offset = 2, FooterEnd = 9;
    private const double BodyTop = 52.1, BodyBottom = 775;
    private static readonly (int Rgb, double Left, bool Box)[] Outer =
        [(0xC000A0, 72, false), (0x1870B8, 90, true), (0x20A020, 126, true), (0xE06000, 162, true), (0x8040C0, 198, true), (0x008080, 234, true)];
    private static readonly (int Rgb, double Left, bool Box)[] Inner = [(0xE00000, 288, false), (0x606060, 306, true)];

    [Theory]
    [InlineData("Fixed", "Fixed")]
    [InlineData("Hidden", "Fixed")]
    [InlineData("Fixed", "Hidden")]
    [InlineData("Hidden", "Hidden")]
    [InlineData("Growing", "Fixed")]
    [InlineData("Fixed", "Growing")]
    [InlineData("Growing", "Growing")]
    [InlineData("Hidden", "Growing")]
    [InlineData("Growing", "Hidden")]
    [InlineData("Cells", "Fixed")]
    [InlineData("Fixed", "Cells")]
    [InlineData("Cells", "Cells")]
    [InlineData("Cells", "Hidden")]
    public Task EveryPieceRunsFromTheHeaderToTheEndOfItsGroup(string innerFooter, string outerFooter) =>
        CheckEveryPageBreak(innerFooter, outerFooter, embedded: false);

    // Inside a subreport, the pieces reach the last row that the placement prints on a page (SP40 case Subreport).
    [Theory]
    [InlineData("Fixed", "Fixed")]
    [InlineData("Hidden", "Fixed")]
    [InlineData("Fixed", "Hidden")]
    [InlineData("Hidden", "Hidden")]
    [InlineData("Growing", "Fixed")]
    [InlineData("Fixed", "Growing")]
    [InlineData("Growing", "Growing")]
    [InlineData("Hidden", "Growing")]
    [InlineData("Growing", "Hidden")]
    [InlineData("Cells", "Fixed")]
    [InlineData("Fixed", "Cells")]
    [InlineData("Cells", "Cells")]
    [InlineData("Cells", "Hidden")]
    public Task EveryPieceInASubreportRunsFromTheHeaderToTheEndOfItsGroup(string innerFooter, string outerFooter) =>
        CheckEveryPageBreak(innerFooter, outerFooter, embedded: true);

    [Fact]
    public async Task GroupsWhoseValuesReadTheSameTogetherKeepTheirOwnDrawings()
    {
        byte[] report = Report("GroupDrawingsNested.rpt", "Hidden", "Hidden");
        async Task<string[]> Print(params (string Tier, string Code)[] groups)
        {
            var rows = Rows(groups.Select(g => (g.Tier, g.Code, 40)).ToArray(), embedded: false);
            using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, rows)).Pdf);
            Assert.Equal(2, pdf.NumberOfPages);
            return pdf.GetPages().Select(p => string.Join(" ", Outer.Concat(Inner).SelectMany(d => Uprights(p, d.Rgb)))).ToArray();
        }
        Assert.Equal(await Print(("A", "B"), ("C", "D")), await Print(("A", "B|C"), ("A|B", "C")));
    }

    [Theory]
    [InlineData("Growing", 144)]
    [InlineData("Cells", 124.5)]
    public async Task ADrawingThatExtendsToTheBottomOfAGrowingFooterEndsAtItsPrintedBottom(string outerFooter, double height)
    {
        using var input = new MemoryStream(Report("GroupDrawingsNested.rpt", "Fixed", outerFooter));
        var report = RptParser.Parse(input).Report!;
        foreach (var shape in report.Sections.SelectMany(s => s.Objects).OfType<ShapeObject>().Where(s => s.EndSection?.GroupLevel == 0))
            shape.ExtendToBottomOfSection = true;
        var rows = Rows([("Key", "K1", 50), ("Key", "K2", 50), ("Key", "K3", 30), ("Strategic", "S1", 3)], embedded: false);
        using var pdf = PdfDocument.Open((await ModelPrinter.RenderAsync(report, PrintData.Read(rows, report), new HashSet<string>())).Pdf);
        Assert.Equal(3, pdf.NumberOfPages);
        var page = pdf.GetPage(3);
        double Baseline(string text) => page.Height - page.GetWords().Where(w => w.Text == text).Max(w => w.Letters[0].StartBaseLine.Y);
        // The footer grows from 15 pt, so Strategic's header starts that much below the footer's top.
        double header = Baseline("OuterStart"), footer = Baseline("OuterEnd");
        Assert.Equal(height, header - footer, 1.0);
        var (_, bottom) = Uprights(page, 0xC000A0).Select(u => (u.Top, u.Bottom)).First();
        var (next, _) = Uprights(page, 0xC000A0).Select(u => (u.Top, u.Bottom)).ElementAt(1);
        Assert.Equal(next - Offset, bottom, .2);
    }

    [Theory]
    [InlineData(null)]
    // The rule lets the row break between its lines, which then print as separate rows.
    [InlineData("{customer.name} = \"none\"")]
    public async Task TheDrawingsOfBothGroupsEndBelowALastRowThatGrows(string? keepTogether)
    {
        byte[] report = Report("GroupDrawingsNested.rpt", "Hidden", "Hidden");
        var doc = ReportDocument.Open(report);
        var name = doc.Layout.Sections.SelectMany(s => s.Objects).First(o => o.Binding == "customer.name");
        PropertyEdit[] edits = [new("CanGrow", "true")];
        if (keepTogether != null) edits = [.. edits, new("KeepTogether", Formula: keepTogether, Syntax: "Crystal")];
        report = doc.SetObjectFormat(new(new FormatTarget("", name.FormatIndex!.Value), edits));
        var rows = new[] { ("Key", "K1", "one"), ("Key", "K1", "two\r\nsecond\r\nthird"), ("Strategic", "S1", "four") }.Select(r => new Dictionary<string, object>
        {
            ["customer.name"] = r.Item3, ["customer.account_code"] = r.Item2, ["customer.tier"] = r.Item1, ["customer.credit_limit"] = 1
        });
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(rows))).Pdf);
        var page = Assert.Single(pdf.GetPages());
        double third = page.Height - page.GetWords().Single(w => w.Text == "third").Letters[0].StartBaseLine.Y;
        // The next group's header starts where the last row ends, and its drawings start 2 pt into it.
        double end = Uprights(page, Outer[0].Rgb)[1].Top - Offset;
        Assert.InRange(end, third, third + 6);
        foreach (int rgb in new[] { Outer[0].Rgb, Inner[0].Rgb }) Assert.Equal(end, Uprights(page, rgb)[0].Bottom, .2);
    }

    private static async Task CheckEveryPageBreak(string innerFooter, string outerFooter, bool embedded)
    {
        foreach (string fixture in new[] { "GroupDrawingsNested.rpt", "GroupDrawingsNestedRepeatOuter.rpt" })
        {
            byte[] report = Report(fixture, innerFooter, outerFooter);
            byte[] plain = WithoutDrawings(report);
            if (embedded) (report, plain) = (Embed(report), Embed(plain));
            // The last row of the second inner group moves from above the second page's end to below it.
            foreach (int rows in new[] { 50, 61, 62, 63, 64, 65, 66 })
            {
                (string Tier, string Code, int Count)[] groups = [("Key", "K1", 50), ("Key", "K2", rows), ("Key", "K3", 30), ("Strategic", "S1", 3)];
                await Check(report, plain, Rows(groups, embedded), groups, innerFooter, outerFooter, embedded, repeats: fixture != "GroupDrawingsNested.rpt", $"{fixture} {rows}");
            }
        }
    }

    private static async Task Check(byte[] report, byte[] plain, JsonElement rows, (string Tier, string Code, int Count)[] groups,
        string innerFooter, string outerFooter, bool embedded, bool repeats, string label)
    {
        var printed = await PrintedReport.RenderAsync(report, rows);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        using var bare = PdfDocument.Open((await PrintedReport.RenderAsync(plain, rows)).Pdf);
        Assert.True(pdf.NumberOfPages >= 3);
        Assert.Equal(bare.NumberOfPages, pdf.NumberOfPages);

        var pages = pdf.GetPages().Select(page => page.GetWords().Where(w => w.Text is "OuterStart" or "InnerStart" or "InnerEnd" or "OuterEnd" || w.Text.Contains('#'))
            .Select(w => (w.Text, Y: page.Height - w.Letters[0].StartBaseLine.Y)).OrderBy(w => w.Y).ToArray()).ToArray();
        // The first group header starts at 82.1 pt, or 60 pt lower in the subreport, and its first row below both headers.
        double first = embedded ? 142.1 : 82.1, labelRise = pages[0][0].Y - first, rowRise = pages[0][2].Y - (first + OuterHeader + InnerHeader);
        double Top((string Text, double Y) e) => e.Y - (e.Text.Contains('#') ? rowRise : labelRise);
        double Height(string text) => text switch
        {
            "OuterStart" => OuterHeader,
            "InnerStart" => InnerHeader,
            "InnerEnd" when innerFooter is "Growing" or "Cells" => pages.SelectMany(p => p.Zip(p.Skip(1))).Where(e => e.First.Text == text).Min(e => Top(e.Second) - Top(e.First)),
            "InnerEnd" => Footer,
            _ => Row
        };
        bool outerOpen = false, innerOpen = false;
        int innerGroups = 0;
        foreach (var page in pdf.GetPages())
        {
            var events = pages[page.Number - 1];
            double outerTop = BodyTop, innerTop = BodyTop;
            var outer = new List<(double Top, double Bottom)>();
            var inner = new List<(double Top, double Bottom)>();
            foreach (var (text, y) in events)
            {
                double top = Top((text, y));
                if (text == "OuterStart")
                {
                    // A repeated header starts its own page's piece. The inner piece starts below it.
                    if (outerOpen && repeats) innerTop = top + OuterHeader;
                    (outerTop, outerOpen) = (top + Offset, true);
                }
                else if (text == "InnerStart") (innerTop, innerOpen) = (top + Offset, true);
                else if (text == "InnerEnd")
                {
                    CloseInner(top + FooterEnd);
                    if (outerFooter == "Hidden" && LastInTier(innerGroups)) CloseOuter(top + Height(text));
                    innerGroups++;
                }
                else if (text == "OuterEnd") CloseOuter(top + FooterEnd);
                else if (IsLast(text, out int group) && innerFooter == "Hidden")
                {
                    CloseInner(top + Row);
                    if (outerFooter == "Hidden" && LastInTier(group)) CloseOuter(top + Row);
                }
            }
            double bodyBottom = embedded && events.Length > 0 ? Top(events[^1]) + Height(events[^1].Text) : BodyBottom;
            if (outerOpen) outer.Add((outerTop, bodyBottom));
            if (innerOpen) inner.Add((innerTop, bodyBottom));
            AssertDrawings(page, Outer, outer, label);
            AssertDrawings(page, Inner, inner, label);

            void CloseInner(double bottom) { inner.Add((innerTop, bottom)); innerOpen = false; }
            void CloseOuter(double bottom) { outer.Add((outerTop, bottom)); outerOpen = false; }
        }
        Assert.False(outerOpen || innerOpen);

        bool LastInTier(int group) => group == groups.Length - 1 || groups[group + 1].Tier != groups[group].Tier;
        bool IsLast(string name, out int group)
        {
            group = Array.FindIndex(groups, g => name == $"{g.Code}#{g.Count}");
            return group >= 0;
        }
    }

    // Each drawing has exactly these pieces: no gap, no second stroke and none left over.
    private static void AssertDrawings(Page page, (int Rgb, double Left, bool Box)[] drawings, List<(double Top, double Bottom)> pieces, string label)
    {
        foreach (var (rgb, left, box) in drawings)
        {
            // SAP strokes a line half a point right of its bounds and a box half a point inside them.
            double inset = box ? .5 : 0;
            var uprights = Uprights(page, rgb);
            var expected = pieces.SelectMany(p => (box ? new[] { left + .5, left + 23.5 } : [left + .5])
                .Select(x => (X: x, Top: p.Top + inset, Bottom: p.Bottom - inset))).Order().ToArray();
            Assert.True(expected.Length == uprights.Length && expected.Zip(uprights).All(z => Math.Abs(z.First.X - z.Second.X) < .15 &&
                    Math.Abs(z.First.Top - z.Second.Top) < .2 && Math.Abs(z.First.Bottom - z.Second.Bottom) < .2),
                $"{label}, page {page.Number}, #{rgb:X6}: expected {string.Join(" ", expected)}, printed {string.Join(" ", uprights)}");
        }
    }

    private static (double X, double Top, double Bottom)[] Uprights(Page page, int rgb)
    {
        return page.Paths.Where(p => p.IsStroked && p.StrokeColor != null && Matches(p.StrokeColor.ToRGBValues(), rgb))
            .Select(p => p.GetBoundingRectangle()!.Value).Where(b => b.Width < .1)
            .Select(b => (X: Math.Round(b.Left, 1), Top: Math.Round(page.Height - b.Top, 1), Bottom: Math.Round(page.Height - b.Bottom, 1)))
            .Order().ToArray();

        static bool Matches((double R, double G, double B) c, int rgb) => Math.Abs(c.R * 255 - (rgb >> 16)) < 1 &&
            Math.Abs(c.G * 255 - ((rgb >> 8) & 255)) < 1 && Math.Abs(c.B * 255 - (rgb & 255)) < 1;
    }

    private static byte[] Report(string fixture, string innerFooter, string outerFooter)
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, fixture));
        foreach (var (section, label, state) in new[] { ("Group header 0", "OuterStart", "Fixed"), ("Group header 1", "InnerStart", "Fixed"),
            ("Group footer 1", "InnerEnd", innerFooter), ("Group footer 0", "OuterEnd", outerFooter) })
        {
            var doc = ReportDocument.Open(bytes);
            int index = doc.Layout.Sections.ToList().FindIndex(s => s.Name == section);
            if (state == "Hidden")
            {
                bytes = doc.SetObjectFormat(new(new FormatTarget("", Section: index), [new PropertyEdit("SectionSuppress", "true")]));
                continue;
            }
            if (state == "Cells")
            {
                bytes = PrintingCells(bytes, index, label);
                continue;
            }
            bytes = doc.InsertControl(new("", index, "Text", label, new(6700, 0, 1300, 220), label));
            if (state != "Growing") continue;
            bytes = ReportDocument.Open(bytes).InsertControl(new("", index, "Text", label + "Note", new(8200, 0, 1200, 200),
                string.Join(" ", Enumerable.Repeat("note", 24))));
            doc = ReportDocument.Open(bytes);
            var note = doc.Layout.Sections[index].Objects.Single(o => o.Name == label + "Note");
            bytes = doc.SetObjectFormat(new(new FormatTarget("", note.FormatIndex!.Value), [new PropertyEdit("CanGrow", "true")]));
        }
        return bytes;
    }

    // A footer that fills the grid columns of the details, so the converter prints it as a row of
    // cells. Every cell prints, and the text in the fourth can grow. The label is in the first.
    private static byte[] PrintingCells(byte[] bytes, int footer, string label)
    {
        while (ReportDocument.Open(bytes).Layout.Sections[footer].Objects.FirstOrDefault() is { } old)
            bytes = ReportDocument.Open(bytes).DeleteControl(old.Id);
        (int Left, int Width)[] columns = [(0, 1800), (1800, 1000), (2800, 900), (3700, 1100), (4800, 1900), (6700, 1400), (8100, 1100), (9200, 1267)];
        for (int n = 0; n < columns.Length; n++)
        {
            string text = n == 0 ? label : n == 3 ? string.Join(" ", Enumerable.Repeat("note", 24)) : $"Foot{n}";
            bytes = ReportDocument.Open(bytes).InsertControl(new("", footer, "Text", $"{label}Cell{n}", new(columns[n].Left, 0, columns[n].Width, 240), text));
        }
        var filled = ReportDocument.Open(bytes);
        var note = filled.Layout.Sections[footer].Objects.Single(o => o.Name == label + "Cell3");
        return filled.SetObjectFormat(new(new FormatTarget("", note.FormatIndex!.Value), [new PropertyEdit("CanGrow", "true")]));
    }

    private static byte[] WithoutDrawings(byte[] bytes)
    {
        while (true)
        {
            var doc = ReportDocument.Open(bytes);
            var drawing = doc.Layout.Sections.Where(s => s.Name.StartsWith("Group header", StringComparison.Ordinal))
                .SelectMany(s => s.Objects).FirstOrDefault(o => o.Kind is "Line" or "Box");
            if (drawing == null) return bytes;
            bytes = doc.DeleteControl(drawing.Id);
        }
    }

    // The report as a subreport in the Details section of a report with one row.
    private static byte[] Embed(byte[] child)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        return doc.InsertControl(new("", details, "Subreport", "Nested", new(0, 260, 10467, 600)) { Report = child, ReportName = "Nested.rpt" });
    }

    private static JsonElement Rows((string Tier, string Code, int Count)[] groups, bool embedded)
    {
        var rows = groups.SelectMany(g => Enumerable.Range(1, g.Count).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = $"{g.Code}#{i}", ["customer.account_code"] = g.Code, ["customer.tier"] = g.Tier, ["customer.credit_limit"] = 1
        })).ToArray();
        return embedded
            ? JsonSerializer.SerializeToElement(new { rows = new[] { new { name = "Parent", tier = "P", account_code = "P", credit_limit = 1 } },
                subreports = new Dictionary<string, object> { ["Nested"] = rows } })
            : JsonSerializer.SerializeToElement(rows);
    }
}
