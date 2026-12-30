using System.Text.Json;
using System.Text.Json.Nodes;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using UglyToad.PdfPig;
using static RptStudio.Core.NativeControlWriter;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class SubreportFormatTests
{
    private static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static LayoutObject Find(ReportLayout layout, string name) => layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);
    private static FormatTarget Target(ReportDocument doc, string name) => new("", Find(doc.Layout, name).FormatIndex!.Value);
    private static FormatProperty Property(ReportDocument doc, FormatTarget target, string key) =>
        doc.InspectFormat(target).Properties.Single(p => p.Key == key);
    private static byte[] Imported()
    {
        var child = ReportDocument.Open(Read("ReportCustomer.rpt")).SaveCopy(new Dictionary<string, string> { ["Text1"] = "Parcel catalog" });
        return ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(new("", 0, "Subreport", "OrderView", new(0, 0, 9000, 900))
            { Report = child, ReportName = "Order lines.rpt" });
    }

    [Fact]
    public void SharedEmbeddedNameChangesEveryAliasAndPreservesPlacementNamesAndLinks()
    {
        var file = Read("LinkedSubreport.rpt");
        var doc = ReportDocument.Open(file);
        var target = Target(doc, "ByName");
        Assert.Equal("text", Property(doc, target, "ReportName").Input);
        var saved = doc.SetObjectFormat(new(target, [new("ReportName", "Lignes de détail.rpt")]));
        Assert.Equal(StreamBytes(file), StreamBytes(saved));
        var reopened = ReportDocument.Open(saved);
        Assert.Equal("Lignes de détail.rpt", Assert.Single(reopened.Layout.Subreports).Name);
        foreach (string name in new[] { "ByName", "ByCity" })
        {
            Assert.Equal("Lignes de détail.rpt", Property(reopened, Target(reopened, name), "ReportName").Value);
            Assert.Equal(Find(doc.Layout, name).SubreportLinks, Find(reopened.Layout, name).SubreportLinks);
        }
        var changed = TslvReader.ReadAll(ContentsCodec.Decode(StreamBytes(saved, "Subdocument 7")));
        var before = TslvReader.ReadAll(ContentsCodec.Decode(StreamBytes(file, "Subdocument 7")));
        Assert.Equal("Lignes de détail.rpt", changed[0].ReadMutf8String(7, out int newSize));
        before[0].ReadMutf8String(7, out int oldSize);
        Assert.Equal(before[0].Data[(7 + oldSize)..], changed[0].Data[(7 + newSize)..]);
        Assert.Equal(before.Skip(1).SelectMany(r => r.Data), changed.Skip(1).SelectMany(r => r.Data));
        Assert.Equal(saved, reopened.SetObjectFormat(new(target, [new("ReportName", "Lignes de détail.rpt")])));
    }

    [Fact]
    public void NativeSwitchesPreserveBothCaptionReferencesAndOnlyTouchTwoBytes()
    {
        var file = WithCaptionReferences(Imported(), [0, 0], named: true);
        var doc = ReportDocument.Open(file);
        var target = Target(doc, "OrderView");
        Assert.Equal(("boolean", "false"), (Property(doc, target, "OnDemand").Input, Property(doc, target, "SuppressBlankSubreport").Value));
        var saved = doc.SetObjectFormat(new(target, [new("OnDemand", "true"), new("SuppressBlankSubreport", "true")]));
        using var stream = new MemoryStream(saved);
        var sub = Assert.Single(RptParser.Parse(stream).Report!.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>());
        Assert.True(sub.OnDemand);
        Assert.True(sub.SuppressBlank);
        Assert.Equal("@Parcel caption", sub.OnDemandCaptionFormula);
        var original = Payload(file);
        var after = Payload(saved);
        Assert.Equal(original.Length, after.Length);
        Assert.Equal(2, original.Zip(after).Count(pair => pair.First != pair.Second));
        Assert.Equal(StreamBytes(file, "Subdocument 1"), StreamBytes(saved, "Subdocument 1"));
        var restored = ReportDocument.Open(saved).SetObjectFormat(new(target, [new("OnDemand", "false"), new("SuppressBlankSubreport", "false")]));
        Assert.Equal(original, Payload(restored));
    }

    [Fact]
    public async Task MainAndOnDemandPreviewsRejectAmbiguousOrMalformedChildRowsTogether()
    {
        var doc = ReportDocument.Open(Imported());
        byte[] template = doc.SetObjectFormat(new(Target(doc, "OrderView"), [new("OnDemand", "true")]));
        string scope = Assert.Single(doc.Layout.Subreports).Id;
        const string data = """[{"CustomerID":13,"CustomerName":"Pine Leaf"}]""";
        static JsonElement Input(string entries) =>
            JsonSerializer.Deserialize<JsonElement>($$"""{"rows":[{}],"subreports":{{entries}}}""");
        var parent = await PrintedReport.RenderAsync(template, Input($$"""{"OrderView":{{data}}}"""));
        var target = Assert.Single(parent.Links).Target;
        foreach (string key in new[] { "orderview", "Order lines.rpt", scope })
        {
            var byKey = Input($$"""{"{{key}}":{{data}}}""");
            var child = await SubreportPreview.RenderAsync(template, byKey, [target]);
            Assert.Contains("Pine Leaf", PrintedReport.ReadPage(child.Pdf, 1).Text);
        }
        var tables = Input("""
            {"OrderView":{"tables":{"CReport_Models_Customer":[{"CustomerID":13,"CustomerName":"Pine Leaf"}]}}}
            """);
        var fromTables = await SubreportPreview.RenderAsync(template, tables, [target]);
        Assert.Contains("Pine Leaf", PrintedReport.ReadPage(fromTables.Pdf, 1).Text);
        foreach (var input in new[]
        {
            Input($$"""{"OrderView":{{data}},"{{scope}}":[]}"""),
            Input($$"""{"Order lines.rpt":[],"OrderView":{{data}}}"""),
            Input($$"""{"OrderView":[],"orderview":{{data}}}"""),
            Input("""{"OrderView":{"rows":[]}}"""),
            Input("""{"OrderView":true}"""),
            Input("""{"OrderView":{"tables":{},"rows":[]}}"""),
            Input("[]"),
            Input("""{"Gone":[]}"""),
            JsonSerializer.Deserialize<JsonElement>("""{"subreports":{"OrderView":[]},"subreports":{"OrderView":[]}}"""),
            JsonSerializer.Deserialize<JsonElement>("""{"subreportParameters":{"OrderView":[]}}"""),
            JsonSerializer.Deserialize<JsonElement>("""{"subreportParameters":false}"""),
            JsonSerializer.Deserialize<JsonElement>("""{"subreportParameters":{"Gone":{}}}""")
        })
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(template, input));
            var drill = await Assert.ThrowsAsync<ArgumentException>(() => SubreportPreview.RenderAsync(template, input, [target]));
            Assert.Equal(error.Message, drill.Message);
        }
    }

    [Fact]
    public async Task AChildTabRequiresTheSpecificDesignWhenTwoImportsShareAFileName()
    {
        var doc = ReportDocument.Open(ReportDocument.Open(Imported()).InsertControl(
            new("", 0, "Subreport", "ReturnView", new(0, 950, 9000, 900))
            { Report = Read("ReportCustomer.rpt"), ReportName = "Order lines.rpt" }));
        var template = doc.SetObjectFormat(new(Target(doc, "OrderView"), [new("OnDemand", "true")]));
        var byName = JsonSerializer.Deserialize<JsonElement>("""
            {"rows":[{}],"subreports":{
              "OrderView":[{"CustomerID":1,"CustomerName":"Pine Leaf"}],
              "ReturnView":[{"CustomerID":2,"CustomerName":"Elm Wood"}]}}
            """);
        var parent = await PrintedReport.RenderAsync(template, byName);
        var target = Assert.Single(parent.Links).Target;
        var child = await SubreportPreview.RenderAsync(template, byName, [target]);
        string page = PrintedReport.ReadPage(child.Pdf, 1).Text;
        Assert.Contains("Pine Leaf", page);
        Assert.DoesNotContain("Elm Wood", page);

        var shared = JsonSerializer.Deserialize<JsonElement>("""
            {"rows":[{}],"subreports":{"order lines":[{"CustomerID":1,"CustomerName":"Pine Leaf"}]}}
            """);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(template, shared));
        var drill = await Assert.ThrowsAsync<ArgumentException>(() => SubreportPreview.RenderAsync(template, shared, [target]));
        Assert.Contains("multiple subreports", error.Message);
        Assert.Equal(error.Message, drill.Message);
    }

    [Fact]
    public async Task AChildTabUsesTheSuppliedParameterAndRowsFromTheSamePlacement()
    {
        var doc = ReportDocument.Open(Read("LinkedSubreport.rpt"));
        var byName = Find(doc.Layout, "ByName");
        string key = Assert.Single(byName.SubreportLinks!).Parameter;
        doc = ReportDocument.Open(doc.SetSubreportLink(new(byName.Id, key, null, "Remove")));
        var template = doc.SetObjectFormat(new(Target(doc, "ByName"), [new("OnDemand", "true")]));
        var data = JsonNode.Parse(Read("LinkedSubreport.json"))!.AsObject();
        data["subreportParameters"] = new JsonObject
        {
            ["ByName"] = new JsonObject { [key] = "ParentA" }
        };
        var rows = JsonSerializer.SerializeToElement(data);
        var main = await PrintedReport.RenderAsync(template, rows);
        Assert.Equal(2, main.Links.Count);
        foreach (var link in main.Links)
        {
            var child = await SubreportPreview.RenderAsync(template, rows, [link.Target]);
            string text = PrintedReport.ReadPage(child.Pdf, 1).Text;
            Assert.Contains("LineOne", text);
            Assert.Contains("LineTwo", text);
            Assert.DoesNotContain("LineAlt", text);
            Assert.DoesNotContain("Orphan", text);
        }
    }

    [Fact]
    public async Task AConstantOnDemandCaptionPrintsInTheReportHeaderWithAnEmptyDataset()
    {
        var doc = ReportDocument.Open(Imported());
        var file = doc.SetObjectFormat(new(Target(doc, "OrderView"), [new("OnDemand", "true"),
            new("OnDemandCaption", Formula: "Formula = \"Dispatch \" & ToText(3, 0)", Syntax: "Basic")]));
        var printed = await PrintedReport.RenderAsync(file, JsonSerializer.SerializeToElement(new { rows = Array.Empty<object>() }));
        Assert.Empty(printed.Warnings);
        Assert.Contains("Dispatch 3", PrintedReport.ReadPage(printed.Pdf, 1).Text);
    }

    [Fact]
    public async Task TheFormatEditorSetsTheFontOfAnOnDemandSubreportCaption()
    {
        var parent = ReportDocument.Open(ReportDocument.CreateBlank());
        var inserted = parent.InsertControl(new("", 0, "Subreport", "Subreport1", new(0, 0, 4500, 600))
            { CreateSubreport = true, ReportName = "Nativecaption" });
        var doc = ReportDocument.Open(inserted);
        doc = ReportDocument.Open(doc.InsertControl(new("", 0, "Text", "Text1", new(0, 600, 4500, 500), "Printedlabel")));
        var label = Target(doc, "Text1");
        doc = ReportDocument.Open(doc.SetObjectFormat(new(label, [new("FontName", "Courier New"), new("FontSize", "16")])));
        var target = Target(doc, "Subreport1");
        Assert.Equal("Arial", Property(doc, target, "FontName").Value);
        byte[] saved = doc.SetObjectFormat(new(target, [new("OnDemand", "true"), new("FontName", "Courier New"), new("FontSize", "16")]));
        doc = ReportDocument.Open(saved);
        Assert.Equal("Courier New", Property(doc, target, "FontName").Value);
        Assert.Equal("16", Property(doc, target, "FontSize").Value);
        var printed = await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(new { rows = new[] { new { } } }));
        using var pdf = PdfDocument.Open(printed.Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).ToArray();
        var caption = Assert.Single(words, word => word.Text == "Nativecaption").Letters[0];
        var reference = Assert.Single(words, word => word.Text == "Printedlabel").Letters[0];
        Assert.Equal(reference.PointSize, caption.PointSize, 2);
        Assert.Equal(reference.FontName, caption.FontName);
    }

    [Fact]
    public void MissingOrUnknownBlankWordIsNeverWritten()
    {
        foreach (byte[] tail in new byte[][] { [], [0, 9], [0, 0, 0, 1] })
        {
            var doc = ReportDocument.Open(WithCaptionReferences(Imported(), tail));
            var target = Target(doc, "OrderView");
            Assert.DoesNotContain(doc.InspectFormat(target).Properties, p => p.Key == "SuppressBlankSubreport");
            Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("SuppressBlankSubreport", "true")])));
        }
    }

    [Fact]
    public void EditorRejectsAmbiguousSubreportNamesAndRollsBackOtherChanges()
    {
        var file = ReportDocument.Open(Imported()).InsertControl(new("", 0, "Subreport", "OtherPreview", new(0, 0, 400, 400))
            { CreateSubreport = true, ReportName = "Other detail.rpt" });
        var doc = ReportDocument.Open(file);
        var target = Target(doc, "OrderView");
        foreach (string name in new[] { "OTHER DETAIL", "OtherPreview.rpt", @"C:\private\file", " ", new string('a', 256) })
            Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("OnDemand", "true"), new("ReportName", name)])));
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("SuppressBlankSubreport", "yes")])));
        Assert.Equal(file, doc.SaveDesign(new()));
    }

    [Fact]
    public async Task FormatEditorChangesInlineDisplayAndPrintsTheRenamedOnDemandCaption()
    {
        var original = Imported();
        var doc = ReportDocument.Open(original);
        var target = Target(doc, "OrderView");
        async Task<string> Print(byte[] file, bool populated)
        {
            var data = JsonSerializer.SerializeToElement(new { rows = new[] { new { } }, subreports = new Dictionary<string, object> {
                ["OrderView"] = populated ? new[] { new { CustomerID = 13, CustomerName = "Pine Leaf" } } : Array.Empty<object>() } });
            var result = await PrintedReport.RenderAsync(file, data);
            Assert.Empty(result.Warnings);
            return PrintedReport.ReadPage(result.Pdf, 1).Text;
        }
        Assert.Contains("Parcel catalog", await Print(original, false));
        var blank = doc.SetObjectFormat(new(target, [new("SuppressBlankSubreport", "true")]));
        Assert.DoesNotContain("Parcel catalog", await Print(blank, false));
        string filled = await Print(blank, true);
        Assert.Contains("Parcel catalog", filled);
        Assert.Contains("Pine Leaf", filled);
        var demand = ReportDocument.Open(blank).SetObjectFormat(new(target, [new("OnDemand", "true"), new("ReportName", "Orders on request")]));
        foreach (bool populated in new[] { false, true })
        {
            string caption = await Print(demand, populated);
            Assert.Contains("Orders on request", caption);
            Assert.DoesNotContain("Parcel catalog", caption);
            Assert.DoesNotContain("Pine Leaf", caption);
        }
    }

    [Fact]
    public async Task OnDemandCaptionsUseEachPlacementAndItsParentRowInBothDialects()
    {
        var file = WithCaptionReferences(Read("LinkedSubreport.rpt"), [0, 0]);
        var doc = ReportDocument.Open(file);
        const string name = "\"Order \" & {CReport_Models_Customer.CustomerName}";
        const string city = "Formula = \"City \" & {CReport_Models_Customer.CustomerCity}";
        foreach (var (placement, source, dialect) in new[] { ("ByName", name, "Crystal"), ("ByCity", city, "Basic") })
        {
            var target = Target(doc, placement);
            Assert.Equal("String", Property(doc, target, "OnDemandCaption").ResultType);
            doc = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("OnDemand", "true"), new("OnDemandCaption", Formula: source, Syntax: dialect)])));
            Assert.Equal((source, dialect), (Property(doc, target, "OnDemandCaption").Formula, Property(doc, target, "OnDemandCaption").Syntax));
        }
        var data = JsonSerializer.Deserialize<JsonElement>(Read("LinkedSubreport.json"));
        var input = data.GetProperty("rows")[0].Deserialize<Dictionary<string, object?>>()!;
        input["CustomerCountry"] = "Norway";
        input["CustomerEmail"] = "";
        var row = doc.PreviewRow("", JsonSerializer.Serialize(input));
        Assert.Empty(row.Diagnostics);
        var captions = row.Sections.SelectMany(s => s.Objects).Select(o => o.Text).ToArray();
        Assert.Contains("Order ParentA", captions);
        Assert.Contains("City CityA", captions);
        byte[] saved = doc.SaveDesign(new());
        var result = await PrintedReport.RenderAsync(saved, data);
        Assert.Empty(result.Warnings);
        var printed = PrintedReport.ReadPage(result.Pdf, 1).Text;
        foreach (string expected in new[] { "Order ParentA", "Order ParentB", "City CityA", "City CityB" }) Assert.Contains(expected, printed);
        Assert.DoesNotContain("LineOne", printed);
        Assert.Equal(StreamBytes(file, "Subdocument 7"), StreamBytes(saved, "Subdocument 7"));
        var first = Target(doc, "ByName");
        Assert.Equal(saved, doc.SetObjectFormat(new(first, [new("OnDemandCaption", Formula: name)])));
        var before = doc.Layout.Scripts.Count;
        doc = ReportDocument.Open(doc.SetObjectFormat(new(first, [new("OnDemandCaption", Formula: "Formula = \"New caption\"", Syntax: "Basic")])));
        Assert.Equal(before, doc.Layout.Scripts.Count);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(first, [new("OnDemandCaption", Formula: "")])));
        Assert.Null(Property(doc, first, "OnDemandCaption").Formula);
        Assert.Equal(city, Property(doc, Target(doc, "ByCity"), "OnDemandCaption").Formula);
        Assert.DoesNotContain(doc.Layout.Scripts, s => s.Text == "Formula = \"New caption\"");
        doc = ReportDocument.Open(doc.SetObjectFormat(new(first, [new("OnDemandCaption", Formula: name)])));
        Assert.Equal(before, doc.Layout.Scripts.Count);
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(first, [new("OnDemand", "false"), new("OnDemandCaption", Formula: "4")])));
        Assert.Equal("true", Property(doc, first, "OnDemand").Value);
    }

    [Theory]
    [InlineData("Crystal", "WhilePrintingRecords; NumberVar parcels; parcels := parcels + 1; \"Open \" & ToText(parcels, 0) & \" on \" & ToText(PageNumber, 0)")]
    [InlineData("Basic", "WhilePrintingRecords\nGlobal parcels As Number\nparcels = parcels + 1\nFormula = \"Open \" & ToText(parcels, 0) & \" on \" & ToText(PageNumber, 0)")]
    public async Task CaptionRunsAtItsPrintedPlacement(string syntax, string source)
    {
        var doc = ReportDocument.Open(WithCaptionReferences(Read("LinkedSubreport.rpt"), [0, 0]));
        var saved = doc.SetObjectFormat(new(Target(doc, "ByName"), [new("OnDemand", "true"), new("OnDemandCaption", Formula: source, Syntax: syntax)]));
        var result = await PrintedReport.RenderAsync(saved, JsonSerializer.Deserialize<JsonElement>(Read("LinkedSubreport.json")));
        Assert.Empty(result.Warnings);
        var page = PrintedReport.ReadPage(result.Pdf, 1);
        Assert.Contains("Open 1 on 1", page.Text);
        Assert.Contains("Open 2 on 1", page.Text);
        Assert.DoesNotContain("LineOne", page.Text);
    }

    [Fact]
    public async Task OnDemandFrameAndPreviewTabCanDisplaySelectionText()
    {
        var doc = ReportDocument.Open(WithCaptionReferences(Read("LinkedSubreport.rpt"), [0, 0]));
        var record = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        const string source = "{CReport_Models_Customer.CustomerName} <> \"Skip\"";
        doc = ReportDocument.Open(doc.SetScript(new("", record.Name, "Crystal", "Boolean", source) { Ordinal = record.Ordinal }));
        var saved = doc.SetObjectFormat(new(Target(doc, "ByName"), [new("OnDemand", "true"),
            new("OnDemandCaption", Formula: "If Len(RecordSelection) > 0 Then \"Open selected\" Else \"Empty filter\""),
            new("PreviewTabCaption", Formula: "Formula = \"F\" & ToText(Len(RecordSelection),0) & \"Z\"", Syntax: "Basic")]));
        var printed = await PrintedReport.RenderAsync(saved, JsonSerializer.Deserialize<JsonElement>(Read("LinkedSubreport.json")));
        Assert.Empty(printed.Warnings);
        Assert.Equal(2, printed.Links.Count);
        Assert.All(printed.Links, link => Assert.Equal("F" + source.Length + "Z", link.Caption));
        Assert.Contains("Open selected", PrintedReport.ReadPage(printed.Pdf, 1).Text);
    }

    [Fact]
    public async Task PreviewTabsOpenTheClickedPlacementWithItsParentLinksAndItsOwnCaption()
    {
        var doc = ReportDocument.Open(WithCaptionReferences(Read("LinkedSubreport.rpt"), [0, 0]));
        foreach (string name in new[] { "ByName", "ByCity" })
        {
            bool byName = name == "ByName";
            var target = Target(doc, name);
            string formula = byName ? "\"Orders \" & {CReport_Models_Customer.CustomerName}" : "Formula = \"City \" & {CReport_Models_Customer.CustomerCity}";
            doc = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("OnDemand", "true"),
                new("OnDemandCaption", Formula: "\"Open details\""), new("PreviewTabCaption", Formula: formula, Syntax: byName ? "Crystal" : "Basic")])));
            Assert.Equal(formula, Property(doc, target, "PreviewTabCaption").Formula);
        }
        var template = doc.SaveDesign(new());
        var data = JsonSerializer.Deserialize<JsonElement>(Read("LinkedSubreport.json"));
        var parent = await PrintedReport.RenderAsync(template, data);
        Assert.Empty(parent.Warnings);
        Assert.DoesNotContain("LineOne", PrintedReport.ReadPage(parent.Pdf, 1).Text);
        Assert.Equal(4, parent.Links.Count);
        Assert.Equal(4, parent.Links.Select(l => (l.X,l.Y)).Distinct().Count());
        foreach (var link in parent.Links)
        {
            Assert.Equal(1, link.Page);
            Assert.InRange(link.X, 0, 1 - link.Width);
            Assert.InRange(link.Y, 0, 1 - link.Height);
            var child = await SubreportPreview.RenderAsync(template, data, [link.Target]);
            var text = PrintedReport.ReadPage(child.Pdf, 1).Text;
            Assert.Empty(child.Warnings);
            Assert.Equal(link.Caption == "Orders ParentA", text.Contains("LineOne"));
            Assert.Equal(link.Caption == "Orders ParentA", text.Contains("LineTwo"));
            Assert.Equal(link.Caption == "City CityA", text.Contains("LineAlt"));
            Assert.DoesNotContain("Orphan", text);
        }
        Assert.Equal(new[] { "City CityA", "City CityB", "Orders ParentA", "Orders ParentB" }, parent.Links.Select(l => l.Caption).Order().ToArray());
        var first = Target(doc, "ByName");
        var cleared = ReportDocument.Open(doc.SetObjectFormat(new(first, [new("PreviewTabCaption", Formula: "")])));
        Assert.Null(Property(cleared, first, "PreviewTabCaption").Formula);
        Assert.Equal("\"Open details\"", Property(cleared, first, "OnDemandCaption").Formula);
        Assert.NotNull(Property(cleared, Target(cleared, "ByCity"), "PreviewTabCaption").Formula);
    }

    [Theory]
    [InlineData("Crystal", "WhilePrintingRecords; NumberVar visits; visits := visits + 1; \"Visit \" & ToText(visits,0) & \" row \" & ToText(RecordNumber,0) & \" page \" & ToText(PageNumber,0)")]
    [InlineData("Basic", "WhilePrintingRecords\nGlobal visits As Number\nvisits = visits + 1\nFormula = \"Visit \" & ToText(visits,0) & \" row \" & ToText(RecordNumber,0) & \" page \" & ToText(PageNumber,0)")]
    public async Task PrintTimeTabScriptsKeepTheFrameCaptionAndIdentifyTheCurrentPage(string syntax, string expression)
    {
        var doc = ReportDocument.Open(WithCaptionReferences(Read("LinkedSubreport.rpt"), [0, 0]));
        byte[] template = doc.SetObjectFormat(new(Target(doc, "ByName"), [new("OnDemand", "true"),
            new("OnDemandCaption", Formula: "\"Open order\""), new("PreviewTabCaption", Formula: expression, Syntax: syntax)]));
        var result = await PrintedReport.RenderAsync(template, JsonSerializer.Deserialize<JsonElement>(Read("LinkedSubreport.json")));
        Assert.Empty(result.Warnings);
        Assert.Equal(new[] { "Visit 1 row 1 page 1", "Visit 2 row 2 page 1" }, result.Links.OrderBy(l => l.Y).Select(l => l.Caption));
        string printed = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Contains("Open order", printed);
        Assert.DoesNotContain("Visit", printed);
    }

    [Theory]
    [InlineData("\"Old caption\"")]
    [InlineData("PartnerCaption({unavailable.code})")]
    public void EditingAnExistingPublicCaptionDoesNotChangeTheFormulaOrTheSecondReference(string source)
    {
        var original = ReportDocument.Open(Imported()).SetScript(new("", "Parcel caption", "Crystal", "String", "\"Old caption\"") { DefaultValuesForNulls = true });
        var field = ReportDocument.Open(original).Layout.Scripts.Single(s => s.Name == "Parcel caption");
        if (source != field.Text)
        {
            original = ReplaceContents(original, "", contents =>
            {
                var raw = ContentsCodec.Decode(contents);
                var native = NativeFormula.Read(raw, TslvReader.ReadAll(raw))[field.Ordinal]!;
                using var output = new MemoryStream();
                output.Write(raw.AsSpan(0, native.Wrapper.StreamOffset));
                native.Write(output, raw, source, native.Dependencies);
                output.Write(raw.AsSpan(native.End));
                return ContentsCodec.Encode(output.ToArray(), contents);
            });
        }
        byte[] full = ReplaceContents(original, "", envelope => {
            var payload = ContentsCodec.Decode(envelope);
            var wrapper = TslvReader.ReadAll(payload).Single(r => r.Tag == 163);
            int pos = 8 + wrapper.ParseChildren()[0].Data.Length + 8;
            byte[] caption = [..String("@Parcel caption"), 1, ..UInt16(field.Ordinal)];
            byte[] tab = [..String("@Parcel caption"), 0x80, 1, ..UInt16(field.Ordinal)];
            var replacement = Frame(163, [..wrapper.Data.AsSpan(0, pos), ..caption, ..tab, 0, 1]);
            return ContentsCodec.Encode([..payload.AsSpan(0, wrapper.StreamOffset), ..replacement,
                ..payload.AsSpan(wrapper.StreamOffset + 8 + wrapper.Data.Length)], envelope);
        });
        var doc = ReportDocument.Open(full);
        var target = Target(doc, "OrderView");
        Assert.Equal(source, Property(doc, target, "OnDemandCaption").Formula);
        Assert.True(Property(doc, target, "OnDemandCaption").DefaultValuesForNulls);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("OnDemandCaption") { DefaultValuesForNulls = false }])));
        Assert.Equal(source, Property(doc, target, "OnDemandCaption").Formula);
        Assert.False(Property(doc, target, "OnDemandCaption").DefaultValuesForNulls);
        Assert.True(Property(doc, target, "PreviewTabCaption").DefaultValuesForNulls);
        Assert.True(doc.Layout.Scripts.Single(s => s.Ordinal == field.Ordinal).DefaultValuesForNulls);
        var edited = doc.SetObjectFormat(new(target, [new("OnDemandCaption", Formula: "\"New caption\"")]));
        doc = ReportDocument.Open(edited);
        Assert.Equal(source, doc.Layout.Scripts.Single(s => s.Ordinal == field.Ordinal).Text);
        Assert.Equal("\"New caption\"", Property(doc, target, "OnDemandCaption").Formula);
        var wrapper = TslvReader.ReadAll(Payload(edited)).Single(r => r.Tag == 163);
        byte[] expectedTail = [..String("@Parcel caption"), 0x80, 1, ..UInt16(field.Ordinal), 0, 1];
        Assert.True(wrapper.Data.AsSpan().EndsWith(expectedTail));
        var unresolved = ReportDocument.Open(WithCaptionReferences(Imported(), [0, 1], named: true));
        Assert.Equal("readonly", Property(unresolved, Target(unresolved, "OrderView"), "OnDemandCaption").Input);
        Assert.Throws<ArgumentException>(() => unresolved.SetObjectFormat(new(Target(unresolved, "OrderView"), [new("OnDemandCaption", Formula: "\"Replacement\"")])));
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 2)]
    public async Task BlankSuppressionUsesEachParentLinkIndependently(bool both, int copies)
    {
        var file = WithCaptionReferences(Read("LinkedSubreport.rpt"), [0, 0]);
        var doc = ReportDocument.Open(file);
        var title = Find(Assert.Single(doc.Layout.Subreports).Layout, "Text1");
        doc = ReportDocument.Open(doc.SaveDesign(new DesignChanges { Labels = { [title.Id] = "Parcel lines" } }));
        foreach (string placement in both ? new[] { "ByName", "ByCity" } : new[] { "ByName" })
            doc = ReportDocument.Open(doc.SetObjectFormat(new(Target(doc, placement), [new("SuppressBlankSubreport", "true")])));
        var data = JsonSerializer.Deserialize<JsonElement>(Read("LinkedSubreport.json"));
        var result = await PrintedReport.RenderAsync(doc.SaveDesign(new()), data);
        var text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Equal(copies, text.Split("Parcel lines").Length - 1);
        foreach (var expected in new[] { "ParentA", "ParentB", "LineOne", "LineTwo", "LineAlt" }) Assert.Contains(expected, text);
        Assert.DoesNotContain("Orphan", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SectionExpertReleasesBlankSubreportSpaceButKeepsPopulatedRowsAndOtherControls(bool linked)
    {
        var doc = ReportDocument.Open(linked ? WithCaptionReferences(Read("LinkedSubreport.rpt"), [0, 0]) : ReportDocument.CreateBlank());
        int detail = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        var section = new FormatTarget("", Section: detail);
        JsonElement data;
        if (linked)
        {
            foreach (var obj in doc.Layout.Sections[detail].Objects.Where(o => o.Kind != "Subreport").ToArray())
                doc = ReportDocument.Open(doc.DeleteControl(Find(doc.Layout, obj.Name).Id));
            foreach (string name in new[] { "ByName", "ByCity" })
                doc = ReportDocument.Open(doc.SetObjectFormat(new(Target(doc,name), [new("SuppressBlankSubreport", "true")])));
            data = JsonSerializer.Deserialize<JsonElement>(Read("LinkedSubreport.json"));
        }
        else
        {
            doc = ReportDocument.Open(doc.InsertControl(new("", detail, "Subreport", "OrderView", new(0, 0, 9000, 900))
                { Report = Read("ReportCustomer.rpt"), ReportName = "Orders.rpt" }));
            doc = ReportDocument.Open(doc.SetObjectFormat(new(Target(doc,"OrderView"), [new("SuppressBlankSubreport", "true")])));
            data = JsonSerializer.SerializeToElement(new { rows = new[] { new { } }, subreports = new { OrderView = Array.Empty<object>() } });
        }
        doc = ReportDocument.Open(doc.InsertControl(new("",footer,"Text","FooterMark",new(0,0,2400,260),"ENDMARK")));
        async Task<double> Position(ReportDocument source, bool hide)
        {
            byte[] bytes = source.SetObjectFormat(new(section, [new("SuppressBlankSection", hide ? "true" : "false")]));
            var result = await PrintedReport.RenderAsync(bytes, data);
            Assert.Empty(result.Warnings);
            using var pdf = PdfDocument.Open(result.Pdf);
            var words = pdf.GetPages().SelectMany(p => p.GetWords()).ToArray();
            if (linked)
            {
                foreach (string name in new[] { "LineOne", "LineTwo", "LineAlt" }) Assert.Contains(words, w => w.Text == name);
                Assert.DoesNotContain(words, w => w.Text == "Orphan");
            }
            return Assert.Single(words, w => w.Text == "ENDMARK").BoundingBox.Bottom;
        }
        double before = await Position(doc, false);
        double after = await Position(doc, true);
        Assert.True(after - before > 20, $"The footer should move up when a blank section disappears ({before} -> {after}).");
        if (linked)
        {
            // The city of the second parent, which has no lines, is null. That condition has no value, and the section is blank still.
            var rows = JsonNode.Parse(data.GetRawText())!;
            rows["rows"]![1]!["CustomerCity"] = null;
            data = JsonSerializer.SerializeToElement(rows);
            var condition = ReportDocument.Open(doc.SetObjectFormat(new(section, [new("SectionSuppress", "false", Formula: "{CReport_Models_Customer.CustomerCity} > \"Zz\"", Syntax: "Crystal")])));
            Assert.Equal(after, await Position(condition, true), 2);
        }
        var sibling = ReportDocument.Open(doc.InsertControl(new("",detail,"Text","Sibling",new(20,0,2400,260),"KEEP")));
        Assert.Equal(await Position(sibling, false), await Position(sibling, true), 2);
    }

    [Fact]
    public async Task AChildThatDiscardsAllGroupsReleasesBlankSectionSpace()
    {
        var child = GroupOrderPrintTests.SetOrder(GroupOrderPrintTests.Report(), "Specified",
            GroupOrderPrintTests.Named("Separate", GroupOrderPrintTests.Group("Keep", "Equal", "North")));
        child = GroupOrderAuthoringTests.WithOthers(child, 1);
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("parent", [new("key", TableColumnType.Number)]));
        int detail = CrewReport.Section(doc, "Details");
        doc = ReportDocument.Open(doc.InsertControl(new("", detail, "Subreport", "Orders", new(0, 0, 8500, 900))
            { Report = child, ReportName = "Orders" }));
        doc = ReportDocument.Open(doc.SetObjectFormat(new(Target(doc, "Orders"), [new("SuppressBlankSubreport", "true")])));
        doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: detail), [new("SuppressBlankSection", "true")])));
        var file = doc.InsertControl(new("", CrewReport.Section(doc, "Report footer"), "Text", "Mark", new(0, 0, 2600, 260), "ENDMARK"));
        async Task<double> Position(params string[] regions)
        {
            var rows = regions.Select(region => new { region, id = 1, amount = 9 });
            var result = await PrintedReport.RenderAsync(file, JsonSerializer.SerializeToElement(new {
                rows = new[] { new { key = 1 } }, subreports = new { Orders = rows }
            }));
            Assert.Empty(result.Warnings);
            using var pdf = PdfDocument.Open(result.Pdf);
            var words = pdf.GetPage(1).GetWords().ToArray();
            Assert.Equal(regions.Contains("North"), words.Any(w => w.Text == "Keep"));
            return Assert.Single(words, w => w.Text == "ENDMARK").BoundingBox.Bottom;
        }
        double empty = await Position();
        Assert.Equal(empty, await Position("South"), 2);
        Assert.True(await Position("North") < empty);
    }

    // Native link fixtures have short older tails. Give each test placement two real
    // variable-length caption references and the requested optional flag, leaving its links intact.
    private static byte[] WithCaptionReferences(byte[] file, byte[] tail, bool named = false) =>
        ReplaceContents(file, "", envelope =>
        {
            var bytes = ContentsCodec.Decode(envelope);
            using var output = new MemoryStream();
            int next = 0;
            foreach (var record in TslvReader.ReadAll(bytes).Where(r => r.Tag == 163))
            {
                output.Write(bytes.AsSpan(next, record.StreamOffset - next));
                int headerEnd = 8 + record.ParseChildren()[0].Data.Length;
                byte[] caption = named ? [..String("@Parcel caption"), 1, 0, 17] : [..String(""), 0, 255, 255];
                byte[] tab = named ? [..String("@Preview title"), 0x80, 1, 0, 25] : [..String(""), 0, 255, 255];
                output.Write(Frame(163, [..record.Data.AsSpan(0, headerEnd + 8), ..caption, ..tab, ..tail]));
                next = record.StreamOffset + 8 + record.Data.Length;
            }
            output.Write(bytes.AsSpan(next));
            return ContentsCodec.Encode(output.ToArray(), envelope);
        });
}
