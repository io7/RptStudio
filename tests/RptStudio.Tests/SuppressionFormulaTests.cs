using System.Data;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class SuppressionFormulaTests
{
    private const string Hazard = ":656", Band = ":668";
    private static string FixturePath => Path.Combine(AppContext.BaseDirectory, "SuppressionDialects.rpt");
    private static byte[] Fixture() => File.ReadAllBytes(FixturePath);

    // The Basic fixture is the Meridian product catalog with its alternate-row band condition
    // stored in the Basic dialect. Everything else keeps the original bytes.
    internal static byte[] DeriveFixture(byte[] productCatalog) => NativeReportFixture.ReplaceContents(productCatalog, "", contents =>
    {
        var payload = ContentsCodec.Decode(contents);
        var formula = NativeFormula.Read(payload, TslvReader.ReadAll(payload)).Single(f => f?.Text == "Remainder(RecordNumber, 2) = 0")!;
        using var output = new MemoryStream();
        output.Write(payload, 0, formula.Wrapper.StreamOffset);
        formula.Write(output, payload, "formula = Remainder(RecordNumber, 2) = 0", formula.Dependencies, basic: true);
        output.Write(payload, formula.End, payload.Length - formula.End);
        return ContentsCodec.Encode(output.ToArray(), contents);
    });

    private static LayoutObject Object(ReportDocument document, string id) =>
        document.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Id == id);

    private static byte[] Edit(byte[] file, params (string Id, string Text)[] formulas)
    {
        var document = ReportDocument.Open(file);
        var changes = new DesignChanges();
        foreach (var (id, text) in formulas) changes.SuppressFormulas[id] = text;
        return new NativeEdit(document.Layout.Revision!, changes).Apply(document);
    }

    private static NativeFormula[] Formulas(byte[] file)
    {
        var payload = NativeReportFixture.Payload(file);
        return NativeFormula.Read(payload, TslvReader.ReadAll(payload)).OfType<NativeFormula>().ToArray();
    }

    [Fact]
    public void FixtureStoresOneEditableConditionInEachDialect()
    {
        var catalog = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt"));
        Assert.Equal(Fixture(), DeriveFixture(catalog));
        var document = ReportDocument.Open(Fixture());
        Assert.Equal(("Crystal", "{product.is_hazardous} <> \"1\""), (Object(document, Hazard).SuppressSyntax, Object(document, Hazard).SuppressFormula));
        Assert.Equal(("Basic", "formula = Remainder(RecordNumber, 2) = 0"), (Object(document, Band).SuppressSyntax, Object(document, Band).SuppressFormula));
        Assert.All(document.Layout.Sections.SelectMany(s => s.Objects).Where(o => o.SuppressFormula == null), o => Assert.Null(o.SuppressSyntax));
        var original = ReportDocument.Open(catalog);
        Assert.Equal("Crystal", Object(original, Band).SuppressSyntax);
    }

    [Fact]
    public void EditingBothDialectsRewritesOnlyTheirFormulaRecords()
    {
        byte[] source = Fixture();
        byte[] saved = Edit(source, (Hazard, "{product.is_hazardous} = \"1\""), (Band, "formula = {Product.Unit_Price} > 100"));
        var reopened = ReportDocument.Open(saved);
        Assert.Equal(("Crystal", "{product.is_hazardous} = \"1\""), (Object(reopened, Hazard).SuppressSyntax, Object(reopened, Hazard).SuppressFormula));
        Assert.Equal(("Basic", "formula = {Product.Unit_Price} > 100"), (Object(reopened, Band).SuppressSyntax, Object(reopened, Band).SuppressFormula));

        // The new reference copies the entry the Price formula stores. The special field stays listed.
        var band = Formulas(saved).Single(f => f.Text.StartsWith("formula =", StringComparison.Ordinal));
        var price = Formulas(saved).Single(f => f.Name == "Price");
        Assert.Equal(["Record Number", "product.unit_price"], band.Dependencies.Select(d => d.Name));
        Assert.Equal(price.Dependencies[0].Entry, band.Dependencies[1].Entry);
        Assert.True(band.Basic);

        var before = TslvReader.ReadAll(NativeReportFixture.Payload(source));
        var after = TslvReader.ReadAll(NativeReportFixture.Payload(saved));
        Assert.Equal(before.Count, after.Count);
        var changed = before.Zip(after).Where(p => p.First.Tag != p.Second.Tag || !p.First.Data.AsSpan().SequenceEqual(p.Second.Data)).ToArray();
        Assert.Equal(2, changed.Length);
        Assert.All(changed, p => Assert.Equal(119, p.First.Tag));

        // Every stream other than the main design keeps its bytes.
        using var a = RootStorage.Open(new MemoryStream(source));
        using var b = RootStorage.Open(new MemoryStream(saved));
        foreach (var entry in a.EnumerateEntries().Where(e => e.Type == EntryType.Stream && e.Name != "Contents"))
            Assert.Equal(NativeReportFixture.StreamBytes(source, "", entry.Name), NativeReportFixture.StreamBytes(saved, "", entry.Name));
    }

    [Theory]
    [InlineData("150", "0", true, false)]
    [InlineData("50", "1", false, true)]
    public void DesignPreviewFollowsBothBranchesOfTheEditedRules(string price, string hazardous, bool bandHidden, bool hazardHidden)
    {
        var document = ReportDocument.Open(Edit(Fixture(), (Hazard, "{product.is_hazardous} = \"1\""), (Band, "formula = {product.unit_price} > 100")));
        var row = document.PreviewRow("", $$"""{"product.unit_price":{{price}},"product.is_hazardous":"{{hazardous}}"}""");
        var objects = document.Layout.Sections.SelectMany((s, i) => s.Objects.Select((o, j) => (o.Id, row.Sections[i].Objects[j].Hidden)))
            .ToDictionary(x => x.Id, x => x.Hidden);
        Assert.DoesNotContain(row.Diagnostics, d => d.Contains("visibility", StringComparison.Ordinal) || d.StartsWith("Text9", StringComparison.Ordinal));
        Assert.Equal(bandHidden, objects[Band]);
        Assert.Equal(hazardHidden, objects[Hazard]);
    }

    [Theory]
    [InlineData(Hazard, "{product.is_hazardous} =", "Crystal formula is not valid")]
    [InlineData(Band, "formula = (", "Basic formula is not valid")]
    [InlineData(Hazard, "{product.name} = \"Fir Desk\"", "is not used by another formula")]
    [InlineData(Hazard, "PageNumber > 1", "special field pagenumber")]
    [InlineData(Hazard, "Sum({product.unit_price}) > 10", "summary sum")]
    [InlineData(Band, "' formula = True", "cannot remove a stored condition")]
    [InlineData(Hazard, "  // none\r\n", "cannot remove a stored condition")]
    [InlineData(Hazard, "{product.is_hazardous} = \"\0\"", "without NUL")]
    public void InvalidEditsKeepTheLastValidFormulaAndItsDialect(string id, string text, string message)
    {
        var error = Assert.Throws<ArgumentException>(() => Edit(Fixture(), (id, text)));
        Assert.Contains(message, error.Message, StringComparison.OrdinalIgnoreCase);
        var document = ReportDocument.Open(Fixture());
        Assert.Equal(id == Band ? "Basic" : "Crystal", Object(document, id).SuppressSyntax);
    }

    [Fact]
    public void UnchangedTextReturnsTheOriginalBytesAndLineBreaksUseCrystalsConvention()
    {
        Assert.Equal(Fixture(), Edit(Fixture(), (Band, "formula = Remainder(RecordNumber, 2) = 0")));
        var saved = ReportDocument.Open(Edit(Fixture(), (Band, "formula = Remainder(RecordNumber, 2) = 0\nOr {product.unit_price} > 500")));
        Assert.Equal("formula = Remainder(RecordNumber, 2) = 0\r\nOr {product.unit_price} > 500", Object(saved, Band).SuppressFormula);
        var tooLong = new string('x', NativeFormula.MaxTextBytes + 1);
        Assert.Throws<ArgumentException>(() => Edit(Fixture(), (Hazard, tooLong)));
    }

    [Fact]
    public void OnlyObjectsWithAnEditableStoredConditionAcceptAFormula()
    {
        var document = ReportDocument.Open(Fixture());
        var plain = document.Layout.Sections.SelectMany(s => s.Objects).First(o => o.Id.Length > 0 && o.SuppressFormula == null);
        var changes = new DesignChanges();
        changes.SuppressFormulas[plain.Id] = "true";
        Assert.Throws<ArgumentException>(() => document.SaveDesign(changes));
        var bad = new DesignChanges();
        bad.SuppressFormulas[":999999"] = "true";
        Assert.Throws<ArgumentException>(() => document.SaveDesign(bad));
    }

    [Fact]
    public void ProtocolRejectsAnUnknownConditionProperty()
    {
        var document = ReportDocument.Open(Fixture());
        string json = JsonSerializer.Serialize(new { revision = document.Layout.Revision, changes = new { suppressFormulas = new Dictionary<string, string> { [Hazard] = "true" }, suppressDialects = new { } } });
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<NativeEdit>(json, NativeEdit.JsonOptions(true)));
        string valid = JsonSerializer.Serialize(new { revision = document.Layout.Revision, changes = new { suppressFormulas = new Dictionary<string, string> { [Hazard] = "{product.is_hazardous} = \"1\"" } } });
        var edit = JsonSerializer.Deserialize<NativeEdit>(valid, NativeEdit.JsonOptions(true))!;
        Assert.Equal("{product.is_hazardous} = \"1\"", Object(ReportDocument.Open(edit.Apply(document)), Hazard).SuppressFormula);
    }

    private static string SuppressionData => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SuppressionDialects.json"));

    private static async Task<Dictionary<string, (bool Hazard, bool Band)>> PrintedRows(byte[] file)
    {
        var pdf = await PrintedReport.RenderAsync(file, JsonDocument.Parse(SuppressionData).RootElement);
        using var pages = PdfDocument.Open(pdf.Pdf);
        var page = pages.GetPage(1);
        var words = page.GetWords().ToList();
        var result = new Dictionary<string, (bool, bool)>();
        foreach (var sku in new[] { "DESK-A", "CHAIR-B", "LAMP-C", "SAFE-D" })
        {
            var anchor = words.Single(w => w.Text == sku);
            bool hazard = words.Any(w => w.Text == "HAZ" && Math.Abs(w.BoundingBox.Bottom - anchor.BoundingBox.Bottom) < 2);
            // The alternating band is a row-sized fill. The page clip encloses every row without painting one.
            var row = anchor.BoundingBox;
            bool band = page.Paths.Any(p => p.IsFilled && p.GetBoundingRectangle() is { Width: > 400, Height: > 10 and < 16 } r &&
                r.Bottom <= row.Bottom + 1 && r.Top >= row.Top - 1);
            result[sku] = (hazard, band);
        }
        return result;
    }

    [Fact]
    public async Task PrintedPagesFollowBothBranchesBeforeAndAfterTheEdits()
    {
        // The catalog prints Battery Safe, Fir Desk, Reading Lamp and Solvent Kit, in that order.
        var before = await PrintedRows(Fixture());
        Assert.Equal((true, true), before["SAFE-D"]);
        Assert.Equal((false, false), before["DESK-A"]);
        Assert.Equal((false, true), before["LAMP-C"]);
        Assert.Equal((true, false), before["CHAIR-B"]);
        var saved = Edit(Fixture(), (Hazard, "{product.is_hazardous} = \"1\""), (Band, "formula = {product.unit_price} > 100"));
        var after = await PrintedRows(saved);
        Assert.Equal((false, false), after["SAFE-D"]);
        Assert.Equal((true, false), after["DESK-A"]);
        Assert.Equal((true, true), after["LAMP-C"]);
        Assert.Equal((false, true), after["CHAIR-B"]);
        // A second render with other inputs carries nothing over from the first.
        Assert.Equal(after, await PrintedRows(saved));
    }
}
