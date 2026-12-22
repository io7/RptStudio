using System.Text;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Core.Legacy85;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests.Legacy85;

public sealed class LegacyCrossTabTests
{
    // Invented orders: a day, a region and an amount.
    private static readonly object[] Orders =
    [
        new { Ordered = "2026-04-01", Region = "North", Amount = 5 },
        new { Ordered = "2026-04-02", Region = "South", Amount = 7 },
        new { Ordered = "2026-04-02", Region = "North", Amount = 11 }
    ];

    private static LegacyConversionResult Upgrade(CrossTabArchive archive) =>
        LegacyConverter.Convert(archive.Report(), LegacyConvertMode.Upgrade);

    private static (LayoutObject Object, CrossTabDefinition Grid) Grid(ReportDocument doc)
    {
        var obj = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        return (obj, obj.CrossTab!);
    }

    private static FormatTarget Target(ReportDocument doc) =>
        new("", Grid(doc).Object.FormatIndex!.Value) { CrossTabExpert = true };

    private static FormatProperty Property(ReportDocument doc, string key) =>
        doc.InspectFormat(Target(doc)).Properties.Single(p => p.Key == key);

    [Theory]
    [InlineData(0, "Sum")]
    [InlineData(1, "Average")]
    [InlineData(4, "Maximum")]
    [InlineData(6, "Count")]
    public void UpgradeKeepsTheRowColumnAndCalculation(int operation, string function)
    {
        var result = Upgrade(new() { Operation = operation });

        Assert.DoesNotContain(result.Losses, l => l.Message.Contains("ross-tab"));
        var doc = ReportDocument.Open(result.Bytes);
        var grid = Grid(doc).Grid;
        Assert.Equal("Orders.Ordered", Assert.Single(grid.Rows).Field);
        Assert.True(grid.Rows[0].IsDate);
        Assert.Equal("Orders.Region", Assert.Single(grid.Columns).Field);
        var measure = Assert.Single(grid.Measures);
        Assert.Equal(function, measure.Function);
        Assert.Null(grid.SummaryError);
        Assert.True(grid.Options.ShowGrid);
        Assert.True(grid.Options.RowGrandTotals);
        Assert.True(grid.Options.ColumnGrandTotals);
    }

    [Fact]
    public void GridSitsWhereTheStoredGridDid()
    {
        var result = Upgrade(new());
        var obj = Grid(ReportDocument.Open(result.Bytes)).Object;
        Assert.Equal((CrossTabArchive.GridLeft, CrossTabArchive.GridTop), (obj.Bounds.Left, obj.Bounds.Top));
        Assert.Equal((CrossTabArchive.GridWidth, CrossTabArchive.GridHeight), (obj.Bounds.Width, obj.Bounds.Height));
    }

    // South has no order on the first day. The stored number format has no leading zero.
    [Theory]
    [InlineData(0, "5.00 .00 5.00", "11.00 7.00 18.00", "Total 16.00 7.00 23.00")]
    [InlineData(6, "1 1", "1 1 2", "Total 2 1 3")]
    public async Task UpgradedGridPrintsItsCellsAndTotals(int operation, string first, string second, string totals)
    {
        var data = JsonSerializer.SerializeToElement(Orders);

        var print = await PrintedReport.RenderAsync(Upgrade(new() { Operation = operation }).Bytes, data);

        string Day(int day) => MachineFormats.Current.ShortDate(new DateTime(2026, 4, day));
        Assert.Equal(["North South Total", $"{Day(1)} {first}", $"{Day(2)} {second}", totals],
            PrintedReport.ReadPage(print.Pdf, 1).Text.ReplaceLineEndings("\n").Split('\n'));
    }

    [Fact]
    public async Task GridAfterDetailRowsStillPrints()
    {
        var data = JsonSerializer.SerializeToElement(Orders);
        var print = await PrintedReport.RenderAsync(Upgrade(new() { DetailField = true }).Bytes, data);
        var lines = PrintedReport.ReadPage(print.Pdf, 1).Text.ReplaceLineEndings("\n").Split('\n');
        Assert.Equal(["North", "South", "North", "North South Total"], lines.Take(4));
        Assert.Equal("Total 16.00 7.00 23.00", lines[^1]);
    }

