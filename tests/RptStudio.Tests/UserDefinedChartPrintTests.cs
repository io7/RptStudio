using System.Buffers.Binary;
using System.Data;
using System.Text;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser.Chunks;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace RptStudio.Tests;

// An invented ticket report with a column chart in the user-defined style, whose
// two-byte subtype an upgraded report keeps. No saved report is needed.
public sealed class UserDefinedChartPrintTests
{
    private static readonly string[] Palette = ["#A01010", "#10A010", "#1010A0", "#A0A010"];
    private static readonly ObjectBounds Placed = new(100, 0, 15000, 7000);

    [Fact]
    public void ADefinitionWithATwoByteSubtypeKeepsItsTitleLegendAndLettering()
    {
        var definition = Definition("Tickets à la carte", showLegend: true);

        Assert.True(definition.UserDefined);
        Assert.True(definition.WideStyle);
        Assert.Equal("Tickets à la carte", definition.Title);
        var appearance = Assert.IsType<ChartAppearance>(definition.Appearance);
        Assert.True(appearance.ShowLegend);
        Assert.Equal(0, appearance.LegendPosition);
        Assert.False(appearance.ValueGrid);
        Assert.False(appearance.CategoryGrid);
        Assert.Equal(("Arial", true), (appearance.Title.Family, appearance.Title.Bold));
        Assert.Equal(("Arial", false), (appearance.Legend.Family, appearance.Legend.Bold));
        Assert.Equal(("Arial", false), (appearance.Labels.Family, appearance.Labels.Bold));
        Assert.False(Definition("Hidden key", showLegend: false).Appearance!.ShowLegend);
    }

    [Fact]
    public void TheModelTakesItsChartTextFromTheDefinition()
    {
        // A reader that takes one byte for the subtype sees a face name as the title.
        var (report, layout) = Report("Arial", "Ticket totals", "day");

        PrintChartFields.Apply(report, layout);

        var chart = report.Sections.SelectMany(s => s.Objects).OfType<ChartObject>().Single();
        Assert.Equal("Ticket totals", chart.Title);
        Assert.True(chart.ShowLegend);
        Assert.Equal(("Arial", true, 20d), (chart.TitleFont.Name, chart.TitleFont.Bold, chart.TitleFont.SizePt!.Value));
        Assert.Equal(("Arial", 12d), (chart.LegendFont.Name, chart.LegendFont.SizePt!.Value));
        Assert.Equal(Palette, chart.Palette);
        Assert.Equal(["opened"], chart.CategoryFields);
    }

    [Fact, Culture("en-US")]
    public async Task DailyColumnsCountTheSelectedRowsAndCoverTheGridlines()
    {
        var page = await Print("day", "{tickets.amount} < 50",
            ("2031-03-02", "north", 2m), ("2031-03-01", "south", 1m), ("2031-03-02", "east", 1m), ("2031-03-04", "west", 99m));

        using var pdf = PdfDocument.Open(page);
        var printed = pdf.GetPage(1);
        Assert.Empty(printed.GetImages());
        var words = printed.GetWords().ToArray();
        // The lettering is a little smaller than its stored size, like the whole chart.
        Assert.Equal("Ticket totals", string.Join(" ", words.Where(w => w.Letters[0].PointSize > 15).Select(w => w.Text)));
        // Under each column and again in the key; the unselected day is in neither.
        Assert.Equal(2, words.Count(w => w.Text == "3/1/2031"));
        Assert.Equal(2, words.Count(w => w.Text == "3/2/2031"));
        Assert.DoesNotContain(words, w => w.Text == "3/4/2031");
        // A highest total of 3 gives eight steps of 0.4.
        Assert.Equal(["3.2", "2.8", "2.4", "2", "1.6", "1.2", "0.8", "0.4", "0"],
            words.Where(w => w.Letters[0].PointSize < 10.5).OrderByDescending(w => w.BoundingBox.Bottom).Select(w => w.Text));

        var columns = Columns(printed);
        Assert.Equal(2, columns.Length);
        Assert.Equal(1.0 / 3, columns[0].Height / columns[1].Height, 2);
        Assert.Equal(columns[0].Bottom, columns[1].Bottom, 1);
        // The report's own line turns on paint ordering. The gridlines stay behind.
        var paths = printed.Paths.ToList();
        int firstColumn = paths.FindIndex(p => p.IsFilled && IsColumn(p.GetBoundingRectangle()!.Value));
        var gridlines = paths.Select((path, index) => (path, index)).Where(p => p.path.IsStroked &&
            p.path.GetBoundingRectangle() is { Height: < 0.1, Width: > 500 and < 700 }).ToArray();
        // The user-defined drawing has a line for every tick even when the
        // standard grid flag is clear. The outline alone gives only two heights.
        Assert.Equal(9, gridlines.Select(p => Math.Round(p.path.GetBoundingRectangle()!.Value.Bottom)).Distinct().Count());
        Assert.All(gridlines, p => Assert.True(p.index < firstColumn));
    }

