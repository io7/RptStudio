using System.Globalization;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

public sealed record LayoutGroup(string Id, string Field, string Order, bool CanEditOrder, int HeaderSection)
{
    public bool CanAddSummary { get; init; }
    /// <summary>0 for the outermost group. A summary can be a percentage of the total for a group with a lower level.</summary>
    public int Level { get; init; }
    /// <summary>The field, with the date interval, and with the group's number when another group has the same two.</summary>
    public string Label => NativeGroupOrder.Label(Field, Interval ?? PrintedInterval, SharesLabel ? Level : null);
    internal bool SharesLabel { get; init; }
    // The interval that print uses when the stored one cannot be matched to this group.
    internal string? PrintedInterval { get; init; }
    public bool CanEditInterval { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Interval { get; init; }
    // The choices for an editable interval, which depend on the field's stored type.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Intervals { get; init; }
    /// <summary>The named groups or the formula of a group in specified order or ordered by a formula.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GroupOrderDetails? OrderDetails { get; init; }
    /// <summary>The group can get a formula for its order, or go back from one or from a specified order.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanSetOrder { get; init; }
    /// <summary>The current N when the existing ranking can change direction or count.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? EditableRankCount { get; init; }
    /// <summary>The database field whose stored group Sum can rank this ordinary group.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RankField { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanRemoveRank { get; init; }
    // How the group's field can be compared, for a group that can also get a specified order.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? NamedGroupOperators { get; init; }
    // The stored top or bottom N, for the print.
    internal GroupRanking? Ranking { get; init; }
    internal string? CaptionField { get; init; }
}

internal sealed record NativeGroupOrder(int ConditionOffset, int? SortOffset)
{
    private sealed record Condition(int Level, string Field, int Order, int Offset, bool HasFormula, bool Ordinary, byte Interval, byte? DateType)
    {
        // The place of a report group's own condition in the records, -1 for the axis of a chart or grid.
        internal int Record { get; init; } = -1;
        internal string OthersName { get; init; } = "";
        // The N of a top or bottom N, 0 on an ordinary group, and what it does with the other groups.
        internal (int Count, bool Discard, string OthersName) Rank { get; init; }
        internal GroupOrderDetails? Named { get; init; }
        // The whole record is as RptStudio knows it, so its formula reference is certain.
        internal bool Known { get; init; }
        internal int? SortFormulaSlot { get; init; }
        internal int? CaptionSlot { get; init; }
    }
    private sealed record RecordSort(string Field, int Order, int Offset, bool Ordinary);

    internal void Write(byte[] bytes, string order)
    {
        byte code = order switch
        {
            "Ascending" => 0, "Descending" => 1,
            _ => throw new ArgumentException("Choose ascending or descending group order.", nameof(order))
        };
        bytes[ConditionOffset] = bytes[ConditionOffset + 1] = (byte)(229 ^ code);
        if (SortOffset is int offset) bytes[offset] = (byte)(41 ^ code);
    }

    internal static string Label(string field, string? interval, int? level) => field +
        (interval == null ? "" : $" ({interval.ToLowerInvariant()})") + (level is int n ? FormattableString.Invariant($", group {n + 1}") : "");

    /// <summary>Each group's label by its level, and whether another group has the same field and interval.</summary>
    internal static Dictionary<int, (string Text, bool Shared)> Labels(ReportDefinition report)
    {
        var fields = report.Groups.DistinctBy(g => g.Level).ToDictionary(g => g.Level, g =>
            (Field: g.TableName.Length > 0 ? g.TableName + "." + g.FieldName : g.FieldName,
                Interval: g.Condition == GroupCondition.EachValue ? null : g.Condition.ToString()));
        return fields.ToDictionary(f => f.Key, f =>
        {
            string own = Label(f.Value.Field, f.Value.Interval, null);
            bool shared = fields.Values.Count(other => own.Equals(Label(other.Field, other.Interval, null), StringComparison.OrdinalIgnoreCase)) > 1;
            return (Label(f.Value.Field, f.Value.Interval, shared ? f.Key : null), shared);
        });
    }

