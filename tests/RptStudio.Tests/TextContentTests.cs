using System.Text.Json;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

// Edit Text Object: text in several styles, line breaks and embedded fields in one text object.
public sealed class TextContentTests
{
    // SP40 saved this report. Its text object holds a literal, a field with three conditional font
    // formulas, a literal and the same field again without formulas.
    private static readonly byte[] Mixed = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "MixedTextFields.rpt"));
    private static readonly ReportFont Arial = new("Arial", 10, false, false, false, false);
    private static readonly ReportFont Bold = Arial with { Bold = true };

    internal static LayoutObject Named(ReportDocument doc, string name) =>
        doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);
    internal static TextContentEditor Inspect(ReportDocument doc, string name) => doc.InspectText(new("", Named(doc, name).FormatIndex!.Value));
    internal static byte[] Set(ReportDocument doc, string name, params TextContentParagraph[] paragraphs) =>
        doc.SetTextContent(new("", Named(doc, name).FormatIndex!.Value, paragraphs));
    private static TextContentParagraph Line(params TextContentRun[] runs) => new(runs);
    private static TextContentRun Literal(string text, ReportFont? font = null, string color = "#000000") => new(text, font ?? Arial) { Color = color };
    private static TextContentRun Field(string kind, string name, ReportFont? font = null, string color = "#000000") =>
        new("", font ?? Arial) { FieldKind = kind, Field = name, Color = color };

    /// <summary>A report on an invented customer table with a formula and one text object in Details.</summary>
    internal static ReportDocument Letter(string caption = "Text", int height = 600)
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("customer", [
            new("name", TableColumnType.Text), new("credit_limit", TableColumnType.Decimal), new("tier", TableColumnType.Text)]));
        doc = ReportDocument.Open(doc.SetScript(new("", "Limit", "Crystal", "String", "\"Limit \" & ToText({customer.credit_limit}, 0, \"\")")));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        return ReportDocument.Open(doc.InsertControl(new("", details, "Text", "Letter", new(200, 40, 4000, height), caption)));
    }

    // The shared acceptance text: a bold opening, a field, plain text, a line break and a formula.
    internal static TextContentParagraph[] Invented => [
        Line(Literal("Dear ", Bold), Field("Database", "customer.name"), Literal(", your terms:")),
        Line(Field("Formula", "@Limit"))];

    private static List<TslvRecord> Frames(byte[] file, string name = "Letter")
    {
        var payload = NativeReportFixture.Payload(file);
        var records = TslvReader.ReadAll(payload);
        var control = Assert.Single(ControlRecord.Read(payload, records, ""), c => c.Name == name);
        return records.GetRange(control.Start, control.End - control.Start + 1);
    }

    private static string Bytes(TslvRecord record) => record.Tag + ":" + Convert.ToHexString(record.Data);
    private static string[] Shown(TextContentEditor text) => text.Paragraphs.Select(p => string.Concat(p.Runs.Select(r => r.Text))).ToArray();
    private static TextContentParagraph[] Edit(TextContentEditor text, int paragraph, Func<IReadOnlyList<TextContentRun>, IEnumerable<TextContentRun>> runs) =>
        text.Paragraphs.Select((p, i) => i == paragraph ? p with { Runs = runs(p.Runs).ToArray() } : p).ToArray();

    // The parser of the vendored converter reads the saved file on its own, without RptStudio's record editor.
    private static TextObject Independent(byte[] file, string name)
    {
        using var stream = new MemoryStream(file);
        return RptParser.Parse(stream).Report.Sections.SelectMany(s => s.Objects).OfType<TextObject>().Single(o => o.Name == name);
    }

    [Fact]
    public void ANewTextObjectKeepsABoldOpeningAFieldPlainTextALineBreakAndAFormula()
    {
        var file = Set(Letter(), "Letter", Invented);

        var text = Independent(file, "Letter");
        Assert.Equal("Dear {customer.name}, your terms:\n{@Limit}", text.Text);
        Assert.Equal([("Dear ", true), ("{customer.name}, your terms:\n{@Limit}", false)], text.Runs.Select(r => (r.Text, r.Bold)));

        var saved = ReportDocument.Open(file);
        var runs = Inspect(saved, "Letter").Paragraphs.Select(p => p.Runs.Select(r => (r.Text, r.Field, r.Font.Bold)).ToArray()).ToArray();
        Assert.Equal([("Dear ", null, true), ("{customer.name}", "customer.name", false), (", your terms:", null, false)], runs[0]);
        Assert.Equal([("{@Limit}", "@Limit", false)], runs[1]);
        // The formula itself is still a formula of the report, used by the text.
        Assert.Contains("ToText({customer.credit_limit}", saved.Layout.Scripts.Single(s => s.Name == "Limit").Text);
        Assert.False(Named(saved, "Letter").Editable);
        Assert.True(Named(saved, "Letter").CanFormatText);

        // The records follow each other as in reports that SAP's designer saved.
        int[] literal = [194, 257, 8, 258, 195], field = [196, 257, 8, 258, 234, 241, 249, 249, 239, 243, 247, 245, 251, 235, 197];
        Assert.Equal([192, ..literal, ..field, ..literal, 193, 192, ..field, 193], Frames(file).SkipWhile(r => r.Tag != 192).SkipLast(1).Select(r => r.Tag));
        Assert.All(Frames(file).Where(r => r.Tag == 196), r => Assert.Equal(16, r.Data.Length - 4 - r.ReadInt32BE(0)));
    }

    [Fact]
    public void ASavedReportTakesTheSameTextAroundItsOwnField()
    {
        var doc = ReportDocument.Open(Mixed);
        var before = Frames(Mixed, "SizeProbe");
        var small = Inspect(doc, "SizeProbe").Paragraphs[0].Runs[0].Font;
        doc = ReportDocument.Open(doc.SetScript(new("", "Added", "Crystal", "String", "\"Code \" & {customer.account_code}")));
        var file = Set(doc, "SizeProbe", [..Edit(Inspect(doc, "SizeProbe"), 0, runs =>
            [Literal("Dear ", small with { Bold = true }), runs[1], runs[2] with { Text = ", your terms:" }, runs[3]]), Line(Field("Formula", "@Added", small))]);

        Assert.Equal(["Dear {customer.account_code}, your terms:{customer.account_code}", "{@Added}"], Shown(Inspect(ReportDocument.Open(file), "SizeProbe")));
        var after = Frames(file, "SizeProbe");
        // Both stored fields keep every byte: the three font formulas of the first and all formats.
        string[] Field196(List<TslvRecord> records, int occurrence)
        {
            int start = records.Select((r, i) => (r, i)).Where(x => x.r.Tag == 196).ElementAt(occurrence).i;
            return records.Skip(start).Take(records.FindIndex(start, r => r.Tag == 197) - start + 1).Select(Bytes).ToArray();
        }
        Assert.Equal(Field196(before, 0), Field196(after, 0));
        Assert.Equal(Field196(before, 1), Field196(after, 1));
        // So does everything around the text object.
        var others = ReportDocument.Open(file).Layout.Sections.SelectMany(s => s.Objects).Where(o => o.Name != "SizeProbe");
        foreach (var other in others.Where(o => o.FormatIndex != null && o.Name.Length > 0))
            Assert.Equal(Frames(doc.SaveDesign(new()), other.Name).Select(Bytes), Frames(file, other.Name).Select(Bytes));
    }

    [Fact]
    public void UnchangedContentIsTheSameFile()
    {
        var doc = ReportDocument.Open(Mixed);
        Assert.Equal(Mixed, Set(doc, "SizeProbe", [..Inspect(doc, "SizeProbe").Paragraphs]));
        // Two pieces of one run in one style, and an empty piece, are still that run.
        Assert.Equal(Mixed, Set(doc, "SizeProbe", Edit(Inspect(doc, "SizeProbe"), 0, runs =>
            [runs[0] with { Text = "LIT" }, runs[0] with { Text = "LEFT " }, runs[0] with { Text = "", Element = null }, ..runs.Skip(1)])));
    }

    [Fact]
    public void TextBeforeAndAfterAFieldCanChangeWithoutTheField()
    {
        var doc = ReportDocument.Open(Mixed);
        var file = Set(doc, "SizeProbe", Edit(Inspect(doc, "SizeProbe"), 0, runs => [runs[0] with { Text = "Before " }, runs[1], runs[2] with { Text = " after " }, runs[3]]));
        var differ = Frames(Mixed, "SizeProbe").Zip(Frames(file, "SizeProbe")).Where(p => Bytes(p.First) != Bytes(p.Second)).Select(p => p.First.Tag);
        Assert.Equal([194, 194], differ);
        Assert.Equal(["Before {customer.account_code} after {customer.account_code}"], Shown(Inspect(ReportDocument.Open(file), "SizeProbe")));
    }

    [Fact]
    public void AFormatAcrossTwoRunsSplitsThemAndKeepsTheFieldsFormulas()
    {
        var doc = ReportDocument.Open(Mixed);
        var font = Inspect(doc, "SizeProbe").Paragraphs[0].Runs[0].Font with { Italic = true };
        var file = Set(doc, "SizeProbe", Edit(Inspect(doc, "SizeProbe"), 0, runs =>
            [runs[0] with { Text = "LIT" }, runs[0] with { Text = "LEFT ", Font = font }, runs[1] with { Color = "#FF0000" }, ..runs.Skip(2)]));
        var saved = ReportDocument.Open(file);
        Assert.Equal([("LIT", false, "#000000"), ("LEFT ", true, "#000000"), ("{customer.account_code}", false, "#FF0000")],
            Inspect(saved, "SizeProbe").Paragraphs[0].Runs.Take(3).Select(r => (r.Text, r.Font.Italic, r.Color!)));
        string?[] Formulas(ReportDocument report, int element) => report.InspectFormat(new("", Named(report, "SizeProbe").FormatIndex!.Value) { TextElement = element })
            .Properties.Select(p => p.Formula).ToArray();
        Assert.Equal(3, Formulas(doc, 1).Count(f => !string.IsNullOrEmpty(f)));
        Assert.Equal(Formulas(doc, 1), Formulas(saved, 2));
        // A second copy of that field has its fixed format. One stored formula never belongs to two runs.
        file = Set(doc, "SizeProbe", Edit(Inspect(doc, "SizeProbe"), 0, runs => [..runs, runs[1]]));
        saved = ReportDocument.Open(file);
        Assert.Equal(Formulas(doc, 1), Formulas(saved, 1));
        Assert.All(Formulas(saved, 4), f => Assert.True(string.IsNullOrEmpty(f)));
        // Clear it again: the report holds the same text object as before.
        Assert.Equal(Frames(Mixed, "SizeProbe").Select(Bytes), Frames(Set(saved, "SizeProbe", Edit(Inspect(saved, "SizeProbe"), 0, runs => runs.SkipLast(1))), "SizeProbe").Select(Bytes));
    }

    [Fact]
    public void ParagraphsKeepTheirOwnAlignmentAndIndents()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "MixedTextParagraphs.rpt"));
        var doc = ReportDocument.Open(bytes);
        string name = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.TextElements?.Any(e => e.Paragraph == 1) == true).Name;
        var text = Inspect(doc, name);
        Assert.Equal(2, text.Paragraphs.Count);
        // A new line between the two continues the first one.
        var file = Set(doc, name, text.Paragraphs[0], Line(Literal("New")) with { Source = 0 }, text.Paragraphs[1]);
        string[] before = Frames(bytes, name).Where(r => r.Tag == 192).Select(Bytes).ToArray();
        Assert.NotEqual(before[0], before[1]);
        Assert.Equal([before[0], before[0], before[1]], Frames(file, name).Where(r => r.Tag == 192).Select(Bytes));
        var saved = ReportDocument.Open(file);
        file = Set(saved, name, Inspect(saved, name).Paragraphs[2]);
        Assert.Equal([before[1]], Frames(file, name).Where(r => r.Tag == 192).Select(Bytes));
    }

    // A change of one text object changes nothing else in it, in every stored text object of every test report.
    [Fact]
    public void EveryStoredTextTakesAnEditAndKeepsTheRest()
    {
        int edited = 0, refused = 0;
        foreach (string path in Directory.GetFiles(AppContext.BaseDirectory, "*.rpt", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var doc = ReportDocument.Open(File.ReadAllBytes(path));
            foreach (var (scope, obj) in Scopes(doc.Layout, "").SelectMany(s => s.Layout.Sections.SelectMany(b => b.Objects).Where(o => o.CanFormatText).Select(o => (s.Id, o))))
            {
                var target = new TextContentTarget(scope, obj.FormatIndex!.Value);
                TextContentEditor text;
                try { text = doc.InspectText(target); }
                catch (ArgumentException e) { Assert.Contains("RptStudio keeps it as it is.", e.Message); refused++; continue; }
                Assert.Equal(File.ReadAllBytes(path), doc.SetTextContent(new(scope, target.Index, text.Paragraphs)));
                bool formula = obj.Editable && obj.FormatRules?.Any(r => r.Property.StartsWith("Font", StringComparison.Ordinal)) == true;
                if (formula) continue;
                var added = Line(Literal("Added ", Bold, "#00FF00"), Literal("text")) with { Source = 0 };
                var saved = ReportDocument.Open(doc.SetTextContent(new(scope, target.Index, [..text.Paragraphs, added])));
                var reread = saved.InspectText(target);
                Assert.Equal([..Shown(text), "Added text"], Shown(reread));
                Assert.Equal(doc.Layout.Sections.Sum(s => s.Objects.Count), saved.Layout.Sections.Sum(s => s.Objects.Count));
                // Take it away again. Everything of the text object is as it was stored.
                var restored = ReportDocument.Open(saved.SetTextContent(new(scope, target.Index, reread.Paragraphs.SkipLast(1).ToArray())));
                Assert.Equal(NativeReportFixture.Payload(File.ReadAllBytes(path)), NativeReportFixture.Payload(restored.SaveDesign(new())));
                edited++;
            }
        }
        Assert.True(edited > 75 && refused == 0, $"{edited} edited, {refused} refused");

        static IEnumerable<(string Id, ReportLayout Layout)> Scopes(ReportLayout layout, string id) =>
            layout.Subreports.SelectMany(s => Scopes(s.Layout, s.Id)).Prepend((id, layout));
    }

    [Fact]
    public void NewDatabaseFieldsOfOneEditAreDeclaredOnce()
    {
        var doc = ReportDocument.Open(Mixed);
        int declared = Declarations(Mixed);
        // Two columns of the report's table that nothing in the report uses yet.
        string[] unused = Inspect(doc, "SizeProbe").Fields.Where(f => f.Kind == "Database").Select(f => f.Source)
            .Where(f => Declarations(Set(doc, "SizeProbe", Line(Field("Database", f)))) > declared).Take(2).ToArray();
        Assert.Equal(2, unused.Length);
        var (first, second) = (unused[0], unused[1]);
        var file = Set(doc, "SizeProbe", Line(Field("Database", first), Literal(" / "), Field("Database", second), Literal(" / "), Field("Database", first, Bold)));
        Assert.Equal($"{{{first}}} / {{{second}}} / {{{first}}}", Independent(file, "SizeProbe").Text);
        Assert.Equal(declared + 2, Declarations(file));
        var slots = Frames(file, "SizeProbe").Where(r => r.Tag == 196).Select(r => Convert.ToHexString(r.Data[^16..])).ToArray();
        Assert.Equal(slots[0], slots[2]);
        Assert.NotEqual(slots[0], slots[1]);
        // Another text with the same fields needs no new declaration.
        var other = ReportDocument.Open(ReportDocument.Open(file).InsertControl(new("", 0, "Text", "Second", new(200, 0, 4000, 300), "x")));
        Assert.Equal(Declarations(file), Declarations(Set(other, "Second", Line(Field("Database", second), Field("Database", first)))));

        static int Declarations(byte[] file) => TslvReader.ReadAll(NativeReportFixture.Payload(file)).Count(r => r.Tag == 115);
    }

    [Theory]
    [InlineData("Special", "Page Number", "{Page Number}")]
    [InlineData("Special", "Total Page Count", "{Total Page Count}")]
    [InlineData("Special", "Print Date", "{Print Date}")]
    [InlineData("Group name", "Group #1 Name", "{Group #1 Name}")]
    public void OtherKindsOfFieldCanBeInserted(string kind, string source, string text)
    {
        var doc = ReportDocument.Open(Letter().InsertGroup(new("", "customer.tier", "Ascending")));
        Assert.Contains(new ReportFieldChoice(kind, source), Inspect(doc, "Letter").Fields);
        var file = Set(doc, "Letter", Line(Literal("x "), Field(kind, source)));
        Assert.Equal("x " + text, Independent(file, "Letter").Text);
        // The same slot and pool as a field object with this value.
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var placed = ReportDocument.Open(file).InsertControl(new("", details, "Field", "Placed", new(4300, 0, 800, 240)) { Binding = source, BindingKind = kind });
        var field = Frames(placed, "Placed").Single(r => r.Tag == 159).Data[^12..];
        var embedded = Frames(file).Single(r => r.Tag == 196).Data;
        Assert.Equal(Convert.ToHexString(field[..3]), Convert.ToHexString(embedded[^16..^13]));
        Assert.Equal(Convert.ToHexString(field[^3..]), Convert.ToHexString(embedded[^3..]));
    }

    [Fact]
    public void WhatAStoredReportDoesNotShowIsRefused()
    {
        var doc = Letter();
        doc = ReportDocument.Open(doc.SetParameter(new("", "Create", Definition: new() { Name = "Asked", Type = "String" })));
        doc = ReportDocument.Open(doc.InsertRunningTotal(new("", "Sum", "customer.credit_limit", "Sum")));
        Assert.DoesNotContain(Inspect(doc, "Letter").Fields, f => f.Kind is "Parameter" or "Running total");
        void Refused(string message, params TextContentParagraph[] text) => Assert.Contains(message, Assert.Throws<ArgumentException>(() => Set(doc, "Letter", text)).Message);
        Refused("cannot add a parameter or a running total", Line(Field("Parameter", "?Asked")));
        Refused("cannot add a parameter or a running total", Line(Field("Running total", "#Sum")));
        Refused("Choose a field", Line(new TextContentRun("{customer.name}", Arial) { Field = "customer.name" }));
        Refused("Keep at least one line");
        Refused("Keep at least one line", Line());
        Refused("printable characters", Line(Literal("a\u0001b")));
        Refused("printable characters", Line(Literal("a\nb")));
        Refused("changed. Open it again.", Line(Literal("a") with { Element = 7 }));
        Refused("changed. Open it again.", Line(Literal("a")) with { Source = 3 });
        Refused("16,384 characters", Line(Literal(new string('a', 16_000))), Line(Literal(new string('b', 400))));
        Assert.Throws<ArgumentException>(() => Set(doc, "Letter", Line(Literal("a", Arial with { Size = 0 }))));
        Assert.Throws<ArgumentException>(() => Set(doc, "Letter", Line(Field("Database", "customer.unknown"))));

        // A stored field stays that field.
        var mixed = ReportDocument.Open(Mixed);
        foreach (var run in new[] { new TextContentRun("AL-1", Arial) { Element = 1 }, new TextContentRun("", Arial) { Element = 1, Field = "customer.name" }, new TextContentRun("", Arial) { Element = 0, Field = "customer.name" } })
            Assert.Contains("stays a field", Assert.Throws<ArgumentException>(() => Set(mixed, "SizeProbe", Line(run))).Message);
        // Printing numbers records only beside the rows.
        int header = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Page header");
        var top = ReportDocument.Open(doc.InsertControl(new("", header, "Text", "Top", new(0, 0, 3000, 300), "x")));
        Assert.DoesNotContain(Inspect(top, "Top").Fields, f => f.Source == "Record Number");
        Assert.Throws<ArgumentException>(() => Set(top, "Top", Line(Field("Special", "Record Number"))));
    }

    [Fact]
    public void ATextWithAnUnknownPartIsKeptAndTheEditorSaysWhy()
    {
        var file = NativeReportFixture.ReplaceContents(Set(Letter(), "Letter", Invented), "", encoded =>
        {
            var payload = ContentsCodec.Decode(encoded);
            int at = TslvReader.ReadAll(payload).First(r => r.Tag == 196).StreamOffset;
            return ContentsCodec.Encode([..payload.AsSpan(0, at), ..NativeControlWriter.Frame(300, [1, 2, 3, 4]), ..payload.AsSpan(at)], encoded);
        });
        var doc = ReportDocument.Open(file);
        Assert.Contains("RptStudio keeps it as it is.", Assert.Throws<ArgumentException>(() => Inspect(doc, "Letter")).Message);
        Assert.Throws<ArgumentException>(() => Set(doc, "Letter", Line(Literal("Flattened"))));
        Assert.False(Named(doc, "Letter").Editable);
    }

    // Crystal reads a font formula of a caption only from its one literal. Beside other runs it would stop without a word.
    [Fact]
    public void ACaptionWithAFontFormulaKeepsOneStyleUntilTheFormulaIsCleared()
    {
        var doc = Letter("First");
        var target = new FormatTarget("", Named(doc, "Letter").FormatIndex!.Value);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("FontColor", Formula: "crRed")])));
        var text = Inspect(doc, "Letter");
        Assert.Contains("Clear it on the Font tab", Assert.Throws<ArgumentException>(() => Set(doc, "Letter", Line(Literal("a", Bold), Literal("b")))).Message);
        var longer = ReportDocument.Open(Set(doc, "Letter", Edit(text, 0, runs => [runs[0] with { Text = "Longer" }])));
        Assert.Equal("crRed", longer.InspectFormat(target).Properties.Single(p => p.Key == "FontColor").Formula);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("FontColor", Formula: "")])));
        Assert.Equal(["ab"], Shown(Inspect(ReportDocument.Open(Set(doc, "Letter", Line(Literal("a", Bold), Literal("b")))), "Letter")));
    }

    [Fact]
    public void AnEmptyLineKeepsItsFontAndALongLetterItsText()
    {
        var big = Arial with { Size = 18 };
        string body = string.Join(" ", Enumerable.Repeat("terms", 1200));
        var file = Set(Letter(), "Letter", Line(Literal("One", Bold)), Line(Literal("", big)), Line(Literal(body), Literal("", Bold)));
        var text = Inspect(ReportDocument.Open(file), "Letter");
        Assert.Equal(["One", "", body], Shown(text));
        Assert.Equal(big, Assert.Single(text.Paragraphs[1].Runs).Font);
        Assert.Single(text.Paragraphs[2].Runs);
        var saved = ReportDocument.Open(file);
        Assert.Equal(file, Set(saved, "Letter", [..text.Paragraphs]));
    }

    [Fact]
    public void ACopyFromCrystal85KeepsItsShorterFieldRecords()
    {
        // RptStudio's copies of Crystal 8.5 reports end these records with 12 bytes where SAP's designer writes 16.
        var copy = NativeReportFixture.ReplaceContents(Set(Letter(), "Letter", Invented), "", encoded =>
        {
            var payload = ContentsCodec.Decode(encoded);
            foreach (var r in TslvReader.ReadAll(payload).Where(r => r.Tag == 196).Reverse())
                payload = [..payload[..r.StreamOffset], ..NativeControlWriter.Frame(196, [..r.Data[..^13], ..new byte[6], ..r.Data[^3..]]), ..payload[(r.StreamOffset + 8 + r.Data.Length)..]];
            return ContentsCodec.Encode(payload, encoded);
        });
        var doc = ReportDocument.Open(copy);
        Assert.All(Frames(copy).Where(r => r.Tag == 196), r => Assert.Equal(12, r.Data.Length - 4 - r.ReadInt32BE(0)));
        var file = Set(doc, "Letter", [..Inspect(doc, "Letter").Paragraphs, Line(Literal("Added"))]);
        Assert.Equal(Frames(copy).Where(r => r.Tag == 196).Select(Bytes), Frames(file).Where(r => r.Tag == 196).Select(Bytes));
        Assert.Equal("Dear {customer.name}, your terms:\n{@Limit}\nAdded", Independent(file, "Letter").Text);
    }

    [Fact]
    public void ASubreportsTextIsEditedInItsOwnReport()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.rpt")));
        var child = doc.Layout.Subreports[0];
        int index = child.Layout.Sections.SelectMany(s => s.Objects).First(o => o.CanFormatText).FormatIndex!.Value;
        var font = doc.InspectText(new(child.Id, index)).Paragraphs[0].Runs[0].Font;
        var file = doc.SetTextContent(new(child.Id, index, [Line(Literal("Child ", font with { Bold = !font.Bold }), Literal("text", font))]));
        var saved = ReportDocument.Open(file);
        Assert.Equal(["Child text"], Shown(saved.InspectText(new(child.Id, index))));
        Assert.Equal(NativeReportFixture.StreamBytes(doc.SaveDesign(new())), NativeReportFixture.StreamBytes(file));
    }

    [Fact]
    public void TheEditorsSendTheTextAsOneVersionedEdit()
    {
        var doc = Letter("Before");
        var options = NativeEdit.JsonOptions(true);
        string id = Named(doc, "Letter").Id;
        var edit = new NativeEdit(doc.Layout.Revision!, new() { Labels = { [id] = "Pending" } }, SetTextContent: new("", Named(doc, "Letter").FormatIndex!.Value, Invented));
        var read = JsonSerializer.Deserialize<NativeEdit>(JsonSerializer.Serialize(edit, options), options)!;
        Assert.Equal("Dear {customer.name}, your terms:\n{@Limit}", Independent(read.Apply(doc), "Letter").Text);
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<NativeEdit>(
            JsonSerializer.Serialize(edit, options).Replace("\"color\"", "\"colour\"", StringComparison.Ordinal), options));
    }
}
