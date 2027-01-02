using System.Collections.Immutable;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

// A group condition and the dependency in its generated order formula must name the same field and native pool.
internal sealed record NativeGroupField(string Source, byte Pool, int Slot, int NameWidth, int NameBytes)
{
    // The intervals a Date, Time or DateTime field can break on; empty for a field that breaks on each value.
    internal IReadOnlyList<string> Intervals { get; init; } = [];

    internal static NativeGroupField Database(NativeDatabaseFields.Field field)
    {
        var type = field.NativeType!;
        return new(field.Source, 0, field.Slot, type.Type == 11 ? type.Width : 64, type.Type == 11 ? type.ByteLength : 128)
            { Intervals = NativeGroupRecords.IntervalsFor(type.Type) };
    }
}

// Schema 7.0 ordinary groups. Each generated field reference identifies
// its pool and slot. The group's generated display value is a separate field (pool 4).
internal static class NativeGroupRecords
{
    // Ordinals in the schema-7 group condition: eight calendar intervals, then four by time of day.
    // They are the runtime's date condition and the names of the parser's GroupCondition. A Date
    // breaks on the first eight, a Time on the last four and a DateTime on any of them.
    internal static readonly ImmutableArray<string> CalendarIntervals =
        ["Daily", "Weekly", "Biweekly", "Semimonthly", "Monthly", "Quarterly", "Semiannually", "Annually"];
    private static readonly string[] AllIntervals = [.. CalendarIntervals, "BySecond", "ByMinute", "ByHour", "ByAmPm"];
    // One instance per type: LayoutGroup is a record and compares this list by reference.
    private static readonly IReadOnlyList<string> DateIntervals = Array.AsReadOnly(AllIntervals[..8]),
        TimeIntervals = Array.AsReadOnly(AllIntervals[8..]), DateTimeIntervals = Array.AsReadOnly(AllIntervals);
    internal static IReadOnlyList<string> IntervalsFor(byte? storageType) => storageType switch
    {
        9 => DateIntervals, 10 => TimeIntervals, 15 => DateTimeIntervals, _ => []
    };
    internal static int IntervalOrdinal(string interval) => Array.IndexOf(AllIntervals, interval);
    internal static string? IntervalName(int ordinal) => (uint)ordinal < AllIntervals.Length ? AllIntervals[ordinal] : null;
    internal static string GroupName(int level) => FormattableString.Invariant($"Group #{level + 1} Name");
    internal static string[] CaptionNames(int level)
    {
        string name = GroupName(level);
        return [name, name[..^" Name".Length]];
    }
    internal static string OrderName(int level) => FormattableString.Invariant($"Group #{level + 1} Order");
    private static readonly byte[] NoField = Reference("", 0, ushort.MaxValue);
    private static readonly byte[] Xml = Frame(337, []);

    private static byte[] Reference(string name, byte pool, int slot) => [..String(name), pool, ..UInt16(slot)];
    private static byte[] Value(string name, byte type, int width, int bytes) =>
        Frame(113, [..String(name), type, ..UInt16(width), ..String(""), ..Int32(bytes)]);

    internal static byte[] OrderFormula(NativeGroupField field, int level) => OrderFormula(field, OrderName(level));

    internal static byte[] OrderFormula(NativeGroupField field, string name)
    {
        // Crystal records one field dependency in its generated order formula. Both possible
        // results are 2 for an ordinary group: the direction itself is in the group condition.
        return OrderFormula(field.Source, field.Pool, field.Slot, name, $"if IsNull ({{{field.Source}}})\r\nthen 2\r\nelse 2", comparesText: false);
    }

    internal static byte[] OrderFormula(string source, byte pool, int slot, string name, string formula, bool comparesText)
    {
        // The options hold a mark that a formula compares texts, which the conditions of named groups can do.
        var body = Frame(118, [..Value(name, 6, 8, 8), ..UInt16(1), ..Reference(source, pool, slot),
            ..FormulaString.Native(formula), 5, 0, ..UInt16(1), ..new byte[7], (byte)(comparesText ? 1 : 0), ..new byte[8]]);
        return Frame(119, [..body, ..Int32(0)]);
    }

    internal static byte[] NameField(NativeGroupField field, int level, byte kind = 0)
    {
        return Frame(121, [..Value("", 11, field.NameWidth, field.NameBytes), kind, ..UInt16(level), 0, 0, 0, 1, 0]);
    }

