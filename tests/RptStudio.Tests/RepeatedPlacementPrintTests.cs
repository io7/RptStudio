using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

// A simple row of Details has one table column per field name, so the second placement of a field printed with the
// settings of the first, and a parameter, which is no field of the data, printed nothing.
public sealed class RepeatedPlacementPrintTests
{
    private static ReportDocument Open(byte[] report) => ReportDocument.Open(report);
    private static readonly object[] Rows = [Row("A", 1.5, 30), Row("B", 2.25, 40)];
    private static Dictionary<string, object> Row(string city, double one, double two) => new() { ["sales.city"] = city, ["sales.one"] = one, ["sales.two"] = two };

    private static byte[] Report() => ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("one", TableColumnType.Number), new("two", TableColumnType.Number)]);

    private static byte[] Place(byte[] report, string binding, int left, string name, string section = "Details") => Open(report).InsertControl(
        new("", Open(report).Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith(section, StringComparison.Ordinal)), "Field", name, new(left, 0, 2000, 240))
        { Binding = binding, BindingKind = binding[0] switch { '@' => "Formula", '#' => "Running total", '?' => "Parameter", _ => PrintSpecialFields.IsName(binding) ? "Special" : null } });

    private static byte[] Format(byte[] report, string name, params PropertyEdit[] edits) => Open(report).SetObjectFormat(
        new(new("", Open(report).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value), edits));

    private static byte[] Parameter(byte[] report, ParameterDefinition definition) =>
        new NativeEdit(Open(report).Layout.Revision!, SetParameter: new("", "Create", Definition: definition)).Apply(Open(report));

    private sealed record Word(string Text, double X, double Y, string Color, double Size, string Font);

    private static async Task<Word[]> Print(byte[] report, object? parameters = null)
    {
        var printed = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new { rows = Rows, parameters = parameters ?? new { } }));
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        return pdf.GetPage(1).GetWords().Select(w =>
        {
            var (r, g, b) = w.Letters[0].Color.ToRGBValues();
            return new Word(w.Text, w.BoundingBox.Left, w.Letters[0].StartBaseLine.Y, FormattableString.Invariant($"{r * 255:F0},{g * 255:F0},{b * 255:F0}"), w.Letters[0].PointSize, w.FontName ?? "");
        }).OrderByDescending(w => w.Y).ThenBy(w => w.X).ToArray();
    }

    [Theory]
    [InlineData("String", "North", "\"North\"")]
    [InlineData("Number", "1234.5", "1234.5")]
    [InlineData("Currency", "1234.5", "1234.5")]
    [InlineData("Boolean", "True", "true")]
    [InlineData("Date", "2026-03-04", "\"2026-03-04\"")]
    [InlineData("Time", "13:05:06", "\"13:05:06\"")]
    [InlineData("DateTime", "2026-03-04 13:05:06", "\"2026-03-04 13:05:06\"")]
    public async Task AParameterPrintsInARowOfDetailsAsItDoesInTheReportHeader(string type, string stored, string answer)
    {
        byte[] report = Parameter(Report(), new() { Name = "Given value", Type = type, DefaultValue = stored, Values = [new(stored)] });
        report = Place(report, "?Given value", 0, "Head", "Report header");
        // Once, twice with a format of its own, and beside another field.
        byte[] details = Place(Place(Place(report, "?Given value", 0, "One"), "sales.one", 3000, "Number"), "?Given value", 6000, "Two");
        var words = await Print(Format(details, "Two", new PropertyEdit("FontColor", "#FF0000")), new Dictionary<string, object?> { ["Given value"] = JsonSerializer.Deserialize<JsonElement>(answer) });
        var lines = words.GroupBy(w => Math.Round(w.Y)).Select(g => g.ToArray()).ToArray();
        Assert.Equal(3, lines.Length);
        string head = string.Join(" ", lines[0].Select(w => w.Text));
        Assert.NotEmpty(head);
        foreach (var (line, number) in lines.Skip(1).Zip(["1.50", "2.25"]))
        {
            Assert.Equal($"{head} {number} {head}", string.Join(" ", line.Select(w => w.Text)));
            Assert.All(line, w => Assert.Equal(w.X > 300 ? "255,0,0" : "0,0,0", w.Color));
        }
    }

    [Fact]
    public async Task AParameterWithSeveralValuesPrintsTheFirstInDetails()
    {
        byte[] report = Place(Parameter(Report(), new() { Name = "Cities", Type = "String", AllowMultipleValues = true, DefaultValue = "North", Values = [new("North"), new("South")] }), "?Cities", 0, "One");
        Assert.Equal(["South", "South"], (await Print(report, new Dictionary<string, object> { ["Cities"] = new[] { "South", "North" } })).Select(w => w.Text));
    }

    [Fact]
    public async Task AParameterAloneInDetailsPrintsOnEveryRowInItsOwnColor()
    {
        byte[] report = Place(Parameter(Report(), new() { Name = "Limit", Type = "Number", DefaultValue = "1234.5", Values = [new("1234.5")] }), "?Limit", 0, "One");
        Assert.Equal([("1,234.50", "255,0,0"), ("1,234.50", "255,0,0")], (await Print(Format(report, "One", new PropertyEdit("FontColor", "#FF0000")), new { Limit = 1234.5 })).Select(w => (w.Text, w.Color)));
    }

    // Each placement has its own font, color and number format, whichever of the two is changed.
    [Theory]
    [InlineData("sales.one", false)]
    [InlineData("sales.one", true)]
    [InlineData("@Twice", false)]
    [InlineData("@Twice", true)]
    [InlineData("@Counter", false)]
    [InlineData("@Counter", true)]
    [InlineData("#Run", false)]
    [InlineData("#Run", true)]
    [InlineData("?Limit", false)]
    [InlineData("?Limit", true)]
    [InlineData("Record Number", false)]
    [InlineData("Record Number", true)]
    [InlineData("Page Number", false)]
    [InlineData("Page Number", true)]
    [InlineData("Report Title", false)]
    [InlineData("Report Title", true)]
    public async Task EachPlacementInARowPrintsWithItsOwnSettings(string binding, bool first)
    {
        byte[] report = Open(Report()).SetScript(new("", "Twice", "Crystal", "Number", "{sales.one} * 2"));
        report = Open(report).SetScript(new("", "Counter", "Crystal", "Number", "WhilePrintingRecords; NumberVar n; n := n + 1; n"));
        report = Parameter(report, new() { Name = "Limit", Type = "Number", DefaultValue = "7", Values = [new("7")] });
        report = Open(report).InsertRunningTotal(new("", "Run", "sales.one", "Sum"));
        report = Place(Place(Place(report, binding, 0, "One"), binding, 3000, "Two"), "sales.two", 6000, "Other");
        // The editor offers no number format for the other fields yet.
        bool decimals = binding is "sales.one" or "@Twice" or "@Counter";
        PropertyEdit[] edits = [new("FontColor", "#FF0000"), new("FontSize", "14"), .. decimals ? [new PropertyEdit("DecimalPlaces", "1")] : Array.Empty<PropertyEdit>()];
        var plain = await Print(report, new { Limit = 7 });
        var words = await Print(Format(report, first ? "One" : "Two", edits), new { Limit = 7 });

        (Word[] One, Word[] Two, Word[] Other) Split(Word[] all) => (all.Where(w => w.X < 145).ToArray(), all.Where(w => w.X is >= 145 and < 295).ToArray(), all.Where(w => w.X >= 295).ToArray());
        var (before, after) = (Split(plain), Split(words));
        Assert.Equal(before.Other.Select(w => (w.Text, w.Color, w.Size)), after.Other.Select(w => (w.Text, w.Color, w.Size)));
        Assert.Equal(2, after.Other.Length);
        var (changed, kept) = first ? (after.One, after.Two) : (after.Two, after.One);
        Assert.Equal((first ? before.Two : before.One).Select(w => (w.Text, w.Color, w.Size)), kept.Select(w => (w.Text, w.Color, w.Size)));
        Assert.All(changed, w => Assert.Equal("255,0,0", w.Color));
        if (binding == "Report Title") return;
        Assert.Equal(2, changed.Length);
        Assert.Equal(2, kept.Length);
        Assert.All(changed, w => Assert.True(w.Size > kept[0].Size, $"{w.Size} against {kept[0].Size}"));
        if (!decimals)
        {
            Assert.Equal(kept.Select(w => w.Text), changed.Select(w => w.Text));
            return;
        }
        // One decimal, of the same value.
        Assert.All(changed.Zip(kept), p => Assert.Matches(@"^\d+\.\d$", p.First.Text));
        Assert.All(changed.Zip(kept), p => Assert.Equal(double.Parse(p.Second.Text, System.Globalization.CultureInfo.InvariantCulture), double.Parse(p.First.Text, System.Globalization.CultureInfo.InvariantCulture), 0.06));
    }

    // The converter hides a repeated value by the cell's own setting too.
    [Fact]
    public async Task OnlyThePlacementWithSuppressHidesItsValue()
    {
        byte[] report = Place(Place(Report(), "sales.one", 0, "One"), "sales.one", 3000, "Two");
        report = Format(report, "Two", new PropertyEdit("Suppress", Syntax: "Crystal", Formula: "{sales.two} > 35"));
        Assert.Equal(["1.50", "1.50", "2.25"], (await Print(report)).Select(w => w.Text));
        report = Format(report, "One", new PropertyEdit("Suppress", "true"));
        var left = Assert.Single(await Print(report));
        Assert.Equal("1.50", left.Text);
        Assert.True(left.X > 145);
    }

    [Theory]
    [InlineData("Group header")]
    [InlineData("Group footer")]
    [InlineData("Report header")]
    [InlineData("Report footer")]
    [InlineData("Page header")]
    public async Task EachPlacementInAnotherSectionPrintsWithItsOwnSettings(string section)
    {
        byte[] report = Open(Report()).InsertGroup(new("", "sales.city", "Ascending"));
        report = Place(Place(Place(report, "sales.one", 0, "Below"), "sales.one", 0, "One", section), "sales.one", 3000, "Two", section);
        var words = await Print(Format(report, "Two", new PropertyEdit("FontColor", "#FF0000")));
        var red = words.Where(w => w.Color == "255,0,0").ToArray();
        Assert.NotEmpty(red);
        Assert.All(red, w => Assert.True(w.X > 145));
        Assert.All(words.Where(w => w.X > 145), w => Assert.Equal("255,0,0", w.Color));
    }
}
