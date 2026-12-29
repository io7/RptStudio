using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.FormatProperties;

namespace RptStudio.Core;

// The paragraphs and runs of a text object. Crystal stores each paragraph between records 192 and 193,
// each literal between 194 and 195 and each embedded field between 196 and 197, with its own font and
// color. An empty paragraph holds one empty literal, which keeps the font of the line; no stored report
// has an empty literal beside another run. Anything else in a text object is refused, so that a save
// never drops what the editors cannot show.
internal sealed class NativeTextContent
{
    internal const int MaxLength = 16 * 1024;
    private const int MaxRuns = 2000;
    // The kinds of field that a stored report shows inside text. None shows a parameter or a running total there.
    private static readonly string[] FieldKinds = ["Database", "Formula", "Group name", "Special"];
    private readonly List<NativeTextElement> elements;
    private readonly List<NativeTextElement.Span> spans;
    internal ControlRecord Control { get; }
    internal IReadOnlyList<TextContentParagraph> Paragraphs { get; }

    private NativeTextContent(ReportDefinitionPart part, ControlRecord control, List<NativeTextElement> elements, List<NativeTextElement.Span> spans)
    {
        (Control, this.elements, this.spans) = (control, elements, spans);
        var runs = elements.ToLookup(e => e.Paragraph, e => new TextContentRun(e.Text, e.Face.Format)
            { Element = e.Index, Color = Color(part, e), Field = e.IsField ? e.Text[1..^1] : null });
        Paragraphs = Enumerable.Range(0, spans.Count).Select(i => new TextContentParagraph(runs[i].ToArray()) { Source = i }).ToArray();
    }

    internal static NativeTextContent Read(ReportDefinitionPart part, int index)
    {
        const string kept = " RptStudio keeps it as it is.";
        var control = part.Controls.ElementAtOrDefault(index);
        if (control == null || !CanEdit(part, control))
            throw new ArgumentException("Choose a text object in a writable section.");
        // The first 192 follows the object's own format records. Only records of the paragraphs come after it.
        var records = part.Records;
        int first = records.FindIndex(control.Start, control.End - control.Start, r => r.Tag == 192);
        if (first < 0 || NativeTextElement.ReadAll(part.Payload, records, first - 1, control.End, control.Id) is not var (elements, spans))
            throw new ArgumentException("This text object has a part that RptStudio cannot read, or more than " + MaxLength.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " characters." + kept);
        bool complete = spans[^1].End == records[control.End].StreamOffset && spans.TrueForAll(s => s.Known) &&
            spans.Zip(spans.Skip(1)).All(pair => pair.First.End == pair.Second.Start) &&
            records.Skip(first).Take(control.End - first).All(r => r.Schema == 0x700) &&
            elements.ToLookup(e => e.Paragraph) is var lines && Enumerable.Range(0, spans.Count).All(i => lines[i].Any() &&
                (lines[i].Count() == 1 || lines[i].All(e => e.Text.Length > 0))) &&
            elements.All(e => Style(part, e) != null) &&
            // Some early authored one-line headings leave their count at zero.
            control.ParagraphCount is int count && (count == spans.Count || count == 0 && spans.Count == 1);
        if (!complete) throw new ArgumentException("This text object holds more than text and fields." + kept);
        var content = new NativeTextContent(part, control, elements, spans);
        if (Length(content.Paragraphs) > MaxLength || elements.Count > MaxRuns) throw new ArgumentException("This text is too long to edit." + kept);
        return content;
    }

    internal static bool CanEdit(ReportDefinitionPart part, ControlRecord control) =>
        control is { Kind: "Text", GridId: null, ParagraphCount: not null } && part.WritableSections.ContainsKey(control.Section);

    // The lines of a text with one literal in each paragraph. The text can be longer than the caption editor takes.
    internal static IReadOnlyList<LayoutTextElement>? CaptionLines(ReportDefinitionPart part, ControlRecord control)
    {
        if (control is not { Kind: "Text" or "Field heading", GridId: null, TextElements: null, ParagraphCount: not (null or 1) } ||
            NativeTextElement.ReadAll(part.Payload, part.Records, control.Start, control.End, control.Id) is not var (elements, _)) return null;
        var lines = elements.Select(e => e.Describe(part, control.Id)).ToArray();
        return lines.Where(l => l.Text.Length > 0).Select(l => (l.Color, l.Font)).Distinct().Count() > 1 ? lines : null;
    }

