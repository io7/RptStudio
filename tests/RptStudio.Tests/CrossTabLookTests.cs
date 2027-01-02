using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace RptStudio.Tests;

// Text rotation and alignment in the cells of a cross-tab. No print of them by Crystal Reports is on file
// (unmeasured): a cell's text turns and moves inside its own object as text elsewhere does (ObjectLookPrintTests).
public sealed class CrossTabLookTests
{
    private static readonly object[][] Records = [["Ashby", "Q1", 100], ["Ashby", "Q2", 50], ["Brook", "Q2", 20], ["Cliff", "Q1", 200]];

    // The grid stands at the left margin (18 points) and the top one. Its caption column is 75 points wide, a value
    // column 70 and each row 22 points high. A text's object is 5 points inside its cell and 12 points high.
    private const double Edge = 18, Captions = 75, Column = 70, Row = 22, Inside = 5, High = 12, Baseline = 9;

    // Which object of the design holds each kind of cell, by its place there in twips, and the cells that it prints.
    private static readonly Dictionary<string, (string Kind, int Left, int Top, (int Column, int Row, string Text)[] Cells)> Roles = new()
    {
        ["column heading"] = ("Field", 1600, 100, [(0, -1, "Q1"), (1, -1, "Q2")]),
        ["column of totals"] = ("Text", 3000, 100, [(2, -1, "Total")]),
        ["row heading"] = ("Field", 100, 540, [(-1, 0, "Ashby"), (-1, 1, "Brook"), (-1, 2, "Cliff")]),
        ["row of totals"] = ("Text", 100, 980, [(-1, 3, "Total")]),
        ["value"] = ("Field", 1600, 540, [(0, 0, "100.00"), (1, 0, "50.00"), (0, 1, "0.00"), (1, 1, "20.00"), (0, 2, "200.00"), (1, 2, "0.00")]),
        ["row total"] = ("Field", 3000, 540, [(2, 0, "150.00"), (2, 1, "20.00"), (2, 2, "200.00")]),
        ["column total"] = ("Field", 1600, 980, [(0, 3, "300.00"), (1, 3, "70.00")]),
        ["grand total"] = ("Field", 3000, 980, [(2, 3, "370.00")])
    };
    public static TheoryData<string> RoleNames => new(Roles.Keys);

    private sealed record Run(int Page, string Text, int Degrees, double X, double Y, double EndX, double EndY);

