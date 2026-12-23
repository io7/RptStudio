using Majorsilence.Crystal.Parser.Chunks;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Model.Fields;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

// A field that is placed twice in one row of Details. The converter writes both cells by the field's
// name, with the format of the first placement, so each placement needs a name of its own there.
public sealed partial class ObjectLookPrintTests
{
    private const string First = "DetName", Second = "Again";

    // The second placement stands right of the other fields, or right of the first one, which then reaches into it.
    private static byte[] Twice(bool overlap = false, int height = 0)
    {
        byte[] report = Fixture("BasicSyntax.rpt");
        var layout = ReportDocument.Open(report).Layout;
        var details = layout.Sections.Single(s => s.Name == "Details");
        var first = details.Objects.Single(o => o.Name == First).Bounds;
        int left = overlap ? first.Left + 400 : details.Objects.Max(o => o.Bounds.Left + o.Bounds.Width) + 100;
        if (height == 0) height = first.Height;
        report = ReportDocument.Open(report).InsertControl(new("", layout.Sections.ToList().IndexOf(details), "Field", Second, first with { Left = left, Width = 1200, Height = height })
            { Binding = details.Objects.Single(o => o.Name == First).Binding });
        return ReportDocument.Open(report).SaveDesign(new DesignChanges { Bounds = { [Placed(report, First).Id] = first with { Height = height } } });
    }

    // Two placements of a formula, right of the other fields.
    private static byte[] TwiceFormula() =>
        TwicePlaced(ReportDocument.Open(Fixture("BasicSyntax.rpt")).SetScript(new("", "Both", "Crystal", "String", "{customer.name}")), "@Both", "Formula", 0);

    private static byte[] TwicePlaced(byte[] report, string binding, string? kind, int height)
    {
        var layout = ReportDocument.Open(report).Layout;
        var details = layout.Sections.Single(s => s.Name == "Details");
        int band = layout.Sections.ToList().IndexOf(details), left = details.Objects.Max(o => o.Bounds.Left + o.Bounds.Width) + 100;
        var bounds = details.Objects[0].Bounds with { Width = 1000 };
        if (height > 0) bounds = bounds with { Height = height };
        foreach (string name in new[] { "Formula1", "Formula2" })
        {
            report = ReportDocument.Open(report).InsertControl(new("", band, "Field", name, bounds with { Left = left }) { Binding = binding, BindingKind = kind });
            left += 1100;
        }
        return report;
    }