    [Theory, Culture("en-US")]
    [InlineData("month", "3/2031", "4/2031")]
    [InlineData("text", "north", "South")]
    public async Task MonthAndTextCategoriesFollowTheGroupOrder(string kind, string first, string second)
    {
        var page = await Print(kind, null,
            ("2031-04-09", "South", 4m), ("2031-03-02", "north", 6m), ("2031-04-20", "South", 2m));

        using var pdf = PdfDocument.Open(page);
        var words = pdf.GetPage(1).GetWords().ToArray();
        foreach (string label in new[] { first, second }) Assert.Equal(2, words.Count(w => w.Text == label));
        Assert.True(words.Where(w => w.Text == first).Min(w => w.BoundingBox.Left) <
            words.Where(w => w.Text == second).Min(w => w.BoundingBox.Left));
        var columns = Columns(pdf.GetPage(1));
        Assert.Equal(2, columns.Length);
        Assert.Equal(1, columns[0].Height / columns[1].Height, 2);
    }

    [Fact, Culture("en-US")]
    public async Task NoSelectedRowsAndNoRowsPrintNoChart()
    {
        foreach (var page in new[]
        {
            await Print("day", "{tickets.amount} > 1000", ("2031-03-02", "north", 2m)),
            await Print("day", null)
        })
        {
            using var pdf = PdfDocument.Open(page);
            Assert.DoesNotContain(pdf.GetPage(1).GetWords(), w => w.Text is "Ticket" or "totals" or "0");
            Assert.Empty(Columns(pdf.GetPage(1)));
        }
    }

    [Theory, Culture("en-US")]
    [InlineData(6, 1, 7)]
    [InlineData(140, 20, 8)]
    [InlineData(45000, 10000, 6)]
    public void TheValueAxisTakesUpToEightEvenSteps(int highest, int step, int count)
    {
        var (report, layout, plot) = Converted("day");
        var rows = Rows(("2031-03-02", "north", highest));
        var document = XDocument.Parse(PrintChartPalette.Apply(report, plot, rows, layout));
        var labels = document.Descendants().Where(e => e.Name.LocalName == "Textbox" &&
            e.Descendants().Any(s => s.Name.LocalName == "TextAlign" && s.Value == "Right"))
            .Select(e => e.Elements().Single(v => v.Name.LocalName == "Value").Value).ToArray();
        Assert.Equal(Enumerable.Range(0, count).Select(i => (i * step).ToString(System.Globalization.CultureInfo.InvariantCulture)), labels);
    }