    // The converter prints the lines of a caption in their own fonts, but not in their own color or strikethrough.
    // In some boxes it also gives every line the font of one of them (always). A caption with a typed {name}
    // prints as before: as the value of that field, in the style of one line.
    internal static bool PrintsLinesApart(LayoutObject obj, bool always = false) => obj.CaptionLines is { } lines && !lines.Any(l => l.Text.Contains('{')) &&
        (always || lines.Where(l => l.Text.Length > 0).Select(l => (l.Color, l.Font.Strikeout)).Distinct().Count() > 1);

    internal static IReadOnlyList<ReportFieldChoice> Fields(ReportDefinitionPart part, ReportLayout layout, LayoutSection? section) =>
        part.DatabaseFields.Sources.Select(source => new ReportFieldChoice("Database", source))
            .Concat(part.ReportFields.Choices.Where(c => FieldKinds.Contains(c.Kind) && PlaceRefusal(part, layout, section, c) == null)).ToArray();

    // A text object takes a special field in the same sections as a field object.
    private static string? PlaceRefusal(ReportDefinitionPart part, ReportLayout layout, LayoutSection? section, ReportFieldChoice field) =>
        field.Kind == "Special" ? NativeReportFields.PlaceRefusal(layout, part.Scope, section?.Name, field.Source) : null;

    internal static (NativeDatabaseFields.Field Field, byte Pool) Resolve(ReportDefinitionPart part, ReportLayout layout, LayoutSection? section, TextContentRun run)
    {
        if (run.FieldKind == "Database") return (part.DatabaseFields.Resolve(run.Field), 0);
        if (run.FieldKind is "Parameter" or "Running total")
            throw new ArgumentException("RptStudio cannot add a parameter or a running total to a text object. Use a formula that returns it.");
        if (!FieldKinds.Contains(run.FieldKind)) throw new ArgumentException("Choose a field to insert in the text.");
        var resolved = part.ReportFields.Resolve(run.FieldKind!, run.Field);
        if (PlaceRefusal(part, layout, section, new(run.FieldKind!, resolved.Field.Source)) is { } refusal) throw new ArgumentException(refusal);
        return resolved;
    }

    private static int Length(IReadOnlyList<TextContentParagraph> paragraphs) =>
        paragraphs.Sum(p => p.Runs.Sum(r => r.Text.Length)) + paragraphs.Count - 1;

    private static Block? Style(ReportDefinitionPart part, NativeTextElement element) =>
        Block.Read(part, element.FontColor) is { Cells.Count: > 0 } block &&
        (block.Slots.Count == 0 ? block.Prefix : block.Slots[^1].End) == element.FontColor.Data.Length ? block : null;

    private static string Color(ReportDefinitionPart part, NativeTextElement element) => Style(part, element)?.Cells[0].Value ?? "";

    // Check the request against the stored elements and put it in one form: no empty literal beside another
    // run, and one run where neighbours have the same style and at most one of them has an own element.
    internal IReadOnlyList<TextContentParagraph> Normalize(IReadOnlyList<TextContentParagraph>? request)
    {
        if (request is not { Count: > 0 } || request.Any(p => p?.Runs is not { Count: > 0 } || p.Runs.Any(r => r?.Font == null || r.Text == null)))
            throw new ArgumentException("Keep at least one line in the text object.");
        if (request.Sum(p => p.Runs.Count) > MaxRuns) throw new ArgumentException("Use fewer changes of style in one text object.");
        var result = new List<TextContentParagraph>();
        foreach (var paragraph in request)
        {
            int source = paragraph.Source ?? paragraph.Runs.Select(r => r.Element).OfType<int>().Where(e => (uint)e < (uint)elements.Count)
                .Select(e => (int?)elements[e].Paragraph).FirstOrDefault() ?? result.LastOrDefault()?.Source ?? 0;
            if ((uint)source >= (uint)spans.Count) throw new ArgumentException("The text object changed. Open it again.");
            var runs = new List<TextContentRun>();
            foreach (var item in paragraph.Runs)
            {
                var run = Check(item);
                if (run.Field == null && runs.LastOrDefault() is { Field: null } last && (run.Text.Length == 0 || last.Text.Length == 0 ||
                    run.Font == last.Font && run.Color == last.Color && (run.Element == last.Element || run.Element == null || last.Element == null)))
                {
                    var kept = run.Text.Length == 0 ? last : last.Text.Length == 0 ? run : last with { Element = last.Element ?? run.Element, Copy = last.Copy && run.Copy };
                    runs[^1] = kept with { Text = last.Text + run.Text };
                }
                else runs.Add(run);
            }
            if (runs.Count > 1) runs.RemoveAll(r => r.Field == null && r.Text.Length == 0);
            result.Add(new(runs) { Source = source });
        }
        if (Length(result) > MaxLength)
            throw new ArgumentException("Use up to " + MaxLength.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " characters in a text object, line breaks and field names included.");
        return result;
    }