    // The trailing word names the summary's group, 1 the outermost. Level -1 stores 0, the whole report.
    // A percentage also names the group whose total it divides by, 0 the whole report. A weighted average names its weight
    // field as the second field.
    internal static byte[] Summary(NativeDatabaseFields.Field measure, int level, GroupSummaryFunction function, int parameter = 0, int? shareOf = null,
        NativeDatabaseFields.Field? weight = null) =>
        Summary(NativeSummaryDefinition.Reference.Database(measure), level, function, parameter, shareOf, weight, measure.NativeType);

    internal static byte[] Summary(NativeSummaryDefinition.Reference measure, int level, GroupSummaryFunction function, int parameter,
        int? shareOf = null, NativeDatabaseFields.Field? weight = null, NativeDatabaseFields.StorageType? type = null)
    {
        // SummaryFunctions.rpt stores both counts as Int32 and its five numeric aggregates as Number. In reports saved by
        // Crystal, a minimum or maximum of text or dates has the type, width and byte length of its field.
        var resultType = function.Operation is 6 or 9 ? new(4, 4, 4) :
            function.TextAndDates && type is { IsTextOrDate: true } own ? own : new NativeDatabaseFields.StorageType(6, 8, 8);
        var definition = new NativeSummaryDefinition("", function.Operation, parameter, measure,
            weight == null ? new("", 0, ushort.MaxValue) : NativeSummaryDefinition.Reference.Database(weight)) { ShareOf = shareOf }.Encode(resultType);
        return Frame(127, [..definition, ..UInt16(1), ..UInt16(level + 1)]);
    }

    // SP40 reads all 13 trailing bytes even when the group has no ranking.
    private static readonly byte[] UnrankedTrailer = new byte[13];

    private static byte[] OrdinaryCondition(byte[] fieldReference, int level, int formulaSlot, byte direction, byte interval, int count = 0) =>
        [..fieldReference, interval, direction, direction,
            ..String("Others"), ..UInt16(count), ..UInt16(1), ..String("Others"),
            ..Reference(GroupName(level), 4, level), ..Reference("@" + OrderName(level), 1, formulaSlot),
            ..UInt16(ushort.MaxValue), ..new byte[10], ..NoField, ..UInt16(0), ..NoField, ..NoField,
            0, ..new byte[8], ..UInt16(0), ..UInt16(0), ..NoField, ..UInt16(0), ..NoField];

    // Inserting a group leaves the trailer clear. Changing its ordinary order can
    // also write the direction in the last byte. Both layouts already discard others.
    internal static bool ReversibleCondition(NativeGroupCondition condition, int level, int count)
    {
        var data = condition.Record.Data.AsSpan();
        var expected = OrdinaryCondition(Reference(condition.Field, 0, condition.Slot), level,
            condition.OrderSlot, condition.Direction, condition.Interval, count);
        return data.Length == expected.Length + UnrankedTrailer.Length && data[..expected.Length].SequenceEqual(expected) &&
            data[expected.Length..^1].SequenceEqual(UnrankedTrailer.AsSpan(1)) && (data[^1] == 0 || data[^1] == condition.Direction);
    }

    // Earlier RptStudio versions stopped after the last empty field reference. Match their
    // entire unranked condition in a report group, including its two generated field names.
    internal static byte[]? RepairPreviousConditions(byte[] payload, List<TslvRecord> records)
    {
        using var output = new MemoryStream();
        int copied = 0, level = -1;
        for (int i = 0; i + 2 < records.Count; i++)
        {
            var r = records[i];
            if (r.Tag == 136)
            {
                var owner = records[i + 1];
                level = owner is { Tag: 155, Schema: 0x700, Data: [3, _, _] } ? owner.ReadInt16BE(1) : -1;
            }
            if (level < 0 || r.Tag != 229 || r.Schema != 0x700 || records[i + 1].Tag != 230 || records[i + 2].Tag != 137 ||
                payload[r.StreamOffset] != 0xf8 || !r.Data.AsSpan().EndsWith(NoField) || !IsPreviousCondition(r, level)) continue;
            byte[] frame = Frame(229, [.. r.Data, .. UnrankedTrailer]);
            output.Write(payload.AsSpan(copied, r.StreamOffset - copied));
            output.Write(frame);
            copied = r.StreamOffset + 8 + r.Data.Length;
        }
        if (copied == 0) return null;
        output.Write(payload.AsSpan(copied));
        return output.ToArray();
    }

