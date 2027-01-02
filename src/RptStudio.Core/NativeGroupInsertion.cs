using System.Buffers.Binary;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

public sealed record NewGroup(string Scope, string Field, string Order, string? SumField = null)
{
    public string? Interval { get; init; }
}

// An innermost group introduces new field-pool members and two sections in the print sequence.
// Resolve every offset against the unmodified, scoped Contents stream before writing a copy.
internal sealed class NativeGroupInsertion
{
    private int AreaCount { get; init; }
    private int Census { get; init; }
    private int FormulaEnd { get; init; }
    private int SummaryEnd { get; init; }
    private int GroupNameEnd { get; init; }
    private int DetailStart { get; init; }
    private int FormulaSlot { get; init; }
    private int SummarySlot { get; init; }
    private int Level { get; init; }
    private Dictionary<int, ushort> ShapeTargets { get; init; } = [];

    private Dictionary<string, NativeGroupField> Bindings { get; init; } = new(StringComparer.Ordinal);
    internal string[] Fields => Bindings.Values.OrderBy(f => f.Pool)
        .ThenBy(f => f.Intervals.Count > 0)
        .ThenBy(f => f.Source, StringComparer.OrdinalIgnoreCase).Select(f => f.Source).ToArray();
    internal string[] DateFields => Bindings.Values.Where(f => f.Intervals.Count > 0).Select(f => f.Source).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    internal Dictionary<string, IReadOnlyList<string>> FieldIntervals => DateFields.ToDictionary(f => f, f => Bindings[f].Intervals, StringComparer.Ordinal);
    internal required string[] SumFields { get; init; }

