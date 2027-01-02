using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

// Legend position 0 is at the right. Text sizes are in the drawing template.
internal sealed record ChartAppearance(bool ShowLegend, int LegendPosition, bool CategoryGrid, bool ValueGrid,
    ReportFont Title, ReportFont CategoryTitle, ReportFont ValueTitle, ReportFont Legend, ReportFont Labels, bool AutomaticColumns);

public sealed record ChartDefinition(int StyleCode, int Subtype, string Family, string Title,
    string Subtitle, string CategoryAxis, string ValueAxis)
{
    public string Footnote { get; init; } = "";
    internal string? FormulaSeries { get; private init; }
    internal byte? ReportGroupIndex { get; init; }
    internal bool NestedSeries { get; init; }
    // Qualified database input of a single monthly subgroup Sum, when verified.
    internal string? NestedSumField { get; init; }
    internal string[] CategoryFields { get; private init; } = [];
    internal IEnumerable<string> FormulaInputs => CategoryFields.Where(name => name.StartsWith('@'))
        .Concat(FormulaSeries == null ? [] : [FormulaSeries]);

    internal ChartDefinition ReadDetailFields(List<TslvRecord> records, int start, int end)
    {
        // SP40 preserves axis captions after rebinding. The detail grid records, between
        // the chart's start and end, contain the live category and summarised source.
        var categories = new List<string>();
        var references = new List<NativeSummaryDefinition.Reference>();
        var values = new List<ChartValue>();
        string? series = null;
        bool complete = true;
        for (int i = start; i < end; i++)
        {
            var record = records[i];
            if (record.Tag == 229 && record.ReadMutf8String(0, out int size) is not { Length: > 0 }) complete = false;
            else if (record.Tag == 229 && record.ReadMutf8String(0, out size) is { } category)
            {
                categories.Add(category);
                if (size + 3 <= record.Data.Length)
                {
                    var reference = new NativeSummaryDefinition.Reference(category, record.Data[size], record.ReadInt16BE(size + 1) & 0xffff);
                    references.Add(reference);
                    // RptStudio edits and prints only the condition it writes: on each value, ascending,
                    // with no date interval, Top N or other order.
                    if (NativeChart.ReadCondition(record) is not { } stored || !NativeControlWriter.Frame(229, record.Data).AsSpan().SequenceEqual(
                        NativeChart.Condition(new(reference.Name, reference.Pool, reference.Slot, 0, 0), stored.Number, stored.NameSlot, stored.FormulaSlot)))
                        complete = false;
                }
                else complete = false;
            }
            if (record.Tag == 127 && record.ParseChildren().FirstOrDefault(r => r.Tag == 126) is { } summary &&
                summary.ParseChildren().FirstOrDefault(r => r.Tag == 113) is { } field &&
                summary.ReadMutf8String(12 + field.Data.Length, out _) is { Length: > 1 } source && source.StartsWith('@'))
                series = source;
            if (record.Tag == 127)
            {
                if (record.ParseChildren().FirstOrDefault(r => r.Tag == 126) is { } definition &&
                    NativeSummaryDefinition.Read(definition.Data) is { } value)
                    values.Add(new(value.Summarized, value.Operation));
                else complete = false;
            }
        }
        // RptStudio draws and edits only a chart whose definition is the one it writes, with the
        // stored captions, template and legend. Any other option keeps Crystal's layout and print.
        var span = records.Skip(start).Take(end - start).ToArray();
        if (ChartTypes.Find(StyleCode, Subtype) is not { } type || Template is not int template ||
            span.Where(r => r.Tag == 284).ToArray() is not [{ Data: [0, 0, 0, 0, 1] }] ||
            span.Where(r => r.Tag == 289).ToArray() is not [var layout] ||
            !layout.Data.AsSpan().SequenceEqual(NativeChart.Definition(type, NativeChart.Strings(layout), template, Appearance?.ShowLegend ?? false)))
            complete = false;
        var detail = new ChartData(references.ToArray(), values.ToArray(), complete);
        return series == null && !categories.Any(name => name.StartsWith('@')) ? this with { Data = detail }
            : this with { FormulaSeries = series, CategoryFields = categories.ToArray(), Data = detail };
    }

    // The fields of a chart over the detail records: what it groups on and what it summarises.
    internal ChartData? Data { get; private init; }
    // The number in the name of the chart's drawing template stream ("CHART 9l").
    internal int? Template { get; private init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public ChartType? Type => ChartTypes.Find(StyleCode, Subtype);
    // What the editors say about printing this chart.
    [System.Text.Json.Serialization.JsonIgnore]
    internal string Printing => ChartTypes.NotPrinted.Contains(Family) ? "Not printed yet"
        : NestedSumField != null ? "Monthly sums for ranked groups use a logarithmic scale when supported. Check the PDF warnings."
        : NestedSeries ? "Group levels may be missing from the print"
        : Type != null && Data?.Editable == true ? "Printed by RptStudio" : "Printed by the report engine";
    private int WritableText { get; init; }
    internal ReportFont SubtitleFont { get; init; } = DefaultSubtitle;
    internal ReportFont FootnoteFont { get; init; } = DefaultFootnote;
    // Style and subtype are variable-width. Readers that take one byte for each lose every
    // later field of a definition whose style or subtype needs two.
    internal bool WideStyle => StyleCode >= 128 || Subtype >= 128;
    // The user-defined style keeps what it draws in the chart's drawing template.
    internal bool UserDefined => StyleCode == 50 && Subtype == 1000;
    internal ChartAppearance? Appearance { get; private init; }
    private static readonly ReportFont DefaultSubtitle = new("Arial", 10, false, false, false, false);
    private static readonly ReportFont DefaultFootnote = new("Arial", 8, true, true, false, false);

    private static readonly string[] Families = ["Bar", "Line", "Area", "Pie", "Doughnut",
        "3D riser", "3D surface", "Scatter", "Radar", "Bubble", "Stock", "Numeric axis",
        "Gauge", "Gantt", "Funnel", "Histogram"];

    // The same eight native strings precede the chart's fonts, options and bindings.
    // The unexposed slots must keep their original bytes, including the form of an empty string.
    internal static readonly string?[] TextKeys = ["Caption", "Subtitle", "Footnote", null, null, "CategoryAxis", "ValueAxis", null];

    internal bool CanEditText(string key)
    {
        int index = Array.IndexOf(TextKeys, key);
        return index >= 0 && (WritableText & (1 << index)) != 0;
    }

    internal static ChartDefinition? Read(byte[] payload, TslvRecord record, string id, out TextRecord? title)
    {
        title = null;
        int at = 0;
        int style = record.ReadOrdinal(ref at), subtype = record.ReadOrdinal(ref at);
        if (style < 0 || subtype < 0) return null;
        int writable = 0;
        TextRecord? first = null;
        var strings = new string[TextKeys.Length];
        for (int i = 0; i < strings.Length; i++)
        {
            if (record.Data.Length - at < 4) return null;
            int length = record.ReadInt32BE(at);
            if (length < 0 || length > record.Data.Length - at - 4) return null;
            strings[i] = record.ReadMutf8String(at, out _) ?? "";
            if (TextKeys[i] is not null && TextRecord.AtString(payload, record, at, id) is { } text)
            {
                if (i == 0) first = text;
                if (record.Schema == 0x700 && !(style is 3 or 4 && i is 5 or 6)) writable |= 1 << i;
            }
            at += length + 4;
        }
        title = first;
        var (subtitleFont, footnoteFont, appearance) = Fonts(record, at, style, out int? template);
        return new(style, subtype, style < Families.Length ? Families[style] : $"Chart style {style}",
            strings[0], strings[1], strings[5], strings[6]) { Footnote = strings[2], WritableText = writable,
                SubtitleFont = subtitleFont, FootnoteFont = footnoteFont, Appearance = appearance, Template = template };
    }

    // Tag 289 stores eight font faces following its captions. The weight and slant
    // follow the axes, two more faces, ten font flags and the six-byte sizing block.
    private static (ReportFont Subtitle, ReportFont Footnote, ChartAppearance? Appearance) Fonts(TslvRecord record, int at, int style,
        out int? template)
    {
        template = null;
        var subtitle = DefaultSubtitle;
        var footnote = DefaultFootnote;
        bool Face(out string face)
        {
            face = "";
            if (record.Data.Length - at < 4) return false;
            int bytes = record.ReadInt32BE(at);
            if (bytes < 0 || bytes > 385 || bytes > record.Data.Length - at - 4) return false;
            face = record.ReadMutf8String(at, out _) ?? "";
            at += 4 + bytes;
            return true;
        }
        bool Ordinals(int number)
        {
            for (int i = 0; i < number; i++) if (record.ReadOrdinal(ref at) < 0) return false;
            return true;
        }
        var faces = new string[8];
        for (int i = 0; i < 8; i++)
        {
            if (!Face(out var name)) return (subtitle, footnote, null);
            if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || !TextRecord.IsSupported(name)) continue;
            faces[i] = name;
            if (i == 1) subtitle = subtitle with { Family = name };
            if (i == 2) footnote = footnote with { Family = name };
        }
        if (record.Data.Length - at < 2) return (subtitle, footnote, null);
        bool showLegend = record.Data[at + 1] == 1;
        at += 2; // legend flags
        int legendPosition = record.ReadOrdinal(ref at);
        if (legendPosition < 0) return (subtitle, footnote, null);
        bool vertical = record.Data.Length >= at + 2 && record.ReadInt16BE(at) == 1;
        at += 2; // bar orientation
        if (!Ordinals(style is 3 or 4 ? 5 : 3)) return (subtitle, footnote, null); // bar and marker sizes, pie settings
        int categoryGrid = record.ReadOrdinal(ref at);
        if (categoryGrid < 0 || !Ordinals(1)) return (subtitle, footnote, null);
        int valueGrid = record.ReadOrdinal(ref at);
        if (valueGrid < 0 || !Ordinals(1)) return (subtitle, footnote, null);
        at += 48; // three axis ranges
        int settings = at;
        if (!Ordinals(9)) return (subtitle, footnote, null); // formats, automatic ranges and division methods
        bool automaticColumns = vertical && record.Data.AsSpan(settings, at - settings) is [0, 0, 0, 1, 1, 1, 0, 0, 0];
        at += 12; // division counts
        int drawing = at;
        if (!Ordinals(style is 5 or 6 ? 4 : 3)) return (subtitle, footnote, null);
        // The monthly plot uses the template palette, no data labels and a flat view.
        automaticColumns &= record.Data.AsSpan(drawing, at - drawing) is [0, 0, 0];
        // The drawing template's stream number, then 22 bytes.
        if (record.Data.Length - at >= 4) template = record.ReadInt32BE(at);
        at += 26;
        if (!Face(out _) || !Face(out _)) return (subtitle, footnote, null);
        at += 26;
        if (record.Data.Length - at < 15) return (subtitle, footnote, null);
        ReportFont ReadStyle(ReportFont font, int offset, int italicOffset = 2)
        {
            int start = at + offset;
            if (record.Data.Length - start <= italicOffset) return font;
            int weight = record.ReadInt16BE(start);
            byte italic = record.Data[start + italicOffset];
            return weight is >= 100 and <= 900 && weight % 100 == 0 && italic <= 1
                ? font with { Bold = weight >= 600, Italic = italic == 1 } : font;
        }
        // The group title's entry is a byte longer than the others, so later offsets shift.
        ReportFont Lettered(int face, int offset, int italicOffset = 2) =>
            ReadStyle(new(faces[face] ?? "Arial", 0, false, false, false, false), offset, italicOffset);
        var appearance = new ChartAppearance(showLegend, legendPosition, categoryGrid is 2 or 3, valueGrid is 2 or 3,
            Lettered(0, 0), Lettered(3, 15, 3), Lettered(4, 21), Lettered(6, 31), Lettered(7, 36), automaticColumns);
        return (ReadStyle(subtitle, 5), ReadStyle(footnote, 10), appearance);
    }

    internal static byte[] WriteText(ReportDefinitionPart part, ControlRecord control, IReadOnlyDictionary<string, string> edits)
    {
        if (control.Chart == null || edits.Any(e => !control.Chart.CanEditText(e.Key) || !TextRecord.IsSupported(e.Value)))
            throw new ArgumentException($"Use single-line chart text of up to {ReportDocument.MaxLabelLength} characters.");
        var record = part.Records.Skip(control.Start + 2).Take(control.End - control.Start - 2).First(r => r.Tag == 289);
        int at = 0;
        record.ReadOrdinal(ref at);
        record.ReadOrdinal(ref at);
        using var data = new MemoryStream();
        data.Write(record.Data.AsSpan(0, at));
        foreach (var key in TextKeys)
        {
            int size = 4 + record.ReadInt32BE(at);
            if (key != null && edits.TryGetValue(key, out var value)) data.Write(NativeControlWriter.String(value));
            else data.Write(record.Data.AsSpan(at, size));
            at += size;
        }
        data.Write(record.Data.AsSpan(at));
        var frame = NativeControlWriter.Frame(record.Tag, data.ToArray());
        if (part.Payload.Length - record.Data.Length - 8L + frame.Length > ContentsCodec.MaxPayloadSize)
            throw new ArgumentException("These chart titles exceed the report size limit.");
        byte[] payload = [..part.Payload.AsSpan(0, record.StreamOffset), ..frame, ..part.Payload.AsSpan(record.StreamOffset + 8 + record.Data.Length)];
        return ContentsCodec.Encode(payload, part.Envelope);
    }
}
