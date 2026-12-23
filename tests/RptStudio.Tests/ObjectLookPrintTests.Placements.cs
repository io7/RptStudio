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
    private static byte[] TwiceFormula()
    {
        byte[] report = ReportDocument.Open(Fixture("BasicSyntax.rpt")).SetScript(new("", "Both", "Crystal", "String", "{customer.name}"));
        var layout = ReportDocument.Open(report).Layout;
        var details = layout.Sections.Single(s => s.Name == "Details");
        int band = layout.Sections.ToList().IndexOf(details), left = details.Objects.Max(o => o.Bounds.Left + o.Bounds.Width) + 100;
        foreach (string name in new[] { "Formula1", "Formula2" })
        {
            report = ReportDocument.Open(report).InsertControl(new("", band, "Field", name, details.Objects[0].Bounds with { Left = left, Width = 1000 }) { Binding = "@Both", BindingKind = "Formula" });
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
