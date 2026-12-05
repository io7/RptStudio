using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed class PlainCaptionFormattingTests
{
    private static (List<TslvRecord> Records, byte[] Bytes) Control(byte[] file, string name)
    {
        var bytes = NativeReportFixture.Payload(file);
        var records = TslvReader.ReadAll(bytes);
        var native = ControlRecord.Read(bytes, records, "").Single(c => c.Name == name);
        return (records.GetRange(native.Start, native.End - native.Start + 1), bytes);
    }

    [Fact]
    public void InlineSaveThenFormatObjectChangesEveryParagraphAndKeepsStoredFontHooks()
    {
        var report = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt")));
        int index = report.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Text1").FormatIndex!.Value;
        var target = new FormatTarget("", index);
        const string formula = "Formula = 18";
        var historical = report.SetObjectFormat(new(target, [new("FontSize", Formula: formula, Syntax: "Basic")]));
        var typed = ReportDocument.Open(historical).SaveCopy(new Dictionary<string, string> { ["Text1"] = "Typed\n\nLine\n" });
        var reopened = ReportDocument.Open(typed);
        target = target with { FormatDialog = true };
        var rows = reopened.InspectFormat(target).Properties;
        Assert.Equal(["Common", "Border", "Font", "Paragraph", "Hyperlink"], rows.Select(p => p.Tab).Distinct());
        Assert.Equal(["FontName", "FontStyle", "FontSize", "Underline", "Strikeout", "FontColor"],
            rows.Where(p => p.Tab == "Font").Select(p => p.Key));
        Assert.All(rows.Where(p => p.Tab == "Font"), p => { Assert.NotNull(p.Value); Assert.Null(p.ResultType); Assert.Null(p.Formula); });
        var changes = new ObjectFormatChange(target, [new("FontName", "Courier New"), new("FontStyle", "3"),
            new("FontSize", "14.5"), new("Underline", "true"), new("Strikeout", "true"), new("FontColor", "#285A71"),
            new("ParagraphAlignment", "3"), new("TextLeftIndent", "240"), new("TextRightIndent", "120"),
            new("TextFirstIndent", "60"), new("Suppress", Formula: "False")]);
        var saved = reopened.SetObjectFormat(changes);
        var after = ReportDocument.Open(saved);
        var values = after.InspectFormat(target).Properties.ToDictionary(p => p.Key);
        foreach (var edit in changes.Properties.Where(e => e.Value != null)) Assert.Equal(edit.Value, values[edit.Key].Value);
        Assert.Equal("False", values["Suppress"].Formula);
        Assert.Equal("Typed\n\nLine\n", after.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Text1").Text);
        Assert.Equal(saved, after.SetObjectFormat(changes));

        var (records, bytes) = Control(saved, "Text1");
        var fonts = records.Where(r => r.Tag == 8).Select(r => FontRecord.Read(bytes, r, "")!.Format).ToArray();
        Assert.Equal(4, fonts.Length);
        Assert.All(fonts, font => Assert.Equal(new ReportFont("Courier New", 14.5, true, true, true, true), font));
        foreach (var para in records.Where(r => r.Tag == 192))
            Assert.Equal(["240", "120", "60", "3"], FormatProperties.Block.Read(para, 0, 0)!.Cells.Take(4).Select(c => c.Value));
        var before = Control(typed, "Text1").Records;
        foreach (var (a, b) in before.Where(r => r.Tag == 257).Zip(records.Where(r => r.Tag == 257)))
        {
            var color = FormatProperties.Block.Read(b, 0, 0)!;
            Assert.Equal("#285A71", color.Cells[0].Value);
            Assert.Equal("Font_Size", color.Slots[1].Name);
            Assert.Equal(a.Data[color.Prefix..], b.Data[color.Prefix..]);
        }
        Assert.Contains(NativeFormula.Read(bytes, TslvReader.ReadAll(bytes)), f => f?.Text == formula && f.Syntax == "Basic");
    }

    [Fact]
    public void MixedValuesStayDistinctUntilTheirPropertyIsEdited()
    {
        const string name = "MixedCaption";
        var single = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
            new("", 0, "Text", name, new(0, 0, 2400, 900), "First\nSecond"));
        var mixed = NativeReportFixture.ReplaceContents(single, "", encoded =>
        {
            byte[] bytes = ContentsCodec.Decode(encoded);
            var records = TslvReader.ReadAll(bytes);
            var paragraph = records.Last(r => r.Tag == 192);
            bytes[paragraph.StreamOffset + 8 + 12] = (byte)(192 ^ 2);
            var color = FormatProperties.Block.Read(records.Last(r => r.Tag == 257), records.Last(r => r.Tag == 257).StreamOffset, 0)!;
            color.SetValue(color.Cells[0], "#123456").CopyTo(bytes, color.Offset);
            var last = FontRecord.Read(bytes, records.Last(r => r.Tag == 8), "")!;
            using var output = new MemoryStream();
            output.Write(bytes, 0, last.Face.Offset);
            last.Write(output, bytes, last.Format with { Family = "Georgia", Size = 12, Bold = true, Underline = true });
            output.Write(bytes.AsSpan(last.Face.End));
            return ContentsCodec.Encode(output.ToArray(), encoded);
        });
        var doc = ReportDocument.Open(mixed);
        var target = new FormatTarget("", 0) { FormatDialog = true };
        var rows = doc.InspectFormat(target).Properties.ToDictionary(p => p.Key);
        foreach (string key in new[] { "FontName", "FontStyle", "FontSize", "Underline", "FontColor", "ParagraphAlignment" })
        {
            Assert.True(rows[key].Mixed);
            Assert.Null(rows[key].Value);
        }
        Assert.False(rows["Strikeout"].Mixed);
        Assert.False(rows["TextLeftIndent"].Mixed);
        Assert.Equal(mixed, doc.SetObjectFormat(new(target, [])));
        var elsewhere = doc.SetObjectFormat(new(target, [new("Suppress", "true")]));
        static IEnumerable<string> StyleFrames(byte[] file) => Control(file, name).Records
            .Where(r => r.Tag is 192 or 257 or 8).Select(r => Convert.ToHexString(r.Data));
        Assert.Equal(StyleFrames(mixed), StyleFrames(elsewhere));
        var updated = ReportDocument.Open(elsewhere).SetObjectFormat(new(target,
            [new("FontSize", "15.5"), new("TextLeftIndent", "150"), new("FontColor", "#123456")]));
        var persisted = ReportDocument.Open(updated).InspectFormat(target).Properties.ToDictionary(p => p.Key);
        foreach (var (key, value) in new[] { ("FontSize","15.5"), ("TextLeftIndent","150"), ("FontColor","#123456") })
        {
            Assert.Equal(value, persisted[key].Value);
            Assert.False(persisted[key].Mixed);
        }
        foreach (var key in new[] { "FontName", "FontStyle", "Underline", "ParagraphAlignment" }) Assert.True(persisted[key].Mixed);
        var (records, bytes) = Control(updated, name);
        var fonts = records.Where(r => r.Tag == 8).Select(r => FontRecord.Read(bytes, r, "")!.Format).ToArray();
        Assert.Equal(new ReportFont("Arial", 15.5, false, false, false, false), fonts[0]);
        Assert.Equal(new ReportFont("Georgia", 15.5, true, false, true, false), fonts[1]);
    }
}