    [Fact]
    public async Task TrailingTotalsKeepTheirOwnColumnWidth()
    {
        async Task<double> RightEdge(int width)
        {
            var bytes = Upgrade(new() { TotalWidth = width }).Bytes;
            var print = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(Orders));
            using var pdf = PdfDocument.Open(print.Pdf);
            var page = pdf.GetPage(1);
            Assert.Contains(page.GetWords(), word => word.Text == "23.00");
            // The numbers are left aligned. Measure the grid's right border.
            return page.Paths.Where(p => p.IsStroked).Max(p => p.GetBoundingRectangle()!.Value.Right);
        }

        Assert.Equal(10, await RightEdge(1500) - await RightEdge(1300), 1);
    }

    [Theory]
    [InlineData(0, "Sum")]
    [InlineData(6, "Count")]
    [InlineData(9, "DistinctCount")]
    public void UpgradedGridCanBeEditedSavedAndReopened(int operation, string original)
    {
        var doc = ReportDocument.Open(Upgrade(new() { Operation = operation }).Bytes);
        Assert.Equal("Orders.Region", Property(doc, "ColumnFields").Value);
        Assert.Equal(original, Property(doc, "SummaryOperation0").Value);

        var saved = doc.SetObjectFormat(new(Target(doc),
            [new("SummaryOperation0", "Average"), new("ShowGrid", "false")]));
        var reopened = ReportDocument.Open(saved);

        var grid = Grid(reopened).Grid;
        Assert.Equal("Average", Assert.Single(grid.Measures).Function);
        Assert.False(grid.Options.ShowGrid);
        Assert.Equal(Grid(doc).Grid.Rows, grid.Rows);
        Assert.Equal(Grid(doc).Grid.Columns, grid.Columns);

        var column = Property(reopened, "ColumnFields");
        string other = column.Choices!.Select(c => c.Value).First(v => v != column.Value);
        var moved = ReportDocument.Open(reopened.SetObjectFormat(new(Target(reopened), [new("ColumnFields", other)])));
        Assert.Equal(other, Assert.Single(Grid(moved).Grid.Columns).Field);
        Assert.Equal("Average", Assert.Single(Grid(moved).Grid.Measures).Function);
    }

    public static TheoryData<string, string> Unsupported => new()
    {
        { "percentile", "summary operation" },
        { "rank", "summary operation" },
        { "color", "colors or sizes" },
        { "sorting", "sorting or grouping" },
        { "style", "style settings" },
        { "cell", "cell settings" }
    };

    [Theory]
    [MemberData(nameof(Unsupported))]
    public void UnsupportedCrossTabIsReportedAndLeftOutWhole(string variant, string reason)
    {
        var archive = new CrossTabArchive
        {
            Operation = variant switch { "percentile" => 14, "rank" => 15, _ => 0 },
            LevelColor = variant == "color" ? 255 : -1,
            SortOption = variant == "sorting" ? (byte)1 : (byte)0,
            Style = variant == "style" ? 1 : 0,
            CellFlag = variant == "cell" ? (byte)1 : (byte)0
        };

        var result = Upgrade(archive);

        var loss = Assert.Single(result.Losses, l => l.Message.Contains("ross-tab"));
        Assert.Contains(reason, loss.Message);
        var doc = ReportDocument.Open(result.Bytes);
        Assert.DoesNotContain(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.CrossTab != null);
    }

    [Theory]
    [InlineData("{Orders.Amount} / 2")]
    [InlineData("5")]
    [InlineData("5 // {Orders.Amount}")]
    [InlineData("5 // Details.AmountTax")]
    [InlineData("{Orders.Amount} * 2 // was {OldOrders.Amount}")]
    [InlineData("5 // OldOrders.Amount then {Orders.Amount}")]
    public void AGridBindsToItsOwnTableWhenAnotherTableOnlyDeclaresTheColumns(string expression)
    {
        var result = Upgrade(new() { JoinedField = "Amount", FormulaExpression = expression });
        Assert.Empty(result.Losses);
        using var input = new MemoryStream(result.Bytes);
        var report = RptParser.Parse(input).Report!;
        PrintScripts.Configure(report, ReportDocument.Open(result.Bytes).Layout, savedRows: false);
        foreach (var name in new[] { "Region", "Ordered", "Amount" })
            Assert.Equal("Orders", Assert.Single(report.Fields.OfType<DatabaseField>(), f => f.ColumnName == name).TableName);
    }

    [Theory]
    [InlineData("Amount", "5 // {Details.Amount}")]
    [InlineData("Amount", "5 // OtherDetails.Amount")]
    [InlineData(null, "5 // OtherDetails.Amount")]
    [InlineData("Amount", "5 // {Order Details.Amount Due}")]
    [InlineData("Amount", "{Orders.Amount} // {Details.Amount}")]
    [InlineData("Amount", "{Orders.Amount} // {Details .Amount}")]
    [InlineData("Amount", "{Orders.Amount} // {Details.Amount }")]
    public void AFormulaCommentCannotRedirectAStoredGridMeasure(string? joinedField, string expression)
    {
        var result = Upgrade(new() { JoinedField = joinedField, FormulaExpression = expression });
        Assert.Contains("more than one table", Assert.Single(result.Losses, l => l.Kind == "Cross-tab").Message);
        Assert.DoesNotContain(ReportDocument.Open(result.Bytes).Layout.Sections.SelectMany(s => s.Objects), o => o.CrossTab != null);
    }

    [Fact]
    public void AFormulaWhoseNameClashesWithAColumnPreventsAnUnsafeGrid()
    {
        var result = Upgrade(new() { FormulaName = "Amount" });
        Assert.Contains("formula and a column", Assert.Single(result.Losses, l => l.Kind == "Cross-tab").Message);
        Assert.DoesNotContain(ReportDocument.Open(result.Bytes).Layout.Sections.SelectMany(s => s.Objects), o => o.CrossTab != null);
    }

    [Theory]
    [InlineData("Region")]
    [InlineData("Amount")]
    public void AJoinedDetailFieldCannotReplaceAnAxisOrMeasure(string field)
    {
        var result = Upgrade(new() { JoinedField = field, DetailField = true });
        Assert.Contains("more than one table", Assert.Single(result.Losses, l => l.Kind == "Cross-tab").Message);
        var objects = ReportDocument.Open(result.Bytes).Layout.Sections.SelectMany(s => s.Objects).ToArray();
        Assert.DoesNotContain(objects, o => o.CrossTab != null);
        Assert.Contains(objects, o => o.Kind == "Field");
    }

    [Fact]
    public void ConversionLeavesTheOriginalBytesAlone()
    {
        var original = new CrossTabArchive().Report();
        var copy = original.ToArray();
        LegacyConverter.Convert(original, LegacyConvertMode.Upgrade);
        Assert.Equal(copy, original);
    }

    // An invented Crystal 8.5 report with one cross-tab in its report footer,
    // written record by record. As in saved reports, the grid is first written
    // where its summary names it, and brings its footer section with it.
    private sealed class CrossTabArchive
    {
        internal const int GridLeft = 240, GridTop = 120, GridWidth = 4200, GridHeight = 1280;

        internal int Operation { get; init; }
        internal int TotalWidth { get; init; } = 1300;
        internal bool DetailField { get; init; }
        internal string? JoinedField { get; init; }
        internal string FormulaName { get; init; } = "Half";
        internal string FormulaExpression { get; init; } = "{Orders.Amount} / 2";
        internal int LevelColor { get; init; } = -1;
        internal byte SortOption { get; init; }
        internal int Style { get; init; }
        internal byte CellFlag { get; init; }

        private readonly Dictionary<string, int> classes = [];
        private readonly Dictionary<string, int> ids = [];
        private readonly List<int> sections = [];
        private readonly MemoryStream data = new();
        private BinaryWriter writer = null!;
        private int next = 1;

        private void Word(int value) => writer.Write((ushort)value);
        private void Int(int value) => writer.Write(value);
        private void Byte(byte value) => writer.Write(value);
        private void Zero(int count) => writer.Write(new byte[count]);
        private void Version(int v = 0) => Word(0x500 + v);
        private void Text(string value)
        {
            Byte((byte)value.Length);
            writer.Write(Encoding.ASCII.GetBytes(value));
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
            Version(1);
            Word(5);
            Zero(5);
            Begin("RDReportDefinition", "report", 1);
            Zero(6);
            Version(1);
            Zero(18);
            Int(1);
            Begin("DefaultPrinter", "printer");
            Word(0);
            Version();
            Begin("FontManager");
            Ref("printer");
            Int(1);
            Begin("TypeFace", "face");
            Text("Arial");
            Word(32); Word(2); Int(0);
            Int(1);
            Begin("LogicalFont");
            Ref("face");
            Zero(6); Word(400); Word(10);
            Begin("RDPaigeManager");
            Ref("report");
            Fields();
            Version();
            for (int i = 0; i < 4; i++) Int(360);
            Int(0); // sorts
            Int(0);
            Int(3);
            Pair("Page", 1);
            Ref("Report");
            Pair("Detail", 4);
            Version(1); Word(1);
            Begin("RDHorizontalRulerDefinition");
            Int(0);
            Version();
            Ref("report");
            Int(sections.Count);
            foreach (int id in sections) Word(id);
            Int(0);
            Int(1); Ref("grid");
            Int(-1); Int(-1); Word(0);
            Begin("RDReportFormulaInterface");
            Ref("report"); Ref("fields");
            Version();
            Begin("FLFormulaVariableManager");
            Int(0);
            Version();
            Zero(22);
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
            void Column(string id, string name, int type, int width, string table = "Orders")
            {
                Definition("Database", id, name, type, width);
                string column = table + "." + name;
                Version(); Word(0x1008); Word(column.Length + 1);
                writer.Write(Encoding.ASCII.GetBytes(column));
                Byte(0);
            }
            void Formula(string id, string name, string expression, int use)
            {
                Definition("Formula", id, name, use == 0 ? 6 : 8, use == 0 ? 8 : 2);
                Text(expression);
                Word(use);
                Zero(12);
                Int(0);
                Version();
            }

            Int(JoinedField == null ? 3 : 4);
            if (JoinedField == "Region") Column("joined", "Region", 11, 11, "Details");
            if (JoinedField == "Amount") Column("joined", "Amount", 6, 8, "Details");
            Column("ordered", "Ordered", 9, 4);
            Column("region", "Region", 11, 11);
            Column("amount", "Amount", 6, 8);
            Int(1);
            Formula("half", FormulaName, FormulaExpression, 0);
            Int(0); // special fields
            Int(1);
            Definition("Summary", "total", "", 6, 8);
            Word(0);
            CrossTab();
            Ref("amount");
            Word(Operation);
            Zero(2);
            Int(2);
            Ref("rowName");
            Ref("columnName");
            Int(0); // parameters
            Formula("record", "Record Selection", "", 1);
            Formula("condition", "Group Selection", "", 2);
            Formula("find", "Record Search", "", 3);
            Formula("findGroup", "Group Search", "", 4);
        }

        private void CrossTab()
        {
            Object("RDCrossTabObject", "grid", GridLeft, GridTop, GridWidth, GridHeight, text: false,
                section: () => Pair("Report", 2));

            // Stored options and default column width and row height.
            Word(1); Word(1); Int(Style); Int(426); Int(1404); Int(100); Int(100);

            // Row and column 0 are the grand totals, 1 is the field.
            Int(4);
            foreach (var (name, x, y) in new[] { ("c00", 2800, 800), ("c01", 1400, 800), ("c10", 2800, 400), ("c11", 1400, 400) })
                Cell(name, x, y);

            Int(2);
            Level("RDCrossTabRow", ["c00", "c01"], null, "");
            Level("RDCrossTabRow", ["c10", "c11"], ("rowHeading", "ordered", "rowName", 2), "");
            Int(2);
            Level("RDCrossTabColumn", ["c00", "c10"], null, "");
            Level("RDCrossTabColumn", ["c01", "c11"], ("columnHeading", "region", "columnName", 1), "");
        }

        private void Cell(string name, int x, int y)
        {
            Begin("RDCrossTabCell", name);
            Int(100); Int(100); Word(0); Int(x); Int(y); Int(x == 2800 ? TotalWidth : 1300); Int(230);
            Version();
            Zero(8); Byte(1); Byte(CellFlag); Byte(1); Byte(0); Byte(1); Zero(3);
            CellField(name + " value", "total", x, y);
            Ref("grid");
        }

        private void Level(string type, string[] cells, (string Heading, string Field, string Name, int Axis)? field,
            string suffix)
        {
            string key = type + (field == null ? " total" : " field") + suffix;
            Begin(type);
            Int(LevelColor); Int(1300); Int(230); Int(0); Int(0);
            Int(cells.Length);
            foreach (string cell in cells) Ref(cell);
            if (field is { } heading) CellField(heading.Heading, heading.Field, 100, 400);
            else Word(0);
            Version();
            if (field is { } axis) Ref(axis.Field);
            else Word(0);
            Byte(field != null ? SortOption : (byte)0); Zero(9);
            Text("Others"); Zero(4); Text("Others");
            if (field is { } group)
            {
                Definition("GroupName", group.Name, "", 11, 255);
                Int(group.Axis); Text("");
            }
            else Word(0);
            Zero(2);
            CellLabel(key + " label", "Total");
            Ref("grid");
        }

        private void CellField(string name, string field, int x, int y)
        {
            Object("RDFieldObjectInCrossTab", name, x, y, 1300, 230, text: false);
            Ref(field);
            Font();
            Format();
            Version();
            Ref("grid");
        }

        private void CellLabel(string name, string text)
        {
            Object("RDTextObjectInCrossTab", name, 100, 800, 1200, 230, text: true);
            Int(1);
            Begin("RDParagraph", name + " paragraph");
            Ref(name); Int(1);
            Begin("RDTextElement");
            Ref(name + " paragraph"); Font();
            Version(); Text(text);
            Zero(16); Word(1); Word(1); Zero(6);
            Version();
            Ref("grid");
        }

        // The first object in a section not yet written brings it along.
        private void Object(string type, string name, int x, int y, int width, int height, bool text,
            Action? section = null)
        {
            Begin(type, name);
            Begin("RDSectionContainerRef");
            if (section != null) section();
            else Ref("ReportFooterSection");
            Int(x); Int(y); Int(0); Int(0);
            Int(width); Int(height); Zero(16);
            Begin("RDReportObjectFormat");
            Version(); Word(1); Word(text ? 0 : 1); Word(6); Word(1); Word(0); Word(0);
            Version(); Zero(12);
            Begin("RDAdornmentType");
            Zero(18); Int(-1); Int(20); Word(1); Word(1); Word(0); Version(); Zero(22);
            Version(text ? 1 : 0);
        }

        // A report pair met through the grid starts at its footer: that area,
        // then the pair, then the header area inside the pair.
        private void Pair(string name, int kind)
        {
            if (name == "Report")
            {
                Section("ReportFooterSection", "ReportB", kind, false, () =>
                {
                    Begin("RDReportAreaPair", "Report");
                    Ref("report"); Version(); Word(kind); Word(0);
                    Section("ReportHeaderSection", "ReportA", kind, true, () => Ref("Report"), () => Int(0));
                    Ref("ReportB");
                    Version();
                }, () => { Int(1); Ref("grid"); });
                return;
            }
            Begin("RD" + name + (kind == 4 ? "Area" : "AreaPair"), name);
            Ref("report"); Version(); Word(kind); Word(0);
            if (kind == 4)
            {
                Section("DetailSection", "DetailA", kind, true, () => Ref(name), () =>
                {
                    if (!DetailField) { Int(0); return; }
                    Int(1);
                    Object("RDFieldObject", "detail region", 120, 20, 1800, 230, text: false,
                        section: () => Ref("DetailSection"));
                    Ref(JoinedField == null ? "region" : "joined");
                    Font();
                    Format();
                });
                Area("DetailB", kind, false, () => Ref(name));
                Int(0); Int(0);
                return;
            }
            Section("PageHeaderSection", "PageA", kind, true, () => Ref(name), () => Int(0));
            Section("PageFooterSection", "PageB", kind, false, () => Ref(name), () => Int(0));
            Version();
        }

        private void BandFormat(int kind, bool header, bool section)
        {
            Version(1); Word(kind);
            Word(header ? 1 : 0); Word(section ? 1 : 0); Word(1); Word(1);
            Word(0); Word(0); Word(section ? 1 : 0); Word(0); Word(0); Word(0); Word(0);
            Int(-1); Word(1); Version(); Zero(20);
        }

        private void Area(string label, int kind, bool header, Action pair)
        {
            Begin("RDArea", label);
            Version(); BandFormat(kind, header, false);
            pair(); Version(); Word(kind); Word(0); Version(); Word(header ? 1 : 0);
        }

        // A section is written inside its area the first time either is named.
        // The grid's footer is named by the grid itself, so its section comes first.
        private void Section(string section, string area, int kind, bool header, Action pair, Action objects)
        {
            if (section == "ReportFooterSection")
            {
                Begin("RD" + section, section);
                sections.Add(ids[section]);
                Area(area, kind, header, pair);
                Int(1); Ref(section); Zero(4);
                Body(kind, header, objects);
                return;
            }
            Area(area, kind, header, pair);
            Int(1);
            Begin("RD" + section, section);
            sections.Add(ids[section]);
            Ref(area);
            Body(kind, header, objects);
            Zero(4);
        }

        private void Body(int kind, bool header, Action objects)
        {
            Version(); Word(kind); Word(0);
            Version(); Word(header ? 1 : 0); Version(); Word(0);
            Int(1600);
            Word(0); Version(); BandFormat(kind, header, true);
            objects();
            Version();
        }

        private void Font()
        {
            Begin("RDFontColour");
            Version(1); Text("Arial"); Word(0); Byte(34); Int(0);
            Int(200); Int(15); Int(0); Int(400); Int(0); Version(); Word(0);
        }

        private void Format()
        {
            Begin("RDFieldFormat");
            for (int i = 0; i < 4; i++) Version();
            Word(0); Word(1); Zero(26);
            Text(","); Text("."); Text("$");
            Zero(52);
            Text(","); Text("."); Text("$");
            Zero(56);
            Text("/"); Text("/"); Text(""); Zero(34);
            Text(" AM"); Text(" PM"); Text(":"); Text(":"); Zero(26);
            Text("  "); Zero(38);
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
            void Name(int tag, string value) => Tag(tag, Encoding.ASCII.GetBytes(value + '\0'));
            void Column(string name, ushort type, ushort size, ushort offset)
            {
                Name(8, name); Words(9, type, size, 1, 0, 1, size, offset, size, 0);
                Words(0x3c, 0, 0, 0, 0, 0, 0, 0, 0, 1);
            }
            Tag(0x44, [5, 0, 0, 0, (byte)'b']); Tag(0, [0, 0, 1, 0, 0, 0, (byte)'T']);
            void Table(string name)
            {
                Name(6, "pdsodbc.dll"); Name(4, "sample." + name); Tag(5, [0]); Name(0x11, name);
                Words(0x12, 1, 23, 0, 1, 0, 1);
                Words(0x39, 0);
                Name(0x19, "ODBC - Store"); Name(0x1a, "Store"); Name(0x1b, "Sample");
                Name(0x1c, "Reader"); Tag(0x21, [0]); Name(0x22, name); Words(7, 3);
                Column("Ordered", 9, 4, 0);
                Column("Region", 11, 11, 4);
                Column("Amount", 6, 8, 15);
                Words(0x2a, 0); Words(10, 0);
                Words(0x2f, 0);
            }
            Tag(0x23, new byte[12]); Words(3, JoinedField == null ? (ushort)1 : (ushort)2, 0);
            if (JoinedField != null) Table("Details");
            Table("Orders");
            if (JoinedField == null) Words(13, 0);
            else
            {
                Words(13, 1);
                Name(14, "Orders"); Words(0x13, 1); Name(15, "Ordered"); Name(14, "Details");
                Words(0x10, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 3, 0);
            }
            Tag(0x36, new byte[90]);
            return stream.ToArray();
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
                Store("Contents SS 1282l", new byte[12]);
                Store("Contents SS 1292l", [0, 0]);
                Store("Database (TLV)", Database());
                storage.ModifiedTime = DateTime.FromFileTimeUtc(0);
            }
            return file.ToArray();
        }
    }
}