    internal static LayoutGroup[] Describe(ReportDefinition report, ReportDefinitionPart part, Section[] sections, LayoutSection[] bands)
    {
        if (report.Groups.Count == 0) return [];
        var labels = Labels(report);
        var conditions = new List<Condition>();
        var sorts = new List<RecordSort>();
        var summarySorts = new List<GroupRanking.Sort>();
        var unqualifiedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool unidentifiedSort = false;
        for (int i = 0; i < part.Records.Count; i++)
        {
            var r = part.Records[i];
            if (r.Tag is not (229 or 41)) continue;
            int end = i + 1 == part.Records.Count ? part.Payload.Length : part.Records[i + 1].StreamOffset;
            int start = end - r.Data.Length;
            int cursor = 0;
            if (ReadString(r, ref cursor) is not { Length: > 0 } field)
            {
                unidentifiedSort |= r.Tag == 41;
                continue;
            }
            if (r.Tag == 229)
            {
                // A chart or grid can use a separate condition on the same column.
                int named = NativeGroupCondition.NamedRecords(part.Records, i, out string others, out var groups), next = i + 1 + Math.Max(0, named);
                bool reportGroup = next + 1 < part.Records.Count && part.Records[next].Tag == 230 && part.Records[next + 1].Tag == 137;
                if (ReadCondition(r, field, cursor, start, reportGroup ? part.DatabaseFields.FindDeclared(field) : null) is { } group)
                    conditions.Add(group with
                    {
                        Record = reportGroup ? i : -1,
                        Named = reportGroup && named > 0 && group.Order == 3 ? DescribeNamed(part, field, others, group.OthersName, groups) : null
                    });
            }
            if (r.Tag == 41)
            {
                if (cursor + 4 > r.Data.Length)
                {
                    unidentifiedSort = true;
                    continue;
                }
                int kind = r.Data[cursor], order = r.Data[cursor + 3];
                if (kind == GroupRanking.SummarySort)
                {
                    summarySorts.Add(new(field, r.ReadInt16BE(cursor + 1) & 0xffff, order));
                    continue;
                }
                // These spellings can name the group but lack the verified native binding.
                // Preserve a braced reference or an ambiguous unqualified database column.
                bool braced = field.StartsWith('{') && field.EndsWith('}');
                if (braced) field = field[1..^1].Trim();
                if (kind == 1 && !field.StartsWith('@')) field = "@" + field;
                if (kind == 0 && !field.Contains('.')) unqualifiedColumns.Add(field);
                bool knownKind = kind == 1 || kind == 0 && !field.StartsWith('@');
                sorts.Add(new(field, order, start + cursor + 3, !braced && r.Schema == 0x701 && knownKind && order is 0 or 1));
            }
        }

        var byLevel = conditions.ToLookup(c => c.Level);
        var summaries = part.Records.Where(r => r.Tag == 127).ToArray();
        var byField = sorts.GroupBy(s => s.Field, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
        string Field(GroupDefinition g) => g.TableName.Length == 0 ? g.FieldName : g.TableName + "." + g.FieldName;
        var repetitions = report.Groups.GroupBy(Field, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var headers = sections.Select((s, i) => (s, i)).Where(p => p.s.Type == SectionType.GroupHeader)
            .ToLookup(p => p.s.GroupLevel, p => p.i);
        var footers = sections.Select((s, i) => (s, i)).Where(p => p.s.Type == SectionType.GroupFooter)
            .ToLookup(p => p.s.GroupLevel, p => p.i);
        return report.Groups.Select(group =>
        {
            string field = Field(group);
            string id = part.Scope + ":g" + group.Level.ToString(CultureInfo.InvariantCulture);
            var matches = byLevel[group.Level].ToArray();
            var c = matches.Length == 1 && field.Equals(matches[0].Field, StringComparison.OrdinalIgnoreCase) ? matches[0] : null;
            bool formula = c?.HasFormula == true || c?.Known != true && group.SortOrderFormula != null;
            string order = group.TopN is { } ranking ? FormattableString.Invariant($"{(ranking.Bottom ? "Bottom" : "Top")} {ranking.Count}") :
                formula ? "Formula" : c?.Order switch
            {
                0 => "Ascending", 1 => "Descending", 2 => "OriginalOrder", 3 => "Specified", _ => "Unknown"
            };
            var companion = byField.GetValueOrDefault(field) ?? [];
            bool ambiguousColumn = group.TableName.Length > 0 && unqualifiedColumns.Contains(group.FieldName);
            bool writable = c is { Ordinary: true, Order: 0 or 1 } && !formula && !unidentifiedSort && !ambiguousColumn && group.TopN == null &&
                (companion.Length == 0 || companion is [{ Ordinary: true } sort] && repetitions[field] == 1 && sort.Order == c.Order);
            if (writable) part.GroupOrders.Add(id, new(c!.Offset, companion.FirstOrDefault()?.Offset));
            int footer = footers[group.Level].LastOrDefault(-1);
            bool canPlace = c != null && footer >= 0 && group.Level >= 0 && group.Level < ushort.MaxValue &&
                part.WritableSections.TryGetValue(bands[footer].FileIndex, out var section) &&
                part.SummaryPool?.CanPlace(section) == true;
            if (canPlace) part.SummaryTargets.Add(id, (group.Level, footer));
            string? interval = c != null && NativeGroupRecords.IntervalName(c.Interval) == group.Condition.ToString()
                ? group.Condition.ToString() : null;
            var intervals = NativeGroupRecords.IntervalsFor(c?.DateType);
            bool canEditInterval = interval != null && intervals.Contains(interval) && c is { Ordinary: true, Order: 0 or 1 } &&
                !formula && group.TopN == null;
            if (canEditInterval) part.GroupIntervals.Add(id, c!.Offset - 1);
            part.GroupConditions[id] = group.Condition.ToString();
            // A record sort on the same field stays as it is: it orders the records inside the group.
            var record = c is { Record: >= 0 } && group.TopN == null && !unidentifiedSort && !ambiguousColumn &&
                (companion.Length == 0 || companion is [{ Ordinary: true }] && repetitions[field] == 1) ? OrderRecord(part, c, group.Level) : null;
            if (record != null) part.GroupOrderRecords.Add(id, (c!.Record, record, companion.FirstOrDefault()?.Offset));
            var details = !formula ? c?.Named : group.TopN != null ? null : OrderFormula(part, c);
            return new LayoutGroup(id, field, order, writable, headers[group.Level].FirstOrDefault(-1))
            {
                CanAddSummary = canPlace, Level = group.Level, SharesLabel = labels[group.Level].Shared,
                PrintedInterval = interval == null && group.Condition != GroupCondition.EachValue ? group.Condition.ToString() : null,
                Interval = interval, CanEditInterval = canEditInterval, Intervals = canEditInterval ? intervals : null,
                Ranking = c is { Rank: { Count: >= 0 } rank } ? GroupRanking.Read(rank.Count, rank.Discard, rank.OthersName, group.Level, summarySorts, summaries) : null,
                CaptionField = c is { Record: >= 0, CaptionSlot: int slot } ? CaptionField(part, slot) : null,
                OrderDetails = details, CanSetOrder = record != null, NamedGroupOperators = record == null ? null : Kind(part, record.Field) switch
                {
                    null => null,
                    NamedGroupConditions.ValueKind.Text => NamedGroupConditions.TextOperators,
                    _ => NamedGroupConditions.NumberOperators
                }
            };
        }).ToArray();
    }

    // Tag 229 also describes chart and cross-tab axes. Read the length-prefixed group
    // order marker in its own slot; the same words may occur in a field or custom label.
    private static Condition? ReadCondition(TslvRecord r, string field, int cursor, int start, NativeDatabaseFields.Field? declared)
    {
        if (cursor + 6 > r.Data.Length) return null;
        byte? dateType = declared?.NativeType?.Type is 9 or 10 or 15 && r.Data[cursor] == 0 &&
            System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(r.Data.AsSpan(cursor + 1)) == declared.Slot
            ? declared.NativeType.Type : null;
        int direction = cursor + 4;
        cursor += 6;
        if (ReadString(r, ref cursor) is not { } others || cursor + 4 > r.Data.Length) return null;
        int n = r.ReadInt16BE(cursor); // Top/bottom N, zero on an ordinary group
        bool discard = r.ReadInt16BE(cursor + 2) != 0;
        cursor += 4;
        if (ReadString(r, ref cursor) is not { } gathered || ReadString(r, ref cursor) == null) return null;
        cursor += 3;
        string? marker = ReadString(r, ref cursor);
        const string prefix = "@Group #", suffix = " Order";
        if (marker == null || !marker.StartsWith(prefix, StringComparison.Ordinal) || !marker.EndsWith(suffix, StringComparison.Ordinal) ||
            !int.TryParse(marker.AsSpan(prefix.Length, marker.Length - prefix.Length - suffix.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out int number) || number < 1) return null;
        // A record that is not read in full can still name a formula. In one that is, a group's own name can hold these words.
        var known = NativeGroupCondition.Read(r, number - 1);
        bool hasFormula = known == null ? r.Data.AsSpan().IndexOf("@Group Sort Order Formula"u8) >= 0 : known.SortFormulaSlot != null;
        int order = r.Data[direction] == r.Data[direction + 1] ? r.Data[direction] : -1;
        bool ordinary = r.Schema == 0x700 && n == 0;
        return new(number - 1, field, order, start + direction, hasFormula, ordinary, r.Data[direction - 1], dateType)
            { OthersName = others, Rank = (n, discard, gathered), Known = known != null, SortFormulaSlot = known == null ? SortFormulaSlot(r) : known.SortFormulaSlot,
                CaptionSlot = CaptionSlot(r, cursor) };
    }

    // The first reference after the group order options can point to a generated caption.
    // Two empty references follow it before the switch that enables the custom group name.
    private static int? CaptionSlot(TslvRecord r, int at)
    {
        if (r.Schema != 0x700 || at > r.Data.Length - 15 || r.Data[at] != 1 ||
            r.Data.AsSpan(at + 3, 12) is not [255, 255, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]) return null;
        at += 15;
        if (NativeSummaryDefinition.ReadReference(r.Data, ref at) is not { Name: "@GroupNameFormula", Pool: 1 } formula ||
            at > r.Data.Length - 2 || r.ReadInt16BE(at) != 0) return null;
        at += 2;
        for (int i = 0; i < 2; i++)
            if (NativeSummaryDefinition.ReadReference(r.Data, ref at) is not { Name.Length: 0, Slot: ushort.MaxValue }) return null;
        return at < r.Data.Length && r.Data[at] == 1 ? formula.Slot : null;
    }

    private static string? CaptionField(ReportDefinitionPart part, int slot)
    {
        if (part.Formulas.ElementAtOrDefault(slot) is not
            { Name: "GroupNameFormula", Purpose: 9, ResultCode: 11, Basic: false, Dependencies: [var source] } formula ||
            part.DatabaseFields.FindDeclared(source.Name) is not { NativeType.Type: 11 } column ||
            source.Entry is not [.., 0, var high, var low] || (high << 8 | low) != column.Slot ||
            formula.Text != $"ToText ({{{source.Name}}})") return null;
        return column.Source;
    }

    /// <summary>How a value of the group's field is written in a condition. Null for a date, a time or a Boolean:
    /// no stored report shows how a specified order keeps them.</summary>
    internal static NamedGroupConditions.ValueKind? Kind(ReportDefinitionPart part, string field) =>
        field.StartsWith('@') ? RunningTotalFormulas.Named(part).GetValueOrDefault(field[1..]) is { } formula ? NamedGroupConditions.Kind(formula.ResultCode) : null
            : part.DatabaseFields.FindDeclared(field)?.NativeType is { } type ? NamedGroupConditions.Kind(type.Type) : null;

    private static GroupOrderDetails DescribeNamed(ReportDefinitionPart part, string field, string others, string othersName,
        List<(string Name, string Condition)> groups)
    {
        var kind = Kind(part, field);
        return new()
        {
            Named = groups.Select(g => NamedGroupConditions.Describe(g.Name, g.Condition, field, kind)).ToArray(),
            Conditions = groups.Select(g => g.Condition).ToArray(), Others = others, OthersName = othersName
        };
    }

    // The condition when every record that another order changes is as RptStudio writes it.
    private static NativeGroupCondition? OrderRecord(ReportDefinitionPart part, Condition stored, int level)
    {
        if (NativeGroupCondition.Read(part.Records[stored.Record], level) is not { Pool: 0 or 1 } condition ||
            condition.HasNamedGroups != (condition.Direction == 3) || condition.HasNamedGroups != (stored.Named != null) || stored.Order is < 0 or > 3 ||
            part.Formulas.ElementAtOrDefault(condition.OrderSlot) is not { Purpose: 5 } order || order.Name != NativeGroupRecords.OrderName(level)) return null;
        // Another order removes the formula, which renumbers the ones after it.
        return condition.SortFormulaSlot is int slot && (SortFormula(part, slot) == null ||
            NativeFieldPool.Locate(part.Payload, part.Records)?.Consistent(NativeFieldPool.Formula) != true) ? null : condition;
    }

    private static NativeFormula? SortFormula(ReportDefinitionPart part, int slot) => part.Formulas.ElementAtOrDefault(slot) is
        { Purpose: NativeGroupCondition.SortFormulaPurpose, Name: NativeGroupCondition.SortFormulaName } formula ? formula : null;

    private static int? SortFormulaSlot(TslvRecord r)
    {
        int name = r.Data.AsSpan().IndexOf("@Group Sort Order Formula\0"u8), at = name + "@Group Sort Order Formula\0"u8.Length + 1;
        return name >= 0 && at + 2 <= r.Data.Length ? r.ReadInt16BE(at) & 0xffff : null;
    }

    private static GroupOrderDetails? OrderFormula(ReportDefinitionPart part, Condition? stored) =>
        stored is { Record: >= 0, SortFormulaSlot: int slot } && SortFormula(part, slot) is { } formula ? new() { Formula = formula.Text, Syntax = formula.Syntax } : null;

    private static string? ReadString(TslvRecord r, ref int cursor)
    {
        if (cursor > r.Data.Length - 4) return null;
        int length = r.ReadInt32BE(cursor);
        if (length < 1 || length > r.Data.Length - cursor - 4 || r.Data[cursor + 3 + length] != 0) return null;
        string? value = r.ReadMutf8String(cursor, out int consumed);
        cursor += consumed;
        return value;
    }
}
