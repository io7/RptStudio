using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

// Legend position 0 is at the right. Text sizes are in the drawing template.
internal sealed record ChartAppearance(bool ShowLegend, int LegendPosition, bool CategoryGrid, bool ValueGrid,
    ReportFont Title, ReportFont CategoryTitle, ReportFont ValueTitle, ReportFont Legend, ReportFont Labels);

public sealed record ChartDefinition(int StyleCode, int Subtype, string Family, string Title,
    string Subtitle, string CategoryAxis, string ValueAxis)
{
    public string Footnote { get; init; } = "";
    internal string? FormulaSeries { get; private init; }
    internal byte? ReportGroupIndex { get; init; }
    internal string[] CategoryFields { get; private init; } = [];
    internal IEnumerable<string> FormulaInputs => CategoryFields.Where(name => name.StartsWith('@'))
        .Concat(FormulaSeries == null ? [] : [FormulaSeries]);

    internal ChartDefinition ReadDetailFields(List<TslvRecord> records, int start, int end)
    {
        // SP40 preserves axis captions after rebinding. The detail grid records, between
        // the chart's start and end, contain the live category and summarised source.
        var categories = new List<string>();
        string? series = null;
        for (int i = start; i < end; i++)
        {
            var record = records[i];
            if (record.Tag == 229 && record.ReadMutf8String(0, out _) is { Length: > 0 } category)
                categories.Add(category);
            if (record.Tag == 127 && record.ParseChildren().FirstOrDefault(r => r.Tag == 126) is { } summary &&
                summary.ParseChildren().FirstOrDefault(r => r.Tag == 113) is { } field &&
                summary.ReadMutf8String(12 + field.Data.Length, out _) is { Length: > 1 } source && source.StartsWith('@'))
                series = source;
        }
        return series == null && !categories.Any(name => name.StartsWith('@')) ? this
            : this with { FormulaSeries = series, CategoryFields = categories.ToArray() };
    }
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
    private static readonly string?[] TextKeys = ["Caption", "Subtitle", "Footnote", null, null, "CategoryAxis", "ValueAxis", null];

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
        var (subtitleFont, footnoteFont, appearance) = Fonts(record, at, style);
        return new(style, subtype, style < Families.Length ? Families[style] : $"Chart style {style}",
            strings[0], strings[1], strings[5], strings[6]) { Footnote = strings[2], WritableText = writable,
                SubtitleFont = subtitleFont, FootnoteFont = footnoteFont, Appearance = appearance };
    }

    // Tag 289 stores eight font faces following its captions. The weight and slant
    // follow the axes, two more faces, ten font flags and the six-byte sizing block.
    private static (ReportFont Subtitle, ReportFont Footnote, ChartAppearance? Appearance) Fonts(TslvRecord record, int at, int style)
    {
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
        at += 2; // bar orientation
        if (!Ordinals(style is 3 or 4 ? 5 : 3)) return (subtitle, footnote, null); // bar and marker sizes, pie settings
        int categoryGrid = record.ReadOrdinal(ref at);
        if (categoryGrid < 0 || !Ordinals(1)) return (subtitle, footnote, null);
        int valueGrid = record.ReadOrdinal(ref at);
        if (valueGrid < 0 || !Ordinals(1)) return (subtitle, footnote, null);
        at += 48; // three axis ranges
        if (!Ordinals(9)) return (subtitle, footnote, null); // formats, automatic ranges and division methods
        at += 12; // division counts
        if (!Ordinals(style is 5 or 6 ? 4 : 3)) return (subtitle, footnote, null); // color, labels and optional viewing angle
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
            Lettered(0, 0), Lettered(3, 15, 3), Lettered(4, 21), Lettered(6, 31), Lettered(7, 36));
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
