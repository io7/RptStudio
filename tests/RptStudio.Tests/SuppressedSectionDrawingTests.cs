using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;
using DataSource = Majorsilence.Crystal.Model.DataSource;

namespace RptStudio.Tests;

// Two group levels with a line and a box from each group header to its footer, and a group
// header or footer that has one more section, always suppressed. Everything is invented and built
// from RptStudio's blank template. SAP was not measured for such a section in a group band. The
// expected print is the one of the same report without the section, which takes no room.
public sealed class SuppressedSectionDrawingTests
{
    private const int OuterLine = 0xC000A0, OuterBox = 0x1870B8, InnerLine = 0xE00000, InnerBox = 0x606060;
    private static readonly int[] Colors = [OuterLine, OuterBox, InnerLine, InnerBox];
    // Points: the height of every group section, and the start and end of a drawing in it.
    private const double Band = 15, Start = 2, End = 9, LocalHeight = 7;

    [Theory]
    [InlineData(SectionType.GroupHeader, 0, true, true)]
    [InlineData(SectionType.GroupHeader, 0, false, true)]
    [InlineData(SectionType.GroupHeader, 0, true, false)]
    [InlineData(SectionType.GroupHeader, 0, false, false)]
    [InlineData(SectionType.GroupHeader, 1, true, true)]
    [InlineData(SectionType.GroupHeader, 1, false, true)]
    [InlineData(SectionType.GroupFooter, 0, true, true)]
    [InlineData(SectionType.GroupFooter, 0, false, true)]
    [InlineData(SectionType.GroupFooter, 1, true, true)]
    [InlineData(SectionType.GroupFooter, 1, false, false)]
    public async Task ASuppressedSectionOfAGroupBandLeavesTheDrawingsWhole(SectionType type, int level, bool first, bool repeat)
    {
        using var plain = await Print(Design(repeat));
        AssertContinued(plain, repeat);
        var report = Design(repeat);
        AddSection(report, type, level, first, suppress: true);
        using var pdf = await Print(report);
        AssertSamePrint(plain, pdf);
    }

    [Fact]
    public async Task SuppressedSectionsInsideASubreportLeaveTheDrawingsWhole()
    {
        using var plain = await PrintEmbedded(Design(repeat: true));
        AssertContinued(plain, repeat: true);
        var report = Design(repeat: true);
        foreach (int level in new[] { 0, 1 })
        {
            AddSection(report, SectionType.GroupHeader, level, first: false, suppress: true);
            AddSection(report, SectionType.GroupFooter, level, first: true, suppress: true);
        }
        using var pdf = await PrintEmbedded(report);
        AssertSamePrint(plain, pdf);
    }

    [Fact]
    public async Task ASectionThatAConditionCanHideStillKeepsTheOuterDrawingsLocal()
    {
        // The formula is false on every record, so the section prints and is an occupied one.
        var report = Design(repeat: true);
        AddSection(report, SectionType.GroupHeader, 0, first: false, suppress: false);
        using var pdf = await Print(report);
        var outer = pdf.GetPages().SelectMany(p => Uprights(p, OuterLine)).ToArray();
        Assert.NotEmpty(outer);
        Assert.All(outer, u => Assert.Equal(LocalHeight, u.Bottom - u.Top, .2));
    }

    // Every footer section of a group is suppressed. The line ends in the original footer and the
    // box in the added section; both end where they do with the one suppressed footer.
    [Theory]
    [InlineData(true, false, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, true, false, true)]
    [InlineData(true, true, true, true)]
    [InlineData(true, true, false, false)]
    public async Task SeveralSuppressedFooterSectionsEndTheDrawingsAsOneDoes(bool outer, bool inner, bool first, bool repeat)
    {
        int[] hidden = HiddenLevels(outer, inner);
        using var single = await Print(Design(repeat, hidden));
        AssertContinued(single, repeat, outer, inner);
        using var pdf = await Print(WithSecondHiddenFooters(repeat, first, hidden));
        AssertSamePrint(single, pdf);
    }

    [Fact]
    public async Task SeveralSuppressedFooterSectionsInsideASubreportEndTheDrawingsAsOneDoes()
    {
        int[] hidden = [0, 1];
        using var single = await PrintEmbedded(Design(true, hidden));
        AssertContinued(single, repeat: true, outerHidden: true, innerHidden: true);
        using var pdf = await PrintEmbedded(WithSecondHiddenFooters(repeat: true, first: false, hidden));
        AssertSamePrint(single, pdf);
    }

    // A section that a condition can hide, beside a suppressed footer of the outer group or in the
    // inner footer that would end the outer drawings. The last printed row is then not known.
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task AConditionalFooterSectionStillKeepsTheOuterDrawingsLocal(int conditionalLevel, bool innerHidden)
    {
        var report = Design(repeat: false, HiddenLevels(outer: true, innerHidden));
        AddSection(report, SectionType.GroupFooter, 0, first: false, suppress: true);
        AddSection(report, SectionType.GroupFooter, conditionalLevel, first: false, suppress: false);
        using var pdf = await Print(report);
        var lines = pdf.GetPages().SelectMany(p => Uprights(p, OuterLine)).ToArray();
        Assert.Equal(2, lines.Length);
        Assert.All(lines, u => Assert.Equal(LocalHeight, u.Bottom - u.Top, .2));
    }

