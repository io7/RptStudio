using System.Text;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Core.Legacy85;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests.Legacy85;

public sealed class LegacyChartTests
{
    private static readonly DateTime Stamp = new(2026, 6, 15, 12, 30, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("Placed", 0, GroupCondition.Daily)]
    [InlineData("Placed", 4, GroupCondition.Monthly)]
    [InlineData("Seller", 0, GroupCondition.EachValue)]
    public void AGroupBarChartStaysAnEditableNativeChart(string group, int interval, GroupCondition condition)
    {
        var archive = new ChartArchive { Group = group, Interval = interval }.Report();
        var result = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);

        Assert.Empty(result.Losses);
        Assert.Empty(result.Placeholders);
        Assert.Contains("appearance", Assert.Single(result.Notices, n => n.Kind == "ChartAppearance").Message);
        Assert.Equal(result.Bytes, LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp).Bytes);

        var document = ReportDocument.Open(result.Bytes);
        Assert.Null(document.Layout.LegacyArchive);
        var placed = Assert.Single(document.Layout.Sections.SelectMany(s => s.Objects));
        Assert.Equal(("Chart", "Graph1"), (placed.Kind, placed.Name));
        Assert.Equal(new ObjectBounds(60, 40, 10800, 5400), placed.Bounds);
        Assert.Equal((50, 1000, "Chart style 50", "Orders by group"),
            (placed.Chart!.StyleCode, placed.Chart.Subtype, placed.Chart.Family, placed.Chart.Title));
        Assert.True(placed.Chart.CanEditText("Caption"));
        Assert.Equal(result.Bytes, document.SaveDesign(new()));

        var report = Parse(result.Bytes);
        var chart = Assert.Single(Charts(report));
        Assert.Equal(("Graph1", "Orders by group"), (chart.Name, chart.Title));
        Assert.Equal((60, 40, 10800, 5400), (chart.Bounds.Left, chart.Bounds.Top, chart.Bounds.Width, chart.Bounds.Height));
        Assert.Equal((ChartKind.Column, ChartStacking.None), (chart.Kind, chart.Stacking));
        Assert.Equal([group], chart.CategoryFields);
        Assert.Equal(("Amount", AggregateFunction.Sum), (chart.SeriesField, chart.SeriesFunction));
        Assert.Equal(condition, Assert.Single(report.Groups).Condition);
        Assert.Equal(group, report.Groups[0].FieldName.Split('.')[^1]);

        // The new template supplies the default bar chart appearance.
        Assert.True(chart.ColorByCategory);
        Assert.Equal(17, chart.Palette.Count);
        Assert.Equal("#92BAE3", chart.Palette[^1]);
        Assert.Equal(["#3A6598", "#EFA252", "#009470"], chart.Palette.Take(3));
        Assert.True(chart.ShowLegend);
        Assert.Equal(ChartLegendPosition.Right, chart.LegendPosition);
        Assert.False(chart.CategoryAxisGridLines);
        Assert.Equal(("Arial", true, 15.0), (chart.TitleFont.Name, chart.TitleFont.Bold, chart.TitleFont.SizePt));
        Assert.Equal((false, 7.4), (chart.CategoryLabelFont.Bold, chart.ValueLabelFont.SizePt));
    }

    [Fact]
    public void CaptionsAndTheTemplateSurviveAnEditAndASecondOpen()
    {
        var archive = new ChartArchive
        {
            Title = "Faturação diária", Captions = ["June", "Draft", "", "", "Day", "Units", ""]
        }.Report();
        var document = ReportDocument.Open(LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp).Bytes);
        var placed = document.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Chart != null);
        Assert.Equal(("Faturação diária", "June", "Draft", "Day", "Units"), (placed.Chart!.Title, placed.Chart.Subtitle,
            placed.Chart.Footnote, placed.Chart.CategoryAxis, placed.Chart.ValueAxis));

        var saved = document.SetObjectFormat(new(new("", placed.FormatIndex!.Value) { ChartExpert = true },
            [new("Caption", "Orders per day"), new("ValueAxis", "Total")]));
        var reopened = ReportDocument.Open(saved).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Chart != null);
        Assert.Equal(("Orders per day", "Total", "June"), (reopened.Chart!.Title, reopened.Chart.ValueAxis, reopened.Chart.Subtitle));
        var chart = Assert.Single(Charts(Parse(saved)));
        Assert.Equal(("Orders per day", "Day", "Total"), (chart.Title, chart.CategoryAxisTitle, chart.ValueAxisTitle));
        Assert.Equal(17, chart.Palette.Count);
        Assert.Equal("Amount", chart.SeriesField);
    }

    [Theory]
    [InlineData("Faturação", "Placed")]
    [InlineData("Orders", "")]
    public void AnAxisCaptionThatNamesAnotherFieldCannotChangeTheCategory(string title, string categoryCaption)
    {
        var archive = new ChartArchive
        {
            Group = "Placed", Title = title, Captions = ["", "", "", "", categoryCaption, "Amount", ""]
        }.Report();
        var result = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        Assert.Empty(result.Losses);
        var chart = Assert.Single(Charts(Parse(result.Bytes)));
        Assert.Equal(["Placed"], chart.CategoryFields);
        Assert.Equal(("Amount", "Amount"), (chart.SeriesField, chart.ValueAxisTitle));
    }

    [Theory]
    [InlineData(1, AggregateFunction.Average)]
    [InlineData(2, AggregateFunction.Variance)]
    [InlineData(3, AggregateFunction.StandardDeviation)]
    [InlineData(4, AggregateFunction.Maximum)]
    [InlineData(5, AggregateFunction.Minimum)]
    [InlineData(6, AggregateFunction.Count)]
    [InlineData(9, AggregateFunction.DistinctCount)]
    public void TheSummaryOperationIsKept(int operation, AggregateFunction function)
    {
        var result = LegacyConverter.Convert(new ChartArchive { Operation = operation }.Report(), LegacyConvertMode.Upgrade, Stamp);
        Assert.Empty(result.Losses);
        var chart = Assert.Single(Charts(Parse(result.Bytes)));
        Assert.Equal(("Amount", function), (chart.SeriesField, chart.SeriesFunction));
    }

    [Theory, Culture("en-US")]
    [InlineData("Placed", 0, "1/1/2026", "1/2/2026")]
    [InlineData("Placed", 4, "1/2026", "2/2026")]
    [InlineData("Seller", 0, "North", "South")]
    public Task TheCopyPrintsOneColumnPerGroupInItsOwnColor(string group, int interval, string first, string second) =>
        AssertColumns(group, interval, first, second);

    [Theory, Culture("nb-NO")]
    [InlineData(0, "01.01.2026", "02.01.2026")]
    [InlineData(4, "2026-01", "2026-02")]
    public Task DateGroupsUseTheLocalPrintedLabels(int interval, string first, string second) =>
        AssertColumns("Placed", interval, first, second);

    private static async Task AssertColumns(string group, int interval, string first, string second)
    {
        var archive = new ChartArchive { Group = group, Interval = interval }.Report();
        var bytes = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp).Bytes;
        var rows = JsonSerializer.SerializeToElement(new[]
        {
            new { Customer = 1, Placed = "2026-01-01", Seller = "North", Amount = 10 },
            new { Customer = 2, Placed = interval == 4 ? "2026-02-01" : "2026-01-02", Seller = "South", Amount = 30 }
        });

        var print = await PrintedReport.RenderAsync(bytes, rows);

        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Contains("Orders by group", text);
        Assert.Contains(first, text);
        Assert.Contains(second, text);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(print.Pdf);
        var fills = pdf.GetPage(1).Paths.Where(p => p.IsFilled && p.FillColor != null)
            .Select(p => (p.GetBoundingRectangle()!.Value, Color: p.FillColor!.ToRGBValues()))
            .Where(p => p.Value.Width > 50 && p.Value.Height > 20 && p.Color is not (1, 1, 1)).ToList();
        Assert.Equal(2, fills.Count);
        // The second sum is three times the first.
        var columns = fills.OrderBy(p => p.Value.Left).ToList();
        Assert.InRange(columns[1].Value.Height / columns[0].Value.Height, 2.8, 3.2);
        Assert.NotEqual(columns[0].Color, columns[1].Color);
    }

    [Fact]
    public void AChartDrawnByTheEngineKeepsItsGridlinesAndAxisFonts()
    {
        var archive = new ChartArchive { Operation = 1, Captions = ["", "", "", "", "Day", "Total", ""] }.Report();
        var result = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        var chart = Assert.Single(Charts(Parse(result.Bytes)));
        Assert.True(chart.ValueAxisGridLines);
        Assert.False(chart.CategoryAxisGridLines);
        Assert.Equal(("Arial", true), (chart.CategoryAxisTitleFont.Name, chart.CategoryAxisTitleFont.Bold));
        Assert.Equal(("Arial", true), (chart.ValueAxisTitleFont.Name, chart.ValueAxisTitleFont.Bold));
    }

    [Fact]
    public void TwoChartsUsingOneLegacyTemplateBothGetAPalette()
    {
        var archive = new ChartArchive { AlsoInHeader = true }.Report();
        var result = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        Assert.Empty(result.Losses);
        var charts = Charts(Parse(result.Bytes)).ToArray();
        Assert.Equal(2, charts.Length);
        Assert.All(charts, chart => Assert.Equal(17, chart.Palette.Count));
    }

    [Fact]
    public async Task AnEmptyDataSetStillOpensAndPrints()
    {
        var bytes = LegacyConverter.Convert(new ChartArchive().Report(), LegacyConvertMode.Upgrade, Stamp).Bytes;
        var print = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(Array.Empty<object>()));
        Assert.Equal(1, PrintedReport.ReadPage(print.Pdf, 1).Count);
    }

    [Fact]
    public void AFormulaCanSupplyThePlottedValues()
    {
        var result = LegacyConverter.Convert(new ChartArchive { PlotFormula = true }.Report(), LegacyConvertMode.Upgrade, Stamp);
        Assert.Empty(result.Losses);
        var chart = Assert.Single(Charts(Parse(result.Bytes)));
        Assert.Contains("Gross", chart.SeriesField);
        Assert.Equal(AggregateFunction.Sum, chart.SeriesFunction);
    }

    [Theory]
    [InlineData("Amount")]
    [InlineData("placed")]
    public void AFormulaAndAColumnWithTheSamePrintNameRequireALossReview(string formulaName)
    {
        var archive = new ChartArchive { PlotFormula = true, FormulaName = formulaName }.Report();
        var result = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        Assert.Contains("formula and a column", Assert.Single(result.Losses, l => l.Kind == "Chart").Message);
        Assert.Empty(Charts(Parse(result.Bytes)));
    }

    [Theory]
    [InlineData("Amount")]
    [InlineData("Placed")]
    public void AChartCannotSilentlyUseAnotherTablesField(string shared)
    {
        var archive = new ChartArchive { JoinedColumn = shared }.Report();
        var result = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        var loss = Assert.Single(result.Losses, l => l.Kind == "Chart");
        Assert.Contains("more than one table", loss.Message);
        Assert.Single(result.Placeholders);
        Assert.Empty(Charts(Parse(result.Bytes)));
    }

    [Fact]
    public void DroppingAnUnusedDeclarationDoesNotResolveThePrintedSeriesTable()
    {
        var archive = new ChartArchive { JoinedColumn = "Amount", ConstantFormula = "5" }.Report();
        var result = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        var report = Parse(result.Bytes);
        Assert.Single(report.Fields.OfType<DatabaseField>(), f => f.ColumnName == "Amount");
        Assert.Contains("more than one table", Assert.Single(result.Losses, l => l.Kind == "Chart").Message);
        Assert.Empty(Charts(report));
    }

    [Theory]
    [InlineData("5 // {Details.Customer}")]
    [InlineData("5 // details.customer")]
    public void AFormulaCommentCannotRedirectAChartGroup(string expression)
    {
        var archive = new ChartArchive { JoinedColumn = "Customer", Group = "Customer", ConstantFormula = expression }.Report();
        var result = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        Assert.Contains("more than one table", Assert.Single(result.Losses, l => l.Kind == "Chart").Message);
        Assert.Empty(Charts(Parse(result.Bytes)));
    }

    [Theory]
    [InlineData("5 // {OldOrders.Amount}")]
    [InlineData("5 // {OldOrders.Placed}")]
    [InlineData("5 // {Order Details.Amount Due}")]
    public void AnObsoleteTableNameCannotTakeASingleTablesChartField(string expression)
    {
        var archive = new ChartArchive { ConstantFormula = expression }.Report();
        var result = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        Assert.Contains("more than one table", Assert.Single(result.Losses, l => l.Kind == "Chart").Message);
        Assert.Empty(Charts(Parse(result.Bytes)));
    }

    [Fact]
    public void AnObsoleteNameAfterTheCorrectTableDoesNotHideTheChart()
    {
        var archive = new ChartArchive { ConstantFormula = "{Orders.Amount} * 2 // was {OldOrders.Amount}" }.Report();
        var result = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        Assert.Empty(result.Losses);
        var report = Parse(result.Bytes);
        Assert.Single(Charts(report));
        Assert.Equal("Orders", Assert.Single(report.Fields.OfType<DatabaseField>(), f => f.ColumnName == "Amount").TableName);
    }

    [Theory]
    [InlineData("Placed")]
    [InlineData("Customer")]
    public void ASharedJoinKeyDoesNotHideAnUnambiguousChart(string group)
    {
        var archive = new ChartArchive { JoinedColumn = "Customer", Group = group }.Report();
        var result = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        Assert.Empty(result.Losses);
        var report = Parse(result.Bytes);
        var chart = Assert.Single(Charts(report));
        Assert.Equal([group], chart.CategoryFields);
        Assert.Equal("Orders", Assert.Single(report.Fields.OfType<DatabaseField>(), f => f.ColumnName == group).TableName);
        Assert.Equal("Amount", chart.SeriesField);
    }

    [Theory]
    [InlineData("Beløb", "Gross", false)]
    [InlineData("Amount", "Totalt beløb", true)]
    public void ASeriesThePrinterCannotReadRequiresLossApproval(string amount, string formula, bool plotFormula)
    {
        var archive = new ChartArchive { Amount = amount, FormulaName = formula, PlotFormula = plotFormula }.Report();
        var result = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        Assert.Empty(Charts(Parse(result.Bytes)));
        var loss = Assert.Single(result.Losses, l => l.Kind == "Chart");
        Assert.Contains("series", loss.Message);
        Assert.Single(result.Placeholders);
    }

    [Theory]
    [InlineData(-20)]
    [InlineData(32768)]
    public void AnUnrepresentablePositionOmitsOnlyTheChart(int left)
    {
        var archive = new ChartArchive { Left = left }.Report();
        var result = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        var loss = Assert.Single(result.Losses, l => l.Kind == "Chart");
        Assert.Contains("position", loss.Message);
        Assert.Equal(left, Assert.Single(result.Placeholders).Bounds.Left);
        Assert.Empty(Charts(Parse(result.Bytes)));
    }

    [Theory]
    [InlineData("pie", "vertical bar")]
    [InlineData("other name", "vertical bar")]
    [InlineData("no template", "vertical bar")]
    [InlineData("damaged template", "vertical bar")]
    [InlineData("group footer", "report header or report footer")]
    [InlineData("report summary", "outermost report group")]
    [InlineData("options", "data options")]
    [InlineData("median", "summary operation")]
    [InlineData("control character", "captions")]
    public void AnUnsupportedChartIsReportedAndNeverImitated(string variant, string reason)
    {
        var writer = new ChartArchive
        {
            GraphType = variant == "pie" ? 38 : 18,
            GraphName = variant == "other name" ? "Areas" : "Bars",
            Template = variant != "no template",
            DamagedTemplate = variant == "damaged template",
            InGroupFooter = variant == "group footer",
            ReportSummary = variant == "report summary",
            OptionByte = variant == "options" ? (byte)2 : (byte)1,
            Operation = variant == "median" ? 17 : 0,
            Title = variant == "control character" ? "Orders\u0001" : "Orders by group"
        };
        byte[] archive = writer.Report();
        if (variant == "median")
        {
            // The converter already refuses a summary it cannot name.
            var upgraded = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
            Assert.Contains(upgraded.Losses, l => l.Kind == "Chart" && l.Message.Contains(reason));
            return;
        }

        var result = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);

        Assert.False(result.Lossless);
        var loss = Assert.Single(result.Losses, l => l.Kind == "Chart");
        Assert.Contains("omits the chart", loss.Message);
        Assert.Contains("left 60, top 40, width 10800, height 5400", loss.Message);
        Assert.Contains(reason, loss.Message);
        Assert.Single(result.Placeholders);
        Assert.DoesNotContain(result.Notices, n => n.Kind == "ChartAppearance");
        Assert.DoesNotContain(ReportDocument.Open(result.Bytes).Layout.Sections.SelectMany(s => s.Objects), o => o.Kind == "Chart");
        Assert.Empty(Charts(Parse(result.Bytes)));
        using var root = RootStorage.Open(new MemoryStream(result.Bytes, writable: false));
        Assert.DoesNotContain(root.EnumerateEntries(), e => e.Name.StartsWith("CHART ", StringComparison.Ordinal));
    }

    [Fact]
    public void TheTemplateDecompressorFollowsBackReferences()
    {
        // Two literals, then a copy that overlaps itself, then the end marker.
        byte[] packed = [0x00, 0x04, 0x82, 0x24, 0x25, 0x8f, 0x80, 0x7f];
        Assert.Equal("AIAIAIAIAIAIA", Encoding.ASCII.GetString(LegacyChartImplode.Expand(packed, 100)));
        Assert.Throws<InvalidDataException>(() => LegacyChartImplode.Expand(packed, 12));
        Assert.Throws<InvalidDataException>(() => LegacyChartImplode.Expand(packed.AsSpan(0, 6), 100));
        Assert.Throws<InvalidDataException>(() => LegacyChartImplode.Expand([0x01, 0x04, 0x82, 0x24], 100));
    }

    private static ReportDefinition Parse(byte[] bytes)
    {
        using var input = new MemoryStream(bytes, writable: false);
        var parsed = RptParser.Parse(input);
        Assert.True(parsed.Success);
        PrintChartFields.Apply(parsed.Report!, ReportDocument.Open(bytes).Layout);
        return parsed.Report!;
    }

    private static IEnumerable<ChartObject> Charts(ReportDefinition report) =>
        report.Sections.SelectMany(s => s.Objects).OfType<ChartObject>();

    // An invented orders report with one chart, written record by record.
    private sealed class ChartArchive
    {
        internal string Group { get; init; } = "Placed";
        internal int Left { get; init; } = 60;
        internal int Interval { get; init; }
        internal int Operation { get; init; }
        internal bool PlotFormula { get; init; }
        internal string Amount { get; init; } = "Amount";
        internal string FormulaName { get; init; } = "Gross";
        internal string? JoinedColumn { get; init; }
        internal string? ConstantFormula { get; init; }
        internal bool ReportSummary { get; init; }
        internal bool InGroupFooter { get; init; }
        internal bool AlsoInHeader { get; init; }
        internal string Title { get; init; } = "Orders by group";
        internal string[] Captions { get; init; } = ["", "", "", "", "", "", ""];
        internal byte OptionByte { get; init; } = 1;
        internal int GraphType { get; init; } = 18;
        internal string GraphName { get; init; } = "Bars";
        internal bool Template { get; init; } = true;
        internal bool DamagedTemplate { get; init; }

        private const int Number = 57;
        private readonly Dictionary<string, int> classes = [];
        private readonly Dictionary<string, int> ids = [];
        private readonly List<int> sections = [];
        private readonly MemoryStream data = new();
        private BinaryWriter writer = null!;
        private int next = 1;

        private void Word(int value) => writer.Write((ushort)value);
        private void Int(int value) => writer.Write(value);
        private void Zero(int count) => writer.Write(new byte[count]);
        private void Version(int v = 0) => Word(0x500 + v);
        private void Text(string value)
        {
            var bytes = Encoding.Latin1.GetBytes(value);
            writer.Write((byte)bytes.Length);
            writer.Write(bytes);
        }

        private void Ref(string name) => Word(ids[name]);

        private void Begin(string type, string? label = null, int revision = 0)
        {
            if (classes.TryGetValue(type, out int index)) Word(index | 0x8000);
            else
            {
                Word(0xffff);
                Word(0);
                Word(type.Length);
                writer.Write(Encoding.ASCII.GetBytes(type));
                classes.Add(type, next++);
            }
            if (label != null) ids.Add(label, next);
            next++;
            Version(revision);
        }

        private byte[] Contents()
        {
            writer = new BinaryWriter(data, Encoding.ASCII, leaveOpen: true);
            Version(1); Word(5); Zero(5);
            Begin("RDReportDefinition", "report", 1);
            Zero(6); Version(1); Zero(18); Int(1);
            Begin("DefaultPrinter", "printer"); Word(0);
            Version();
            Begin("FontManager"); Ref("printer"); Int(0);
            Begin("RDPaigeManager"); Ref("report");
            Fields();
            Version();
            for (int i = 0; i < 4; i++) Int(360);
            Int(0); // record sorts
            Int(0);
            Int(4);
            Pair("Page", 1);
            if (ids.ContainsKey("Report")) Ref("Report"); else Pair("Report", 2);
            if (ids.ContainsKey("Group")) Ref("Group"); else Pair("Group", 3);
            Pair("Detail", 4);
            Version(1); Word(1);
            Begin("RDHorizontalRulerDefinition", "ruler"); Int(0);
            Version(); Ref("report");
            Int(sections.Count);
            foreach (int id in sections) Word(id);
            Int(0); Int(0);
            Int(-1); Int(-1); Word(0);
            Begin("RDReportFormulaInterface"); Ref("report"); Ref("fields");
            Version();
            Begin("FLFormulaVariableManager", "variables"); Int(0);
            Version(); Int(2461380); Int(36000); Zero(14);
            return data.ToArray();
        }

        private void Definition(string kind, string id, string name, int type, int width)
        {
            Begin("RD" + kind + "FieldDefinition", id);
            Text(name); Word(type); Word(width); Ref("fields"); Text(""); Version();
        }

        private void Fields()
        {
            Begin("RDFieldManager", "fields");
            Version(); Ref("report");
            void Column(string name, int type, int width, string table = "Orders")
            {
                Definition("Database", table == "Orders" ? name : "detail", name, type, width);
                string column = table + "." + name;
                Version(); Word(0x1008); Word(column.Length + 1);
                writer.Write(Encoding.Latin1.GetBytes(column));
                writer.Write((byte)0);
            }
            void Formula(string id, string name, string expression, int use, params string[] dependencies)
            {
                Definition("Formula", id, name, use is 0 or 5 ? 6 : 8, use is 0 or 5 ? 8 : 2);
                Text(expression); Word(use); Zero(12);
                Int(dependencies.Length);
                foreach (string dependency in dependencies) Ref(dependency);
                Version();
            }

            Int(JoinedColumn == null ? 4 : 5);
            Column("Customer", 4, 4);
            Column("Placed", 9, 4);
            Column("Seller", 11, 11);
            Column(Amount, 6, 8);
            if (JoinedColumn == "Amount") Column(Amount, 6, 8, "Details");
            if (JoinedColumn == "Placed") Column("Placed", 9, 4, "Details");
            if (JoinedColumn == "Customer") Column("Customer", 4, 4, "Details");
            Int(2);
            if (ConstantFormula != null) Formula("gross", FormulaName, ConstantFormula, 0);
            else Formula("gross", FormulaName, "{Orders." + Amount + "} * 2", 0, Amount);
            Formula("order", "Group #1 Order", "if IsNull ({Orders." + Group + "}) then 2 else 2", 5, Group);
            Int(0); // special fields
            Int(1);
            Definition("Summary", "summary", "", Operation is 6 or 9 ? 7 : 6, 8);
            if (ReportSummary) Pair("Report", 2); else Pair("Group", 3);
            Word(0); Ref(PlotFormula ? "gross" : JoinedColumn == Amount ? "detail" : Amount); Word(Operation); Zero(2);
            Int(1);
            if (ids.ContainsKey("groupName")) Ref("groupName"); else GroupName();
            Int(0); // parameters
            Formula("record", "Record Selection", "", 1);
            Formula("condition", "Group Selection", "", 2);
            Formula("find", "Record Search", "", 3);
            Formula("findGroup", "Group Search", "", 4);
        }

        private void GroupName()
        {
            Definition("GroupName", "groupName", "", 11, 255);
            Int(0); Text("");
        }

        private void Pair(string name, int kind)
        {
            Begin("RD" + name + (kind == 4 ? "Area" : "AreaPair"), name);
            Ref("report"); Version(); Word(kind); Word(0);
            Area(name, kind, true);
            Area(name, kind, false);
            if (kind == 4) return;
            Version();
            if (kind != 3) return;
            Int(0); Version(); Ref(JoinedColumn == "Placed" ? "detail" : Group); Word(Interval); Word(0); Word(0); Ref(name);
            Word(0); Text("Other"); Int(0); Text("Other");
            if (ids.ContainsKey("groupName")) Ref("groupName"); else GroupName();
            Ref("order");
        }

        private void BandFormat(int kind, bool header, bool section)
        {
            Version(1); Word(kind);
            Word(header ? 1 : 0); Word(section ? 1 : 0); Word(1); Word(1);
            Word(0); Word(0); Word(section ? 1 : 0); Word(0); Word(0); Word(0); Word(0);
            Int(-1); Word(1); Version(); Zero(20);
        }

        private void Area(string pair, int kind, bool header)
        {
            string label = pair + (header ? "A" : "B");
            Begin("RDArea", label);
            Version(); BandFormat(kind, header, false);
            Ref(pair); Version(); Word(kind); Word(0); Version(); Word(header ? 1 : 0);
            if (kind == 4 && !header) { Int(0); Int(0); return; }
            Int(1);
            string band = kind == 4 ? "Detail" : pair + (header ? "Header" : "Footer");
            string section = band + "Section";
            Begin("RD" + section, section);
            sections.Add(ids[section]);
            Ref(label);
            Version(); Word(kind); Word(0);
            Version(); Word(header ? 1 : 0); Version(); Word(0);
            bool chart = band == (InGroupFooter ? "GroupFooter" : "ReportFooter") || AlsoInHeader && band == "ReportHeader";
            Int(chart ? 5600 : 0);
            Word(0); Version(); BandFormat(kind, header, true);
            if (chart)
            {
                Int(1);
                Chart(section);
            }
            else Int(0);
            Version();
            Int(0);
        }

        private void Chart(string section)
        {
            Begin("RDChartObject");
            Begin("RDSectionContainerRef");
            Ref(section); Int(Left); Int(40); Int(0); Int(0); Int(10800); Int(5400); Zero(16);
            Begin("RDReportObjectFormat");
            Version(); Word(1); Word(0); Word(6); Word(1); Word(0); Word(0); Version(); Zero(12);
            Begin("RDAdornmentType");
            Zero(18); Int(-1); Int(20); Word(1); Word(1); Word(0); Version(); Zero(22);
            Version();
            Version();
            Zero(16); Int(7500); Int(3750); // size in thousandths of an inch
            Version();
            Begin("RDChartDefinition");
            Word(Number);
            Zero(4); Word(0xffff); Word(500); writer.Write(OptionByte); Zero(17);
            Ref("summary");
            Text(Title);
            foreach (string caption in Captions) Text(caption);
            Int(1440); Int(1440);
        }

        private byte[] ChartTemplate()
        {
            var template = new byte[64];
            "TDIGRAPH"u8.CopyTo(template);
            template[8] = 1;
            template[9] = 2;
            template[26] = 2;
            template[28] = (byte)GraphType;
            Encoding.ASCII.GetBytes(GraphName).CopyTo(template, 30);
            // PKWARE stream of plain literals followed by the end marker.
            var packed = new List<byte> { 0, 6 };
            int bits = 0, used = 0;
            void Put(int value, int count)
            {
                for (int i = 0; i < count; i++)
                {
                    bits |= (value >> i & 1) << used;
                    if (++used == 8) { packed.Add((byte)bits); bits = used = 0; }
                }
            }
            foreach (byte value in template) { Put(0, 1); Put(value, 8); }
            Put(1, 1); Put(0, 7); Put(255, 8);
            if (used > 0) packed.Add((byte)bits);
            return DamagedTemplate ? packed.Take(20).ToArray() : packed.ToArray();
        }

        private byte[] Database()
        {
            using var stream = new MemoryStream();
            using var db = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
            void Tag(int tag, byte[] bytes)
            {
                db.Write((ushort)(0x2000 + tag)); db.Write((ushort)bytes.Length); db.Write(bytes);
            }
            void Words(int tag, params ushort[] words)
            {
                db.Write((ushort)(0x2000 + tag)); db.Write((ushort)(2 * words.Length));
                foreach (var word in words) db.Write(word);
            }
            void Name(int tag, string value) => Tag(tag, Encoding.Latin1.GetBytes(value + '\0'));
            Tag(0x44, [5, 0, 0, 0, (byte)'b']); Tag(0, [0, 0, 1, 0, 0, 0, (byte)'T']);
            Tag(0x23, new byte[12]); Words(3, JoinedColumn == null ? (ushort)1 : (ushort)2, 0);
            Table("Orders", [("Customer", 4, 4), ("Placed", 9, 4), ("Seller", 11, 11), (Amount, 6, 8)]);
            if (JoinedColumn != null)
            {
                Table("Details", JoinedColumn switch
                {
                    "Amount" => [("Customer", 4, 4), (Amount, 6, 8)],
                    "Placed" => [("Customer", 4, 4), ("Placed", 9, 4)],
                    _ => [("Customer", 4, 4)]
                });
                Words(13, 1);
                Name(14, "Orders"); Words(0x13, 1); Name(15, "Customer"); Name(14, "Details");
                Words(0x10, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 3, 0);
            }
            else Words(13, 0);
            Tag(0x36, new byte[90]);
            return stream.ToArray();

            void Table(string table, (string Name, ushort Type, ushort Size)[] columns)
            {
                Name(6, "pdsodbc.dll"); Name(4, "sample." + table); Tag(5, [0]); Name(0x11, table);
                Words(0x12, 1, (ushort)columns.Sum(c => c.Size), 0, 1, 0, 1);
                Words(0x39, 0);
                Name(0x19, "ODBC - Store"); Name(0x1a, "Store"); Name(0x1b, "Sample");
                Name(0x1c, "Reader"); Tag(0x21, [0]); Name(0x22, table); Words(7, (ushort)columns.Length);
                ushort offset = 0;
                foreach (var (name, type, size) in columns)
                {
                    Name(8, name); Words(9, type, size, 1, 0, 1, size, offset, size, 0);
                    Words(0x3c, 0, 0, 0, 0, 0, 0, 0, 0, 1);
                    offset += size;
                }
                Words(0x2a, 0); Words(10, (ushort)columns.Length);
                for (ushort i = 0; i < columns.Length; i++)
                {
                    Words(11, 0, 1, 1, 1, 0, 1, 1); Words(12, i);
                }
                Words(0x2f, 0);
            }
        }

        internal byte[] Report()
        {
            using var file = new MemoryStream();
            using (var storage = RootStorage.Create(file, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
            {
                void Store(string name, byte[] bytes)
                {
                    using var stream = storage.CreateStream(name);
                    stream.Write(bytes);
                }
                Store("Contents", Contents());
                // Declare the code page used by this archive's accented captions.
                using var summary = new MemoryStream();
                using (var properties = new BinaryWriter(summary, Encoding.ASCII, leaveOpen: true))
                {
                    properties.Write((ushort)0xfffe);
                    properties.Write(new byte[22]);
                    properties.Write(1);
                    properties.Write(new Guid("f29f85e0-4ff9-1068-ab91-08002b27b3d9").ToByteArray());
                    properties.Write(48);
                    properties.Write(24);
                    properties.Write(1);
                    properties.Write(1);
                    properties.Write(16);
                    properties.Write(2);
                    properties.Write(1252);
                }
                Store("\u0005SummaryInformation", summary.ToArray());
                if (Template) Store($"CHART {Number}l", ChartTemplate());
                Store("Database (TLV)", Database());
                storage.ModifiedTime = DateTime.FromFileTimeUtc(0);
            }
            return file.ToArray();
        }
    }
}
