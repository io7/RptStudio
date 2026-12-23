using System.Globalization;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

/// <summary>
/// A chart type the editors offer: the stored style (tag 289 byte 0) and subtype. Only the
/// types that RptStudio prints are offered; <see cref="ChartTypes.NotPrinted"/> lists the
/// families that are read and kept but not printed yet.
/// </summary>
public sealed record ChartType(string Name, int Style, int Subtype)
{
    internal bool Pie => Style is 3 or 4;
    internal bool Stacked => Style == 0 && Subtype == 1;
    internal bool Percent => Style == 0 && Subtype == 2;
}

public static class ChartTypes
{
    // Bar 0, 1 and 2 (side by side, stacked, percent), line 10, pie 30 and doughnut 40 are the
    // subtypes the Crystal runtime reports for charts of those kinds. Area 20 follows the same
    // numbering and is not confirmed by a stored Crystal chart.
    public static readonly IReadOnlyList<ChartType> Offered =
    [
        new("Bar", 0, 0), new("Stacked bar", 0, 1), new("Percent bar", 0, 2),
        new("Line", 1, 10), new("Area", 2, 20), new("Pie", 3, 30), new("Doughnut", 4, 40)
    ];

    // The other stored families. RptStudio reads and keeps them, and edits their text.
    public static readonly IReadOnlyList<string> NotPrinted =
        ["3D riser", "3D surface", "Scatter", "Radar", "Bubble", "Stock", "Numeric axis", "Gauge", "Gantt", "Funnel", "Histogram"];

    public static ChartType? Find(int style, int subtype) => Offered.FirstOrDefault(t => t.Style == style && t.Subtype == subtype);
    public static ChartType? Find(string name) => Offered.FirstOrDefault(t => t.Name == name);

    // The summaries a chart value can take, by their stored operation.
    public static readonly IReadOnlyList<(string Name, byte Operation)> Summaries =
        [("Sum", 0), ("Average", 1), ("Maximum", 4), ("Minimum", 5), ("Count", 6)];

    internal static string? SummaryName(byte operation) => Summaries.FirstOrDefault(s => s.Operation == operation).Name;
}

/// <summary>A chart to insert: its type, the field it groups on and one or two summarised fields.</summary>
public sealed record NewChart(string Type, string Category, IReadOnlyList<NewChartValue> Values);

public sealed record NewChartValue(string Field, string Summary = "Sum");

/// <summary>One summarised value of a chart over the detail records.</summary>
internal sealed record ChartValue(NativeSummaryDefinition.Reference Field, byte Operation);

/// <summary>
/// What a chart over the detail records groups on (tag 229, outermost first) and what it
/// summarises (tag 127). Complete is false when a record could not be read, or when the
/// chart's records are not the ones RptStudio writes.
/// </summary>
internal sealed record ChartData(IReadOnlyList<NativeSummaryDefinition.Reference> Categories, IReadOnlyList<ChartValue> Values, bool Complete)
{
    public bool Equals(ChartData? other) => other is not null && Complete == other.Complete &&
        Categories.SequenceEqual(other.Categories) && Values.SequenceEqual(other.Values);
    public override int GetHashCode() => HashCode.Combine(Complete, Categories.Count, Values.Count);

    // RptStudio edits and prints a chart of its own layout that groups on one database field
    // and summarises one or two database fields.
    internal bool Editable => Complete && Categories is [{ Pool: 0 }] && Values.Count is 1 or 2 &&
        Values.All(v => v.Field.Pool == 0 && ChartTypes.SummaryName(v.Operation) != null);
}

/// <summary>
/// Writes a chart over the detail records, as Crystal stores one that groups "on change of"
/// a field and shows the summary of one or two fields. The object's records are, in order:
/// the 180 wrapper with its drawing header, placement (190), format (253) and border (237),
/// the size in thousandths of an inch (9), the data block 296..297 holding the data source
/// (284..285: 0 for the detail records), the grid (294..295) with one tag 127 per value, the
/// group condition (229, 230) and two axis settings (319, 320), then the definition (289).
/// The condition names a group-name field (pool 4) and a generated order formula (pool 1),
/// both added to the field manager in the same form as for a report group.
/// </summary>
internal static class NativeChart
{
    private const string Face = "Arial";
    private static readonly byte[] NoField = [..String(""), 0, ..UInt16(ushort.MaxValue)];

    // The Chart Expert's data settings.
    internal static readonly string[] DataKeys = ["ChartType", "ChartCategory", "ChartValue1", "ChartSummary1", "ChartValue2", "ChartSummary2"];
    internal const string NoValue = "None";