    internal static NativeGroupInsertion? Read(ReportDefinitionPart part, ReportDefinition report, Section[] display,
        IReadOnlyList<NativeRunningTotal> runningTotals)
    {
        var records = part.Records;
        int level = report.Groups.Count;
        // A chart/grid can have its own group-name and summary pools even with no report groups.
        if (records.Count(r => r.Tag == 136) != level || records.Count(r => r.Tag == 137) != level ||
            records.Count(r => r.Tag == 229) != level || records.Any(r => r.Tag == 41 && !PlainRecordSort(r)) ||
            part.Formulas.Any(f => string.Equals(f?.Name, NativeGroupRecords.OrderName(level), StringComparison.OrdinalIgnoreCase)) ||
            report.Fields.Any(f => string.Equals(f.Name.TrimStart('@'), NativeGroupRecords.OrderName(level), StringComparison.OrdinalIgnoreCase)) ||
            records.Count(r => r.Tag == 111) != 1 || records.Count(r => r.Tag == 112) != 1 ||
            records.Count(r => r.Tag == 134) != 1 || records.Count(r => r.Tag == 135) != 1) return null;

        // PageSetup carries the number of area pairs. Its first three enums use one or
        // two bytes; after them lie four int32 margins and 22 fixed bytes before the count.
        // One page, one report and one details pair, plus one pair per existing group.
        if (records.Count(r => r.Tag == 102) != 1 || records.Count(r => r.Tag == 130) != 1 ||
            records.Count(r => r.Tag == 131) != 1 || records.Count(r => r.Tag == 132) != 1 ||
            records.Count(r => r.Tag == 133) != 1) return null;
        var setup = records.First(r => r.Tag == 102);
        int countAt = NativeSection.AreaCountOffset(setup, 3 + level);
        if (!FullFrame(part, setup) || countAt < 0) return null;
        int manager = records.FindIndex(r => r.Tag == 111);
        var header = records[manager];
        if (!FullFrame(part, header) || !NativeDatabaseFields.Nested(header.Data, 110, out var census) || census.Length != 20 ||
            Word(census, 10) != level || census.AsSpan(16).ContainsAnyExcept((byte)0)) return null;
        // Append only at the innermost level. Existing group numbers and formula slots do
        // not move. Reject a dangling condition before the new group could give it a meaning.
        int parameters = Word(census, 12), totals = Word(census, 14);
        if (totals != runningTotals.Count || runningTotals.Any(t => t.Evaluate.Group > level || t.Reset.Group > level)) return null;
        int database = Word(census, 2), formulas = Word(census, 4), specials = Word(census, 6), sums = Word(census, 8);
        if (formulas == ushort.MaxValue || sums == ushort.MaxValue || database == 0) return null;
        int formulaStart = manager + 1 + database, formulaEnd = formulaStart + formulas, specialEnd = formulaEnd + specials;
        int sumEnd = specialEnd + sums, groupEnd = sumEnd + level, parameterEnd = groupEnd + parameters, end = parameterEnd + totals;
        int detailStart = records.FindIndex(r => r.Tag == 134);
        if (end >= detailStart || records[end].Tag != 112 || records.FindIndex(r => r.Tag == 135) <= detailStart ||
            !records.Skip(manager + 1).Take(database).All(r => r.Tag == 115) ||
            !records.Skip(formulaStart).Take(formulas).All(r => r.Tag == 119) ||
            !records.Skip(formulaEnd).Take(specials).All(r => r.Tag == 120) ||
            !records.Skip(specialEnd).Take(sums).All(r => r.Tag == 127) ||
            !records.Skip(sumEnd).Take(level).All(r => r.Tag == 121) ||
            !records.Skip(groupEnd).Take(parameters).All(r => part.Payload[r.StreamOffset] == 0xf8 && NativeParameterRecord.Read(r) != null) ||
            !records.Skip(parameterEnd).Take(totals).All(r => r.Tag == 128 && FullFrame(part, r)) ||
            records.Count(r => r.Tag == 122) != parameters ||
            records.Count(r => r.Tag == 128) != totals ||
            records.Count(r => r.Tag == 127) != sums || records.Count(r => r.Tag == 121) != level) return null;

        // Use the layout's display order, which differs from physical order for page/report
        // footers. A shape targeting a second details section must keep that same section.
        var nativeSections = records.Where(r => TslvRecord.IsSectionStart(r.Tag)).ToArray();
        if (!ValidAreaPairs(records, level, detailStart) || nativeSections.Length != display.Length || part.WritableSections.Count != display.Length ||
            display.Length > short.MaxValue - 2 || !display.Any(s => s.Type == SectionType.Details)) return null;
        for (int i = 0; i < nativeSections.Length; i++)
        {
            var type = report.Sections[i].Type;
            int tag = type switch
            {
                SectionType.ReportHeader => 141, SectionType.ReportFooter => 143,
                SectionType.PageHeader => 145, SectionType.PageFooter => 147, SectionType.Details => 149,
                SectionType.GroupHeader => 151, SectionType.GroupFooter => 153, _ => -1
            };
            if (nativeSections[i].Tag != tag) return null;
        }
        var targets = new Dictionary<int, ushort>();
        foreach (var r in records.Where(r => r.Tag is 170 or 172))
        {
            if (!FullFrame(part, r) || NativeShapeGeometry.Read(r) is not { } shape ||
                (uint)shape.Section >= (uint)display.Length) return null;
            int old = shape.Section;
            int delta = display[old].Type switch
            {
                SectionType.Details => 1,
                SectionType.GroupFooter or SectionType.ReportFooter or SectionType.PageFooter => 2,
                _ => 0
            };
            if (delta != 0)
            {
                // Two nested payload masks: shape wrapper and drawing header.
                ushort mask = (ushort)((r.Tag ^ 169) * 0x0101);
                targets.Add(r.StreamOffset + shape.SectionOffset, (ushort)((old + delta) ^ mask));
            }
        }

        // The parser calls Date, Time and DateTime columns "DateTime"; the stored type says which.
        var timeOnly = report.Fields.OfType<DatabaseField>().Where(f => f.DataType == "DateTime")
            .ToLookup(f => f.TableName + "." + f.ColumnName, f => f.TimeOnly, StringComparer.OrdinalIgnoreCase);
        var known = part.DatabaseFields.Declared.Where(f => (f.NativeType is
            { Type: 4, Width: 4, ByteLength: 4 } or { Type: 6, Width: 8, ByteLength: 8 } or { Type: 11, Width: > 0, ByteLength: > 0 } ||
            f.NativeType is ({ Type: 9, Width: 4, ByteLength: 4 } or { Type: 15, Width: 8, ByteLength: 8 }) && timeOnly[f.Source].Contains(false) ||
            f.NativeType is { Type: 10, Width: 4, ByteLength: 4 } && timeOnly[f.Source].Contains(true)) &&
            f.Source.IndexOfAny(['{', '}', '\r', '\n']) < 0).OrderBy(f => f.Source, StringComparer.OrdinalIgnoreCase).ToArray();
        var bindings = known.Select(NativeGroupField.Database).Concat(FormulaGroups(part, report, formulaStart, formulas))
            .GroupBy(f => f.Source, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1)
            .ToDictionary(g => g.First().Source, g => g.First(), StringComparer.Ordinal);
        if (bindings.Count == 0) return null;
        return new()
        {
            Bindings = bindings,
            SumFields = known.Where(f => f.NativeType!.Type is 4 or 6).Select(f => f.Source).ToArray(),
            AreaCount = setup.StreamOffset + 8 + countAt, Census = header.StreamOffset + 16, FormulaEnd = records[formulaEnd].StreamOffset,
            SummaryEnd = records[sumEnd].StreamOffset, GroupNameEnd = records[groupEnd].StreamOffset, Level = level,
            FormulaSlot = formulas, SummarySlot = sums, DetailStart = records[detailStart].StreamOffset,
            ShapeTargets = targets
        };
    }

