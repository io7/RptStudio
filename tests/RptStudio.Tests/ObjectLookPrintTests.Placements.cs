using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

// A field that is placed twice in one row of Details. The converter writes both cells by the field's
// name, with the format of the first placement.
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
        var plain = (await Names(report, "Al", "Bo")).OrderBy(l => l.Y).ThenBy(l => l.X).ToArray();
        Assert.Equal(["Al", "Al", "Bo", "Bo"], plain.Select(l => l.Text));
        report = Format(report, name, new PropertyEdit("VerticalAlignment", Syntax: "Crystal",
            Formula: (atPrint ? "WhilePrintingRecords; NumberVar seen; seen := 1; " : "") + "If {customer.name} = \"Bo\" Then crBottomAligned Else crTopAligned"));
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

    // The converter lets no line break in a cell whose field cannot grow.
    [Theory]
    [InlineData(First)]
    [InlineData(Second)]
    public async Task OnlyThePlacementThatGrowsBreaksItsLines(string turned)
    {
        byte[] report = Twice();
        foreach (string name in new[] { First, Second }) report = Format(report, name, new PropertyEdit("CanGrow", "true"));
        const string text = "Several long words that need more than one line in both places";
        var rows = System.Text.Json.JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["customer.name"] = text, ["customer.tier"] = "A",
            ["customer.account_code"] = "C1", ["customer.credit_limit"] = 2, ["customer.customer_id"] = 1 } } });
        double left = (await Names(report, "Al")).OrderBy(l => l.X).ElementAt(turned == First ? 1 : 0).X;
        async Task<string[]> Upright() => Lines(await PrintAsync(report, rows)).Where(l => l.Degrees == 0 && Math.Abs(l.X - left) < 3 && text.Contains(l.Text)).Select(l => l.Text).ToArray();
        string[] whole = await Upright();
        Assert.True(whole.Length > 1);
        report = Format(report, turned, new PropertyEdit("Rotation", "90"));
        Assert.Equal(whole, await Upright());
    }
}