    private static async Task<Line[]> Names(byte[] report, params string[] names)
    {
        var rows = names.Select((name, i) => new Dictionary<string, object> { ["customer.name"] = name, ["customer.tier"] = "A",
            ["customer.account_code"] = "C" + i, ["customer.credit_limit"] = 2, ["customer.customer_id"] = i + 1 }).ToArray();
        var pdf = await PrintAsync(report, System.Text.Json.JsonSerializer.SerializeToElement(new { rows }));
        var words = names.SelectMany(name => name.Split('\n')).ToHashSet();
        return Lines(pdf).Where(l => words.Contains(l.Text)).ToArray();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task EachPlacementInARowIsTurnedByItsOwnSetting(bool turnFirst, bool overlap)
    {
        byte[] report = Twice(overlap);
        var first = Placed(report, First).Bounds;
        var plain = (await Names(report, "Al")).OrderBy(l => l.X).ToArray();
        Assert.Equal(2, plain.Length);
        var names = await Names(Format(report, turnFirst ? First : Second, new PropertyEdit("Rotation", "270")), "Al");
        var (turned, upright) = (Assert.Single(names, l => l.Degrees == 270), Assert.Single(names, l => l.Degrees == 0));
        Assert.InRange(upright.X - plain[turnFirst ? 1 : 0].X, -0.1, 0.1);
        // The turned value stands at the right edge of its own object.
        double edge = turnFirst ? plain[0].X + first.Width / 20d : plain[1].X + 1200 / 20d;
        Assert.InRange(edge - turned.X, 5, 12);
    }

    [Theory]
    [InlineData(First, false)]
    [InlineData(First, true)]
    [InlineData(Second, false)]
    [InlineData(Second, true)]
    public async Task EachPlacementInARowHasItsOwnAlignmentFormula(string name, bool atPrint)
    {
        byte[] report = Twice(height: 480);
        static PropertyEdit Align(string other, bool atPrint) => new("VerticalAlignment", Syntax: "Crystal",
            Formula: (atPrint ? "WhilePrintingRecords; NumberVar seen; seen := 1; " : "") + $"If {{customer.name}} = \"Bo\" Then {other} Else crTopAligned");
        // The converter gives both cells one font until one of them has such a setting.
        var plain = (await Names(Format(report, name, Align("crTopAligned", atPrint)), "Al", "Bo")).OrderBy(l => l.Y).ThenBy(l => l.X).ToArray();
        Assert.Equal(["Al", "Al", "Bo", "Bo"], plain.Select(l => l.Text));
        report = Format(report, name, Align("crBottomAligned", atPrint));
        var lines = (await Names(report, "Al", "Bo")).OrderBy(l => l.Text).ThenBy(l => l.X).ToArray();
        int moved = name == First ? 2 : 3;
        for (int i = 0; i < 4; i++)
            Assert.InRange(lines[i].Y - plain[i].Y, i == moved ? 5 : -0.1, i == moved ? 20 : 0.1);
    }

    [Theory]
    [InlineData(First)]
    [InlineData(Second)]
    public async Task EachPlacementInARowKeepsItsLineLimit(string indented)
    {
        byte[] report = Twice();
        foreach (string name in new[] { First, Second }) report = Format(report, name, new("CanGrow", "true"), new("MaxLines", "2"));
        report = Format(report, indented, new PropertyEdit("FirstIndent", "100"));
        var lines = await Names(report, "one\ntwo\nthree");
        Assert.Equal(["one", "one", "two", "two"], lines.Select(l => l.Text).Order());
    }

    // A missing amount stays blank, and a formula, running total or record number keeps its value.
    [Theory]
    [InlineData("customer.credit_limit", null, false, true, 2)]
    [InlineData("customer.credit_limit", null, false, false, 2)]
    [InlineData("customer.credit_limit", null, true, true, 3)]
    [InlineData("@Double", "Formula", false, true, 3)]
    [InlineData("@Double", "Formula", false, false, 2)]
    [InlineData("@Double", "Formula", true, true, 3)]
    [InlineData("#credit_total", "Running total", false, true, 3)]
    [InlineData("Record Number", "Special", false, true, 3)]
    [InlineData("Print Date", "Special", false, true, 3)]
    [InlineData("Page Number", "Special", false, true, 3)]
    public async Task EachPlacementInARowPrintsTheValueOfTheField(string binding, string? kind, bool convertDatabaseNulls, bool convertOtherNulls, int rows)
    {
        byte[] report = Fixture("BasicSyntax.rpt");
        if (kind == "Formula") report = ReportDocument.Open(report).SetScript(new("", "Double", "Crystal", "Number", "{customer.credit_limit} * 2"));
        if (kind == "Running total") report = ReportDocument.Open(report).InsertRunningTotal(new("", binding[1..], "customer.credit_limit", "Sum"));
        // The report options hold the two null settings of Report Options.
        report = NativeReportFixture.ReplaceContents(TwicePlaced(report, binding, kind, 900), "", contents =>
        {
            var payload = ContentsCodec.Decode(contents);
            var options = TslvReader.ReadAll(payload).First(r => r.Tag == 352);
            // The file masks each byte of a record with the same value.
            int start = options.StreamOffset + 8, mask = payload[start] ^ options.Data[0];
            Assert.All(options.Data.Index(), b => Assert.Equal(b.Item, payload[start + b.Index] ^ mask));
            payload[start + 4] = (byte)((convertDatabaseNulls ? 1 : 0) ^ mask);
            payload[start + 28] = (byte)((convertOtherNulls ? 1 : 0) ^ mask);
            // A total can have the name of a column, which then gets another name in the print.
            foreach (string prefix in kind == "Running total" ? ["", "#"] : Array.Empty<string>())
                foreach (int at in NativeFieldPool.FindStrings(payload, prefix + "credit_total"))
                    for (int i = 0; i < "credit_total".Length; i++) payload[at + 4 + prefix.Length + i] ^= (byte)("credit_total"[i] ^ "credit_limit"[i]);
            return ContentsCodec.Encode(payload, contents);
        });
        if (kind == "Running total") Assert.Equal("#credit_limit", Placed(report, "Formula1").Binding);
        var data = Limits(21, null, 43);
        var plain = await InEachPlace(report, data);
        Assert.Equal(rows, plain.First.Length);
        Assert.Equal(plain.First.Select(l => l.Text), plain.Second.Select(l => l.Text));

        var turned = await InEachPlace(Format(report, "Formula2", new PropertyEdit("Rotation", "90")), data);
        Assert.Equal(plain.First.Select(l => (l.Text, 0)), turned.First.Select(l => (l.Text, l.Degrees)));
        Assert.Equal(plain.Second.Select(l => (l.Text, 90)), turned.Second.Select(l => (l.Text, l.Degrees)));
    }

    // The value of each placement on each row, from the top down.
    private static async Task<(Line[] First, Line[] Second)> InEachPlace(byte[] report, System.Text.Json.JsonElement data)
    {
        double margin = (await Names(Twice(), "Al")).Min(l => l.X) - Placed(Twice(), First).Bounds.Left / 20d - 4;
        double left = Placed(report, "Formula1").Bounds.Left / 20d + margin, right = Placed(report, "Formula2").Bounds.Left / 20d + margin;
        var lines = Lines(await PrintAsync(report, data)).Where(l => l.X > left && l.Text.Any(char.IsDigit)).OrderBy(l => l.Page).ThenBy(l => l.Y).ToArray();
        return (lines.Where(l => l.X < right).ToArray(), lines.Where(l => l.X >= right).ToArray());
    }

    private static System.Text.Json.JsonElement Limits(params double?[] limits) => System.Text.Json.JsonSerializer.SerializeToElement(new { rows = limits.Select((limit, i) => new Dictionary<string, object?>
        { ["customer.name"] = "N", ["customer.tier"] = "A", ["customer.account_code"] = "C", ["customer.credit_limit"] = limit, ["customer.customer_id"] = i + 1 }) });

    // A number format has the converter write a field that a formula hides, also for a report without rows.
    [Fact]
    public async Task ASuppressFormulaReadsTheValueOfItsOwnPlacement()
    {
        byte[] report = Format(TwicePlaced(Fixture("BasicSyntax.rpt"), "customer.credit_limit", null, 900), "Formula2", new("Rotation", "90"),
            new("DecimalPlaces", Syntax: "Crystal", Formula: "If CurrentFieldValue > 30 Then 1 Else 2"), new("Suppress", Syntax: "Crystal", Formula: "CurrentFieldValue > 50"));
        var (first, second) = await InEachPlace(report, Limits(21, 65, 43));
        Assert.Equal((3, 2), (first.Length, second.Length));
        Assert.All(second, l => Assert.Equal(90, l.Degrees));
        var (none, hidden) = await InEachPlace(report, Limits());
        Assert.Empty(none.Concat(hidden));
    }

    // A line break at the end takes no room, and a tab stops where Crystal's does.
    [Fact]
    public async Task ACopyOfAFormulaKeepsItsTabsAndItsLastLineBreak()
    {
        byte[] report = TwicePlaced(ReportDocument.Open(Fixture("BasicSyntax.rpt")).SetScript(new("", "Both", "Crystal", "String",
            "{customer.name} & Chr(9) & \"Local end\" & Chr(13) & Chr(10)")), "@Both", "Formula", 900);
        foreach (string name in new[] { "Formula1", "Formula2" }) report = Format(report, name, new PropertyEdit("VerticalAlignment", "8"));
        double left = Placed(report, "Formula1").Bounds.Left / 20d;
        var lines = Lines(await PrintAsync(report, System.Text.Json.JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object>
            { ["customer.name"] = "Al", ["customer.tier"] = "A", ["customer.account_code"] = "C", ["customer.credit_limit"] = 2, ["customer.customer_id"] = 1 } } })));
        var names = lines.Where(l => l.Text.StartsWith("Al", StringComparison.Ordinal) && l.X > left).OrderBy(l => l.X).ToArray();
        var ends = lines.Where(l => l.Text.EndsWith("end", StringComparison.Ordinal) && l.X > left).OrderBy(l => l.X).ToArray();
        Assert.Equal((2, 2), (names.Length, ends.Length));
        Assert.InRange(names[1].Y - names[0].Y, -0.1, 0.1);
        Assert.InRange(ends[1].EndX - names[1].X - (ends[0].EndX - names[0].X), -0.1, 0.1);
    }

    // The converter lets no line break in a cell whose field cannot grow.
    [Theory]
    [InlineData(First, Second)]
    [InlineData(Second, First)]
    [InlineData("Formula1", "Formula2")]
    [InlineData("Formula2", "Formula1")]
    public async Task OnlyThePlacementThatGrowsBreaksItsLines(string turned, string other)
    {
        byte[] report = turned.StartsWith("Formula", StringComparison.Ordinal) ? TwiceFormula() : Twice();
        foreach (string name in new[] { turned, other }) report = Format(report, name, new PropertyEdit("CanGrow", "true"));
        const string text = "Several long words that need more than one line in both places";
        var rows = System.Text.Json.JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["customer.name"] = text, ["customer.tier"] = "A",
            ["customer.account_code"] = "C1", ["customer.credit_limit"] = 2, ["customer.customer_id"] = 1 } } });
        double left = Placed(report, other).Bounds.Left / 20d + (await Names(report, "Al")).Min(l => l.X) - Placed(report, First).Bounds.Left / 20d;
        async Task<string[]> Upright() => Lines(await PrintAsync(report, rows)).Where(l => l.Degrees == 0 && Math.Abs(l.X - left) < 3 && text.Contains(l.Text)).Select(l => l.Text).ToArray();
        // The converter gives both cells one width and font until one of them has such a setting.
        byte[] both = report;
        report = Format(report, turned, new PropertyEdit("LeftIndent", "20"));
        string[] whole = await Upright();
        report = both;
        Assert.True(whole.Length > 1);
        report = Format(report, turned, new PropertyEdit("Rotation", "90"), new("FontSize", "14"));
        Assert.Equal(whole, await Upright());
    }
}