    // The names and pool slots in a chart's group condition: "Group #N Name" and "@Detail Value Grid #N Order".
    internal sealed record StoredCondition(int Number, int NameSlot, int FormulaSlot);

    internal static StoredCondition? ReadCondition(TslvRecord record)
    {
        int at = 0;
        string? Text()
        {
            if (at + 4 > record.Data.Length) return null;
            string? value = record.ReadMutf8String(at, out int size);
            at += size;
            return value;
        }
        int Slot() { int slot = at + 2 < record.Data.Length ? record.ReadInt16BE(at + 1) : -1; at += 3; return slot; }
        int Pool() => at < record.Data.Length ? record.Data[at] : -1;
        if (Text() is not { Length: > 0 }) return null;
        Slot();
        at += 3; // interval and direction
        if (Text() != "Others") return null;
        at += 4;
        if (Text() != "Others") return null;
        string? name = Text();
        bool namePool = Pool() == 4;
        int nameSlot = Slot();
        string? formula = Text();
        bool formulaPool = Pool() == 1;
        int formulaSlot = Slot();
        if (name == null || formula == null || !namePool || !formulaPool || nameSlot < 0 || formulaSlot < 0) return null;
        const string prefix = "Group #", suffix = " Name";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(suffix, StringComparison.Ordinal) ||
            !int.TryParse(name.AsSpan(prefix.Length, name.Length - prefix.Length - suffix.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out int number) || number < 1 || formula != "@" + OrderName(number)) return null;
        return new(number, nameSlot, formulaSlot);
    }

    internal static string OrderName(int number) => FormattableString.Invariant($"Detail Value Grid #{number} Order");

    // Storage types a value can be summarised from: the integer, number and currency types.
    internal static bool Numeric(NativeDatabaseFields.StorageType? type) => type?.Type is >= 2 and <= 7;
    // A category can be any scalar field except a memo or a picture.
    // A chart's condition breaks a date on each day; a Time field has no daily break.
    internal static bool Groupable(NativeDatabaseFields.StorageType? type) => type is { Scalar: true, Type: not (10 or 12 or 13 or 14) };

    internal static NativeDatabaseFields.StorageType? TypeOf(NativeDatabaseFields.Field field) => field.NativeType ?? field.Declaration?.Type;

    internal static IEnumerable<string> Categories(NativeDatabaseFields fields) =>
        fields.Sources.Where(s => fields.Resolve(s) is var f && Groupable(TypeOf(f)) && Fits(s));

    internal static IEnumerable<string> Values(NativeDatabaseFields fields) =>
        fields.Sources.Where(s => fields.Resolve(s) is var f && Numeric(TypeOf(f)) && Fits(s));

    // The print reader scans the records for printable names; keep the field names plain.
    private static bool Fits(string source) => source.All(c => c is >= ' ' and <= '~') && source.IndexOfAny(['{', '}']) < 0;

    internal static string Column(string source) => source[(source.IndexOf('.') + 1)..];

    // The chart's own number in its generated names: one more than any group-name level in use.
    internal static int NextNumber(ReportDefinitionPart part)
    {
        var pool = NativeFieldPool.Locate(part.Payload, part.Records) ?? throw new ArgumentException("This report's field list cannot take a chart.");
        int highest = 0;
        foreach (var name in pool.Entries(NativeFieldPool.GroupName))
        {
            // The value descriptor (113), the kind byte, then the level.
            if (!NativeDatabaseFields.Nested(name.Data, 113, out var value)) continue;
            int at = 8 + value.Length + 1;
            if (at + 2 <= name.Data.Length) highest = Math.Max(highest, (name.ReadInt16BE(at) & 0xffff) + 1);
        }
        return Math.Max(highest, part.Records.Count(r => r.Tag == 136)) + 1;
    }