    private TextContentRun Check(TextContentRun run)
    {
        NativeTextElement? stored = null;
        if (run.Element is int index)
        {
            stored = elements.ElementAtOrDefault(index) ?? throw new ArgumentException("The text object changed. Open it again.");
            // An embedded field never becomes text, and text never takes the place of a stored field.
            if (stored.IsField != (run.Field != null) || stored.IsField && (run.Field != stored.Text[1..^1] || run.FieldKind != null))
                throw new ArgumentException("An embedded field stays a field. Delete it, or insert another one.");
        }
        if (run.Field == null ? run.FieldKind != null || !PlainCaption.IsLine(run.Text, MaxLength) : run.Field.Length == 0)
            throw new ArgumentException("Use printable characters in the text, and start a new line for each paragraph.");
        if (stored == null || run.Font != stored.Face.Format) run.Font.Validate();
        // A run always has the text that the parser shows for its field, whatever the request says.
        return run with { Text = run.Field == null ? run.Text : "{" + run.Field + "}", Color = (run.Color ?? "#000000").ToUpperInvariant(), Copy = run.Copy && stored != null };
    }

    internal bool Matches(IReadOnlyList<TextContentParagraph> paragraphs) => paragraphs.Count == Paragraphs.Count &&
        paragraphs.Zip(Paragraphs).All(p => p.First.Source == p.Second.Source && p.First.Runs.SequenceEqual(p.Second.Runs));

    internal byte[] Write(ReportDefinitionPart part, ReportLayout layout, IReadOnlyList<TextContentParagraph> paragraphs, LayoutSection? section)
    {
        byte[] payload = part.Payload;
        paragraphs = KeepCaptionFormulas(part, paragraphs);
        if (paragraphs.Count != spans.Count)
        {
            payload = (byte[])payload.Clone();
            Control.SetParagraphCount(payload, paragraphs.Count);
        }
        using var output = new MemoryStream();
        output.Write(payload, 0, spans[0].Start);
        // Each element belongs to one run: the first that is no copy, or a copy when the original is gone.
        var owners = paragraphs.SelectMany(p => p.Runs).Where(r => r.Element != null).GroupBy(r => r.Element)
            .Select(runs => runs.FirstOrDefault(r => !r.Copy) ?? runs.First()).ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var paragraph in paragraphs)
        {
            var span = spans[paragraph.Source!.Value];
            output.Write(payload, span.Start, span.Open - span.Start);
            foreach (var run in paragraph.Runs)
            {
                if (run.Element is int index) WriteStored(output, part, elements[index], run, owners.Contains(run));
                else
                {
                    output.Write(run.Field == null ? NativeControlWriter.LiteralRun(run.Text) : Embedded(run));
                    WriteStyle(output, NativeControlWriter.SubreportFont, run);
                    output.Write(run.Field == null ? NativeControlWriter.CloseLiteral : NativeControlWriter.CloseEmbedded);
                }
                if (output.Length > ContentsCodec.MaxPayloadSize) throw new InvalidDataException("The edited report exceeds the supported layout size.");
            }
            output.Write(payload, span.Close, span.End - span.Close);
        }
        output.Write(payload, spans[^1].End, payload.Length - spans[^1].End);
        if (output.Length > ContentsCodec.MaxPayloadSize) throw new InvalidDataException("The edited report exceeds the supported layout size.");
        var bytes = output.ToArray();
        TextRecord.ValidateFrames(bytes);
        return bytes;

