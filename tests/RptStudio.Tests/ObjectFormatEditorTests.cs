using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public class ObjectFormatEditorTests
{
    private static byte[] Example => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private static FormatTarget Target(ReportDocument doc, string name) =>
        new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value);
    private static FormatProperty Property(ReportDocument doc, FormatTarget target, string key) =>
        doc.InspectFormat(target).Properties.Single(p => p.Key == key);

    [Fact]
    public async Task TooltipsAndWebsiteFormulasRetainTheirNativeDefaultsAndFollowEachRow()
    {
        var design = ReportDocument.Open(Example);
        var target = Target(design, "DetName");
        const string fallback = "https://example.invalid/all";
        const string dynamicLink = """Formula = "https://example.invalid/" & {customer.account_code}""";
        var changed = design.SetObjectFormat(new(target, [
            new("ToolTip", Value:"All customers", Formula:"\"Customer \" & CurrentFieldValue", Syntax:"Crystal"),
            new("HyperlinkType", "0"), new("Hyperlink", Value:fallback, Formula:dynamicLink, Syntax:"Basic")]));
        var doc = ReportDocument.Open(changed);
        Assert.Equal("All customers", Property(doc, target, "ToolTip").Value);
        Assert.Equal(dynamicLink, Property(doc, target, "Hyperlink").Formula);
        // In SP40 the literal tooltip is field 12, while the two conditional formulas occupy slots 6 and 7.
        var block = Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(NativeReportFixture.Payload(changed))
            .Where(r => r.Tag == 253).Select(r => FormatProperties.Block.Read(r, 0, 0))
            .Single(b => b?.Cells.ElementAtOrDefault(12)?.Value == "All customers")!;
        Assert.Equal("Tool_Tip_Text", block.Slots[6].Name);
        Assert.Equal("Hyperlink_Text", block.Slots[7].Name);
        using var data = JsonDocument.Parse("""{"rows":[{"customer.name":"Alder","customer.account_code":"A1"},{"customer.name":"Birch","customer.account_code":"B2"}]}""");
        var (section, index) = doc.Layout.Sections.SelectMany((s, n) => s.Objects.Select((o, i) => (o, n, i)))
            .Where(p => p.o.Name == "DetName").Select(p => (p.n,p.i)).Single();
        foreach (var row in data.RootElement.GetProperty("rows").EnumerateArray())
        {
            var style = doc.PreviewRow("", row.GetRawText()).Sections[section].Objects[index].Styles!;
            Assert.Equal("Customer " + row.GetProperty("customer.name").GetString(), style["ToolTip"]);
            Assert.Equal("https://example.invalid/" + row.GetProperty("customer.account_code").GetString(), style["Hyperlink"]);
        }
        async Task<string[]> Links(byte[] bytes)
        {
            var result = await PrintedReport.RenderAsync(bytes, data.RootElement);
            Assert.Empty(result.Warnings);
            using var pdf = PdfDocument.Open(result.Pdf);
            return pdf.GetPages().SelectMany(p => p.GetHyperlinks()).Select(l => l.Uri).ToArray();
        }
        Assert.Equal(["https://example.invalid/A1", "https://example.invalid/B2"], await Links(changed));
        var cleared = doc.SetObjectFormat(new(target, [new("ToolTip", Formula:""), new("Hyperlink", Formula:"")]));
        var fixedValues = ReportDocument.Open(cleared).PreviewRow("", """{"customer.name":"Alder"}""").Sections[section].Objects[index].Styles!;
        Assert.Equal("All customers", fixedValues["ToolTip"]);
        Assert.Equal(fallback, fixedValues["Hyperlink"]);
        Assert.Equal([fallback, fallback], await Links(cleared));
        var disabled = doc.SetObjectFormat(new(target, [new("HyperlinkType", "6")]));
        var disabledLink = Property(ReportDocument.Open(disabled), target, "Hyperlink");
        Assert.Equal("", disabledLink.Value);
        Assert.Null(disabledLink.Formula);
        Assert.Equal("All customers", Property(ReportDocument.Open(disabled), target, "ToolTip").Value);
        Assert.Empty(await Links(disabled));
    }

    [Fact]
    public void AStoredLinkWithAnUndefinedTypeCanBeDisabledInTheFormatEditor()
    {
        var doc = ReportDocument.Open(Example);
        var target = Target(doc, "DetName");
        const string url = "https://example.invalid/native-file";
        var linked = doc.SetObjectFormat(new(target, [new("HyperlinkType", "0"), new("Hyperlink", url)]));
        var undefined = NativeReportFixture.ReplaceContents(linked, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var block = Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(payload).Where(r => r.Tag == 253)
                .Select(r => FormatProperties.Block.Read(r, r.StreamOffset, r.Data.Length + 8)).Single(b => b?.Cells[7].Value == url)!;
            block.SetValue(block.Cells[13], "6").CopyTo(payload, block.Offset);
            return ContentsCodec.Encode(payload, envelope);
        });
        var legacy = ReportDocument.Open(undefined);
        Assert.Equal("2", Property(legacy, target, "HyperlinkType").Value);
        var disabled = ReportDocument.Open(legacy.SetObjectFormat(new(target, [new("HyperlinkType", "6")])));
        Assert.Equal("6", Property(disabled, target, "HyperlinkType").Value);
        Assert.Equal("", Property(disabled, target, "Hyperlink").Value);
    }

    [Theory]
    [InlineData("4", "DetName", "{customer.name}", "https://example.invalid/field", "https://example.invalid/field")]
    [InlineData("5", "DetName", "\"mailto:\" & {customer.name}", "office@example.invalid", "mailto:office@example.invalid")]
    public async Task CurrentFieldLinksUseTheNativeSelectedField(string mode, string name, string formula, string raw, string expected)
    {
        var doc = ReportDocument.Open(Example);
        var target = Target(doc, name);
        var file = doc.SetObjectFormat(new(target, [new("HyperlinkType", mode)]));
        var link = Property(ReportDocument.Open(file), target, "Hyperlink");
        Assert.Equal(formula, link.Formula);
        Assert.Equal("Crystal", link.Syntax);
        using var rows = JsonDocument.Parse(JsonSerializer.Serialize(new { rows = new[] { new Dictionary<string, string> { ["customer.name"] = raw } } }));
        var printed = await PrintedReport.RenderAsync(file, rows.RootElement);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(expected, Assert.Single(pdf.GetPages().SelectMany(p => p.GetHyperlinks())).Uri);
        var email = doc.SetObjectFormat(new(target, [new("HyperlinkType", "1"), new("Hyperlink", "office@example.invalid")]));
        Assert.Equal("mailto:office@example.invalid", Property(ReportDocument.Open(email), target, "Hyperlink").Value);
        Assert.DoesNotContain(Property(doc, Target(doc, "DetCreditLimit"), "HyperlinkType").Choices!, choice => choice.Value is "4" or "5");
    }

    [Theory]
    [InlineData("0", "WhilePrintingRecords; Shared NumberVar n; n := n+1; \"https://example.invalid/\" & ToText(n,0)", "https://example.invalid/1", "https://example.invalid/2")]
    [InlineData("1", "\"mailto:team\" & {customer.account_code} & \"@example.invalid\"", "mailto:teamA@example.invalid", "mailto:teamB@example.invalid")]
    public async Task ChildLinksResolveAtTheirPrintedPlacement(string type, string formula, string first, string second)
    {
        var doc = ReportDocument.Open(Example);
        var child = doc.SetObjectFormat(new(Target(doc, "DetName"), [new("HyperlinkType", type), new("Hyperlink", Formula:formula)]));
        var parent = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(new("", 0, "Subreport", "Child", new(0,0,10500,700))
            { ReportName = "Child.rpt", Report = child });
        using var rows = JsonDocument.Parse("""{"rows":[{}],"subreports":{"Child.rpt":[{"customer.name":"Alder","customer.account_code":"A"},{"customer.name":"Birch","customer.account_code":"B"}]}}""");
        var result = await PrintedReport.RenderAsync(parent, rows.RootElement);
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Equal([first, second], pdf.GetPages().SelectMany(p => p.GetHyperlinks()).Select(l => l.Uri));
    }

    [Fact]
    public async Task NewConditionsOnAnOrdinaryFieldControlBothPdfGlyphSizeAndVisibility()
    {
        var doc = ReportDocument.Open(Example);
        var target = Target(doc, "DetName");
        Assert.Null(Property(doc, target, "FontSize").Formula);
        var saved = doc.SetObjectFormat(new(target, [
            new("Suppress", Formula:"{customer.credit_limit} = 0", Syntax:"Crystal"),
            new("FontSize", Value:"11", Formula:"Formula = IIf({customer.credit_limit} > 50, 20, 9)", Syntax:"Basic")]));
        var reopened = ReportDocument.Open(saved);
        Assert.Equal("Basic", Property(reopened, target, "FontSize").Syntax);
        Assert.Equal("11", Property(reopened, target, "FontSize").Value);
        using var rows = JsonDocument.Parse("""{"rows":[{"customer.name":"Birch","customer.credit_limit":90},{"customer.name":"Cedar","customer.credit_limit":5},{"customer.name":"Hidden","customer.credit_limit":0}]}""");
        var section = reopened.Layout.Sections.Select((s, i) => (s, i)).Single(s => s.s.Objects.Any(o => o.Name == "DetName"));
        int index = section.s.Objects.ToList().FindIndex(o => o.Name == "DetName");
        var evaluated = rows.RootElement.GetProperty("rows").EnumerateArray().Select(row =>
            reopened.PreviewRow("", row.GetRawText()).Sections[section.i].Objects[index]).ToArray();
        Assert.Equal("20", evaluated[0].Styles!["FontSize"]);
        Assert.Equal("9", evaluated[1].Styles!["FontSize"]);
        Assert.True(evaluated[2].Hidden);
        var print = await PrintedReport.RenderAsync(saved, rows.RootElement);
        using var pdf = PdfDocument.Open(print.Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).ToArray();
        var big = Assert.Single(words, w => w.Text == "Birch").Letters[0].PointSize;
        var small = Assert.Single(words, w => w.Text == "Cedar").Letters[0].PointSize;
        Assert.True(big > small * 1.9);
        Assert.DoesNotContain(words, w => w.Text == "Hidden");
    }

    [Theory]
    [InlineData("Crystal", "{customer.credit_limit} = 0")]
    [InlineData("Basic", "Formula = {customer.credit_limit} = 0")]
    public async Task IdenticalSuppressConditionsKeepTheirOwnNullTreatmentInPreviewAndPdf(string dialect, string formula)
    {
        var doc = ReportDocument.Open(Example);
        var target = Target(doc, "DetName");
        var section = doc.Layout.Sections.ToList().FindIndex(s => s.Objects.Any(o => o.Name == "DetName"));
        var band = new FormatTarget("", Section: section);
        var condition = new PropertyEdit("Suppress", Formula: formula, Syntax: dialect) { DefaultValuesForNulls = true };
        doc = ReportDocument.Open(doc.SetObjectFormat(new(target, [condition])));
        doc = ReportDocument.Open(doc.SetObjectFormat(new(band, [condition with { Key = "SectionSuppress", DefaultValuesForNulls = false }])));
        using var data = JsonDocument.Parse("""[{"name":"Alder","tier":"Silver","credit_limit":null},{"name":"Birch","tier":"Gold","credit_limit":5}]""");
        var row = data.RootElement[0].GetRawText();
        int placement = doc.Layout.Sections[section].Objects.ToList().FindIndex(o => o.Name == "DetName");
        var original = doc.PreviewRow("", row).Sections[section];
        Assert.False(original.Hidden);
        Assert.True(original.Objects[placement].Hidden);
        var pdf = await PrintedReport.RenderAsync(doc.SaveDesign(new()), data.RootElement);
        string text = PrintedReport.ReadPage(pdf.Pdf, 1).Text;
        Assert.DoesNotContain("Alder", text);
        Assert.Contains("Birch", text);
        Assert.Equal(formula, Property(doc, band, "SectionSuppress").Formula);
        var mode = new PropertyEdit("Suppress") { DefaultValuesForNulls = false };
        var before = NativeReportFixture.Payload(doc.SaveDesign(new()));
        var toggled = doc.SetObjectFormat(new(target, [mode]));
        Assert.Single(before.Zip(NativeReportFixture.Payload(toggled)), pair => pair.First != pair.Second);
        doc = ReportDocument.Open(toggled);
        Assert.False(Property(doc, target, "Suppress").DefaultValuesForNulls);
        Assert.False(doc.PreviewRow("", row).Sections[section].Objects[placement].Hidden);
        pdf = await PrintedReport.RenderAsync(toggled, data.RootElement);
        Assert.Contains("Alder", PrintedReport.ReadPage(pdf.Pdf, 1).Text);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(band, [mode with { Key = "SectionSuppress", DefaultValuesForNulls = true }])));
        Assert.True(doc.PreviewRow("", row).Sections[section].Hidden);
        pdf = await PrintedReport.RenderAsync(doc.SaveDesign(new()), data.RootElement);
        Assert.DoesNotContain("Alder", PrintedReport.ReadPage(pdf.Pdf, 1).Text);
    }

    [Fact]
    public async Task SharedFontFormulaIsEvaluatedForBothPlacementsAndDetachesOnAModeOnlyEdit()
    {
        var doc = ReportDocument.Open(Example);
        var name = Target(doc, "DetName");
        var account = Target(doc, "DetAccount");
        const string source = "If {customer.credit_limit} = 0 Then 18 Else 8";
        doc = ReportDocument.Open(doc.SetObjectFormat(new(name, [new("FontSize", "8", Formula: source) { DefaultValuesForNulls = true }])));
        var bytes = doc.SetObjectFormat(new(account, [new("FontSize", Formula: "12")]));
        // Both placements reference the same private formula in this native template.
        var shared = NativeReportFixture.ReplaceContents(bytes, "", contents =>
        {
            var payload = ContentsCodec.Decode(contents);
            var records = Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(payload);
            var fields = NativeFormula.Read(payload, records).OfType<NativeFormula>().Where(f => f.Name == "Font_Size").ToArray();
            int keep = fields.Single(f => f.Text == source).Ordinal, replace = fields.Single(f => f.Text == "12").Ordinal;
            var block = records.Single(r => r.Tag == 257 && NativeConditions.Hooks(r, 256).Any(h => h.Ordinal == replace));
            int pos = 8 + block.ParseChildren()[0].Data.Length;
            for (int slot = 0; slot <= 1; slot++)
            {
                block.ReadMutf8String(pos, out int count);
                pos += count + 3;
            }
            // The two-byte ordinal is XOR-encoded with the containing TSLV mask.
            int end = block.StreamOffset + 8 + pos;
            payload[end - 2] ^= (byte)((keep ^ replace) >> 8);
            payload[end - 1] ^= (byte)(keep ^ replace);
            return ContentsCodec.Encode(payload, contents);
        });
        using var data = JsonDocument.Parse("""[{"name":"Alder","account_no":"RefOne","tier":"Silver","credit_limit":null}]""");
        async Task<double> Check(byte[] template, string? nameSize)
        {
            var design = ReportDocument.Open(template);
            var expected = new Dictionary<string, string?> { ["DetName"] = nameSize, ["DetAccount"] = "18" };
            var preview = design.PreviewRow("", data.RootElement[0].GetRawText());
            foreach (var (section, i) in design.Layout.Sections.Select((section, i) => (section, i)))
                foreach (var (obj, j) in section.Objects.Select((obj, j) => (obj, j)))
                    if (expected.TryGetValue(obj.Name, out var size)) Assert.Equal(size, preview.Sections[i].Objects[j].Styles?.GetValueOrDefault("FontSize"));
            var print = await PrintedReport.RenderAsync(template, data.RootElement);
            using var pdf = PdfDocument.Open(print.Pdf);
            return Assert.Single(pdf.GetPages().SelectMany(p => p.GetWords()), word => word.Text == "Alder").Letters[0].PointSize;
        }
        var big = await Check(shared, "18");
        doc = ReportDocument.Open(shared);
        Assert.Throws<ArgumentException>(() => doc.ValidateFormatFormula(
            doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetName").Id + "#FontSize", "24"));
        var revised = doc.SetObjectFormat(new(name, [new("FontSize") { DefaultValuesForNulls = false }]));
        var small = await Check(revised, null);
        Assert.True(big > small * 1.9);
        doc = ReportDocument.Open(revised);
        Assert.True(Property(doc, account, "FontSize").DefaultValuesForNulls);
        Assert.False(Property(doc, name, "FontSize").DefaultValuesForNulls);
        // A genuinely new condition starts in Exceptions mode even if its cleared slot used defaults.
        doc = ReportDocument.Open(doc.SetObjectFormat(new(account, [new("FontSize", Formula: "")])));
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(account, [new("FontSize") { DefaultValuesForNulls = true }])));
        doc = ReportDocument.Open(doc.SetObjectFormat(new(account, [new("FontSize", Formula: source)])));
        Assert.False(Property(doc, account, "FontSize").DefaultValuesForNulls);
    }

    [Theory]
    [InlineData("Formula = 22")]
    [InlineData("Formula = IIf(PageNumber = TotalPageCount, 22, 9)")]
    public async Task FontSizeInAPageHeaderPrintsWithNoData(string formula)
    {
        var design = ReportDocument.Open(Example);
        var label = design.Layout.Scripts.Single(s => s.Name == "LblName");
        var original = design.SetScript(new("", label.Name, "Crystal", "String", "\"Hdr\"") { Ordinal = label.Ordinal });
        var doc = ReportDocument.Open(original);
        var target = Target(doc, "HeadName");
        var edited = doc.SetObjectFormat(new(target, [new("FontSize", Formula: formula, Syntax: "Basic")]));
        using var rows = JsonDocument.Parse("""{"rows":[]}""");
        async Task<double> Points(byte[] data)
        {
            var print = await PrintedReport.RenderAsync(data, rows.RootElement);
            using var pdf = PdfDocument.Open(print.Pdf);
            return pdf.GetPages().SelectMany(p => p.GetWords()).Single(w => w.Text == "Hdr").Letters[0].PointSize;
        }
        var baseline = await Points(doc.SetObjectFormat(new(target, [new("FontSize", Value: "22")])));
        Assert.Equal(baseline, await Points(edited), 2);
        Assert.NotEqual(baseline, await Points(original));
    }

    [Theory]
    [InlineData("DetName", true)]
    [InlineData("DetName", false)]
    [InlineData("Text1", false)]
    public async Task CommonLineLimitSurvivesReopenAndCapsThePrintedPlacement(string name, bool explicitBreaks)
    {
        string[] lines = ["GreenLine", "RedLine", "BlueLine", "PinkLine", "AmberLine"];
        string value = string.Join(explicitBreaks ? "\r\n" : " ", lines);
        bool field = name == "DetName";
        var doc = ReportDocument.Open(field ? Example : File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt")));
        var target = Target(doc, name);
        if (!field)
        {
            var label = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);
            doc = ReportDocument.Open(doc.SaveDesign(new DesignChanges { Labels = { [label.Id] = value } }));
        }
        var rows = JsonSerializer.SerializeToElement(new[] { new Dictionary<string, string> { ["customer.name"] = value } });
        Assert.Equal("Common", Property(doc, target, "MaxLines").Tab);
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("MaxLines", "-1")])));
        foreach (int limit in new[] { 1, 2, 0 })
        {
            var saved = doc.SetObjectFormat(new(target, [new("CanGrow", "true"), new("Width", "1010"), new("MaxLines", limit.ToString())]));
            var reopened = ReportDocument.Open(saved);
            Assert.Equal(limit.ToString(), Property(reopened, target, "MaxLines").Value);
            Assert.Equal(saved, reopened.SetObjectFormat(new(target, [new("MaxLines", limit.ToString())])));
            var print = await PrintedReport.RenderAsync(saved, rows);
            using var pdf = PdfDocument.Open(print.Pdf);
            var words = pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text).ToHashSet();
            Assert.Equal(lines.Take(limit == 0 ? lines.Length : limit), lines.Where(words.Contains));
        }
    }

    [Fact]
    public async Task LinkedSubreportPlacementsKeepTheirLineLimitAcrossSimultaneousPrints()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.rpt")));
        var child = doc.Layout.Subreports.Single();
        var field = child.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "CustomerName1");
        var target = new FormatTarget(child.Id, field.FormatIndex!.Value);
        using var rows = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json"))
            .Replace("LineOne", "GreenLine\\r\\nRedLine\\r\\nBlueLine\\r\\nPinkLine"));
        async Task<string> Render(int limit)
        {
            byte[] report = doc.SetObjectFormat(new(target, [new("CanGrow", "true"), new("Width", "1100"), new("MaxLines", limit.ToString())]));
            var printed = await PrintedReport.RenderAsync(report, rows.RootElement);
            using var pdf = PdfDocument.Open(printed.Pdf);
            return string.Join(" ", pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text));
        }
        var output = await Task.WhenAll(Render(1), Render(2));
        Assert.All(output, page => { Assert.Contains("GreenLine", page); Assert.Contains("ParentA", page); Assert.DoesNotContain("BlueLine", page); });
        Assert.DoesNotContain("RedLine", output[0]);
        Assert.Contains("RedLine", output[1]);
    }

    [Fact]
    public void ExistingHooksAndClearedSlotsAreIndependentEvenWithTheSameReservedName()
    {
        var doc = ReportDocument.Open(Example);
        var a = Target(doc, "DetName"); var b = Target(doc, "DetAccount");
        byte[] Save(ReportDocument d, FormatTarget t, string text) => d.SetObjectFormat(new(t, [new("FontSize", Formula: text, Syntax: "Crystal")]));
        doc = ReportDocument.Open(Save(doc, a, "18"));
        doc = ReportDocument.Open(Save(doc, b, "11"));
        doc = ReportDocument.Open(Save(doc, a, ""));
        Assert.Null(Property(doc, a, "FontSize").Formula);
        Assert.Equal("11", Property(doc, b, "FontSize").Formula);
        var before = NativeReportFixture.Payload(Save(doc, b, "11"));
        var again = Save(doc, a, "20");
        var records = Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(before);
        Assert.Equal(records.Count(r => r.Tag == 119), Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(NativeReportFixture.Payload(again)).Count(r => r.Tag == 119));
        Assert.Equal("20", Property(ReportDocument.Open(again), a, "FontSize").Formula);
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(b, [new("FontSize", Value: "16"), new("Suppress", Formula: "123", Syntax: "Basic")])));
        Assert.Equal("9", Property(doc, b, "FontSize").Value);
    }

    [Fact]
    public void CrossTabExpertKeepsAxisAndStyleChangesSeparateFromObjectFormatting()
    {
        var report = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt")));
        var obj = report.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var target = Target(report, obj.Name);
        Assert.Equal("Format Object", obj.FormatCommand);
        Assert.Equal(["Common", "Border", "Hyperlink"], report.InspectFormat(target with { FormatDialog = true }).Properties.Select(p => p.Tab).Distinct());
        Assert.Contains(report.InspectFormat(target).Properties, p => p.Key == "Left");
        var expert = target with { CrossTabExpert = true };
        var sheet = report.InspectFormat(expert);
        Assert.Equal(["Cross-Tab", "Customize Style"], sheet.Properties.Select(p => p.Tab).Distinct());
        Assert.Contains(sheet.Properties, p => p.Key == "RowFields" && p.Value!.Contains("AgingBucket"));
        Assert.Contains(sheet.Properties, p => p.Key == "SuppressRowGrandTotals" && p.Value == "false");
        Assert.Throws<ArgumentException>(() => report.SetObjectFormat(new(expert, [new("Left", "1200")])));
        Assert.Throws<ArgumentException>(() => report.SetObjectFormat(new(expert, [new("SuppressRowGrandTotals", "unknown")])));
        var bytes = report.SetObjectFormat(new(expert, [new("SuppressRowGrandTotals", "true"), new("ShowGrid", "false")]));
        var reopened = ReportDocument.Open(bytes);
        Assert.Equal("false", Property(reopened, target, "RowTotals").Value);
        Assert.Equal("true", Property(reopened, target, "ColumnTotals").Value);
        Assert.Equal("false", Property(reopened, target, "ShowGrid").Value);
        Assert.Equal("true", Property(reopened, expert, "SuppressRowGrandTotals").Value);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void CrossTabEditsReadTheSapGridFlagAndPreserveMixedWordsDuringTotalsEdits(bool first, bool second)
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
        var bytes = NativeReportFixture.ReplaceContents(original, "", stream => {
            var payload = ContentsCodec.Decode(stream);
            int offset = GridWords(payload);
            // Both words are in the nested tag-184 definition inside the tag-185 wrapper.
            payload[offset + 1] = (byte)((first ? 1 : 0) ^ 184 ^ 185);
            payload[offset + 3] = (byte)((second ? 1 : 0) ^ 184 ^ 185);
            return ContentsCodec.Encode(payload, stream);
        });
        var doc = ReportDocument.Open(bytes);
        var target = Target(doc, "CrossTab1") with { CrossTabExpert = true };
        Assert.Equal(second ? "true" : "false", Property(doc, target, "ShowGrid").Value);
        var kept = doc.SetObjectFormat(new(target, [new("SuppressRowGrandTotals", "true")]));
        Assert.Equal((first, second), StoredGrid(kept));
        var toggled = ReportDocument.Open(kept).SetObjectFormat(new(target, [new("ShowGrid", second ? "false" : "true")]));
        Assert.Equal((!second, !second), StoredGrid(toggled));

        static int GridWords(byte[] payload)
        {
            var wrapper = Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(payload).Single(r => r.Tag == 185);
            var definition = wrapper.ParseChildren().First();
            var header = definition.ParseChildren().First();
            return wrapper.StreamOffset + 24 + header.Data.Length;
        }

        static (bool, bool) StoredGrid(byte[] data)
        {
            var payload = NativeReportFixture.Payload(data);
            int start = GridWords(payload);
            return ((payload[start + 1] ^ 184 ^ 185) != 0, (payload[start + 3] ^ 184 ^ 185) != 0);
        }
    }

    [Fact]
    public void SubreportPlacementKeepsGeometryAndLinksInProperties()
    {
        var report = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.rpt")));
        var target = Target(report, "ByName");
        var placement = report.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "ByName");
        Assert.Equal("Format Object", placement.FormatCommand);
        Assert.Contains(report.InspectFormat(target).Properties, p => p.Key == "Links");
        var dialog = report.InspectFormat(target with { FormatDialog = true }).Properties;
        Assert.DoesNotContain(dialog, p => p.Tab == "Position" || p.Key == "Links");
        Assert.Contains(dialog, p => p.Key == "OnDemand" && p.Tab == "Subreport");
        Assert.Throws<ArgumentException>(() => report.InspectFormat(target with { CrossTabExpert = true }));
    }

    [Fact]
    public void CrossTabTotalCaptionAndNumericSummaryOfferTheirOwnFontControls()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt")));
        var cells = doc.Layout.Sections.SelectMany(s => s.Objects).Where(o => o.GridId != null).ToArray();
        var total = cells.Single(o => o.FormatIndex == 2);
        var amount = cells.Single(o => o.FormatIndex == 10);
        Assert.Equal(total.GridId, amount.GridId);
        Assert.Equal("Total", total.Text);
        foreach (var cell in new[] { total, amount })
        {
            var properties = doc.InspectFormat(new("", cell.FormatIndex!.Value) { FormatDialog = true }).Properties;
            Assert.Equal("Format Object", cell.FormatCommand);
            Assert.Equal(["Common", "Border", "Font", cell == total ? "Paragraph" : "Number", "Hyperlink"],
                properties.Select(p => p.Tab).Distinct());
            Assert.Equal(cell == total ? 0 : 6, properties.Count(p => p.Tab == "Font" && p.ResultType != null));
        }
        var amountTarget = new FormatTarget("", amount.FormatIndex!.Value) { FormatDialog = true };
        var otherSum = amountTarget with { Index = 8 };
        string? otherDecimals = Property(doc, otherSum, "DecimalPlaces").Value;
        Assert.Equal("true", Property(doc, amountTarget, "SystemDefaults").Value);
        var unchanged = ReportDocument.Open(doc.SetObjectFormat(new(amountTarget, [new("DecimalPlaces", "2")])));
        Assert.Equal("true", Property(unchanged, amountTarget, "SystemDefaults").Value);
        var edited = ReportDocument.Open(doc.SetObjectFormat(new(amountTarget, [new("DecimalPlaces", "4")])));
        Assert.Equal("4", Property(edited, amountTarget, "DecimalPlaces").Value);
        Assert.Equal("false", Property(edited, amountTarget, "SystemDefaults").Value);
        Assert.Equal(otherDecimals, Property(edited, otherSum, "DecimalPlaces").Value);
        Assert.Equal(Property(doc, otherSum, "SystemDefaults").Value, Property(edited, otherSum, "SystemDefaults").Value);
        var explicitMode = ReportDocument.Open(doc.SetObjectFormat(new(amountTarget, [new("SystemDefaults", "true"), new("DecimalPlaces", "4")])));
        Assert.Equal("true", Property(explicitMode, amountTarget, "SystemDefaults").Value);
    }

    [Fact]
    public void LinkedFieldHeadingHasTheTextFormatDialogAndKeepsItsFieldInProperties()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt")));
        var heading = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Text7");
        Assert.Equal("Field heading", heading.Kind);
        Assert.Equal("Format Object", heading.FormatCommand);
        var target = Target(doc, "Text7");
        var dialog = doc.InspectFormat(target with { FormatDialog = true }).Properties;
        Assert.Equal(["Common", "Border", "Font", "Paragraph", "Hyperlink"], dialog.Select(p => p.Tab).Distinct());
        var fonts = dialog.Where(p => p.Tab == "Font").ToArray();
        Assert.Equal(6, fonts.Length);
        Assert.All(fonts, p => { Assert.NotNull(p.Value); Assert.Null(p.ResultType); });
        Assert.Contains(doc.InspectFormat(target).Properties, p => p.Value == "name2");
        var historical = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("FontSize", Formula: "18")])));
        Assert.Equal("18", Property(historical, target, "FontSize").Formula);
        var savedHeading = historical.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Text7");
        Assert.DoesNotContain(savedHeading.AppliedFormatRules, rule => rule.Property == "FontSize");
    }

    [Fact]
    public void TextObjectFormatKeepsLiteralFontsAndPreservesRulesFromOlderFiles()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt")));
        var target = Target(doc, "Text1");
        var oldRule = new PropertyEdit("FontSize", Formula: "Formula = 18", Syntax: "Basic") { DefaultValuesForNulls = true };
        doc = ReportDocument.Open(doc.SetObjectFormat(new(target, [oldRule])));
        var dialog = doc.InspectFormat(target with { FormatDialog = true }).Properties;
        Assert.Equal(["Common", "Border", "Font", "Paragraph", "Hyperlink"], dialog.Select(p => p.Tab).Distinct());
        Assert.All(dialog.Where(p => p.Tab == "Font"), p =>
        {
            Assert.Null(p.ResultType);
            Assert.Null(p.Formula);
            Assert.Null(p.Syntax);
            Assert.Null(p.DefaultValuesForNulls);
        });
        Assert.Contains(dialog, p => p.Key == "FontSize" && p.Input == "size");
        foreach (var key in new[] { "Suppress", "CanGrow", "KeepTogether" })
            Assert.Contains(dialog, p => p.Key == key && p.ResultType == "Boolean");
        Assert.DoesNotContain(dialog, p => p.Key is "Caption" or "Left" or "DisplayString");
        doc = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("FontSize", "15"), new("Suppress", Formula: "False")])));
        var size = Property(doc, target, "FontSize");
        Assert.Equal("15", size.Value);
        Assert.Equal(oldRule.Formula, size.Formula);
        Assert.Equal("Basic", size.Syntax);
        Assert.True(size.DefaultValuesForNulls);
        Assert.Equal("False", Property(doc, target, "Suppress").Formula);
        Assert.Equal("Text", Property(doc, target, "Caption").Tab);
        Assert.Equal("Position", Property(doc, target, "Left").Tab);
    }

    [Fact]
    public async Task StaticLabelPrintsWithItsSavedFontWhenItHasOlderFontRules()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt")));
        var target = Target(doc, "Text1");
        var baseline = doc.SetObjectFormat(new(target, [new("Caption", "SizeProbeWord"), new("FontSize", "8")]));
        var saved = ReportDocument.Open(baseline).SetObjectFormat(new(target, [
            new("FontName", Formula: "\"Courier New\""), new("FontSize", Formula: "16"), new("FontStyle", Formula: "3"),
            new("FontColor", Formula: "crRed"), new("Underline", Formula: "True"), new("Strikeout", Formula: "True")]));
        var reopened = ReportDocument.Open(saved);
        var (section, index) = reopened.Layout.Sections.SelectMany((s, i) => s.Objects.Select((o, j) => (o, i, j)))
            .Where(p => p.o.Name == "Text1").Select(p => (p.i, p.j)).Single();
        const string row = """{"Customer.CustomerName":"Example"}""";
        var preview = reopened.PreviewRow("", row).Sections[section].Objects[index];
        Assert.Null(preview.Color);
        Assert.Null(preview.Bold);
        Assert.Null(preview.Italic);
        Assert.Null(preview.Styles);
        Assert.Equal("16", Property(reopened, target, "FontSize").Formula);
        using var rows = JsonDocument.Parse("[" + row + "]");
        async Task<(string? Font, double Size)> PrintedFont(byte[] bytes)
        {
            var result = await PrintedReport.RenderAsync(bytes, rows.RootElement);
            using var pdf = PdfDocument.Open(result.Pdf);
            var letter = pdf.GetPages().SelectMany(p => p.GetWords()).First(w => w.Text == "SizeProbeWord").Letters[0];
            return (letter.FontName, letter.PointSize);
        }
        Assert.Equal(await PrintedFont(baseline), await PrintedFont(saved));
    }

    [Fact]
    public void NumberAndTextFieldsOfferTheirOwnTabsAndSaveStaticBorderAndFontTogether()
    {
        var doc = ReportDocument.Open(Example);
        var number = Target(doc, "DetCreditLimit"); var text = Target(doc, "DetName");
        var properties = doc.InspectFormat(text).Properties;
        Assert.DoesNotContain(properties, p => p.Tab == "Number");
        Assert.Contains(properties, p => p.Key == "Left" && p.Tab == "Position");
        Assert.Contains(properties, p => p.Key == "SourceField" && p.Tab == "Field");
        var dialog = doc.InspectFormat(text with { FormatDialog = true });
        Assert.Equal(["Common", "Border", "Font", "Paragraph", "Hyperlink"], dialog.Properties.Select(p => p.Tab).Distinct());
        Assert.Equal(6, dialog.Properties.Count(p => p.Tab == "Font" && p.ResultType != null));
        Assert.Contains(doc.InspectFormat(number with { FormatDialog = true }).Properties, p => p.Key == "DecimalPlaces");
        var outFile = doc.SetObjectFormat(new(number, [new("DecimalPlaces","1"),new("BackColor","#AABBCC"),
            new("LeftLine","1"), new("FontStyle","3"),new("FontName","Courier New"), new("FontSize","12.5")]));
        var updated = ReportDocument.Open(outFile);
        foreach (var (key, value) in new[]{("DecimalPlaces","1"),("BackColor","#AABBCC"),("LeftLine","1"),
            ("FontStyle","3"),("FontName","Courier New"),("FontSize","12.5")})
            Assert.Equal(value, Property(updated, number, key).Value);
        var field = updated.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetCreditLimit");
        Assert.Equal("#AABBCC", field.Background);
        Assert.True(field.Font!.Bold && field.Font.Italic);
    }
}
