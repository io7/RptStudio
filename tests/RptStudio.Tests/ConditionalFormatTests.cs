using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class ConditionalFormatTests
{
    private const string FontColorRuleId = ":385#FontColor";
    private const string SectionBackRuleId = "s:5#SectionBackColor";
    private static byte[] Scorecard() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CarrierScorecard.rpt"));
    private static byte[] Fixture() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ConditionalFormatDialects.rpt"));
    private static string ScorecardData => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CarrierScorecard.json"));

    internal static byte[] DeriveFixture(byte[] scorecard) => NativeReportFixture.ReplaceContents(scorecard, "", contents =>
    {
        var payload = ContentsCodec.Decode(contents);
        var formula = NativeFormula.Read(payload, TslvReader.ReadAll(payload)).Single(f => f?.Name == "Section_Back_Color")!;
        using var output = new MemoryStream();
        output.Write(payload, 0, formula.Wrapper.StreamOffset);
        formula.Write(output, payload, "formula = IIf({@IsUnderperformer}, RGB(255, 220, 220), crWhite)", formula.Dependencies, basic: true);
        output.Write(payload, formula.End, payload.Length - formula.End);
        return ContentsCodec.Encode(output.ToArray(), contents);
    });

    // Move GroupCarrierName's tag-257 condition from slot 0 (@Font_Color) to slot 4 (@Font_Style)
    // and replace the formula name & body with a conditional font style rule.
    private static byte[] DeriveFontStyleFixture(byte[] scorecard, string body, bool basic) => NativeReportFixture.ReplaceContents(scorecard, "", contents =>
    {
        var payload = ContentsCodec.Decode(contents);
        var chunks = TslvReader.ReadAll(payload);
        var formula = NativeFormula.Read(payload, chunks).Single(f => f?.Name == "Font_Color")!;
        var fontProps = chunks.Single(r => r.Tag == 257 && r.Data.Length > 20 &&
            Encoding.ASCII.GetString(r.Data).Contains("@Font_Color", StringComparison.Ordinal));
        // Build a tag-257 record with the same tag-256 color child, 4 empty slots, slot 4 = @Font_Style -> ord, 1 empty slot.
        var inner = fontProps.ParseChildren().First(c => c.Tag == 256);
        using var propsBody = new MemoryStream();
        propsBody.Write(fontProps.Data, 0, 8 + inner.Data.Length);
        byte[] emptySlot = [0, 0, 0, 1, 0, 0, 0xff, 0xff];
        for (int i = 0; i < 4; i++) propsBody.Write(emptySlot);
        byte[] hookName = Encoding.UTF8.GetBytes("@Font_Style");
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, hookName.Length + 1);
        propsBody.Write(word);
        propsBody.Write(hookName);
        propsBody.WriteByte(0);
        propsBody.WriteByte(1); // formula pool
        BinaryPrimitives.WriteInt16BigEndian(word, (short)formula.Ordinal);
        propsBody.Write(word[..2]);
        propsBody.Write(emptySlot);
        byte[] newPropsData = propsBody.ToArray();

        // Also rename the formula's tag-113 definition from Font_Color to Font_Style.
        byte[] wrapperRaw;
        using (var ms = new MemoryStream())
        {
            formula.Write(ms, payload, body, formula.Dependencies, basic: basic);
            wrapperRaw = ms.ToArray();
        }
        // Rewrite the tag-113 name inside wrapperRaw (same byte length: "Font_Color" -> "Font_Style" = 10 bytes!).
        // Wrapper XOR = 119, Body XOR = 118, Def XOR = 113 -> combined XOR on tag-113 payload = 119 ^ 118 ^ 113.
        byte nameXor = 119 ^ 118 ^ 113;
        byte[] oldName = Encoding.ASCII.GetBytes("Font_Color").Select(b => (byte)(b ^ nameXor)).ToArray();
        byte[] newName = Encoding.ASCII.GetBytes("Font_Style").Select(b => (byte)(b ^ nameXor)).ToArray();
        int nameAt = wrapperRaw.AsSpan().IndexOf(oldName);
        Assert.True(nameAt > 0);
        newName.CopyTo(wrapperRaw, nameAt);

        var replacements = new SortedDictionary<int, (int End, byte[] Bytes)>
        {
            [formula.Wrapper.StreamOffset] = (formula.End, wrapperRaw),
            [fontProps.StreamOffset] = (fontProps.StreamOffset + 8 + fontProps.Data.Length, EncodeRecord(payload, fontProps.StreamOffset, 257, newPropsData))
        };
        using var output = new MemoryStream();
        int cursor = 0;
        foreach (var (start, (end, bytes)) in replacements)
        {
            output.Write(payload, cursor, start - cursor);
            output.Write(bytes);
            cursor = end;
        }
        output.Write(payload, cursor, payload.Length - cursor);
        return ContentsCodec.Encode(output.ToArray(), contents);
    });

    private static byte[] EncodeRecord(byte[] payload, int offset, int tag, byte[] decodedData)
    {
        byte mask = (byte)(tag & 0xFF);
        byte[] result = new byte[8 + decodedData.Length];
        payload.AsSpan(offset, 4).CopyTo(result);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(4), decodedData.Length);
        for (int i = 0; i < decodedData.Length; i++) result[8 + i] = (byte)(decodedData[i] ^ mask);
        return result;
    }

    private static byte[] EditFormats(byte[] file, params (string Id, string Text)[] rules)
    {
        var document = ReportDocument.Open(file);
        var changes = new DesignChanges();
        foreach (var (id, text) in rules) changes.FormatFormulas[id] = text;
        return new NativeEdit(document.Layout.Revision!, changes).Apply(document);
    }

    private static FormatRule FindRule(ReportLayout layout, string id) =>
        layout.Sections.SelectMany(s => (s.FormatRules ?? []).Concat(s.Objects.SelectMany(o => o.FormatRules ?? []))).Single(r => r.Id == id);

    [Fact]
    public void FixtureStoresEditableCrystalAndBasicFormatRules()
    {
        Assert.Equal(Fixture(), DeriveFixture(Scorecard()));
        var doc = ReportDocument.Open(Fixture());
        var fontRule = FindRule(doc.Layout, FontColorRuleId);
        Assert.Equal(("FontColor", "Crystal", "if {@IsUnderperformer} then crRed else crBlack"),
            (fontRule.Property, fontRule.Syntax, fontRule.Formula));
        var sectionRule = FindRule(doc.Layout, SectionBackRuleId);
        Assert.Equal(("SectionBackColor", "Basic", "formula = IIf({@IsUnderperformer}, RGB(255, 220, 220), crWhite)"),
            (sectionRule.Property, sectionRule.Syntax, sectionRule.Formula));
    }

    [Fact]
    public void EditingFontColorAndSectionBackColorRewritesOnlyTheirFormulaRecords()
    {
        byte[] source = Fixture();
        byte[] saved = EditFormats(source,
            (FontColorRuleId, "if {@IsUnderperformer} then crBlue else RGB(0, 128, 0)"),
            (SectionBackRuleId, "formula = IIf({@IsUnderperformer}, RGB(220, 235, 255), RGB(255, 250, 200))"));
        var reopened = ReportDocument.Open(saved);
        var fontRule = FindRule(reopened.Layout, FontColorRuleId);
        var sectionRule = FindRule(reopened.Layout, SectionBackRuleId);
        Assert.Equal(("Crystal", "if {@IsUnderperformer} then crBlue else RGB(0, 128, 0)"), (fontRule.Syntax, fontRule.Formula));
        Assert.Equal(("Basic", "formula = IIf({@IsUnderperformer}, RGB(220, 235, 255), RGB(255, 250, 200))"), (sectionRule.Syntax, sectionRule.Formula));

        var before = TslvReader.ReadAll(NativeReportFixture.Payload(source));
        var after = TslvReader.ReadAll(NativeReportFixture.Payload(saved));
        Assert.Equal(before.Count, after.Count);
        var changed = before.Zip(after).Where(p => p.First.Tag != p.Second.Tag || !p.First.Data.AsSpan().SequenceEqual(p.Second.Data)).ToArray();
        Assert.Equal(2, changed.Length);
        Assert.All(changed, p => Assert.Equal(119, p.First.Tag));

        using var a = RootStorage.Open(new MemoryStream(source));
        using var b = RootStorage.Open(new MemoryStream(saved));
        foreach (var entry in a.EnumerateEntries().Where(e => e.Type == EntryType.Stream && e.Name != "Contents"))
            Assert.Equal(NativeReportFixture.StreamBytes(source, "", entry.Name), NativeReportFixture.StreamBytes(saved, "", entry.Name));
    }

    [Theory]
    [InlineData(1, "#0000FF", "#DCEBFF")]
    [InlineData(2, "#008000", "#FFFAC8")]
    public void DesignPreviewFollowsBothBranchesOfEditedColorRules(int carrierId, string expectedFont, string expectedBack)
    {
        byte[] saved = EditFormats(Fixture(),
            (FontColorRuleId, "if {@IsUnderperformer} then crBlue else RGB(0, 128, 0)"),
            (SectionBackRuleId, "formula = IIf({@IsUnderperformer}, RGB(220, 235, 255), RGB(255, 250, 200))"));
        var doc = ReportDocument.Open(saved);
        var preview = doc.PreviewRow("", $$"""{"carrier.carrier_id":{{carrierId}},"carrier.name":"Test"}""");
        int gh = doc.Layout.Sections.Select((s, i) => (s, i)).Single(x => x.s.Id == "s:5").i;
        int objIdx = doc.Layout.Sections[gh].Objects.Select((o, i) => (o, i)).Single(x => x.o.Name == "GroupCarrierName").i;
        Assert.Equal(expectedBack, preview.Sections[gh].Background);
        Assert.Equal(expectedFont, preview.Sections[gh].Objects[objIdx].Color);
    }

    [Fact]
    public void DefaultAttributeKeepsStaticDefaultInRowPreview()
    {
        byte[] saved = EditFormats(Fixture(), (FontColorRuleId, "if {@IsUnderperformer} then crBlue else DefaultAttribute"));
        var doc = ReportDocument.Open(saved);
        int gh = doc.Layout.Sections.Select((s, i) => (s, i)).Single(x => x.s.Id == "s:5").i;
        int objIdx = doc.Layout.Sections[gh].Objects.Select((o, i) => (o, i)).Single(x => x.o.Name == "GroupCarrierName").i;
        var hit = doc.PreviewRow("", """{"carrier.carrier_id":1}""");
        var miss = doc.PreviewRow("", """{"carrier.carrier_id":2}""");
        Assert.Equal("#0000FF", hit.Sections[gh].Objects[objIdx].Color);
        Assert.Null(miss.Sections[gh].Objects[objIdx].Color);
        Assert.DoesNotContain(miss.Diagnostics, d => d.Contains("font color", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(FontColorRuleId, "if {@IsUnderperformer} then", "Crystal formula is not valid")]
    [InlineData(SectionBackRuleId, "formula = (", "Basic formula is not valid")]
    [InlineData(FontColorRuleId, "{carrier.scac} = \"X\"", "is not used by another formula")]
    [InlineData(FontColorRuleId, "PageNumber > 1", "special field pagenumber")]
    [InlineData(SectionBackRuleId, "' empty", "cannot remove a stored condition")]
    public void InvalidFormatEditsKeepLastValidFormulaAndOriginalDialect(string id, string text, string message)
    {
        var ex = Assert.Throws<ArgumentException>(() => EditFormats(Fixture(), (id, text)));
        Assert.Contains(message, ex.Message, StringComparison.OrdinalIgnoreCase);
        var doc = ReportDocument.Open(Fixture());
        Assert.Equal(id == SectionBackRuleId ? "Basic" : "Crystal", FindRule(doc.Layout, id).Syntax);
    }

    private static bool ColorMatches((double R, double G, double B) c, int rgb) =>
        Math.Abs(c.R * 255 - (rgb >> 16)) <= 2 && Math.Abs(c.G * 255 - ((rgb >> 8) & 255)) <= 2 &&
        Math.Abs(c.B * 255 - (rgb & 255)) <= 2;

    private static async Task<(bool FontMatches, bool BackMatches)> CheckCarrierOnPdf(byte[] file, string carrierWord, int expectedFontRgb, int expectedBackRgb)
    {
        var pdf = await PrintedReport.RenderAsync(file, JsonDocument.Parse(ScorecardData).RootElement);
        // A hidden band still has drawing commands and extractable text. Check its visible fill.
        using var pages = PdfDocument.Open(pdf.Pdf, new ParsingOptions { ClipPaths = true });
        foreach (var page in pages.GetPages())
        {
            var word = page.GetWords().FirstOrDefault(w => w.Text == carrierWord);
            if (word == null) continue;
            var firstLetter = word.Letters[0];
            bool fontOk = firstLetter.Color != null && ColorMatches(firstLetter.Color.ToRGBValues(), expectedFontRgb);
            var box = word.BoundingBox;
            bool backOk = page.Paths.Any(p => p.IsFilled && p.FillColor != null && ColorMatches(p.FillColor.ToRGBValues(), expectedBackRgb) &&
                p.GetBoundingRectangle() is { } r && r.Width > 200 && r.Bottom <= box.Bottom + 4 && r.Top >= box.Top - 4);
            return (fontOk, backOk);
        }
        throw new InvalidOperationException($"Carrier '{carrierWord}' did not appear on any printed page.");
    }

    [Fact]
    public async Task PrintedPagesFollowBothBranchesBeforeAndAfterColorEdits()
    {
        // Before edit: Apex Freight = crRed (#FF0000) on RGB(255,220,220); Beacon Line = crBlack (#000000) on crWhite (#FFFFFF).
        Assert.Equal((true, true), await CheckCarrierOnPdf(Fixture(), "Apex", 0xFF0000, 0xFFDCDC));
        Assert.Equal((true, true), await CheckCarrierOnPdf(Fixture(), "Beacon", 0x000000, 0xFFFFFF));

        // After edit: Crystal FontColor -> crBlue / RGB(0,128,0); Basic SectionBackColor -> RGB(220,235,255) / RGB(255,250,200).
        byte[] saved = EditFormats(Fixture(),
            (FontColorRuleId, "if {@IsUnderperformer} then crBlue else RGB(0, 128, 0)"),
            (SectionBackRuleId, "formula = IIf({@IsUnderperformer}, RGB(220, 235, 255), RGB(255, 250, 200))"));
        Assert.Equal((true, true), await CheckCarrierOnPdf(saved, "Apex", 0x0000FF, 0xDCEBFF));
        Assert.Equal((true, true), await CheckCarrierOnPdf(saved, "Beacon", 0x008000, 0xFFFAC8));
    }

    [Fact]
    public async Task GroupHeaderBackgroundUsesItsPrintedGroupNumber()
    {
        var doc = ReportDocument.Open(Fixture());
        int header = doc.Layout.Sections.ToList().FindIndex(s => s.FormatRules?.Any(rule => rule.Id == SectionBackRuleId) == true);
        byte[] report = doc.SetObjectFormat(new(new("", Section: header), [new("SectionBackColor",
            Formula: "Formula = IIf(GroupNumber Mod 2 = 1, RGB(10, 50, 90), RGB(240, 230, 190))", Syntax: "Basic")]));
        Assert.Equal((true, true), await CheckCarrierOnPdf(report, "Apex", 0xFF0000, 0x0A325A));
        Assert.Equal((true, true), await CheckCarrierOnPdf(report, "Beacon", 0x000000, 0xF0E6BE));
    }

    [Fact]
    public async Task ConditionalFontStyleRuleUpdatesPreviewAndPrintedPdfFont()
    {
        byte[] styled = DeriveFontStyleFixture(Scorecard(), "formula = IIf({@IsUnderperformer}, crBoldItalic, crRegular)", basic: true);
        var doc = ReportDocument.Open(styled);
        var styleRule = FindRule(doc.Layout, ":385#FontStyle");
        Assert.Equal("Basic", styleRule.Syntax);

        int gh = doc.Layout.Sections.Select((s, i) => (s, i)).Single(x => x.s.Id == "s:5").i;
        int objIdx = doc.Layout.Sections[gh].Objects.Select((o, i) => (o, i)).Single(x => x.o.Name == "GroupCarrierName").i;
        var row1 = doc.PreviewRow("", """{"carrier.carrier_id":1}""").Sections[gh].Objects[objIdx];
        var row2 = doc.PreviewRow("", """{"carrier.carrier_id":2}""").Sections[gh].Objects[objIdx];
        Assert.Equal((true, true), (row1.Bold, row1.Italic));
        Assert.Equal((false, false), (row2.Bold, row2.Italic));

        // Edit the Basic font-style rule so normal carriers become Italic and underperformers become Bold.
        byte[] edited = EditFormats(styled, (":385#FontStyle", "formula = IIf({@IsUnderperformer}, crBold, crItalic)"));
        var pdf = await PrintedReport.RenderAsync(edited, JsonDocument.Parse(ScorecardData).RootElement);
        using var pages = PdfDocument.Open(pdf.Pdf);
        string FontOf(string word) => pages.GetPages().SelectMany(p => p.GetWords()).First(w => w.Text == word).Letters[0].FontName ?? "";
        Assert.Contains("Bold", FontOf("Apex"), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Italic", FontOf("Apex"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Italic", FontOf("Beacon"), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Bold", FontOf("Beacon"), StringComparison.OrdinalIgnoreCase);
    }
}
