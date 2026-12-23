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
}

internal sealed record NativeGroupOrder(int ConditionOffset, int? SortOffset)
{
    private sealed record Condition(int Level, string Field, int Order, int Offset, bool HasFormula, bool Ordinary, byte Interval, byte? DateType);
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
                bool reportGroup = i + 2 < part.Records.Count && part.Records[i + 1].Tag == 230 && part.Records[i + 2].Tag == 137;
                if (ReadCondition(r, field, cursor, start, reportGroup ? part.DatabaseFields.FindDeclared(field) : null) is { } group)
                    conditions.Add(group);
            }
            if (r.Tag == 41)
            {
                if (cursor + 4 > r.Data.Length)
                {
                    unidentifiedSort = true;
                    continue;
                }
                int kind = r.Data[cursor], order = r.Data[cursor + 3];
                if (kind == 2) continue; // A summary sort ranks a group by a measure.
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
            bool formula = c?.HasFormula == true || group.SortOrderFormula != null;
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
            return new LayoutGroup(id, field, order, writable, headers[group.Level].FirstOrDefault(-1))
            {
                CanAddSummary = canPlace, Level = group.Level, SharesLabel = labels[group.Level].Shared,
                PrintedInterval = interval == null && group.Condition != GroupCondition.EachValue ? group.Condition.ToString() : null,
                Interval = interval, CanEditInterval = canEditInterval, Intervals = canEditInterval ? intervals : null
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
        if (ReadString(r, ref cursor) == null || cursor + 4 > r.Data.Length) return null;
        int n = r.ReadInt16BE(cursor); // Top/bottom N, zero on an ordinary group
        cursor += 4;
        if (ReadString(r, ref cursor) == null || ReadString(r, ref cursor) == null) return null;
        cursor += 3;
        string? marker = ReadString(r, ref cursor);
        const string prefix = "@Group #", suffix = " Order";
        if (marker == null || !marker.StartsWith(prefix, StringComparison.Ordinal) || !marker.EndsWith(suffix, StringComparison.Ordinal) ||
            !int.TryParse(marker.AsSpan(prefix.Length, marker.Length - prefix.Length - suffix.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out int number) || number < 1) return null;
        bool hasFormula = r.Data.AsSpan().IndexOf("@Group Sort Order Formula"u8) >= 0;
        int order = r.Data[direction] == r.Data[direction + 1] ? r.Data[direction] : -1;
        bool ordinary = r.Schema == 0x700 && n == 0;
        return new(number - 1, field, order, start + direction, hasFormula, ordinary, r.Data[direction - 1], dateType);
    }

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