    private static bool IsPreviousCondition(TslvRecord record, int level)
    {
        var data = record.Data.AsSpan();
        int nameLength = record.ReadInt32BE(0); // length includes the terminating zero
        if (nameLength < 2 || nameLength > data.Length - 10) return false;
        int fieldEnd = 4 + nameLength + 3;
        if (data[fieldEnd - 4] != 0 || data[fieldEnd - 3] > 1 ||
            data[fieldEnd] >= CalendarIntervals.Length || data[fieldEnd + 1] > 1) return false;
        byte[] orderName = String("@" + OrderName(level));
        int nameAt = data.LastIndexOf(orderName);
        if (nameAt < fieldEnd || nameAt + orderName.Length > data.Length - 3) return false;
        int formulaSlot = record.ReadInt16BE(nameAt + orderName.Length + 1);
        return data.SequenceEqual(OrdinaryCondition(data[..fieldEnd].ToArray(), level, formulaSlot, data[fieldEnd + 1], data[fieldEnd]));
    }

    internal static void WriteBands(Stream output, ReportLayout layout, NativeGroupField field,
        NativeDatabaseFields.Field? sum, int level, int formulaSlot, int summarySlot, byte direction, byte interval)
    {
        var names = layout.Sections.SelectMany(s => s.Objects).Select(o => o.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string Unique(string stem)
        {
            for (int n = 1; ; n++)
            {
                string name = stem + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (names.Add(name)) return name;
            }
        }
        // Group owner 3, zero-based level. A group has two independent areas and sections,
        // followed by the condition that relates both of them to the source field.
        byte[] owner = Frame(155, [3, ..UInt16(level)]);
        output.Write(Frame(136, [..new byte[8], ..Xml, ..Int32(0), ..NoField]));
        output.Write(owner);
        Area(header: true, GroupName(level), 4, level, Unique("GroupName"));
        Area(header: false, sum == null ? null : "Sum of " + sum.Source, 2, summarySlot, sum == null ? "" : Unique("GroupSum"));
        byte[] condition = OrdinaryCondition(Reference(field.Source, field.Pool, field.Slot), level, formulaSlot, direction, interval);
        output.Write(Frame(229, [.. condition, .. UnrankedTrailer]));
        output.Write(Frame(230, []));
        output.Write(Frame(137, []));

        void Area(bool header, string? source, byte pool, int slot, string objectName)
        {
            string suffixNumber = (level + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            string area = (header ? "GroupHeaderArea" : "GroupFooterArea") + suffixNumber;
            string section = (header ? "GroupHeaderSection" : "GroupFooterSection") + suffixNumber;
            int tag = header ? 151 : 153;
            byte[] code = Frame(156, [..owner, ..UInt16(header ? 1 : 0)]);
            byte[] suffix = [..Int32(-1), ..Xml, ..UInt16(0)];
            output.Write(Frame(138, [..Int32(0), ..UInt16(1), ..String(area), ..suffix]));
            output.Write(code);
            output.Write(Format(header, section: false));
            byte[] descriptor = Frame(140, [..Int32(source == null ? 0 : 300), ..UInt16(0), ..UInt16(source == null ? 0 : 1),
                ..String(section), ..suffix]);
            output.Write(Frame(tag, descriptor));
            output.Write(Frame(157, [..code, ..UInt16(0)]));
            output.Write(Format(header, section: true));
            if (source != null)
            {
                var bounds = new Majorsilence.Crystal.Model.ObjectBounds(0, 0, Math.Clamp(layout.WidthTwips, 1, 3600), 240);
                output.Write(NativeControlWriter.Write(new("", 0, "Field", objectName, bounds), new(source, slot), pool));
            }
            output.Write(Frame(tag + 1, []));
            output.Write(Frame(139, []));
        }
    }

    private static byte[] Format(bool header, bool section)
    {
        // Visible, no page breaks or suppression, keep each section together; the colour
        // sentinel leaves the background unset. Every conditional property is unbound.
        byte[] format = Frame(254, [3, ..UInt16(header ? 1 : 0), ..UInt16(section ? 1 : 0),
            ..UInt16(1), ..UInt16(1), ..UInt16(0), ..UInt16(0), ..UInt16(section ? 1 : 0),
            ..new byte[8], ..Int32(-1), ..UInt16(1), ..UInt16(0), ..Int32(0), ..String(""), ..new byte[13]]);
        return Frame(255, [..format, ..Enumerable.Range(0, 14).SelectMany(_ => NoField)]);
    }
}