    // Tag 289: style, subtype, eight captions, eight faces, the drawing options, the
    // template stream number, two more faces, the text sizing flags and the weights.
    internal static byte[] Definition(ChartType type, IReadOnlyList<string> captions, int template, bool legend)
    {
        if (captions.Count != 8) throw new ArgumentException("A chart stores eight captions.");
        using var data = new MemoryStream();
        void Bytes(params byte[] values) => data.Write(values);
        Bytes(Ordinal(type.Style));
        Bytes(Ordinal(type.Subtype));
        foreach (string caption in captions) data.Write(String(caption));
        for (int i = 0; i < 8; i++) data.Write(String(Face));
        Bytes(0, (byte)(legend ? 1 : 0), 0); // legend flags, legend at the right
        data.Write(UInt16(1));                // vertical bars
        Bytes(3, 2, 1);                       // bar size, marker size and shape
        if (type.Pie) Bytes(2, 0);            // pie size and slice detachment
        Bytes(0, 0, (byte)(type.Pie ? 0 : 2), 0); // major gridlines on the value axis of an axis chart
        data.Write(new byte[48]);             // three axis ranges, unused while automatic
        Bytes(0, 0, 0, 1, 1, 1, 0, 0, 0);     // number formats, automatic ranges and divisions
        for (int i = 0; i < 3; i++) data.Write(Int32(1)); // division counts
        Bytes(0, 0, 0);                       // series colours, data labels and viewing angle
        data.Write(Int32(template));
        data.Write(new byte[22]);
        data.Write(String(Face));
        data.Write(String(Face));
        for (int i = 0; i < 10; i++) data.Write(UInt16(0x0110)); // text sizing flags of a new chart
        data.Write(UInt16(0x0010));
        data.Write(UInt16(0x0051));
        data.Write(UInt16(750));
        // Weight and italic of each text style. The category title's entry is one byte longer.
        var weights = new byte[108];
        foreach (var (at, weight, italic) in new[]
        {
            (0, 700, 0), (5, 400, 0), (10, 700, 1),  // title, subtitle, footnote
            (15, 700, 0), (21, 700, 0), (26, 700, 0), // category, value and series titles
            (31, 400, 0), (36, 400, 0), (41, 400, 0)  // legend, category and value labels
        })
        {
            weights[at] = (byte)(weight >> 8);
            weights[at + 1] = (byte)weight;
            weights[at + (at == 15 ? 3 : 2)] = (byte)italic;
        }
        weights[65] = weights[66] = weights[67] = weights[107] = 1;
        data.Write(weights);
        return data.ToArray();
    }

    // An ordinal of up to 127 takes one byte; a larger one two, with the high bit set.
    private static byte[] Ordinal(int value) => value < 128 ? [(byte)value] : [(byte)(0x80 | value >> 8), (byte)value];

    // The summary of one value. 2 and 0 follow the definition in every stored chart value.
    internal static byte[] Value(NativeDatabaseFields.Field field, byte operation)
    {
        NativeDatabaseFields.StorageType result = operation == 6 ? new(4, 4, 4) : new(6, 8, 8);
        var definition = new NativeSummaryDefinition("", operation, 0, NativeSummaryDefinition.Reference.Database(field), new("", 0, ushort.MaxValue));
        return Frame(127, [..definition.Encode(result), ..UInt16(2), ..UInt16(0)]);
    }

    // The group condition: field, interval and direction (each day, ascending), then the
    // same names and empty references as a report group's, with the chart's generated names.
    internal static byte[] Condition(NativeGroupField field, int number, int nameSlot, int formulaSlot) =>
        Frame(229, [..field.Source.Length == 0 ? throw new ArgumentException("Choose a category field.") : String(field.Source),
            field.Pool, ..UInt16(field.Slot), 0, 0, 0,
            ..String("Others"), ..UInt16(0), ..UInt16(1), ..String("Others"),
            ..String(NativeGroupRecords.GroupName(number - 1)), 4, ..UInt16(nameSlot),
            ..String("@" + OrderName(number)), 1, ..UInt16(formulaSlot),
            ..UInt16(ushort.MaxValue), ..new byte[10], ..NoField, ..UInt16(0), ..NoField, ..NoField,
            0, ..new byte[8], ..UInt16(0), ..UInt16(0), ..NoField, ..UInt16(0), ..NoField, ..new byte[13]]);

    // The records between the format block and the chart's end.
    internal static byte[] Body(NewControl control, ChartType type, IReadOnlyList<string> captions, int template,
        byte[] condition, IReadOnlyList<byte[]> values)
    {
        int Thousandths(int twips) => (int)Math.Round(twips * 1000d / 1440, MidpointRounding.AwayFromZero);
        using var output = new MemoryStream();
        output.Write(Frame(9, [..new byte[8], ..Int32(Thousandths(control.Bounds.Width)), ..Int32(Thousandths(control.Bounds.Height)), ..new byte[16]]));
        output.Write(Frame(296, []));
        output.Write(Frame(284, [0, 0, 0, 0, 1])); // the detail records, a sequence number of 1
        output.Write(Frame(294, [..Int32(1), ..Int32(1), ..Int32(1), ..UInt16(1), ..new byte[6], ..NoField]));
        foreach (var value in values) output.Write(value);
        output.Write(condition);
        output.Write(Frame(230, []));
        for (int i = 0; i < 2; i++)
        {
            output.Write(Frame(319, UInt16(0)));
            output.Write(Frame(320, []));
        }
        output.Write(Frame(295, []));
        output.Write(Frame(285, []));
        output.Write(Frame(289, Definition(type, captions, template, legend: values.Count > 1 || type.Pie)));
        output.Write(Frame(297, []));
        return output.ToArray();
    }

