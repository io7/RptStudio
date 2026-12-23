using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

// A one-level text database or existing text formula row has four owners. Change
// the field reference, generated order formula, group name width and default alias
// as one edit. Keep the existing slots, user formulas, row labels, custom formats
// and all column records.
internal sealed class NativeCrossTabRow
{
    internal const string Key = "RowFields";
    private const string Caption = "Row #1 Name";
    private static readonly HashSet<string> DisallowedFormulaIdentifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "pagenumber", "pagenofm", "totalpagecount", "recordnumber", "groupnumber", "groupname",
        "groupselection", "recordselection", "onfirstrecord", "onlastrecord", "drilldowngrouplevel",
        "rowcounter", "inrepeatedgroupheader", "whileprintingrecords", "whilereadingrecords",
        "beforereadingrecords", "evaluateafter", "next", "previous", "nextisnull", "previousisnull"
    };
    private readonly NativeGroupField[] choices;
    private readonly string source, orderName;
    private readonly TslvRecord band, axis, order, name;
    private readonly byte[] header;
    private readonly int id, tail;

    private NativeCrossTabRow(NativeGroupField[] choices, string source, int id, string orderName, TslvRecord band,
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

    internal static NativeCrossTabRow? Read(ReportDefinitionPart part, int controlIndex, CrossTabDefinition? grid)
    {
        if (grid is not { Rows: [{ Period: null, IsDate: false } row], Columns.Count: 1, CellLayouts.Count: 4,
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
        string orderName = FormattableString.Invariant($"Row #{id + 1} Order");

        // The first row band is for the grand total. The second carries the row
        // grouping field. Do not treat an alias chosen by the author as a default.
        var bands = records.GetRange(control.Start, control.End - control.Start)
            .Where(r => r.Tag is 210 or 211).ToArray();
        if (bands is not [{ Tag: 210 }, { Tag: 211 }, { Tag: 210 } band, { Tag: 211 } end] ||
            !NativeDatabaseFields.Nested(band.Data, 205, out var inner) ||
            !NativeDatabaseFields.Nested(inner, 203, out var header) || header.Length < 31 ||
            header[24] != 1) return null;
        int a = records.IndexOf(band), b = records.IndexOf(end);

        // Full schema-7 axis. Only unmodified default text grouping options are
        // understood. Preserve its display settings.
        int used = String(row.Field).Length;
        if (records.GetRange(a, b - a).Where(r => r.Tag == 229).ToArray() is not [var axis] ||
            axis.Data.Length <= used + 6 || axis.Data.AsSpan(used + 3, 3).ContainsAnyExcept((byte)0)) return null;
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
        if (at + 3 > axis.Data.Length) return null;
        byte fieldPool = axis.Data[at];
        if (fieldPool is not (0 or 1)) return null;
        int fieldSlot = BinaryPrimitives.ReadUInt16BigEndian(axis.Data.AsSpan(at + 1));
        at += 3;
        at += 3;
        if (!Match("Others") || at + 4 > axis.Data.Length || axis.ReadInt32BE(at) != 1) return null;
        at += 4;
        if (!Match("Others") || !Match(Caption)) return null;
        int nameSlot = Slot(4);
        if (nameSlot < 0 || !Match("@" + orderName)) return null;
        int orderSlot = Slot(1);
        if (orderSlot < 0 || at + 82 != axis.Data.Length) return null;

        var formulas = pool.Entries(NativeFieldPool.Formula);
        if (pool.Entries(NativeFieldPool.GroupName).ElementAtOrDefault(nameSlot) is not { } name ||
            formulas.ElementAtOrDefault(orderSlot) is not { } order ||
            part.Controls.Where(c => c.GridField is { Pool: 4 } g && g.Slot == nameSlot).ToArray() is not [var placement] ||
            placement.GridId != control.Id || placement.Reference != Caption || placement.Start < a || placement.Start >= b)
            return null;
        if (HasDuplicateOrderName(formulas, orderName) ||
            HasSharedReferences(part, records, axis, records[placement.Start], nameSlot, orderSlot, orderName))
            return null;

        static string BareName(string source) => source[(source.LastIndexOf('.') + 1)..];
        var declared = part.DatabaseFields.Declared.ToArray();
        var uniqueBareNames = declared.GroupBy(f => BareName(f.Source), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var databaseChoices = declared.Where(f => f.NativeType is { Type: 11, Width: > 0, ByteLength: > 0 } &&
                uniqueBareNames.Contains(BareName(f.Source)) &&
                f.Source.IndexOfAny(['{', '}', '\r', '\n']) < 0 && TextRecord.IsSupported(f.Source))
            .Select(NativeGroupField.Database).ToArray();
        if (databaseChoices.Length == 0) return null;

        var formulaChoices = TextFormulas(part, formulas, declared);
        var choices = databaseChoices.Concat(formulaChoices)
            .OrderBy(f => f.Source, StringComparer.OrdinalIgnoreCase).ToArray();
        if (choices.Length < 2 || choices.SingleOrDefault(f => f.Pool == fieldPool && f.Slot == fieldSlot && f.Source == row.Field) is not { } current)
            return null;

        var edit = new NativeCrossTabRow(choices, row.Field, id, orderName, band, header, axis, used + 3, order, name);
        bool Matches(TslvRecord record, byte[] expected) => expected.Length == record.Data.Length + 8 &&
            part.Payload.AsSpan(record.StreamOffset, expected.Length).SequenceEqual(expected);
        // Older templates also have a generic string width until Crystal first saves them.
        if (!Matches(axis, edit.Axis(current)) || !Matches(band, edit.Band(current)) ||
            !Matches(order, NativeGroupRecords.OrderFormula(current, orderName)) ||
            !(Matches(name, NativeGroupRecords.NameField(current, id, 2)) ||
              Matches(name, NativeGroupRecords.NameField(current with { NameWidth = 255, NameBytes = 131070 }, id, 2)))) return null;
        return edit;
    }

    private static NativeGroupField[] TextFormulas(ReportDefinitionPart part, List<TslvRecord> formulas,
        NativeDatabaseFields.Field[] declared)
    {
        if (formulas.Count == 0) return [];
        var names = new string?[formulas.Count];
        for (int i = 0; i < formulas.Count; i++)
        {
            if (NativeDatabaseFields.Nested(formulas[i].Data, 118, out var body) &&
                NativeDatabaseFields.Nested(body, 113, out var value))
                names[i] = new TslvRecord { Data = value }.ReadMutf8String(0, out _)?.TrimStart('@');
        }
        if (names.Any(string.IsNullOrEmpty)) return [];
        var nativeNames = names.ToLookup(n => n!, StringComparer.OrdinalIgnoreCase);
        var nativeByOffset = part.Formulas.OfType<NativeFormula>().ToDictionary(f => f.Wrapper.StreamOffset);
        var declaredBySource = declared.ToDictionary(f => f.Source, StringComparer.OrdinalIgnoreCase);

        var candidates = new List<(NativeFormula Formula, NativeGroupField Field)>();
        for (int slot = 0; slot < formulas.Count; slot++)
        {
            if (nativeByOffset.GetValueOrDefault(formulas[slot].StreamOffset) is not
                { Purpose: 0, ResultCode: 11, Basic: false } formula || formula.Ordinal != slot ||
                nativeNames[formula.Name].Count() != 1 ||
                formula.Name.IndexOfAny(['.', '{', '}', '\r', '\n']) >= 0 ||
                !TextRecord.IsSupported("@" + formula.Name) ||
                formula.Dependencies.Count == 0 ||
                !formula.Dependencies.All(DeclaredDatabaseDependency))
                continue;

            if (!NativeDatabaseFields.Nested(formulas[slot].Data, 118, out var body) ||
                !NativeDatabaseFields.Nested(body, 113, out var value) ||
                new TslvRecord { Data = value }.ReadMutf8String(0, out int afterName) is not { } storedName ||
                !storedName.TrimStart('@').Equals(formula.Name, StringComparison.OrdinalIgnoreCase) ||
                value.Length - afterName != 12 || value[afterName] != 11 ||
                !value.AsSpan(afterName + 3, 5).SequenceEqual((ReadOnlySpan<byte>)[0, 0, 0, 1, 0]))
                continue;

            int width = BinaryPrimitives.ReadUInt16BigEndian(value.AsSpan(afterName + 1));
            int byteLength = BinaryPrimitives.ReadInt32BigEndian(value.AsSpan(^4));
            if (width <= 0 || byteLength <= 0) continue;
            // Crystal stores a saved string formula's group-name slot at double its
            // declared character width and UTF-16 byte length (e.g., 8/16 -> 16/32).
            bool doubled = width <= 127 && byteLength == width * 2;
            int nameWidth = doubled ? width * 2 : 255;
            int nameBytes = doubled ? byteLength * 2 : 131070;
            candidates.Add((formula, new NativeGroupField("@" + formula.Name, 1, slot, nameWidth, nameBytes)));
        }
        if (candidates.Count == 0) return [];

        var customFunctions = part.CustomFunctions.OfType<NativeFormula>()
            .Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var checks = FormulaEngine.CheckFormulas(candidates.Select(c => c.Formula.Expression).ToArray(), part.ScriptTypes);
        var valid = new List<NativeGroupField>();
        for (int i = 0; i < candidates.Count; i++)
        {
            var (formula, field) = candidates[i];
            var check = checks[i];
            if (check.Error != null || check.ResultKind != 7 ||
                check.Calls.Any(customFunctions.Contains) || check.Variables.Count > 0 || check.Groups.Count > 0 ||
                check.RecordLayout != null || check.Balance != null || check.ArrayOperation ||
                check.References.Count == 0 || check.References.Any(r => r.Summary != null || r.After) ||
                check.Adjacent.Any(a => !a.Operation.Equals("IsNull", StringComparison.OrdinalIgnoreCase)) ||
                check.Identifiers.Any(DisallowedFormulaIdentifiers.Contains))
                continue;
            var referenced = check.References.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!referenced.SetEquals(formula.Dependencies.Select(d => d.Name))) continue;
            valid.Add(field);
        }
        return valid.ToArray();

        bool DeclaredDatabaseDependency(FormulaDependency dependency) => dependency.Entry.Length >= 3 &&
            dependency.Entry[^3] == 0 && declaredBySource.TryGetValue(dependency.Name, out var db) &&
            BinaryPrimitives.ReadUInt16BigEndian(dependency.Entry.AsSpan(^2)) == db.Slot;
    }

    private static bool HasDuplicateOrderName(List<TslvRecord> formulas, string orderName)
    {
        int count = 0;
        foreach (var entry in formulas)
        {
            if (NativeDatabaseFields.Nested(entry.Data, 118, out var body) &&
                NativeDatabaseFields.Nested(body, 113, out var value) &&
                new TslvRecord { Data = value }.ReadMutf8String(0, out _) is { } formulaName &&
                formulaName.Equals(orderName, StringComparison.OrdinalIgnoreCase) && ++count > 1)
                return true;
        }
        return count != 1;
    }

    private static bool HasSharedReferences(ReportDefinitionPart part, List<TslvRecord> records,
        TslvRecord axis, TslvRecord placement, int nameSlot, int orderSlot, string orderName)
    {
        static bool Inside(TslvRecord owner, int offset) =>
            offset >= owner.StreamOffset && offset < owner.StreamOffset + 8 + owner.Data.Length;

        var nameRefs = NativeFieldPool.FindReferences(part.Payload, Caption, 4, nameSlot);
        if (nameRefs.Count != 2 || nameRefs.Count(r => Inside(axis, r.At)) != 1 ||
            nameRefs.Count(r => Inside(placement, r.At)) != 1) return true;

        var orderRefs = NativeFieldPool.FindReferences(part.Payload, "@" + orderName, 1, orderSlot);
        if (orderRefs.Count != 1 || !Inside(axis, orderRefs[0].At)) return true;

        if (part.Controls.Any(c => c.FormulaOrdinal == orderSlot) ||
            NativeConditions.CountUses(records).ContainsKey(orderSlot)) return true;

        if (part.Formulas.Concat(part.CustomFunctions).OfType<NativeFormula>().SelectMany(f => f.Dependencies)
            .Any(d => d.Entry.Length >= 3 &&
                (d.Entry[^3] == 1 && BinaryPrimitives.ReadUInt16BigEndian(d.Entry.AsSpan(^2)) == orderSlot ||
                 d.Entry[^3] == 4 && BinaryPrimitives.ReadUInt16BigEndian(d.Entry.AsSpan(^2)) == nameSlot)))
            return true;

        foreach (var record in records)
        {
            if (record.Tag == 159 || (record.Tag == 161 && record != placement))
            {
                if (UsesControlSlot(record, 4, nameSlot) || UsesControlSlot(record, 1, orderSlot)) return true;
            }
            else if (record.Tag == 229 && record != axis)
            {
                if (UsesAxisSlot(record, nameSlot, orderSlot)) return true;
            }
            else if (record.Tag == 41)
            {
                if (record.ReadMutf8String(0, out int after) is { Length: > 0 } && after + 3 <= record.Data.Length &&
                    (record.Data[after] == 1 && BinaryPrimitives.ReadUInt16BigEndian(record.Data.AsSpan(after + 1)) == orderSlot ||
                     record.Data[after] == 4 && BinaryPrimitives.ReadUInt16BigEndian(record.Data.AsSpan(after + 1)) == nameSlot))
                    return true;
            }
            else if (record.Tag == 262)
            {
                if (record.ReadMutf8String(2, out _) is { } link &&
                    (link.Equals("@" + orderName, StringComparison.OrdinalIgnoreCase) ||
                     link.Equals(Caption, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
        }
        return false;
    }

    internal static bool UsesControlSlot(TslvRecord record, byte expectedPool, int expectedSlot)
    {
        byte[] inner;
        if (record.Tag == 161)
        {
            if (!NativeDatabaseFields.Nested(record.Data, 159, out inner)) return false;
        }
        else inner = record.Data;
        if (!NativeDatabaseFields.Nested(inner, 158, out var objHeader)) return false;
        int after = 8 + objHeader.Length;
        var wrapper = new TslvRecord { Data = inner };
        if (wrapper.ReadMutf8String(after, out int len) is not { Length: > 0 }) return false;
        int tail = after + len;
        return tail + 3 <= inner.Length && inner[tail] == expectedPool &&
            BinaryPrimitives.ReadUInt16BigEndian(inner.AsSpan(tail + 1)) == expectedSlot;
    }

    internal static bool UsesAxisSlot(TslvRecord record, int nameSlot, int orderSlot)
    {
        if (record.ReadMutf8String(0, out int at) is null || at + 3 > record.Data.Length) return false;
        byte fieldPool = record.Data[at];
        int fieldSlot = BinaryPrimitives.ReadUInt16BigEndian(record.Data.AsSpan(at + 1));
        if (fieldPool == 1 && fieldSlot == orderSlot || fieldPool == 4 && fieldSlot == nameSlot) return true;
        at += 6;
        if (at >= record.Data.Length || record.ReadMutf8String(at, out int n1) is null) return false;
        at += n1 + 4;
        if (at >= record.Data.Length || record.ReadMutf8String(at, out int n2) is null) return false;
        at += n2;
        if (at >= record.Data.Length || record.ReadMutf8String(at, out int n3) is null) return false;
        at += n3;
        if (at + 3 > record.Data.Length) return false;
        if (record.Data[at] == 4 && BinaryPrimitives.ReadUInt16BigEndian(record.Data.AsSpan(at + 1)) == nameSlot) return true;
        at += 3;
        if (at >= record.Data.Length || record.ReadMutf8String(at, out int n4) is null) return false;
        at += n4;
        return at + 3 <= record.Data.Length && record.Data[at] == 1 &&
            BinaryPrimitives.ReadUInt16BigEndian(record.Data.AsSpan(at + 1)) == orderSlot;
    }

    private byte[] Axis(NativeGroupField field) =>
        Frame(229, [..String(field.Source), field.Pool, ..UInt16(field.Slot), ..axis.Data[tail..]]);

    private byte[] Band(NativeGroupField field) => Frame(210, [..Frame(205, Frame(203,
        [..header[..27], ..String(header.Length == 32 ? "" : field.Source)])), 0, 0]);

    internal FormatProperty Describe(FormatProperty property) => property with
    {
        Input = "choice", Value = source, Choices = choices.Select(f => new FormatChoice(f.Source, f.Source)).ToArray()
    };

    internal void Change(string value, SortedDictionary<int, (int Size, byte[] Data)> edits)
    {
        var field = choices.SingleOrDefault(f => f.Source == value)
            ?? throw new ArgumentException("Choose a row field from this report.");
        if (source == value) return;
        void Set(TslvRecord record, byte[] updated) => edits.Add(record.StreamOffset, (record.Data.Length + 8, updated));
        Set(axis, Axis(field));
        if (header.Length != 32) Set(band, Band(field));
        Set(order, NativeGroupRecords.OrderFormula(field, orderName));
        Set(name, NativeGroupRecords.NameField(field, id, 2));
    }
}