        byte[] Embedded(TextContentRun run)
        {
            var (field, pool) = Resolve(part, layout, section, run);
            return NativeControlWriter.EmbeddedRun(field.Source, pool, field.Slot);
        }
    }

    // The font formulas of a caption are stored in its literals and belong to the whole text. Those of a deleted literal
    // go to one that has none.
    private IReadOnlyList<TextContentParagraph> KeepCaptionFormulas(ReportDefinitionPart part, IReadOnlyList<TextContentParagraph> paragraphs)
    {
        if (Control.TextElements != null) return paragraphs;
        var conditional = Enumerable.Range(0, elements.Count).Where(i => Style(part, elements[i])!.Slots.Any(slot => slot.Ordinal >= 0)).ToArray();
        foreach (int lost in conditional.Where(i => !paragraphs.Any(p => p.Runs.Any(r => r.Element == i))).ToArray())
        {
            var heir = paragraphs.SelectMany(p => p.Runs).FirstOrDefault(r => r.Field == null && (r.Element is not int own || !conditional.Contains(own)));
            paragraphs = paragraphs.Select(p => p with { Runs = p.Runs.Select(r => ReferenceEquals(r, heir) ? r with { Element = lost } : r).ToArray() }).ToArray();
        }
        return paragraphs;
    }

    // One run of an element keeps its conditional formulas. Another one, after a split or a copy, has the
    // same fixed style and format without them: no stored object refers to one formula twice.
    private static void WriteStored(Stream output, ReportDefinitionPart part, NativeTextElement element, TextContentRun run, bool owner)
    {
        var payload = part.Payload;
        int start = element.Run.StreamOffset, style = element.FontColor.StreamOffset;
        if (run.Field == null && run.Text != element.Text)
            TextRecord.AtString(payload, element.Run, 0, "", caption: true, MaxLength)!.Write(output, payload, run.Text);
        else output.Write(payload, start, style - start);
        if (owner && run.Font == element.Face.Format && run.Color == Color(part, element))
        {
            output.Write(payload, style, element.End - style);
            return;
        }
        int end = element.Face.Face.End;
        WriteStyle(output, payload[style..end], run, owner);
        if (owner) output.Write(payload, end, element.End - end);
        else WriteFixedFormat(output, payload[end..element.End]);
    }

    // The number, date or other format of an embedded field, without its conditional formulas.
    private static void WriteFixedFormat(Stream output, byte[] source)
    {
        var records = TslvReader.ReadAll(source);
        for (int i = 0; i < records.Count; i++)
        {
            var record = records[i];
            int end = i + 1 < records.Count ? records[i + 1].StreamOffset : source.Length;
            byte[]? changed = null;
            if (record.Tag is 239 or 241 or 243 or 245 or 247 or 249 or 251)
            {
                if (record.Schema != 0x700 || Block.Read(record, 0, end - record.StreamOffset) is not { } block ||
                    (block.Slots.Count == 0 ? block.Prefix : block.Slots[^1].End) != record.Data.Length)
                    throw new ArgumentException("RptStudio cannot copy this field, because its format has a part that RptStudio does not know. Insert the field again instead.");
                changed = block.WithoutConditions();
            }
            if (changed != null) output.Write(changed);
            else output.Write(source, record.StreamOffset, end - record.StreamOffset);
        }
    }

    // The color record (257) and the font record (8), with the run's own values in the stored form.
    private static void WriteStyle(Stream output, byte[] source, TextContentRun run, bool conditions = true)
    {
        foreach (var record in TslvReader.ReadAll(source))
        {
            byte[] frame = source.AsSpan(record.StreamOffset, record.Data.Length == 0 ? 4 : 8 + record.Data.Length).ToArray();
            if (record.Tag == 257)
            {
                var block = Block.Read(record, 0, frame.Length)!;
                if (block.Cells[0].Value != run.Color)
                    block = Block.Read(TslvReader.ReadAll(frame = block.SetValue(block.Cells[0], run.Color!)).Single(), 0, frame.Length)!;
                if (!conditions) frame = block.WithoutConditions() ?? frame;
                output.Write(frame);
            }
            else if (record.Tag == 8) FontRecord.Read(frame, TslvReader.ReadAll(frame).Single(), "")!.Write(output, frame, run.Font);
            else output.Write(frame);
        }
    }
}
