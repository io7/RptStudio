using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

// SP40 prints a number at the default alignment at the right of its field, a print-time value as
// much as a database one: a WhilePrintingRecords group counter in a 1.25 inch group footer field
// that starts at x 36 prints at x 108.5 to 125.9. Text at the default alignment stays at the left.
public sealed class PrintTimeValueAlignmentTests
{
    private const string Counter = "WhilePrintingRecords; NumberVar pv; pv := pv + 1; pv";

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    // GroupDrawings with the formula in a field at the left of the group footer, as wide as the probe's.
    private static byte[] Report(string type, string source, string alignment, string? alignmentFormula = null)
    {
        var doc = ReportDocument.Open(ReportDocument.Open(Fixture("GroupDrawings.rpt")).SetScript(new("", "PrintCounter", "Crystal", type, source)));
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith("Group footer", StringComparison.Ordinal));
        doc = ReportDocument.Open(doc.InsertControl(new("", footer, "Field", "PrintCounterField", new(0, 0, 1800, 240))
            { BindingKind = "Formula", Binding = "@PrintCounter" }));
        var field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "PrintCounterField");
        return doc.SetObjectFormat(new(new("", field.FormatIndex!.Value),
            [new("Alignment", alignment, alignmentFormula, alignmentFormula == null ? null : "Crystal")]));
    }

    // The left and right edges of every printed counter value: one digit and two decimals, which
    // nothing else in the report prints.
    private static async Task<(double Left, double Right)[]> Edges(byte[] report)
    {
        using var rows = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        var result = await PrintedReport.RenderAsync(report, rows.RootElement);
        Assert.True(result.Warnings.Count == 0, string.Join(" | ", result.Warnings));
        using var pdf = PdfDocument.Open(result.Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).Where(w => Regex.IsMatch(w.Text, @"^\d[.,]00$")).ToArray();
        Assert.True(words.Length >= 2, $"{words.Length} counter values printed");
        return words.Select(w => (w.BoundingBox.Left, w.BoundingBox.Right)).ToArray();
    }

    private static void SameEdge((double Left, double Right)[] actual, (double Left, double Right)[] expected,
        Func<(double Left, double Right), double> edge)
    {
        Assert.Equal(expected.Length, actual.Length);
        Assert.All(actual.Zip(expected), pair => Assert.Equal(edge(pair.Second), edge(pair.First), 1));
    }

    [Fact]
    public async Task APrintTimeNumberAtTheDefaultAlignmentPrintsWhereRightAlignmentPutsIt()
    {
        var edges = await Task.WhenAll(new[] { "0", "3", "1" }.Select(a => Edges(Report("Number", Counter, a))));
        var (byDefault, right, left) = (edges[0], edges[1], edges[2]);
        SameEdge(byDefault, right, e => e.Right);
        Assert.All(byDefault.Zip(left), pair => Assert.True(pair.First.Left > pair.Second.Left + 10,
            $"the default-aligned number starts at x {pair.First.Left:0.0}, the left-aligned one at x {pair.Second.Left:0.0}"));
    }

    // An alignment formula places the number as the same fixed alignment does; one that answers
    // the default puts it at the right.
    [Theory]
    [InlineData("crLeftAligned", "1")]
    [InlineData("crCenteredHorizontally", "2")]
    [InlineData("crDefaultHorAligned", "3")]
    public async Task AnAlignmentFormulaPlacesAPrintTimeNumberAsTheFixedAlignmentDoes(string formula, string sameAs)
    {
        var byFormula = await Edges(Report("Number", Counter, "0", formula));
        var byField = await Edges(Report("Number", Counter, sameAs));
        SameEdge(byFormula, byField, e => e.Left);
    }

    [Fact]
    public async Task APrintTimeTextAtTheDefaultAlignmentStaysAtTheLeft()
    {
        const string text = "WhilePrintingRecords; NumberVar pv; pv := pv - 1; ToText(-pv, 2)";
        var byDefault = await Edges(Report("String", text, "0"));
        var left = await Edges(Report("String", text, "1"));
        SameEdge(byDefault, left, e => e.Left);
    }
}
