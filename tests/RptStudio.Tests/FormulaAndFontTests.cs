using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ControlTests
{
    [Theory]
    [InlineData("1", false)]
    [InlineData("0", true)]
    public void ProductCatalogEvaluatesTheStoredHazardousLabelCondition(string value, bool hidden)
    {
        var document = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt")));
        var preview = document.PreviewRow("", JsonSerializer.Serialize(new Dictionary<string,string> { ["product.is_hazardous"] = value }));
        var (section, index, item) = document.Layout.Sections.SelectMany((s, section) =>
            s.Objects.Select((o, index) => (section, index, o))).Single(x => x.o.Name == "Text9");
        Assert.Equal("{product.is_hazardous} <> \"1\"", item.SuppressFormula);
        Assert.Equal(hidden, preview.Sections[section].Objects[index].Hidden);
        Assert.DoesNotContain(preview.Diagnostics, d => d.StartsWith("Text9", StringComparison.Ordinal));
    }

    [Fact]
    public void StoredBasicDialectEvaluatesNamedFieldsAndMultilineConditionals()
    {
        var document = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        Assert.True(document.Layout.Formulas["BasicHello"].Basic);
        Assert.False(document.Layout.Formulas["LblAccount"].Basic);
        var row = document.PreviewRow("", """{"customer.tier":"Strategic","customer.credit_limit":90000}""");
        var values = document.Layout.Sections.SelectMany((s, i) => s.Objects.Select((o,j) =>
            (o.Name, row.Sections[i].Objects[j].Text))).ToDictionary(x => x.Name, x => x.Text);
        Assert.Equal("Hello from Basic syntax", values["DetBasicHello"]);
        Assert.Equal("Top tier", values["DetBasicTierLabel"]);
        Assert.Equal("Medium", values["DetBasicCreditBand"]);
    }

    [Fact]
    public void OneRowEvaluatesSectionAndFieldConditionsInTheirOwnContext()
    {
        var doc = ReportDocument.Open(Fixture());
        var field = All(doc.Layout).Single(o => o.Name == "CustomerCity1");
        var section = new LayoutSection("Details", 300, true,
            [field with { SuppressFormula = "CurrentFieldValue = \"Paris\"" }]) { SuppressFormula = "{@HideBand}" };
        var layout = new ReportLayout(1000, [section]) { Formulas = new Dictionary<string, ReportFormula>
            { ["HideBand"] = new("Formula = {?HIDE}", Basic: true) } };
        FormulaPreview Row(string city, bool hide) => FormulaEngine.Preview(layout, JsonSerializer.Serialize(
            new Dictionary<string, object> { [field.Binding!] = city, ["?hide"] = hide }));
        var first = Row("Paris", false);
        var second = Row("London", true);
        Assert.Empty(first.Diagnostics);
        Assert.Empty(second.Diagnostics);
        Assert.False(first.Sections[0].Hidden);
        Assert.True(second.Sections[0].Hidden);
        Assert.Equal(new PreviewObject(true, "Paris"), first.Sections[0].Objects[0]);
        Assert.Equal(new PreviewObject(false, "London"), second.Sections[0].Objects[0]);
    }

    [Fact]
    public void ReportLifetimeVariablesCannotSilentlySuppressARowUsingAnAssumedZero()
    {
        using var values = JsonDocument.Parse("{}");
        var results = FormulaEngine.Evaluate(values.RootElement, new Dictionary<string, ReportFormula>(), [
            new("shared", new("Shared NumberVar seen; seen = 0")),
            new("global", new("Global NumberVar seen; seen = 0")),
            new("local", new("Local NumberVar seen; seen = 0"))]);
        Assert.Contains("report's evaluation order", results["shared"].Error);
        Assert.Contains("report's evaluation order", results["global"].Error);
        Assert.Null(results["local"].Error);
        Assert.True(results["local"].Value.GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RowColumnsCannotSupplyPrintOrRecordContext(bool basic)
    {
        using var row = JsonDocument.Parse("""{"PageNumber":2,"TotalPageCount":5,"RecordNumber":4,"?PageNumber":9}""");
        ReportFormula Expression(string text) => new(basic ? "Formula = " + text : text, basic);
        var results = FormulaEngine.Evaluate(row.RootElement, new Dictionary<string, ReportFormula>(), [
            new("page", Expression("PageNumber")), new("pages", Expression("TotalPageCount")),
            new("record", Expression("RecordNumber")), new("column", Expression("{PageNumber}")),
            new("parameter", Expression("{?PageNumber}")), new("current", Expression("CurrentFieldValue"), "PageNumber")]);
        foreach (string special in new[] { "page", "pages", "record" })
            Assert.Contains("needs print/record context", results[special].Error);
        Assert.Equal(2d, results["column"].Value.GetDouble());
        Assert.Equal(9d, results["parameter"].Value.GetDouble());
        Assert.Equal(2d, results["current"].Value.GetDouble());
    }

    [Fact]
    public void MissingInputsAndCircularFormulasReportTheAffectedControl()
    {
        var field = All(ReportDocument.Open(Fixture()).Layout).Single(o => o.Name == "CustomerCity1");
        var layout = new ReportLayout(1000, [new("Details", 300, false, [field with { SuppressFormula = "{@First}" }])])
        { Formulas = new Dictionary<string, ReportFormula> { ["First"] = new("{@Second}"), ["Second"] = new("{@First}") } };
        var preview = FormulaEngine.Preview(layout, "{}");
        Assert.Contains(preview.Diagnostics, d => d.Contains("Circular") && d.Contains(field.Name));
        Assert.Contains(preview.Diagnostics, d => d.Contains(field.Binding!));
        Assert.Equal(new PreviewObject(false, null), preview.Sections[0].Objects[0]);
    }

    [Theory]
    [InlineData("Text1")]
    [InlineData("CustomerCity1")]
    public void FontAndTextEditsRoundTripWithoutChangingTheCorrespondingSubreportControl(string name)
    {
        byte[] source = Fixture();
        var doc = ReportDocument.Open(source);
        var item = All(doc.Layout).Single(o => o.Name == name);
        var child = All(doc.Layout.Subreports.Single().Layout).Single(o => o.Name == name);
        var style = new ReportFont("Courier New", 12.35, true, true, true, true);
        var edits = new DesignChanges { Fonts = { [item.Id] = style } };
        if (item.Editable) edits.Labels[item.Id] = "New label";
        var saved = doc.SaveDesign(edits);
        var verified = ReportDocument.Open(saved);
        var result = All(verified.Layout).Single(o => o.Id == item.Id);
        Assert.Equal(style, result.Font);
        Assert.Equal(style.Family, result.FontName);
        Assert.True(result.Bold && result.Italic && result.Underline);
        Assert.Equal(item.Editable ? "New label" : item.Text, result.Text);
        Assert.Equal(child.Font, All(verified.Layout.Subreports.Single().Layout).Single(o => o.Id == child.Id).Font);
        Assert.Equal(saved, verified.SaveDesign(edits));
        Assert.Equal(source, doc.SaveDesign(new() { Fonts = { [item.Id] = item.Font! } }));
    }

    [Theory]
    [InlineData("", 12)]
    [InlineData("x\ny", 12)]
    [InlineData("Arial", 12.333)]
    [InlineData("Arial", 256)]
    public void InvalidNativeFontsAreRejected(string family, double size)
    {
        var doc = ReportDocument.Open(Fixture());
        var item = All(doc.Layout).First(o => o.Font != null);
        var style = item.Font! with { Family = family, Size = size };
        Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() { Fonts = { [item.Id] = style } }));
    }

    [Fact]
    public void ShortFontRecordRetainsWideEnumsAndWholePointSizeEncoding()
    {
        byte[] payload = Frame(8, [..Str("Original"), 0x80, 0x82, 0, 1, ..U16(9), ..U16(0), ..U16(0), ..U16(0), ..U16(600)]);
        var original = FontRecord.Read(payload, Assert.Single(TslvReader.ReadAll(payload)), ":0")!;
        Assert.False(original.HasTwips);
        Assert.Equal(new("Original", 9, false, false, false, false), original.Format);
        var font = new ReportFont("Courier New", 11, true, false, false, true);
        using var output = new MemoryStream();
        original.Write(output, payload, font);
        var result = output.ToArray();
        var record = Assert.Single(TslvReader.ReadAll(result));
        var after = FontRecord.Read(result, record, ":0")!;
        Assert.False(after.HasTwips);
        Assert.Equal(font, after.Format);
        int enumOffset = Str(font.Family).Length;
        Assert.Equal(new byte[]{0x80,0x82,0,1}, record.Data.AsSpan(enumOffset, 4).ToArray());
        Assert.Throws<ArgumentException>(() => original.Write(output, payload, font with { Size = 11.5 }));
    }
}
