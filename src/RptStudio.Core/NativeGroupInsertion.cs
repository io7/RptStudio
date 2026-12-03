using System.Buffers.Binary;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

public sealed record NewGroup(string Scope, string Field, string Order, string? SumField = null);

// A first group introduces new field-pool members and two sections in the print sequence.
// Resolve every offset against the unmodified, scoped Contents stream before writing a copy.
internal sealed class NativeGroupInsertion
{
    private int AreaCount { get; init; }
    private int Census { get; init; }
    private int FormulaEnd { get; init; }
    private int ManagerEnd { get; init; }
    private int DetailStart { get; init; }
    private int FormulaSlot { get; init; }
    private Dictionary<int, ushort> ShapeTargets { get; init; } = [];

    internal required string[] Fields { get; init; }
    internal required string[] SumFields { get; init; }

    internal static NativeGroupInsertion? Read(ReportDefinitionPart part, ReportDefinition report, Section[] display)
    {
        var records = part.Records;
        // A chart/grid can have its own group-name and summary pools even with no report groups.
        if (report.Groups.Count != 0 || records.Any(r => r.Tag is 41 or 121 or 127 or 136 or 137 or 151 or 153 or 229) ||
            report.Fields.Any(f => string.Equals(f.Name.TrimStart('@'), NativeGroupRecords.OrderName, StringComparison.OrdinalIgnoreCase)) ||
            records.Count(r => r.Tag == 111) != 1 || records.Count(r => r.Tag == 112) != 1 ||
            records.Count(r => r.Tag == 134) != 1 || records.Count(r => r.Tag == 135) != 1) return null;

        // PageSetup carries the number of area pairs. Its first three enums use one or
        // two bytes; after them lie four int32 margins and 22 fixed bytes before the count.
        // Restrict insertion to one page, one report, and one details pair.
        if (records.Count(r => r.Tag == 102) != 1 || records.Count(r => r.Tag == 130) != 1 ||
            records.Count(r => r.Tag == 131) != 1 || records.Count(r => r.Tag == 132) != 1 ||
            records.Count(r => r.Tag == 133) != 1) return null;
        var setup = records.First(r => r.Tag == 102);
        int cursor = 0;
        for (int i = 0; i < 3; i++)
        {
            if (cursor >= setup.Data.Length) return null;
            cursor += setup.Data[cursor] < 0x80 ? 1 : 2;
        }
        int countAt = cursor + 38;
        if (!FullFrame(part, setup) || countAt > setup.Data.Length - 2 || Word(setup.Data, countAt) != 3) return null;
        int manager = records.FindIndex(r => r.Tag == 111);
        var header = records[manager];
        if (!FullFrame(part, header) || !NativeDatabaseFields.Nested(header.Data, 110, out var census) || census.Length != 20 ||
            census.AsSpan(8).ContainsAnyExcept((byte)0)) return null;
        int database = Word(census, 2), formulas = Word(census, 4), specials = Word(census, 6);
        if (formulas == ushort.MaxValue || database == 0) return null;
        int formulaStart = manager + 1 + database, formulaEnd = formulaStart + formulas, end = formulaEnd + specials;
        int detailStart = records.FindIndex(r => r.Tag == 134);
        if (end >= detailStart || records[end].Tag != 112 || records.FindIndex(r => r.Tag == 135) <= detailStart ||
            !records.Skip(manager + 1).Take(database).All(r => r.Tag == 115) ||
            !records.Skip(formulaStart).Take(formulas).All(r => r.Tag == 119) ||
            !records.Skip(formulaEnd).Take(specials).All(r => r.Tag == 120)) return null;

        // Use the layout's display order, which differs from physical order for page/report
        // footers. A shape targeting a second details section must keep that same section.
        var nativeSections = records.Where(r => TslvRecord.IsSectionStart(r.Tag)).ToArray();
        if (!ValidAreaPairs(records) || nativeSections.Length != display.Length || part.WritableSections.Count != display.Length ||
            display.Length > short.MaxValue - 2 || !display.Any(s => s.Type == SectionType.Details)) return null;
        for (int i = 0; i < nativeSections.Length; i++)
        {
            var type = report.Sections[i].Type;
            int tag = type switch
            {
                SectionType.ReportHeader => 141, SectionType.ReportFooter => 143,
                SectionType.PageHeader => 145, SectionType.PageFooter => 147, SectionType.Details => 149, _ => -1
            };
            if (nativeSections[i].Tag != tag) return null;
        }
        var targets = new Dictionary<int, ushort>();
        foreach (var r in records.Where(r => r.Tag is 170 or 172))
        {
            if (!FullFrame(part, r) || !NativeDatabaseFields.Nested(r.Data, 169, out var drawing) || !NativeDatabaseFields.Nested(drawing, 158, out var name)) return null;
            int at = 8 + name.Length;
            // The endpoint section comes before two variable-width coordinates and a flag.
            int coordinate = at + 2;
            for (int n = 0; n < 2; n++)
            {
                if (coordinate > drawing.Length - 2) return null;
                coordinate += drawing[coordinate] < 0x80 ? 2 : 4;
            }
            if (coordinate + 2 != drawing.Length) return null;
            int old = Word(drawing, at);
            if (old >= display.Length) return null;
            int delta = display[old].Type switch
            {
                SectionType.Details => 1,
                SectionType.ReportFooter or SectionType.PageFooter => 2,
                _ => 0
            };
            if (delta != 0)
            {
                // Two nested payload masks: shape wrapper and drawing header.
                ushort mask = (ushort)((r.Tag ^ 169) * 0x0101);
                targets.Add(r.StreamOffset + 16 + at, (ushort)((old + delta) ^ mask));
            }
        }

        var known = part.DatabaseFields.Declared.Where(f => f.NativeType is
            { Type: 4, Width: 4, ByteLength: 4 } or { Type: 6, Width: 8, ByteLength: 8 } or { Type: 11, Width: > 0, ByteLength: > 0 } &&
            f.Source.IndexOfAny(['{', '}', '\r', '\n']) < 0).OrderBy(f => f.Source, StringComparer.OrdinalIgnoreCase).ToArray();
        if (known.Length == 0) return null;
        return new()
        {
            Fields = known.Select(f => f.Source).ToArray(),
            SumFields = known.Where(f => f.NativeType!.Type is 4 or 6).Select(f => f.Source).ToArray(),
            AreaCount = setup.StreamOffset + 8 + countAt, Census = header.StreamOffset + 16, FormulaEnd = records[formulaEnd].StreamOffset,
            ManagerEnd = records[end].StreamOffset, FormulaSlot = formulas, DetailStart = records[detailStart].StreamOffset,
            ShapeTargets = targets
        };
    }