    private static int[] HiddenLevels(bool outer, bool inner) => new[] { 0, 1 }.Where(level => level == 0 ? outer : inner).ToArray();

    private static ReportDefinition WithSecondHiddenFooters(bool repeat, bool first, params int[] levels)
    {
        var report = Design(repeat, levels);
        foreach (int level in levels)
        {
            var footer = report.Sections.Single(s => s.Type == SectionType.GroupFooter && s.GroupLevel == level);
            AddSection(report, SectionType.GroupFooter, level, first, suppress: true);
            var added = report.Sections.Single(s => s.Type == SectionType.GroupFooter && s.GroupLevel == level && s != footer);
            foreach (var box in report.Sections.SelectMany(s => s.Objects).OfType<BoxObject>().Where(b => b.EndSection == footer))
                box.EndSection = added;
        }
        return report;
    }

    // North's second bin runs over the page end. South has one short bin on page 2.
    private static void AssertContinued(PdfDocument pdf, bool repeat, bool outerHidden = false, bool innerHidden = false)
    {
        Assert.Equal(2, pdf.NumberOfPages);
        var (page1, page2) = (pdf.GetPage(1), pdf.GetPage(2));
        var (outer1, inner1) = (Uprights(page1, OuterLine), Uprights(page1, InnerLine));
        var (outer2, inner2) = (Uprights(page2, OuterLine), Uprights(page2, InnerLine));
        Assert.Equal(new[] { 1, 2, 2, 2 }, new[] { outer1.Length, inner1.Length, outer2.Length, inner2.Length });

        // The inner header follows the outer one, and both pieces end with the page body.
        Assert.Equal(Band, inner1[0].Top - outer1[0].Top, .2);
        Assert.Equal(outer1[0].Bottom, inner1[1].Bottom, .2);
        // A repeated outer header starts the outer piece, and the inner one resumes below it.
        Assert.Equal(repeat ? Band - Start : 0, inner2[0].Top - outer2[0].Top, .2);
        // Each group's drawings end at the same offset in two footers that follow each other,
        // and the next outer group starts below the second one. With a hidden footer they end at
        // the bottom of the last printed row, where the next band starts.
        double belowInner = innerHidden ? 0 : Band - End, belowOuter = outerHidden ? 0 : Band - End;
        Assert.Equal(belowInner + (outerHidden ? 0 : End), outer2[0].Bottom - inner2[0].Bottom, .2);
        Assert.Equal(belowOuter + Start, outer2[1].Top - outer2[0].Bottom, .2);
    }

    private static void AssertSamePrint(PdfDocument expected, PdfDocument actual)
    {
        Assert.Equal(expected.NumberOfPages, actual.NumberOfPages);
        foreach (var page in expected.GetPages())
        {
            var other = actual.GetPage(page.Number);
            Assert.Equal(page.Letters.Select(Place), other.Letters.Select(Place));
            foreach (int rgb in Colors)
            {
                var pieces = Uprights(page, rgb);
                Assert.NotEmpty(pieces);
                Assert.Equal(pieces, Uprights(other, rgb));
            }
        }

        static (string, double, double) Place(Letter l) =>
            (l.Value, Math.Round(l.StartBaseLine.X, 1), Math.Round(l.StartBaseLine.Y, 1));
    }

    private static (double X, double Top, double Bottom)[] Uprights(Page page, int rgb)
    {
        return page.Paths.Where(p => p.IsStroked && p.StrokeColor != null && Matches(p.StrokeColor.ToRGBValues()))
            .Select(p => p.GetBoundingRectangle()!.Value).Where(b => b.Width < .1)
            .Select(b => (X: Math.Round(b.Left, 1), Top: Math.Round(page.Height - b.Top, 1), Bottom: Math.Round(page.Height - b.Bottom, 1)))
            .OrderBy(u => u.Top).ThenBy(u => u.X).ToArray();

        bool Matches((double R, double G, double B) c) => Math.Abs(c.R * 255 - (rgb >> 16)) < 1 &&
            Math.Abs(c.G * 255 - ((rgb >> 8) & 255)) < 1 && Math.Abs(c.B * 255 - (rgb & 255)) < 1;
    }

    private static ReportDefinition Blank()
    {
        using var input = new MemoryStream(ReportDocument.CreateBlank(), writable: false);
        var report = RptParser.Parse(input).Report!;
        string[] columns = ["Region", "Bin", "Item"];
        report.DataSources.Add(new DataSource
        {
            Name = "Stock",
            Tables = [new() { Name = "Stock", Columns = columns.Select(c => new ColumnDefinition { Name = c, DataType = "String" }).ToList() }]
        });
        foreach (string column in columns)
            report.Fields.Add(new DatabaseField { Name = column, TableName = "Stock", ColumnName = column, DataType = "String" });
        return report;
    }