    [Fact, Culture("en-US")]
    public void MonthlyHeaderKeepsItsPaletteWhenVectorColumnsCannotShowTheValues()
    {
        var (report, layout) = Report("Ticket totals", "Ticket totals", "month");
        report.Groups.Clear();
        var chart = Assert.IsType<ChartObject>(Assert.Single(report.Sections[1].Objects));
        chart.CategoryConditions.Add(GroupCondition.Monthly);
        report.Sections[1] = new Section { Type = SectionType.ReportHeader, HeightTwips = 7200, Objects = [chart] };
        var (rdl, _) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(report, omitConnections: true,
            keyedDescriptions: true, rowSentinel: true));
        var rows = Rows(("2031-01-10", "north", -2m), ("2031-02-20", "south", 3m));
        var printed = XDocument.Parse(PrintChartPalette.Apply(report, rdl, rows, layout));
        XNamespace ns = printed.Root!.Name.Namespace;
        var series = printed.Descendants(ns + "ChartSeries").ToArray();
        Assert.Equal(Palette.Take(2), series.Select(s => s.Descendants(ns + "BackgroundColor").Single().Value));
    }

    [Fact, Culture("en-US")]
    public void UnmeasuredShapesKeepTheEngineChart()
    {
        var (report, layout, rdl) = Converted("day");
        var chart = report.Sections.SelectMany(s => s.Objects).OfType<ChartObject>().Single();
        string Apply(DataTable rows, ISet<int>? selected = null) => PrintChartPalette.Apply(report, rdl, rows, layout, selected);
        var day = ("2031-03-02", "north", 2m);

        Assert.NotEqual(rdl, Apply(Rows(day)));
        // Without the style's own definition the chart is not this one.
        Assert.Equal(rdl, PrintChartPalette.Apply(report, rdl, Rows(day)));
        Assert.Equal(rdl, Apply(Rows(("2031-03-02", "north", -1m))));
        Assert.Equal(rdl, Apply(Rows(("2031-03-02", "north", 0m))));
        Assert.Equal(rdl, Apply(Rows(Enumerable.Range(1, Palette.Length + 1)
            .Select(i => ($"2031-03-0{i}", "north", 1m)).ToArray())));
        report.GroupSelectionFormula = "Sum({tickets.amount}, {tickets.opened}) > 0";
        Assert.Equal(rdl, Apply(Rows(day)));
        report.GroupSelectionFormula = null;
        chart.Palette = [];
        Assert.Equal(rdl, Apply(Rows(day)));
    }

    // Lettering that has no room is left to the engine's chart. Sizes are points.
    [Theory]
    [InlineData(1000, 216, 17, "Totals", 12, 6.8, 5.9, true)] // the key is as high as the plot
    [InlineData(1000, 216, 22, "Totals", 12, 6.8, 5.9, false)]
    [InlineData(106.75, 360, 1, "Ticket", 20, 6, 6, true)]
    [InlineData(106.75, 360, 1, "Ticket totals", 20, 6, 6, false)] // fits in regular letters, not in bold
    [InlineData(115, 360, 1, "Billing limits", 20, 6, 6, false)]
    [InlineData(100, 360, 1, "2025-2026", 20, 6, 6, true)] // digits are as wide in bold
    [InlineData(450, 700, 32, "Totals", 12, 12, 12, true)]
    [InlineData(450, 700, 32, "Totals", 12, 16, 12, false)] // the colours would cross the key's outline
    [InlineData(100, 150, 1, "Totals", 8, 2, 10, true)]
    [InlineData(100, 150, 1, "Totals", 8, 2, 24, false)] // the zero would stand below the chart
    public void AChartIsDrawnOnlyWhenItsLetteringHasRoom(double width, double height, int count, string title,
        double titleSize, double keySize, double valueSize, bool drawn)
    {
        var chart = new ChartObject
        {
            Name = "Graph1", Bounds = new(0, 0, (int)(width * 20), (int)(height * 20)), Title = title, ShowLegend = true,
            Palette = [.. Enumerable.Repeat("#A01010", count)], ColorByCategory = true,
            TitleFont = new() { Name = "Arial", Bold = true, SizePt = titleSize }, LegendFont = new() { Name = "Arial", SizePt = keySize },
            CategoryLabelFont = new() { Name = "Arial", SizePt = keySize }, ValueLabelFont = new() { Name = "Arial", SizePt = valueSize }
        };
        XNamespace ns = "urn:test";
        var plot = new XElement(ns + "Chart", new XAttribute("Name", "Graph1"),
            new XElement(ns + "Height", PrintChartShapes.Points(height)), new XElement(ns + "Width", PrintChartShapes.Points(width)));
        var page = new XDocument(new XElement(ns + "ReportItems", plot));
        var columns = Enumerable.Range(1, count).Select(i => (count is 1 or 32 ? "" : i.ToString("0000"), 5m)).ToArray();

        Assert.Equal(drawn, PrintUserColumnChart.Replace(plot, chart, columns));
        Assert.Equal(drawn ? "Rectangle" : "Chart", page.Root!.Elements().Single().Name.LocalName);
        // Nothing stands outside the chart.
        double Length(XElement item, string name) => double.Parse(item.Element(ns + name)!.Value[..^2], System.Globalization.CultureInfo.InvariantCulture);
        Assert.All(page.Descendants().Where(e => e.Name.LocalName is "Rectangle" or "Textbox").Skip(1), item => Assert.InRange(Length(item, "Top"), 0, height - Length(item, "Height")));
    }

    private static bool IsColumn(UglyToad.PdfPig.Core.PdfRectangle box) => box.Width > 60 && box.Width < 600 && box.Height > 5;

    private static UglyToad.PdfPig.Core.PdfRectangle[] Columns(Page page) => page.Paths
        .Where(p => p.IsFilled && p.FillColor?.ToRGBValues() is { } c && !(c.r == c.g && c.g == c.b))
        .Select(p => p.GetBoundingRectangle()!.Value).Where(IsColumn).OrderBy(r => r.Left).ToArray();

    private static async Task<byte[]> Print(string kind, string? selection, params (string Day, string Region, decimal Amount)[] rows)
    {
        var (report, layout) = Report("Arial", "Ticket totals", kind);
        PrintChartFields.Apply(report, layout);
        report.RecordSelectionFormula = selection;
        var result = await ModelPrinter.RenderAsync(report, new RuntimeOverrides { Data = Rows(rows) },
            new HashSet<string>(), layout: layout);
        return result.Pdf;
    }

    private static (ReportDefinition, ReportLayout, string) Converted(string kind)
    {
        var (report, layout) = Report("Arial", "Ticket totals", kind);
        PrintChartFields.Apply(report, layout);
        var (rdl, _) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(report, omitConnections: true,
            keyedDescriptions: true, rowSentinel: true));
        return (report, layout, rdl);
    }

    private static DataTable Rows(params (string Day, string Region, decimal Amount)[] values)
    {
        var table = new DataTable();
        table.Columns.Add("tickets.opened", typeof(DateTime));
        table.Columns.Add("tickets.region", typeof(string));
        table.Columns.Add("tickets.amount", typeof(decimal));
        foreach (var (day, region, amount) in values)
            table.Rows.Add(DateTime.Parse(day, System.Globalization.CultureInfo.InvariantCulture), region, amount);
        return table;
    }

    // kind is day, month or text: what the chart's group breaks on.
    private static (ReportDefinition, ReportLayout) Report(string readTitle, string title, string kind)
    {
        string field = kind == "text" ? "region" : "opened";
        var chart = new ChartObject
        {
            Name = "Graph1", Bounds = Placed, Title = readTitle, CategoryFields = [field], SeriesField = "amount",
            Palette = [.. Palette], ColorByCategory = true, ChartIndex = 0,
            TitleFont = new() { SizePt = 20 }, LegendFont = new() { SizePt = 12 },
            CategoryLabelFont = new() { SizePt = 10 }, ValueLabelFont = new() { SizePt = 10 }
        };
        var report = new ReportDefinition
        {
            Fields =
            [
                new DatabaseField { Name = "opened", TableName = "tickets", ColumnName = "opened", DataType = "DateTime" },
                new DatabaseField { Name = "region", TableName = "tickets", ColumnName = "region", DataType = "String" },
                new DatabaseField { Name = "amount", TableName = "tickets", ColumnName = "amount", DataType = "Number" }
            ],
            Groups =
            [
                new GroupDefinition
                {
                    Level = 1, TableName = "tickets", FieldName = field,
                    Condition = kind == "day" ? GroupCondition.Daily : kind == "month" ? GroupCondition.Monthly : GroupCondition.EachValue
                }
            ],
            Sections =
            [
                new Section { Type = SectionType.PageHeader, HeightTwips = 300,
                    Objects = [new LineObject { Name = "Rule", Bounds = new(0, 200, 15000, 0) }] },
                new Section { Type = SectionType.ReportFooter, HeightTwips = 7200, Objects = [chart] }
            ]
        };
        var site = new LayoutObject("Graph1", "Chart", "", false, Placed, null, null, false, false, false, null, null, "Left")
            { Chart = Definition(title, showLegend: true) };
        var layout = new ReportLayout(15840,
        [
            new LayoutSection("PageHeader", 300, false, []) { FileIndex = 0 },
            new LayoutSection("ReportFooter", 7200, false, [site]) { FileIndex = 1 }
        ]);
        return (report, layout);
    }

    // The definition record: style 50, subtype 1000, eight strings, eight faces, the
    // legend and axis settings, two more faces, font flags and the weights.
    private static ChartDefinition Definition(string title, bool showLegend)
    {
        using var data = new MemoryStream();
        void Bytes(params byte[] values) => data.Write(values);
        void Zeros(int count) => data.Write(new byte[count]);
        void Text(string value)
        {
            byte[] encoded = Encoding.UTF8.GetBytes(value);
            var length = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, encoded.Length + 1);
            data.Write(length);
            data.Write(encoded);
            Bytes(0);
        }
        Bytes(50, 0x83, 0xE8);
        foreach (var value in new[] { title, "", "", "", "", "", "", "" }) Text(value);
        for (int i = 0; i < 8; i++) Text("Arial");
        Bytes(0, showLegend ? (byte)1 : (byte)0, 0); // legend flags and place
        Zeros(2 + 3); // orientation and marker settings
        Zeros(4); // no grid specified outside the user-defined drawing
        Zeros(48 + 9 + 12 + 3 + 26); // ranges, formats and data labels
        Text("Arial");
        Text("Arial");
        Zeros(26); // font flags and sizing
        var weights = new byte[48];
        foreach (var (at, weight) in new[] { (0, 700), (5, 400), (10, 400), (31, 400), (36, 400) })
            BinaryPrimitives.WriteUInt16BigEndian(weights.AsSpan(at), (ushort)weight);
        data.Write(weights);
        var record = new TslvRecord { Tag = 289, Schema = 0x700, Data = data.ToArray() };
        return ChartDefinition.Read([0xF9], record, "chart", out _)!;
    }
}
