using System.Collections.Immutable;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

// A group condition and the dependency in its generated order formula must name the same field and native pool.
internal sealed record NativeGroupField(string Source, byte Pool, int Slot, int NameWidth, int NameBytes, bool IsDate = false)
{
    internal static NativeGroupField Database(NativeDatabaseFields.Field field)
    {
        var type = field.NativeType!;
        return new(field.Source, 0, field.Slot, type.Type == 11 ? type.Width : 64, type.Type == 11 ? type.ByteLength : 128,
            type.Type is 9 or 15);
    }
}

// Schema 7.0 ordinary groups. Each generated field reference identifies
// its pool and slot. The group's generated display value is a separate field (pool 4).
internal static class NativeGroupRecords
{
    // Ordinals in the schema-7 group condition. Date and DateTime share the eight calendar intervals.
    internal static readonly ImmutableArray<string> CalendarIntervals =
        ["Daily", "Weekly", "Biweekly", "Semimonthly", "Monthly", "Quarterly", "Semiannually", "Annually"];
    internal static string GroupName(int level) => FormattableString.Invariant($"Group #{level + 1} Name");
    internal static string OrderName(int level) => FormattableString.Invariant($"Group #{level + 1} Order");
    private static readonly byte[] NoField = Reference("", 0, ushort.MaxValue);
    private static readonly byte[] Xml = Frame(337, []);

    private static byte[] Reference(string name, byte pool, int slot) => [..String(name), pool, ..UInt16(slot)];
    private static byte[] Value(string name, byte type, int width, int bytes) =>
        Frame(113, [..String(name), type, ..UInt16(width), ..String(""), ..Int32(bytes)]);

    internal static byte[] OrderFormula(NativeGroupField field, int level)
    {
        // Crystal records one field dependency in its generated order formula. Both possible
        // results are 2 for an ordinary group: the direction itself is in the group condition.
        string formula = $"if IsNull ({{{field.Source}}})\r\nthen 2\r\nelse 2";
        var body = Frame(118, [..Value(OrderName(level), 6, 8, 8), ..UInt16(1), ..Reference(field.Source, field.Pool, field.Slot),
            ..String(formula), 5, 0, ..UInt16(1), ..new byte[16]]);
        return Frame(119, [..body, ..Int32(0)]);
    }

    internal static byte[] NameField(NativeGroupField field, int level)
    {
        return Frame(121, [..Value("", 11, field.NameWidth, field.NameBytes), 0, ..UInt16(level), 0, 0, 0, 1, 0]);
    }

    internal static byte[] Summary(NativeDatabaseFields.Field measure, int level, GroupSummaryFunction function)
    {
        // SummaryFunctions.rpt stores both counts as Int32 and its five numeric aggregates as Number.
        var resultType = function.Operation is 6 or 9 ? Value("", 4, 4, 4) : Value("", 6, 8, 8);
        var definition = Frame(126, [..resultType, function.Operation, 0, 0, 0, ..Reference(measure.Source, 0, measure.Slot),
            ..NoField, ..Int32(0)]);
        return Frame(127, [..definition, ..UInt16(1), ..UInt16(level + 1)]);
    }

    private static byte[] Condition(NativeGroupField field, int level, int formulaSlot, byte direction, byte interval)
    {
        // The optional final Top-N cache is omitted for a group with no ranking. Preserve the
        // empty name/parent/instance references and empty specified-order array before it.
        return Frame(229, [..Reference(field.Source, field.Pool, field.Slot), interval, direction, direction,
            ..String("Others"), ..UInt16(0), ..UInt16(1), ..String("Others"),
            ..Reference(GroupName(level), 4, level), ..Reference("@" + OrderName(level), 1, formulaSlot),
            ..UInt16(ushort.MaxValue), ..new byte[10], ..NoField, ..UInt16(0), ..NoField, ..NoField,
            0, ..new byte[8], ..UInt16(0), ..UInt16(0), ..NoField, ..UInt16(0), ..NoField]);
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
        output.Write(Condition(field, level, formulaSlot, direction, interval));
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
