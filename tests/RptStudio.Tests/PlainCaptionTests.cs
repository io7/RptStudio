using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed class PlainCaptionTests
{
    private static LayoutObject Named(ReportDocument report, string name) =>
        report.Layout.Sections.SelectMany(section => section.Objects).Single(control => control.Name == name);

    private static byte[] Insert(string text) => ReportDocument.Open(ReportDocument.CreateBlank())
        .InsertControl(new("", 0, "Text", "Caption", new(30, 45, 1500, 720), text));

    private static List<TslvRecord> CaptionFrames(byte[] file)
    {
        var records = TslvReader.ReadAll(NativeReportFixture.Payload(file));
        int start = records.FindIndex(r => r.Tag == 165);
        int end = records.FindIndex(start, r => r.Tag == 166);
        return records.GetRange(start, end - start + 1);
    }

    [Fact]
    public void InsertEditAndReopenPreserveEmptyParagraphsUnicodeTabsAndFontTogether()
    {
        const string text = "\nAlpha\téΩ😀\n\nLast\n";
        var created = Insert("\rAlpha\téΩ😀\r\n\r\nLast\n");
        var document = ReportDocument.Open(created);
        var caption = Named(document, "Caption");
        Assert.True(caption.Editable);
        Assert.True(caption.CanEditParagraphs);
        Assert.Equal(text, caption.Text);
        Assert.Equal(created, document.SaveCopy(new Dictionary<string, string> { ["Caption"] = text.Replace("\n", "\r\n") }));
        var frames = CaptionFrames(created);
        var wrapper = frames[0];
        var header = wrapper.ParseChildren()[0];
        Assert.Equal(5, wrapper.ReadInt16BE(8 + header.Data.Length + 8));
        int[] paragraph = [192, 194, 257, 8, 258, 195, 193];
        Assert.Equal(Enumerable.Repeat(paragraph, 5).SelectMany(p => p), frames.Skip(4).SkipLast(1).Select(r => r.Tag));
        Assert.Equal(text.Split('\n').Select(line => Convert.ToHexString(NativeControlWriter.String(line))),
            frames.Where(r => r.Tag == 194).Select(r => Convert.ToHexString(r.Data.AsSpan(0, 4 + r.ReadInt32BE(0)))));

        var style = caption.Font! with { Family = "Courier New", Size = 14.5, Bold = true };
        var saved = document.SaveDesign(new() { Labels = { [caption.Id] = "Edited\n\n" }, Fonts = { [caption.Id] = style } });
        var reopened = ReportDocument.Open(saved);
        var edited = Named(reopened, "Caption");
        Assert.Equal(("Edited\n\n", style, caption.Bounds, true), (edited.Text, edited.Font, edited.Bounds, edited.Editable));
        Assert.Equal(3, CaptionFrames(saved).Count(r => r.Tag == 8));
        Assert.Equal(saved, reopened.SaveCopy(new Dictionary<string, string> { ["Caption"] = "Edited\r\n\r\n" }));
        Assert.Equal("", Named(ReportDocument.Open(reopened.SaveCopy(new Dictionary<string, string> { ["Caption"] = "" })), "Caption").Text);
    }

    [Fact]
    public void InsertingALineKeepsTheFormattingOfAnUnchangedSuffix()
    {
        var source = NativeReportFixture.ReplaceContents(Insert("First\nLast"), "", encoded =>
        {
            var payload = ContentsCodec.Decode(encoded);
            var last = TslvReader.ReadAll(payload).Last(r => r.Tag == 192);
            payload[last.StreamOffset + 8 + 12] = (byte)(192 ^ 2); // right alignment
            return ContentsCodec.Encode(payload, encoded);
        });
        var document = ReportDocument.Open(source);
        var after = document.SaveCopy(new Dictionary<string, string> { ["Caption"] = "First\nNew\nLast" });
        Assert.Equal(new byte[] { 1, 1, 2 }, CaptionFrames(after).Where(r => r.Tag == 192).Select(r => r.Data[12]));
        var restored = ReportDocument.Open(after).SaveCopy(new Dictionary<string, string> { ["Caption"] = "First\nLast" });
        Assert.Equal(NativeReportFixture.Payload(source), NativeReportFixture.Payload(restored));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RichRunsAndEmbeddedFieldsStayIntact(bool embedded)
    {
        byte[] original = NativeReportFixture.ReplaceContents(Insert("First"), "", encoded =>
        {
            var payload = ContentsCodec.Decode(encoded);
            var records = TslvReader.ReadAll(payload);
            int start = records.FindIndex(r => r.Tag == 194), end = records.FindIndex(start, r => r.Tag == 193);
            var begin = records[start].StreamOffset;
            var at = records[end].StreamOffset;
            byte[] run = embedded ? [..NativeControlWriter.Frame(196, NativeControlWriter.String("Order.Number")), ..NativeControlWriter.Frame(197, [])]
                : payload[begin..at];
            return ContentsCodec.Encode([..payload.AsSpan(0, at), ..run, ..payload.AsSpan(at)], encoded);
        });
        var doc = ReportDocument.Open(original);
        var caption = Named(doc, "Caption");
        Assert.False(caption.Editable);
        Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() { Labels = { [caption.Id] = "Flattened" } }));
        var withOther = doc.InsertControl(new("", 0, "Text", "Other", new(30, 800, 1500, 720), "Before"));
        var updated = ReportDocument.Open(withOther).SaveCopy(new Dictionary<string, string> { ["Other"] = "After\nedit" });
        Assert.Equal(CaptionFrames(original).Select(r => (r.Tag, Convert.ToHexString(r.Data))),
            CaptionFrames(updated).Select(r => (r.Tag, Convert.ToHexString(r.Data))));
    }

    [Fact]
    public void AnUnrecognizedParagraphCountKeepsTheExistingSingleLineEditor()
    {
        var source = NativeReportFixture.ReplaceContents(Insert("First"), "", encoded =>
        {
            var payload = ContentsCodec.Decode(encoded);
            var text = TslvReader.ReadAll(payload).Single(r => r.Tag == 165);
            int countOffset = 8 + text.ParseChildren()[0].Data.Length + 8;
            Assert.Equal(1, text.ReadInt16BE(countOffset));
            payload[text.StreamOffset + 8 + countOffset + 1] ^= 3; // declared count 1 becomes 2
            return ContentsCodec.Encode(payload, encoded);
        });
        var doc = ReportDocument.Open(source);
        var caption = Named(doc, "Caption");
        Assert.True(caption.Editable);
        Assert.False(caption.CanEditParagraphs);
        var edited = doc.SaveDesign(new() { Labels = { [caption.Id] = "Second" } });
        Assert.Equal("Second", Named(ReportDocument.Open(edited), "Caption").Text);
        Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() { Labels = { [caption.Id] = "Two\nlines" } }));
    }

    [Fact]
    public void ChangingAFieldHeadingPreservesItsLinkAndFindsTheDeletionTargetAfterParagraphsShift()
    {
        var doc = ReportDocument.Open(ControlTests.Fixture());
        var heading = Named(doc, "HoursHeading");
        var first = Named(doc, "Text1");
        var target = doc.Layout.Sections.SelectMany(s => s.Objects)
            .First(o => o.CanDelete && o.FormatIndex > heading.FormatIndex && o.Name.Length > 0 && o.Name != first.Name);
        var pending = new DesignChanges { Labels = { [heading.Id] = "Hours\nworked", [first.Id] = "Front\npage" } };
        var changes = new NativeEdit(doc.Layout.Revision!, pending, DeleteControl: target.Id);
        var after = ReportDocument.Open(changes.Apply(doc));
        Assert.Equal((heading.Binding, "Hours\nworked"), (Named(after, "HoursHeading").Binding, Named(after, "HoursHeading").Text));
        Assert.DoesNotContain(after.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == target.Name);
        Assert.Equal("Front\npage", Named(after, "Text1").Text);
        Assert.Equal(Named(doc, "Text1").Text, after.Layout.Subreports.Single().Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Text1").Text);
    }

    [Fact]
    public void CaptionUnicodeAndLineBreaksKeepTheirOwnValidationRules()
    {
        var doc = ReportDocument.Open(ControlTests.Fixture(includeGraphics: true));
        var titles = doc.Layout.Sections.SelectMany(s => s.Objects).Where(o => o.Editable && o.Kind is "Map" or "Chart").ToArray();
        Assert.NotEmpty(titles);
        foreach (var title in titles)
            Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() { Labels = { [title.Id] = "One\nTwo" } }));
        var caption = Named(doc, "Text1");
        foreach (var invalid in new[] { new string('x', 2049), new string((char)0xd800, 1), "a\u000bb" })
            Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() { Labels = { [caption.Id] = invalid } }));
    }
}
