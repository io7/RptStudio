using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

// A line or box keeps its style in its border record. Its Line or Box tab edits the pattern; the
// Border tab offers only what the print draws (ObjectFormatting.DrawingEntry).
public sealed class DrawingFormatSheetTests
{
    private static readonly string[] Edges = ["LeftLine", "RightLine", "TopLine", "BottomLine"];

    private static (ReportDocument Doc, byte[] Bytes) Drawings()
    {
        var bytes = ReportDocument.CreateBlank();
        foreach (var control in new NewControl[]
                 {
                     new("", 0, "Line", "Rule", new(200, 400, 3000, 0)),
                     new("", 0, "Box", "Frame", new(3600, 40, 1800, 500))
                 })
            bytes = ReportDocument.Open(bytes).InsertControl(control);
        return (ReportDocument.Open(bytes), bytes);
    }

    private static LayoutObject Named(ReportDocument doc, string name) =>
        doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);

    private static IEnumerable<IReadOnlyList<FormatProperty>> Sheets(ReportDocument doc, LayoutObject obj)
    {
        yield return doc.InspectFormat(new("", obj.FormatIndex!.Value)).Properties;
        yield return doc.InspectFormat(new("", obj.FormatIndex!.Value) { FormatDialog = true }).Properties;
    }

    [Fact]
    public void ALineOffersItsPatternOnceAndOnlyTheBorderRowsThatPrint()
    {
        var (doc, _) = Drawings();
        foreach (var sheet in Sheets(doc, Named(doc, "Rule")))
        {
            var keys = sheet.Select(p => p.Key).ToHashSet();
            Assert.Contains("StrokePattern", keys);
            Assert.DoesNotContain(keys, key => Edges.Contains(key));
            Assert.DoesNotContain("BackColor", keys);
            Assert.DoesNotContain("DropShadow", keys);
            Assert.DoesNotContain("DeltaX", keys);
            Assert.DoesNotContain("DeltaWidth", keys);
            var color = Assert.Single(sheet, p => p.Key == "BorderColor");
            Assert.Null(color.ResultType);
            Assert.NotNull(Assert.Single(sheet, p => p.Key == "Suppress").ResultType);
        }
    }

    [Fact]
    public void ABoxOffersItsColourFillAndShadowWithoutFormulas()
    {
        var (doc, _) = Drawings();
        foreach (var sheet in Sheets(doc, Named(doc, "Frame")))
        {
            Assert.DoesNotContain(sheet, p => Edges.Contains(p.Key));
            Assert.Contains(sheet, p => p.Key == "StrokePattern" && p.Input == "choice");
            foreach (string key in new[] { "BorderColor", "BackColor", "DropShadow" })
                Assert.Null(Assert.Single(sheet, p => p.Key == key).ResultType);
        }
    }

    [Theory]
    [InlineData("Rule", "BorderColor")]
    [InlineData("Frame", "BackColor")]
    [InlineData("Frame", "LeftLine")]
    public void AFormulaOrEdgeTheDrawingCannotPrintIsRefused(string name, string key)
    {
        var (doc, _) = Drawings();
        var target = new FormatTarget("", Named(doc, name).FormatIndex!.Value) { FormatDialog = true };
        PropertyEdit edit = key.EndsWith("Line", StringComparison.Ordinal) ? new(key, "0") : new(key, Formula: "255", Syntax: "Crystal");
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [edit])));
    }

    [Fact]
    public void ABoxStoredWithMixedEdgesShowsEachEdgeSoItCanBeMadeEven()
    {
        var (_, bytes) = Drawings();
        var mixed = NativeReportFixture.ReplaceContents(bytes, "", encoded =>
        {
            var payload = ContentsCodec.Decode(encoded);
            var style = TslvReader.ReadAll(payload).Where(r => r.Tag == 237)
                .Select(r => NativeDrawingStyle.Read(payload, r, box: true)).Single(s => s is { Original.Pattern: 1 })!;
            payload[style.Offset] ^= 1; // the left edge: Single becomes None
            return ContentsCodec.Encode(payload, encoded);
        });
        var doc = ReportDocument.Open(mixed);
        var frame = Named(doc, "Frame");
        var sheet = doc.InspectFormat(new("", frame.FormatIndex!.Value) { FormatDialog = true }).Properties;
        Assert.Equal("readonly", Assert.Single(sheet, p => p.Key == "StrokePattern").Input);
        Assert.Equal(["0", "1", "1", "1"], Edges.Select(edge => Assert.Single(sheet, p => p.Key == edge).Value));

        var even = doc.SetObjectFormat(new(new("", frame.FormatIndex!.Value) { FormatDialog = true }, [new("LeftLine", "1")]));
        var reopened = ReportDocument.Open(even);
        var repaired = reopened.InspectFormat(new("", Named(reopened, "Frame").FormatIndex!.Value) { FormatDialog = true }).Properties;
        Assert.Equal("choice", Assert.Single(repaired, p => p.Key == "StrokePattern").Input);
        Assert.DoesNotContain(repaired, p => Edges.Contains(p.Key));

        // One change that passes through even edges keeps each edge it offered, in either order.
        foreach (string[] order in new[] { new[] { "LeftLine", "RightLine" }, ["RightLine", "LeftLine"] })
        {
            var values = new Dictionary<string, string> { ["LeftLine"] = "1", ["RightLine"] = "0" };
            var uneven = ReportDocument.Open(doc.SetObjectFormat(new(new("", frame.FormatIndex!.Value) { FormatDialog = true },
                order.Select(key => new PropertyEdit(key, values[key])).ToList())));
            var edges = uneven.InspectFormat(new("", Named(uneven, "Frame").FormatIndex!.Value) { FormatDialog = true }).Properties;
            Assert.Equal(["1", "0", "1", "1"], Edges.Select(edge => Assert.Single(edges, p => p.Key == edge).Value));
        }
    }
}