    private static ReportDocument Insert(string[]? rows = null, string[]? columns = null, string section = "Report header")
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("Sales", [new("Region", TableColumnType.Text), new("City", TableColumnType.Text), new("Quarter", TableColumnType.Text), new("Amount", TableColumnType.Number)]));
        return ReportDocument.Open(doc.InsertCrossTab(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == section), "SalesGrid", 0, 0,
            rows ?? ["Sales.City"], columns ?? ["Sales.Quarter"], "Sales.Amount")));
    }

    private static LayoutObject Cell(ReportDocument doc, string role) => doc.Layout.Sections.SelectMany(s => s.Objects)
        .Last(o => o.GridId != null && o.Kind == Roles[role].Kind && o.Bounds.Left == Roles[role].Left && o.Bounds.Top == Roles[role].Top);

    private static ReportDocument Set(ReportDocument doc, string role, params PropertyEdit[] edits) =>
        ReportDocument.Open(doc.SetObjectFormat(new(new("", Cell(doc, role).FormatIndex!.Value), edits)));

    private static async Task<Run[]> Print(ReportDocument doc, IEnumerable<object[]>? records = null)
    {
        var data = JsonSerializer.SerializeToElement((records ?? Records).Select(r => new Dictionary<string, object> { ["Region"] = "East", ["City"] = r[0], ["Quarter"] = r[1], ["Amount"] = r[2] }));
        return await Print(doc.SaveDesign(new()), data);
    }

    private static async Task<Run[]> Print(byte[] report, JsonElement data)
    {
        var print = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var runs = new List<Run>();
        foreach (var page in pdf.GetPages())
        {
            Letter? last = null;
            foreach (var letter in page.Letters)
            {
                int degrees = letter.TextOrientation switch { TextOrientation.Rotate270 => 90, TextOrientation.Rotate90 => 270, _ => 0 };
                double x = letter.EndBaseLine.X, y = page.Height - letter.EndBaseLine.Y;
                if (last != null && Math.Abs(last.EndBaseLine.X - letter.StartBaseLine.X) + Math.Abs(last.EndBaseLine.Y - letter.StartBaseLine.Y) < 1)
                    runs[^1] = runs[^1] with { Text = runs[^1].Text + letter.Value, EndX = x, EndY = y };
                else runs.Add(new(page.Number, letter.Value, degrees, letter.StartBaseLine.X, page.Height - letter.StartBaseLine.Y, x, y));
                last = letter;
            }
        }
        return [.. runs.Select(r => r with { Text = r.Text.Trim() })];
    }

    private static (double Left, double Top, double Right) Object(int column, int row)
    {
        double left = Edge + (column < 0 ? 0 : Captions + column * Column) + Inside;
        return (left, Edge + (row + 1) * Row + Inside, left + (column < 0 ? Captions : Column) - 2 * Inside);
    }

    private static void Near(double expected, double actual) => Assert.InRange(actual, expected - 0.5, expected + 0.5);

    [Theory]
    [MemberData(nameof(RoleNames))]
    public async Task TheDesignerReceivesThePlacementOfEachCell(string role)
    {
        var doc = Set(Insert(), role, new("Rotation", "270"), new("VerticalAlignment", "8"));
        var cell = Cell(doc, role);
        byte[] json = await ObjectLookEditorTests.Inspect(doc.SaveDesign(new()));
        var layout = VisualStudio.EngineJson.Deserialize<VisualStudio.TemplateLayout>(json);
        var cells = layout.Sections.SelectMany(s => s.Objects).Where(o => o.GridId != null);
        var placed = Assert.Single(cells, o => o.Look != null);
        Assert.Equal(cell.FormatIndex, placed.FormatIndex);
        Assert.Equal(270, placed.Look!.Rotation);
        Assert.Equal("Bottom", placed.Look.VerticalAlignment);
    }

    // One object of the grid turns alone. The other cells of the same matrix box print as they did.
    [Theory]
    [MemberData(nameof(RoleNames))]
    public async Task EachKindOfCellTurnsAlone(string role)
    {
        var plain = await Print(Insert());
        Assert.All(plain, r => Assert.Equal(0, r.Degrees));
        foreach (int degrees in new[] { 90, 270 })
        {
            var runs = await Print(Set(Insert(), role, new PropertyEdit("Rotation", degrees.ToString())));
            var turned = runs.Where(r => r.Degrees != 0).ToArray();
            Assert.Equal(Roles[role].Cells.Length, turned.Length);
            foreach (var (column, row, text) in Roles[role].Cells)
            {
                var (left, top, right) = Object(column, row);
                bool number = char.IsAsciiDigit(text[0]);
                // Upwards, a line starts at the bottom and has its top at the left. A number ends where its object ends.
                var run = Assert.Single(turned, r => r.Text == text && Math.Abs(r.X - (degrees == 90 ? left + Baseline : right - Baseline)) < 0.5 &&
                    Math.Abs((number ? r.EndY : r.Y) - ((degrees == 90) == number ? top : top + High)) < 0.5);
                Assert.Equal(degrees, run.Degrees);
            }
            var others = plain.ToList();
            foreach (var (column, row, text) in Roles[role].Cells)
                Assert.Equal(1, others.RemoveAll(r => r.Text == text && r.X >= Object(column, row).Left - 1 && r.X < Object(column, row).Right && Math.Abs(r.Y - Object(column, row).Top - Baseline) < 1));
            Assert.Equal(others, runs.Where(r => r.Degrees == 0));
        }
    }

    // The text's own object is a little higher than its line, so centered and bottom text stand lower, by the same step twice.
    [Theory]
    [MemberData(nameof(RoleNames))]
    public async Task EachKindOfCellAlignsAlone(string role)
    {
        // A smaller font leaves more room in the object: 12 points less a line of 6 points.
        PropertyEdit small = new("FontSize", "6");
        var top = await Print(Set(Insert(), role, small));
        var middle = await Print(Set(Insert(), role, small, new("VerticalAlignment", "7")));
        var bottom = await Print(Set(Insert(), role, small, new("VerticalAlignment", "8")));
        Assert.Equal(top.Select(r => (r.Text, r.X)), bottom.Select(r => (r.Text, r.X)));
        int moved = 0;
        for (int i = 0; i < top.Length; i++)
        {
            double half = middle[i].Y - top[i].Y, whole = bottom[i].Y - top[i].Y;
            if (whole < 0.01) { Assert.Equal(top[i], middle[i]); continue; }
            moved++;
            Assert.InRange(whole, 4.5, 5.7);
            Assert.InRange(whole - 2 * half, -0.1, 0.1);
        }
        Assert.Equal(Roles[role].Cells.Length, moved);
    }

    // Turned text has its top at the side, so vertical alignment moves it across its cell.
    [Fact]
    public async Task ATurnedHeadingAlignsAcrossItsColumn()
    {
        var runs = await Print(Set(Insert(), "column heading", new("Rotation", "90"), new("VerticalAlignment", "8")));
        var heading = Assert.Single(runs, r => r.Text == "Q1");
        Assert.Equal(90, heading.Degrees);
        var (_, _, right) = Object(0, -1);
        Assert.InRange(right - heading.X, 1.5, 3.5);
        Near(Object(0, -1).Top + High, heading.Y);
    }

    [Fact]
    public async Task AFormulaAlignsEachValue()
    {
        var plain = await Print(Insert());
        var runs = await Print(Set(Insert(), "value", new("FontSize", "6"), new("VerticalAlignment", Formula: "If CurrentFieldValue > 60 Then crBottomAligned Else crTopAligned", Syntax: "Crystal")));
        var small = await Print(Set(Insert(), "value", new PropertyEdit("FontSize", "6")));
        Assert.Equal(["100.00", "200.00"], runs.Where((r, i) => r.Y - small[i].Y > 4).Select(r => r.Text));
        Assert.Equal(plain.Length, runs.Length);
        Assert.Equal(2, runs.Where((r, i) => r != small[i]).Count());
    }

    private static bool IsAt(Run run, (int Column, int Row, string Text) cell)
    {
        var (left, top, right) = Object(cell.Column, cell.Row);
        return run.Text == cell.Text && run.X >= left - 1 && run.X < right && Math.Abs(run.Y - top - Baseline) < 1;
    }

    // Alignment codes as the file stores them: 1 left, 2 center and 3 right.
    private static void Aligned(Run run, int column, int row, string alignment)
    {
        var (left, _, right) = Object(column, row);
        if (alignment == "1") Near(left, run.X);
        else if (alignment == "2") Near((left + right) / 2, (run.X + run.EndX) / 2);
        else Near(right, run.EndX);
    }

    // The values and the totals share one matrix box. Each keeps the horizontal alignment of its own object.
    [Theory]
    [InlineData("value", "1")]
    [InlineData("value", "2")]
    [InlineData("row total", "1")]
    [InlineData("row total", "2")]
    [InlineData("column total", "1")]
    [InlineData("column total", "2")]
    [InlineData("grand total", "1")]
    [InlineData("grand total", "2")]
    public async Task EachKindOfSummaryAlignsHorizontallyAlone(string role, string alignment)
    {
        var plain = (await Print(Insert())).ToList();
        var runs = (await Print(Set(Insert(), role, new PropertyEdit("Alignment", alignment)))).ToList();
        foreach (var cell in Roles[role].Cells)
        {
            Aligned(Assert.Single(plain, r => IsAt(r, cell)), cell.Column, cell.Row, "3");
            Aligned(Assert.Single(runs, r => IsAt(r, cell)), cell.Column, cell.Row, alignment);
            plain.RemoveAll(r => IsAt(r, cell));
            runs.RemoveAll(r => IsAt(r, cell));
        }
        Assert.Equal(plain, runs);
    }

    // The default of a summary is the right of its cell. DefaultAttribute keeps the stored alignment.
    [Theory]
    [InlineData("0", "crCenteredHorizontally", "2")]
    [InlineData("1", "crRightAligned", "3")]
    [InlineData("1", "crDefaultHorAligned", "3")]
    [InlineData("2", "DefaultAttribute", "2")]
    public async Task AFormulaAlignsEachValueHorizontally(string stored, string otherwise, string expected)
    {
        var plain = (await Print(Insert())).ToList();
        var runs = (await Print(Set(Insert(), "value", new PropertyEdit("Alignment", stored,
            $"If CurrentFieldValue > 60 Then crLeftAligned Else {otherwise}", "Crystal")))).ToList();
        foreach (var cell in Roles["value"].Cells)
        {
            Aligned(Assert.Single(runs, r => IsAt(r, cell)), cell.Column, cell.Row, cell.Text is "100.00" or "200.00" ? "1" : expected);
            plain.RemoveAll(r => IsAt(r, cell));
            runs.RemoveAll(r => IsAt(r, cell));
        }
        Assert.Equal(plain, runs);
    }

    private static PropertyEdit AlignWhen(string condition, string stored = "1", string aligned = "crRightAligned", string otherwise = "DefaultAttribute") =>
        new("Alignment", stored, $"If {condition} Then {aligned} Else {otherwise}", "Crystal");

    // The value of the group is the CurrentFieldValue of its heading. The captions and all numbers stay where they are.
    [Theory]
    [InlineData("row heading", "Brook", "1", "crRightAligned", "DefaultAttribute", "3", "1")]
    [InlineData("column heading", "Q2", "1", "crRightAligned", "DefaultAttribute", "3", "1")]
    [InlineData("row heading", "Brook", "3", "crLeftAligned", "crCenteredHorizontally", "1", "2")]
    [InlineData("column heading", "Q2", "3", "crLeftAligned", "crCenteredHorizontally", "1", "2")]
    // Unlike a number, a text with the default alignment prints at the left.
    [InlineData("row heading", "Brook", "2", "crDefaultHorAligned", "crRightAligned", "1", "3")]
    // The result has no alignment, so the stored one stays.
    [InlineData("row heading", "Brook", "3", "9", "crLeftAligned", "3", "1")]
    public async Task AFormulaAlignsEachHeading(string role, string text, string stored, string aligned, string otherwise, string expected, string others)
    {
        var plain = (await Print(Insert())).ToList();
        var runs = (await Print(Set(Insert(), role, AlignWhen($"CurrentFieldValue = \"{text}\"", stored, aligned, otherwise)))).ToList();
        foreach (var cell in Roles[role].Cells)
        {
            Aligned(Assert.Single(runs, r => IsAt(r, cell)), cell.Column, cell.Row, cell.Text == text ? expected : others);
            plain.RemoveAll(r => IsAt(r, cell));
            runs.RemoveAll(r => IsAt(r, cell));
        }
        Assert.Equal(plain, runs);
    }

    // Formulas on both headings and on the totals beside them, with a stored alignment on the values.
    [Fact]
    public async Task HeadingsAndTotalsEachFollowTheirOwnFormula()
    {
        var doc = Set(Insert(), "row heading", AlignWhen("CurrentFieldValue = \"Brook\""));
        doc = Set(doc, "column heading", AlignWhen("CurrentFieldValue = \"Q1\""));
        doc = Set(doc, "row total", AlignWhen("CurrentFieldValue > 160", "3", "crLeftAligned"));
        doc = Set(doc, "column total", AlignWhen("CurrentFieldValue > 160", "3", "crLeftAligned"));
        doc = Set(doc, "value", new PropertyEdit("Alignment", "2"));
        var runs = await Print(doc);
        foreach (var (role, moved, aligned, otherwise) in new[]
        {
            ("row heading", "Brook", "3", "1"), ("column heading", "Q1", "3", "1"), ("row total", "200.00", "1", "3"),
            ("column total", "300.00", "1", "3"), ("value", "", "2", "2"), ("grand total", "", "3", "3"),
            ("row of totals", "", "1", "1"), ("column of totals", "", "1", "1")
        })
            foreach (var cell in Roles[role].Cells)
                Aligned(Assert.Single(runs, r => IsAt(r, cell)), cell.Column, cell.Row, cell.Text == moved ? aligned : otherwise);
    }

    // The formula belongs to one level. The captions of its subtotal and of the grand total keep their place.
    [Theory]
    [InlineData(1, "East")]
    [InlineData(2, "Ashby", "Brook", "Cliff")]
    public async Task AFormulaAlignsTheHeadingsOfItsOwnLevel(int level, params string[] texts)
    {
        var doc = Insert(["Sales.Region", "Sales.City"]);
        int index = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.GridId != null && o.Text == $"Row #{level} Name").FormatIndex!.Value;
        var plain = await Print(doc);
        var runs = await Print(ReportDocument.Open(doc.SetObjectFormat(new(new("", index), [AlignWhen("CurrentFieldValue <> \"\"")]))));
        Assert.Equal(plain.Length, runs.Length);
        var moved = runs.Where((r, i) => r != plain[i]).ToArray();
        Assert.Equal(texts, moved.Select(r => r.Text));
        Assert.All(moved, r => Near(Edge + level * Captions - Inside, r.EndX));
    }

    // A field in the formula has the value of the record that the section prints, as in the formulas of the values. No print
    // of a heading by Crystal Reports is on file (unmeasured).
    [Theory]
    [InlineData("Report header", false, "3")]
    [InlineData("Report header", true, "1")]
    [InlineData("Report footer", false, "1")]
    [InlineData("Report footer", true, "3")]
    public async Task AFieldInAHeadingFormulaReadsTheRecordOfTheSection(string section, bool reverse, string expected)
    {
        foreach (string role in new[] { "row heading", "column heading" })
        {
            var doc = Set(Insert(section: section), role, AlignWhen("{Sales.City} = \"Ashby\""));
            var runs = await Print(doc, reverse ? Enumerable.Reverse(Records) : Records);
            foreach (var (column, row, text) in Roles[role].Cells)
                Aligned(Assert.Single(runs, r => r.Text == text), column, row, expected);
        }
    }

    // The grid prints once for each currency. Only the headings in the footer of currency A move.
    [Fact]
    public async Task AHeadingFormulaInAGroupFooterReadsTheRecordOfThatGroup()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAgingGroupFooter.rpt")));
        int index = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.GridId != null && o.Text == "Row #1 Name").FormatIndex!.Value;
        var data = JsonSerializer.SerializeToElement(new[] { ("Current", "B", 1), ("Current", "A", 2), ("Late", "A", 3), ("Late", "B", 4) }.Select(r =>
            new Dictionary<string, object> { ["@AgingBucket"] = r.Item1, ["name"] = "East", ["currency_code"] = r.Item2, ["amount_net"] = 1, ["amount_gross"] = 1, ["invoice_id"] = r.Item3 }));
        async Task<Run[]> Headings(string condition) => [.. (await Print(doc.SetObjectFormat(new(new("", index), [AlignWhen(condition)])), data))
            .Where(r => r.Text is "Current" or "Late").OrderBy(r => r.Page).ThenBy(r => r.Y)];
        var left = await Headings("1 = 2");
        var runs = await Headings("{invoice.currency_code} = \"A\"");
        Assert.Equal(["Current", "Late", "Current", "Late"], runs.Select(r => r.Text));
        Assert.Equal([true, true, false, false], runs.Select((r, i) => r.EndX > left[i].EndX + 1));
        Near(runs[0].EndX, runs[1].EndX);
        Assert.Equal(left[2..], runs[2..]);
    }

    // The report engine gives a number without a value as NaN. The formula then has no result and the other headings keep theirs.
    [Fact]
    public async Task AFormulaAlignsNumberHeadingsBesideOneWithoutAValue()
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("Sales", [new("City", TableColumnType.Text), new("Year", TableColumnType.Integer), new("Amount", TableColumnType.Number)]));
        doc = ReportDocument.Open(doc.InsertCrossTab(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report header"), "SalesGrid", 0, 0, ["Sales.City"], ["Sales.Year"], "Sales.Amount")));
        int index = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.GridId != null && o.Text == "Column #1 Name").FormatIndex!.Value;
        var data = JsonSerializer.SerializeToElement(new int?[] { 2025, 2026, null }.Select(year => new Dictionary<string, object?> { ["City"] = "Ashby", ["Year"] = year, ["Amount"] = 5 }));
        async Task<Run[]> Years(string condition) => [.. (await Print(doc.SetObjectFormat(new(new("", index), [AlignWhen(condition)])), data)).Where(r => r.Text is "2,025.00" or "2,026.00").OrderBy(r => r.Text)];
        var left = await Years("1 = 2");
        var runs = await Years("CurrentFieldValue > 2025");
        Assert.Equal(["2,025.00", "2,026.00"], runs.Select(r => r.Text));
        Assert.Equal(left[0], runs[0]);
        Near(left[1].X + Column - 2 * Inside, runs[1].EndX);
    }

    // With one region its subtotal and the grand total print the same numbers, in rows of their own.
    [Fact]
    public async Task ASubtotalAlignsApartFromTheGrandTotal()
    {
        var doc = Insert(["Sales.Region", "Sales.City"]);
        int index = doc.Layout.Sections.SelectMany(s => s.Objects)
            .Single(o => o.GridId != null && o.Kind == "Field" && o.Bounds.Left == 3100 && o.Bounds.Top == 980).FormatIndex!.Value;
        var runs = await Print(ReportDocument.Open(doc.SetObjectFormat(new(new("", index), [new("Alignment", "1")]))));
        var totals = runs.Where(r => r.Text == "300.00").OrderBy(r => r.Y).ToArray();
        Assert.Equal(2, totals.Length);
        double left = Edge + 2 * Captions + Inside;
        Near(left, totals[0].X);
        Near(left + Column - 2 * Inside, totals[1].EndX);
        Near(Row, totals[1].Y - totals[0].Y);
    }

    // A grid with two row levels has a caption for the subtotal of each region and one for the grand total.
    [Theory]
    [InlineData(0, "Total")]
    [InlineData(1, "Total")]
    [InlineData(1, "East")]
    [InlineData(2, "Ashby", "Brook", "Cliff")]
    public async Task EachLevelHasItsOwnHeadingAndCaption(int level, params string[] texts)
    {
        var doc = Insert(["Sales.Region", "Sales.City"]);
        // The caption of the grand total starts where the grid does, the one of a region under the cities.
        int index = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.GridId != null && (texts[0] == "Total" ?
            o.Kind == "Text" && o.Bounds.Left == (level == 0 ? 100 : 1600) : o.Text == $"Row #{level} Name")).FormatIndex!.Value;
        var runs = await Print(ReportDocument.Open(doc.SetObjectFormat(new(new("", index), [new("Rotation", "90")]))));
        Assert.Equal(texts, runs.Where(r => r.Degrees == 90).Select(r => r.Text));
        // The subtotal stands in the row after the three cities, and the grand total in the one after that.
        if (texts[0] == "Total") Near(Edge + (level == 0 ? 5 : 4) * Row + Inside + High, Assert.Single(runs, r => r.Degrees == 90).Y);
    }

    // Columns that do not fit move to a second sheet after the cells are laid out. Their headings stay turned there.
    [Fact]
    public async Task TurnedHeadingsStayTurnedOnTheSecondSheet()
    {
        var records = Enumerable.Range(1, 12).Select(i => new object[] { "Ashby", $"C{i:00}", i });
        var runs = await Print(Set(Insert(), "column heading", new PropertyEdit("Rotation", "270")), records);
        var headings = runs.Where(r => r.Text.StartsWith('C')).ToArray();
        Assert.Equal(12, headings.Length);
        Assert.All(headings, h => Assert.Equal(270, h.Degrees));
        Assert.Equal([1, 2], headings.Select(h => h.Page).Distinct().Order());
    }
}
