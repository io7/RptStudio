using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

// A one-level database column has four owners. Change the field reference,
// generated order formula, group name width and default alias as one edit.
// Keep the existing slots, column labels, custom formats and all row records.
internal sealed class NativeCrossTabColumn
{
    internal const string Key = "ColumnFields";
    private const string Caption = "Column #1 Name";
    private readonly NativeGroupField[] choices;
    private readonly string source, orderName;
    private readonly TslvRecord band, axis, order, name;
    private readonly byte[] header;
    private readonly int id, tail;

    private NativeCrossTabColumn(NativeGroupField[] choices, string source, int id, string orderName, TslvRecord band,
        byte[] header, TslvRecord axis, int tail, TslvRecord order, TslvRecord name)
    {
        this.choices = choices;
        this.source = source;
        this.id = id;
        this.orderName = orderName;
        this.band = band;
        this.header = header;
        this.axis = axis;
        this.tail = tail;
        this.order = order;
        this.name = name;
    }

    internal static NativeCrossTabColumn? Read(ReportDefinitionPart part, int controlIndex, CrossTabDefinition? grid)
    {
        if (grid is not { Rows.Count: 1, Columns: [{ Period: null } column], CellLayouts.Count: 4,
                HasStoredSummaries: true, SummaryError: null } ||
            (uint)controlIndex >= part.Controls.Count || part.Records.Count(r => r.Tag == 185) != 1 ||
            NativeFieldPool.Locate(part.Payload, part.Records) is not { } pool ||
            !pool.Consistent(NativeFieldPool.Database) || !pool.Consistent(NativeFieldPool.Formula) ||
            !pool.Consistent(NativeFieldPool.GroupName)) return null;

        var control = part.Controls[controlIndex];
        var records = part.Records;
        var start = records[control.Start];
        if (start is not { Tag: 185, Schema: 0x700 } || records[control.End].Tag != 186 ||
            !NativeDatabaseFields.Nested(start.Data, 184, out var frame) ||
            !NativeDatabaseFields.Nested(frame, 158, out var outer) || frame.Length != 8 + outer.Length + 53) return null;
        int id = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(8 + outer.Length + 20));
        string orderName = FormattableString.Invariant($"Column #{id + 1} Order");

        // The first column band is for the grand total. The second carries
        // the database field. Do not treat an alias chosen by the author as a default.
        var bands = records.GetRange(control.Start, control.End - control.Start)
            .Where(r => r.Tag is 206 or 207).ToArray();
        if (bands is not [{ Tag: 206 }, { Tag: 207 }, { Tag: 206 } band, { Tag: 207 } end] ||
            !NativeDatabaseFields.Nested(band.Data, 204, out var inner) ||
            !NativeDatabaseFields.Nested(inner, 203, out var header) || header.Length < 31 ||
            header[24] != 1) return null;
        int a = records.IndexOf(band), b = records.IndexOf(end);
        // Full schema-7 axis. Only the unmodified daily/default options are
        // understood for both strings and dates. Preserve its display settings.
        int used = String(column.Field).Length;
        // The generated order name includes the grid number and varies in
        // length. Match each reference below before checking the fixed tail.
        if (records.GetRange(a, b - a).Where(r => r.Tag == 229).ToArray() is not [var axis] ||
            axis.Data.Length < used + 6 || axis.Data.AsSpan(used + 3, 3).ContainsAnyExcept((byte)0)) return null;
        int at = used;
        int Slot(byte kind)
        {
            if (at + 3 > axis.Data.Length || axis.Data[at] != kind) return -1;
            at += 3;
            return BinaryPrimitives.ReadUInt16BigEndian(axis.Data.AsSpan(at - 2));
        }
        bool Match(string expected)
        {
            byte[] encoded = String(expected);
            if (!axis.Data.AsSpan(at).StartsWith(encoded)) return false;
            at += encoded.Length;
            return true;
        }
        int fieldSlot = Slot(0);
        at += 3;
        if (!Match("Others") || at + 4 > axis.Data.Length || axis.ReadInt32BE(at) != 1) return null;
        at += 4;
        if (!Match("Others") || !Match(Caption)) return null;
        int nameSlot = Slot(4);
        if (!Match("@" + orderName)) return null;
        int orderSlot = Slot(1);
        if (at + 82 != axis.Data.Length ||
            pool.Entries(NativeFieldPool.GroupName).ElementAtOrDefault(nameSlot) is not { } name ||
            pool.Entries(NativeFieldPool.Formula).ElementAtOrDefault(orderSlot) is not { } order ||
            part.Controls.Where(c => c.GridField is { Pool: 4 } g && g.Slot == nameSlot).ToArray() is not [var placement] ||
            placement.GridId != control.Id || placement.Reference != Caption || placement.Start < a || placement.Start >= b)
            return null;

        var choices = part.DatabaseFields.Declared.Where(f => f.NativeType is
                ({ Type: 9, Width: 4, ByteLength: 4 } or { Type: 11, Width: > 0, ByteLength: > 0 }) &&
                f.Source.IndexOfAny(['{', '}', '\r', '\n']) < 0 && TextRecord.IsSupported(f.Source))
            .Select(NativeGroupField.Database).OrderBy(f => f.Source, StringComparer.OrdinalIgnoreCase).ToArray();
        if (choices.Length < 2 || choices.SingleOrDefault(f => f.Slot == fieldSlot && f.Source == column.Field) is not { } current)
            return null;
        var edit = new NativeCrossTabColumn(choices, column.Field, id, orderName, band, header, axis, used + 3, order, name);
        bool Matches(TslvRecord record, byte[] expected) => expected.Length == record.Data.Length + 8 &&
            part.Payload.AsSpan(record.StreamOffset, expected.Length).SequenceEqual(expected);
        // Older templates also have a generic string width until Crystal first saves them.
        if (!Matches(axis, edit.Axis(current)) || !Matches(band, edit.Band(current)) ||
            !Matches(order, NativeGroupRecords.OrderFormula(current, orderName)) ||
            !(Matches(name, NativeGroupRecords.NameField(current, id, 1)) ||
              Matches(name, NativeGroupRecords.NameField(current with { NameWidth = 255, NameBytes = 131070 }, id, 1)))) return null;
        return edit;
    }

    private byte[] Axis(NativeGroupField field) =>
        Frame(229, [..String(field.Source), 0, ..UInt16(field.Slot), ..axis.Data[tail..]]);

    private byte[] Band(NativeGroupField field) => Frame(206, [..Frame(204, Frame(203,
        [..header[..27], ..String(header.Length == 32 ? "" : field.Source)])), 0, 0]);

    internal FormatProperty Describe(FormatProperty property) => property with
    {
        Input = "choice", Value = source, Choices = choices.Select(f => new FormatChoice(f.Source, f.Source)).ToArray()
    };

    internal void Change(string value, SortedDictionary<int, (int Size, byte[] Data)> edits)
    {
        var field = choices.SingleOrDefault(f => f.Source == value)
            ?? throw new ArgumentException("Choose a column field from this report.");
        if (source == value) return;
        void Set(TslvRecord record, byte[] updated) => edits.Add(record.StreamOffset, (record.Data.Length + 8, updated));
        Set(axis, Axis(field));
        if (header.Length != 32) Set(band, Band(field));
        Set(order, NativeGroupRecords.OrderFormula(field, orderName));
        Set(name, NativeGroupRecords.NameField(field, id, 1));
    }
}