    private static ReportDefinition Design(bool repeat, params int[] hiddenFooters)
    {
        var report = Blank();
        report.Groups.Add(new GroupDefinition { Level = 0, TableName = "Stock", FieldName = "Region", RepeatGroupHeader = repeat });
        report.Groups.Add(new GroupDefinition { Level = 1, TableName = "Stock", FieldName = "Bin" });
        var details = report.Sections.Single(s => s.Type == SectionType.Details);
        details.HeightTwips = 240;
        details.Objects.Add(new FieldObject { Name = "ItemField", FieldName = "Item", Bounds = new(0, 0, 1800, 240), Format = Font });

        Section Group(SectionType type, int level, string caption) => new()
        {
            Type = type, GroupLevel = level, HeightTwips = 300, RepeatGroupHeader = repeat && type == SectionType.GroupHeader && level == 0,
            Suppress = type == SectionType.GroupFooter && hiddenFooters.Contains(level),
            Objects = [new TextObject { Name = caption, Text = caption, Bounds = new(0, 0, 1800, 240), Format = Font }]
        };
        var (outer, inner) = (Group(SectionType.GroupHeader, 0, "OuterStart"), Group(SectionType.GroupHeader, 1, "InnerStart"));
        var (innerEnd, outerEnd) = (Group(SectionType.GroupFooter, 1, "InnerEnd"), Group(SectionType.GroupFooter, 0, "OuterEnd"));
        Draw(outer, outerEnd, OuterLine, OuterBox, 4000);
        Draw(inner, innerEnd, InnerLine, InnerBox, 6000);
        int at = report.Sections.IndexOf(details);
        report.Sections.InsertRange(at + 1, [innerEnd, outerEnd]);
        report.Sections.InsertRange(at, [outer, inner]);
        return report;
    }

    private static void Draw(Section from, Section to, int line, int box, int left)
    {
        from.Objects.Add(new LineObject
        {
            Name = $"Line{line:X6}", Bounds = new(left, 40, 0, 140), EndSection = to, EndBottomTwips = 180,
            Format = new ObjectFormat { BorderColor = $"#{line:X6}", BorderWidthTwips = 20, BorderLeft = 1 }
        });
        from.Objects.Add(new BoxObject
        {
            Name = $"Box{box:X6}", Bounds = new(left + 400, 40, 480, 140), EndSection = to, EndBottomTwips = 180,
            Format = new ObjectFormat { BorderColor = $"#{box:X6}", BorderWidthTwips = 20, BorderLeft = 1, BorderRight = 1, BorderTop = 1, BorderBottom = 1 }
        });
    }

    // One more section in a group band, before or after the one that holds the drawings. Its text
    // can grow, so a row of cells with it has neither an empty cell nor a known height.
    private static void AddSection(ReportDefinition report, SectionType type, int level, bool first, bool suppress)
    {
        int at = report.Sections.FindIndex(s => s.Type == type && s.GroupLevel == level);
        report.Sections.Insert(first ? at : at + 1, new Section
        {
            Type = type, GroupLevel = level, HeightTwips = 400, RepeatGroupHeader = report.Sections[at].RepeatGroupHeader,
            Suppress = suppress, SuppressFormula = suppress ? null : "{Stock.Bin} = \"none\"",
            Objects = [new TextObject { Name = $"Extra{type}{level}", Text = "Extra", Bounds = new(0, 0, 1700, 240), Format = Font with { CanGrow = true } }]
        });
    }

    private static ObjectFormat Font => new() { FontName = "Arial", FontSize = 9 };

    private static JsonElement Rows() => JsonSerializer.SerializeToElement(
        new[] { (Region: "North", Bin: "A", Count: 30), (Region: "North", Bin: "B", Count: 40), (Region: "South", Bin: "A", Count: 3) }
            .SelectMany(g => Enumerable.Range(1, g.Count).Select(i => new Dictionary<string, string>
            {
                ["Stock.Region"] = g.Region, ["Stock.Bin"] = g.Bin, ["Stock.Item"] = $"{g.Region[0]}{g.Bin}{i:00}"
            })));

    private static async Task<PdfDocument> Print(ReportDefinition report) =>
        PdfDocument.Open((await ModelPrinter.RenderAsync(report, PrintData.Read(Rows(), report), new HashSet<string>())).Pdf);

    // The report as an unlinked subreport in the details of a report with one record.
    private static async Task<PdfDocument> PrintEmbedded(ReportDefinition child)
    {
        var parent = Blank();
        parent.Sections.Clear();
        parent.Sections.Add(new Section
        {
            Type = SectionType.Details, HeightTwips = 1200,
            Objects = [new SubreportObject { Name = "Bins", SubreportName = "Bins", Report = child, Bounds = new(0, 0, 10400, 1200) }]
        });
        var table = PrintData.Read(Rows(), child).Data!;
        var one = table.Clone();
        one.ImportRow(table.Rows[0]);
        var overrides = new RuntimeOverrides { Data = one };
        overrides.SubreportData["Bins"] = table;
        return PdfDocument.Open((await ModelPrinter.RenderAsync(parent, overrides, new HashSet<string>())).Pdf);
    }
}