    // Summaries can still be added when the band layout prevents inserting a new group.
    internal IEnumerable<NativeGroupField> FormulaFields => Bindings.Values.Where(f => f.Pool == NativeFieldPool.Formula.Pool);

    internal static IEnumerable<NativeGroupField> FormulaGroups(ReportDefinitionPart part, ReportDefinition report, int start, int count)
    {
        if (report.ConvertDatabaseNulls || count == 0) yield break;
        var modeled = report.Fields.OfType<FormulaField>().ToLookup(f => f.Name.TrimStart('@'), StringComparer.OrdinalIgnoreCase);
        // Selection and chart formulas can also occur outside this manager. Only its own records have local pool slots.
        var records = part.Records.GetRange(start, count);
        var native = part.Formulas.OfType<NativeFormula>().ToDictionary(f => f.Wrapper.StreamOffset);
        var names = records.Select(r => r.ParseChildren().FirstOrDefault(c => c.Tag == 118)?.ParseChildren()
            .FirstOrDefault(c => c.Tag == 113)?.ReadMutf8String(0, out _)?.TrimStart('@')).ToArray();
        if (names.Any(string.IsNullOrEmpty)) yield break;
        var nativeNames = names.ToLookup(n => n, StringComparer.OrdinalIgnoreCase);
        var database = part.DatabaseFields.Declared.ToDictionary(f => f.Source, StringComparer.OrdinalIgnoreCase);
        for (int slot = 0; slot < count; slot++)
        {
            if (native.GetValueOrDefault(records[slot].StreamOffset) is not { Purpose: 0, Basic: false, HasNumberResult: true } field ||
                nativeNames[field.Name].Count() != 1 ||
                field.Name.IndexOfAny(['.', '{', '}', '\r', '\n']) >= 0 || field.Dependencies.Count == 0) continue;
            var matches = modeled[field.Name];
            if (matches.Count() != 1) continue;
            var formula = matches.First();
            if (formula.FormulaText != field.Text || !field.Dependencies.All(DeclaredDatabaseReference) ||
                !CrystalExpressions.IsNumericRecordGroup(formula, field.Dependencies.Select(d => d.Name))) continue;
            yield return new("@" + field.Name, 1, slot, 64, 128);
        }

        bool DeclaredDatabaseReference(FormulaDependency reference) => reference.Entry[^3] == 0 &&
            database.TryGetValue(reference.Name, out var field) &&
            BinaryPrimitives.ReadUInt16BigEndian(reference.Entry.AsSpan(^2)) == field.Slot;
    }

    // A malformed area that happens to contain a Details opener must not receive sibling
    // bands. Validate the flat begin/end hierarchy and each area's declared section count.
    private static bool PlainRecordSort(TslvRecord r) => r.Schema == 0x701 &&
        r.ReadMutf8String(0, out int size) is { Length: > 0 } field && field.Contains('.') &&
        size + 4 <= r.Data.Length && r.Data[size] == 0 && r.Data[size + 3] <= 1;