    internal static string[] Captions(string category, IReadOnlyList<(string Field, string Summary)> values)
    {
        string Label((string Field, string Summary) v) => v.Summary + " of " + Column(v.Field);
        string data = values.Count == 1 ? Label(values[0]) : "";
        string title = string.Join(", ", values.Select(Label)) + " / " + Column(category);
        if (title.Length > ReportDocument.MaxLabelLength) title = Column(category);
        return [title, "", "", "", "", Column(category), data, ""];
    }

    // The template streams of a storage, by number.
    internal static IEnumerable<int> TemplateNumbers(OpenMcdf.Storage storage) =>
        storage.EnumerateEntries().Select(e => e.Name).Where(n => n.StartsWith("CHART ", StringComparison.Ordinal) && n.EndsWith('l'))
            .Select(n => int.TryParse(n.AsSpan(6, n.Length - 7), NumberStyles.None, CultureInfo.InvariantCulture, out int k) ? k : -1)
            .Where(k => k >= 0);

    // The print reader pairs charts and template streams by position, so a new chart's
    // template must sort after every chart stored before it.
    internal static void CheckOrder(ReportDefinitionPart part, int insertAt)
    {
        if (part.Records.Any(r => r.Tag == 180 && r.StreamOffset >= insertAt))
            throw new ArgumentException("Insert the chart in the section of the report's last chart or in a later section.");
    }

    // A changed type rewrites the definition: its two leading ordinals, or, between a pie
    // and an axis chart, the whole definition with the stored captions and template.
    internal static byte[] Retype(TslvRecord record, ChartDefinition chart, ChartType type)
    {
        if (chart.Type is not { } current) throw new ArgumentException("Choose a chart that RptStudio prints.");
        if (current.Pie != type.Pie)
        {
            var rebuilt = Definition(current, Strings(record), chart.Template ?? 1, chart.Appearance?.ShowLegend ?? false);
            if (!rebuilt.AsSpan().SequenceEqual(record.Data))
                throw new ArgumentException("This chart keeps settings that a pie and an axis chart store differently. Choose a " +
                    (current.Pie ? "pie or doughnut." : "bar, line or area type."));
            return Frame(289, Definition(type, Strings(record), chart.Template ?? 1, chart.Appearance?.ShowLegend ?? false));
        }
        int at = 0;
        record.ReadOrdinal(ref at);
        record.ReadOrdinal(ref at);
        return Frame(289, [..Ordinal(type.Style), ..Ordinal(type.Subtype), ..record.Data.AsSpan(at)]);
    }

    // The definition with some of its eight captions replaced, by slot.
    internal static byte[] Recaption(TslvRecord record, IReadOnlyDictionary<int, string> captions)
    {
        int at = 0;
        record.ReadOrdinal(ref at);
        record.ReadOrdinal(ref at);
        using var data = new MemoryStream();
        data.Write(record.Data.AsSpan(0, at));
        for (int slot = 0; slot < 8; slot++)
        {
            int size = 4 + record.ReadInt32BE(at);
            if (captions.TryGetValue(slot, out var value)) data.Write(String(value));
            else data.Write(record.Data.AsSpan(at, size));
            at += size;
        }
        data.Write(record.Data.AsSpan(at));
        return Frame(289, data.ToArray());
    }

    // The definition with its legend shown or hidden: the second legend flag after the eight faces.
    internal static byte[] Legend(TslvRecord record, bool show)
    {
        int at = 0;
        record.ReadOrdinal(ref at);
        record.ReadOrdinal(ref at);
        for (int i = 0; i < 16; i++) at += 4 + record.ReadInt32BE(at);
        if (at + 2 > record.Data.Length) throw new ArgumentException("RptStudio cannot change this chart's legend.");
        byte[] data = record.Data.ToArray();
        data[at + 1] = (byte)(show ? 1 : 0);
        return Frame(289, data);
    }

    internal static string[] Strings(TslvRecord record)
    {
        int at = 0;
        record.ReadOrdinal(ref at);
        record.ReadOrdinal(ref at);
        var strings = new string[8];
        for (int i = 0; i < 8; i++)
        {
            strings[i] = record.ReadMutf8String(at, out _) ?? "";
            at += 4 + record.ReadInt32BE(at);
        }
        return strings;
    }
}