    // A malformed area that happens to contain a Details opener must not receive sibling
    // bands. Validate the flat begin/end hierarchy and each area's declared section count.
    private static bool ValidAreaPairs(List<TslvRecord> records)
    {
        int pair = 0, section = 0, remaining = -1;
        foreach (var r in records)
        {
            switch (r.Tag)
            {
                case 130 or 132 or 134:
                    if (pair != 0) return false;
                    pair = r.Tag;
                    break;
                case 131 or 133 or 135:
                    if (r.Tag != pair + 1 || remaining != -1) return false;
                    pair = 0;
                    break;
                case 138:
                    if (pair == 0 || remaining != -1 || r.Data.Length < 6) return false;
                    remaining = r.ReadInt16BE(4);
                    if (r.ReadMutf8String(6, out _) is "GroupHeaderArea1" or "GroupFooterArea1") return false;
                    break;
                case 139:
                    if (remaining != 0 || section != 0) return false;
                    remaining = -1;
                    break;
                case 141 or 143 or 145 or 147 or 149:
                    if (remaining <= 0 || section != 0 || pair != (r.Tag switch
                        { 141 or 143 => 130, 145 or 147 => 132, _ => 134 })) return false;
                    if (!NativeDatabaseFields.Nested(r.Data, 140, out var descriptor) ||
                        new TslvRecord { Data = descriptor }.ReadMutf8String(8, out _) is "GroupHeaderSection1" or "GroupFooterSection1")
                        return false;
                    section = r.Tag;
                    remaining--;
                    break;
                case 142 or 144 or 146 or 148 or 150:
                    if (r.Tag != section + 1) return false;
                    section = 0;
                    break;
            }
        }
        return pair == 0 && remaining == -1 && section == 0;
    }

    private static int Word(byte[] data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));
    private static bool FullFrame(ReportDefinitionPart part, TslvRecord r) => r.Schema == 0x700 && part.Payload[r.StreamOffset] == 0xf8;
    internal byte[] Write(ReportDefinitionPart part, ReportLayout layout, NewGroup request)
    {
        byte direction = request.Order switch
        {
            "Ascending" => 0, "Descending" => 1, _ => throw new ArgumentException("Choose ascending or descending group order.")
        };
        if (!Fields.Contains(request.Field, StringComparer.Ordinal) ||
            request.SumField != null && !SumFields.Contains(request.SumField, StringComparer.Ordinal))
            throw new ArgumentException("Choose a group field and optional numeric sum from this report.");
        var field = part.DatabaseFields.Resolve(request.Field);
        var sum = request.SumField == null ? null : part.DatabaseFields.Resolve(request.SumField);
        var bytes = (byte[])part.Payload.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(AreaCount), 4 ^ 0x6666); // PageSetup (102) XOR mask
        foreach (var (offset, value) in ShapeTargets) BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(offset), value);
        // The nested field-pool header uses both the manager and census XOR masks.
        void Count(int offset, int n) => BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(Census + offset), (ushort)(n ^ 0x0101));
        Count(4, FormulaSlot + 1);
        Count(10, 1);
        if (sum != null) Count(8, 1);

        using var result = new MemoryStream();
        result.Write(bytes.AsSpan(0, FormulaEnd));
        result.Write(NativeGroupRecords.OrderFormula(field));
        result.Write(bytes.AsSpan(FormulaEnd, ManagerEnd - FormulaEnd));
        if (sum != null) result.Write(NativeGroupRecords.Summary(sum));
        result.Write(NativeGroupRecords.NameField(field));
        result.Write(bytes.AsSpan(ManagerEnd, DetailStart - ManagerEnd));
        NativeGroupRecords.WriteBands(result, layout, field, sum, FormulaSlot, direction);
        result.Write(bytes.AsSpan(DetailStart));
        if (result.Length > ContentsCodec.MaxPayloadSize) throw new InvalidDataException("The new group exceeds the report design size limit.");
        byte[] payload = result.ToArray();
        TextRecord.ValidateFrames(payload);
        return ContentsCodec.Encode(payload, part.Envelope);
    }
}