    internal static bool ValidAreaPairs(List<TslvRecord> records, int level, int detailStart)
    {
        int pair = 0, section = 0, remaining = -1, groups = 0;
        bool groupCondition = false;
        string number = (level + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        for (int i = 0; i < records.Count; i++)
        {
            var r = records[i];
            switch (r.Tag)
            {
                case 130 or 132 or 134 or 136:
                    if (pair != 0) return false;
                    if (r.Tag == 136)
                    {
                        if (i >= detailStart || i + 1 >= records.Count || records[i + 1] is not { Tag: 155, Data.Length: 3 } owner ||
                            owner.Data[0] != 3 || Word(owner.Data, 1) != groups) return false;
                        groups++;
                        groupCondition = false;
                    }
                    pair = r.Tag;
                    break;
                // A second owner can assign the footer to a different group.
                case 155 when pair == 136 && records[i - 1].Tag != 136:
                    return false;
                case 131 or 133 or 135 or 137:
                    if (r.Tag != pair + 1 || remaining != -1 || (pair == 136 && !groupCondition)) return false;
                    pair = 0;
                    break;
                case 229:
                    if (pair != 136 || section != 0 || remaining != -1 || groupCondition) return false;
                    groupCondition = true;
                    break;
                case 138:
                    if (pair == 0 || remaining != -1 || r.Data.Length < 6) return false;
                    remaining = r.ReadInt16BE(4);
                    string? area = r.ReadMutf8String(6, out _);
                    if (area == "GroupHeaderArea" + number || area == "GroupFooterArea" + number) return false;
                    break;
                case 139:
                    if (remaining != 0 || section != 0) return false;
                    remaining = -1;
                    break;
                case 141 or 143 or 145 or 147 or 149 or 151 or 153:
                    if (remaining <= 0 || section != 0 || pair != (r.Tag switch
                        { 141 or 143 => 130, 145 or 147 => 132, 149 => 134, _ => 136 })) return false;
                    if (!NativeDatabaseFields.Nested(r.Data, 140, out var descriptor)) return false;
                    string? name = new TslvRecord { Data = descriptor }.ReadMutf8String(8, out _);
                    if (name == "GroupHeaderSection" + number || name == "GroupFooterSection" + number) return false;
                    section = r.Tag;
                    remaining--;
                    break;
                case 142 or 144 or 146 or 148 or 150 or 152 or 154:
                    if (r.Tag != section + 1) return false;
                    section = 0;
                    break;
            }
        }
        return groups == level && pair == 0 && remaining == -1 && section == 0;
    }

    private static int Word(byte[] data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));
    private static bool FullFrame(ReportDefinitionPart part, TslvRecord r) => r.Schema == 0x700 && part.Payload[r.StreamOffset] == 0xf8;
    internal byte[] Write(ReportDefinitionPart part, ReportLayout layout, NewGroup request)
    {
        byte direction = request.Order switch
        {
            "Ascending" => 0, "Descending" => 1, _ => throw new ArgumentException("Choose ascending or descending group order.")
        };
        if (request.Field == null || !Bindings.TryGetValue(request.Field, out var field) ||
            request.SumField != null && !SumFields.Contains(request.SumField, StringComparer.Ordinal))
            throw new ArgumentException("Choose a group field and optional numeric sum from this report.");
        // Without a choice, a date or date-time breaks on each day and a time on each second.
        string? chosen = request.Interval ?? (field.Intervals.Count > 0 ? field.Intervals[0] : null);
        if (chosen != null && !field.Intervals.Contains(chosen))
            throw new ArgumentException("Choose an interval that this date, time or date-time field supports.");
        int interval = chosen == null ? 0 : NativeGroupRecords.IntervalOrdinal(chosen);
        var sum = request.SumField == null ? null : part.DatabaseFields.Resolve(request.SumField);
        var bytes = (byte[])part.Payload.Clone();
        // Once grouped, the field's record sort can only be changed through
        // the group order. Conflicting directions would lock both controls.
        var companion = layout.RecordSorts?.Keys.FirstOrDefault(k =>
            k.CanEditDirection && k.Field.Equals(field.Source, StringComparison.OrdinalIgnoreCase));
        if (companion?.Id is { } id)
            bytes[part.RecordSortOrders[id]] = (byte)(41 ^ direction);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(AreaCount), (ushort)((4 + Level) ^ 0x6666)); // PageSetup (102) XOR mask
        foreach (var (offset, value) in ShapeTargets) BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(offset), value);
        // The nested field-pool header uses both the manager and census XOR masks.
        void Count(int offset, int n) => BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(Census + offset), (ushort)(n ^ 0x0101));
        Count(4, FormulaSlot + 1);
        Count(10, Level + 1);
        if (sum != null) Count(8, SummarySlot + 1);

        using var result = new MemoryStream();
        result.Write(bytes.AsSpan(0, FormulaEnd));
        result.Write(NativeGroupRecords.OrderFormula(field, Level));
        result.Write(bytes.AsSpan(FormulaEnd, SummaryEnd - FormulaEnd));
        if (sum != null) result.Write(NativeGroupRecords.Summary(sum, Level, GroupSummaryFunction.Sum));
        result.Write(bytes.AsSpan(SummaryEnd, GroupNameEnd - SummaryEnd));
        result.Write(NativeGroupRecords.NameField(field, Level));
        // The parameter and running-total pools follow group names. Copy them intact,
        // including the references to the separate prompt manager.
        result.Write(bytes.AsSpan(GroupNameEnd, DetailStart - GroupNameEnd));
        NativeGroupRecords.WriteBands(result, layout, field, sum, Level, FormulaSlot, SummarySlot, direction, (byte)interval);
        result.Write(bytes.AsSpan(DetailStart));
        if (result.Length > ContentsCodec.MaxPayloadSize) throw new InvalidDataException("The new group exceeds the report design size limit.");
        byte[] payload = result.ToArray();
        TextRecord.ValidateFrames(payload);
        return ContentsCodec.Encode(payload, part.Envelope);
    }
}
