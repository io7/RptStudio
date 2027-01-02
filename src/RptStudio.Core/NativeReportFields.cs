using System.Buffers.Binary;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

public sealed record ReportFieldChoice(string Kind, string Source);

// Each kind has its own zero-based slot sequence in the report's field manager.
// A placement names the field and carries that slot twice. It adds no definition.
internal sealed class NativeReportFields
{
    private sealed record Entry(ReportFieldChoice Choice, byte Pool, int Slot, byte? ScalarType, bool Range);
    private readonly Dictionary<string, Entry> fields = new(StringComparer.OrdinalIgnoreCase);
    // The conditions of formats and running totals. No list offers them. An earlier version did, so a subreport link can name one.
    private Entry[] conditions = [];
    // Every declared special field that RptStudio knows by its code, also one that this report does not offer.
    private readonly Dictionary<int, string> specialNames = [];
    private readonly Dictionary<(byte Pool, int Slot), byte> gridTypes = [];
    private readonly Dictionary<int, NativeCrossTabSummary> gridSummaries = [];
    private readonly Dictionary<int, string> summarySources = [];
    private readonly Dictionary<int, string> mapValues = [];
    internal string? MapValue(ControlRecord map) => mapValues.GetValueOrDefault(map.Start);
    private readonly Dictionary<int, string?> nestedCharts = [];
    internal ChartDefinition? Chart(ControlRecord control) =>
        control.Chart is { } chart && nestedCharts.TryGetValue(control.Start, out var field)
            ? chart with { NestedSeries = true, NestedSumField = field } : control.Chart;
    private readonly Dictionary<int, PrintedSummary> printedSummaries = [];
    private readonly Dictionary<int, byte> summaryTypes = [];
    internal byte? SummaryType(int slot) => summaryTypes.TryGetValue(slot, out var type) ? type : null;
    internal string? SummarySource(int slot) => summarySources.GetValueOrDefault(slot);
    // Summaries the converter cannot compute, or computes from the caption alone, which printing replaces.
    internal PrintedSummary? PrintedStatistic(int slot) => printedSummaries.GetValueOrDefault(slot);

    // Only placed summaries enter printedSummaries. A deleted placement no longer needs the name.
    internal string? ConflictingRankedFormula(string name)
    {
        string printed = NativeCrossTabLayout.PrintName(name);
        foreach (var summary in printedSummaries.Values)
            if (summary is { Operation: >= 13 and <= 18, Problem: null, Source: ['@', ..] } &&
                NativeCrossTabLayout.PrintName(summary.Source[1..]).Equals(printed, StringComparison.OrdinalIgnoreCase))
                return summary.Source;
        return null;
    }

    internal NativeCrossTabSummary? GridSummary((byte Pool, int Slot)? field) =>
        field is { Pool: 2 } key ? gridSummaries.GetValueOrDefault(key.Slot, NativeCrossTabSummary.Missing) : null;
    internal byte? GridType((byte Pool, int Slot)? field) =>
        field is { } key && gridTypes.TryGetValue(key, out byte type) ? type : null;
    internal SpecialFieldFunction? SpecialFunction(int? slot, string? source) =>
        slot != null && source != null && specialNames.TryGetValue(slot.Value, out string? name) &&
        name.Equals(source, StringComparison.OrdinalIgnoreCase) ? SpecialFieldFunction.Find(name) : null;

    public ReportFieldChoice[] Choices => fields.Values.Select(f => f.Choice)
        .OrderBy(f => f.Kind, StringComparer.Ordinal).ThenBy(f => f.Source, StringComparer.OrdinalIgnoreCase).ToArray();
    // A name alone is ambiguous. Require both copies of the placement's slot
    // to agree with the field manager before restoring a missing reference.
    internal bool IsRunningTotal(string source, int slot) =>
        fields.TryGetValue(source, out var field) && field.Pool == 9 && field.Slot == slot;

    internal IEnumerable<SubreportLinkField> LinkSources => fields.Values.Where(f => f.ScalarType.HasValue)
        .Select(LinkField);

    /// <summary>The conditions, which a stored link can name. Several can have the same name, so the slot tells which one it is.</summary>
    internal IEnumerable<SubreportLinkField> LinkedConditions => conditions.Where(f => f.ScalarType.HasValue).Select(LinkField);

    private static SubreportLinkField LinkField(Entry f) => new(f.Choice.Source, f.ScalarType!.Value) { Pool = f.Pool, Slot = f.Slot, Range = f.Range };

    public (NativeDatabaseFields.Field Field, byte Pool) Resolve(string kind, string? source)
    {
        if (source == null || !fields.TryGetValue(source, out var entry) || entry.Choice.Kind != kind)
            throw new ArgumentException(kind == "Special" && WithoutExample.FirstOrDefault(n => n.Equals(source, StringComparison.OrdinalIgnoreCase)) is { } name
                ? $"RptStudio cannot place {name}: no report is known that shows how Crystal stores it."
                : "Choose a report field from the current report.");
        return (new(entry.Choice.Source, entry.Slot), entry.Pool);
    }

    // Crystal has these too. A placement stores a name and a form that no known report shows.
    private static readonly string[] WithoutExample = ["Group Selection Formula", "Template Field"];

    // Why a section cannot hold this special field, for a field object and for a field in a text.
    internal static string? PlaceRefusal(ReportLayout layout, string scope, string? section, string source) => source switch
    {
        // Printing numbers records only beside the rows: in Details and the main report's group headers.
        "Record Number" when section != "Details" && !(scope.Length == 0 && section?.StartsWith("Group header ", StringComparison.Ordinal) == true) =>
            "Place Record Number in a Details section or a main report group header.",
        // Only these sections belong to one group. The number of a page's or the report's group has no example.
        "Group Number" when section?.StartsWith("Group ", StringComparison.Ordinal) != true && !(section == "Details" && layout.Groups.Count > 0) =>
            "Place Group Number in a group header, a group footer or the Details section of a grouped report.",
        _ => null
    };

    // A grouped map names the geographic database field in 281. Its value in 287 references the
    // summary pool, and the group's ordinary Sum names its input field. A caption alone can be stale.
    private static string? ReadMapValue(ReportDefinitionPart part, ControlRecord map, TslvRecord[] summaries, ReportDefinition report)
    {
        var records = part.Records.GetRange(map.Start + 2, map.End - map.Start - 2);
        if (records.Where(r => r.Tag is 281 or 284 or 287 or 288 or 285).ToArray() is not
            [{ Schema: 0x700, Tag: 281 } geographic, { Schema: 0x700, Tag: 284, Data: [0, var group, 1, _, _] },
             { Schema: 0x700, Tag: 287, Data: [0, var owner, 0, 0, 0, 1, ..] } stored, { Tag: 288 }, { Tag: 285 }] ||
            owner != group || report.Groups.Where(g => g.Level == group).Take(2).ToArray() is not [var level])
            return null;
        int at = 0;
        if (NativeSummaryDefinition.ReadReference(geographic.Data, ref at) is not { Pool: 0 } field ||
            at != geographic.Data.Length || part.DatabaseFields.FindDeclared(field.Name)?.Slot != field.Slot ||
            field.Name != (level.TableName.Length > 0 ? level.TableName + "." + level.FieldName : level.FieldName))
            return null;

        at = 6;
        if (NativeSummaryDefinition.ReadReference(stored.Data, ref at) is not { Pool: 2 } value ||
            stored.Data.AsSpan(at) is not [0, 0, 0, 1] || value.Slot >= summaries.Length ||
            summaries[value.Slot] is not { Schema: 0x700 } entry ||
            !NativeDatabaseFields.Nested(entry.Data, 126, out var body) ||
            entry.Data.AsSpan(8 + body.Length) is not [0, 1, 0, var number] || number != group + 1 ||
            SumSource(part, value, body) == null)
            return null;
        return value.Name;
    }

    private static string? SumSource(ReportDefinitionPart part, NativeSummaryDefinition.Reference value, byte[] body)
    {
        if (NativeSummaryDefinition.Read(body) is not { Name.Length: 0, Operation: 0, Parameter: 0, ShareOf: null, GridShare: 0,
                Hierarchical: false, Summarized.Pool: 0, Secondary: { Name.Length: 0, Pool: 0, Slot: ushort.MaxValue } } sum ||
            part.DatabaseFields.FindDeclared(sum.Summarized.Name) is not { NativeType.Type: <= 7 } source ||
            source.Slot != sum.Summarized.Slot || value.Name != "Sum of " + source.Source)
            return null;
        return source.Source;
    }

    // A group chart can draw one series for each subgroup. Check the group of the
    // referenced summary itself, since its caption can be identical at every level.
    private static bool NestedSeries(ReportDefinitionPart part, ControlRecord chart, TslvRecord[] summaries,
        ReportDefinition report, out string? sumField)
    {
        sumField = null;
        if (chart.Chart?.ReportGroupIndex is not { } outer) return false;
        var records = part.Records.GetRange(chart.Start + 2, chart.End - chart.Start - 2);
        foreach (var record in records)
        {
            int at = 6;
            if (record is not { Tag: 287, Schema: 0x700, Data: [_, _, 0, 0, 0, 1, ..] } ||
                NativeSummaryDefinition.ReadReference(record.Data, ref at) is not { Pool: 2 } reference ||
                reference.Slot >= summaries.Length || record.Data.Length != at + 4 ||
                summaries[reference.Slot] is not { Schema: 0x700 } summary ||
                !NativeDatabaseFields.Nested(summary.Data, 126, out var body) ||
                summary.Data.AsSpan(8 + body.Length) is not [0, 1, var high, var low]) continue;
            int level = (high << 8) | low;
            if (level <= outer + 1 || level > report.Groups.Count || record.ReadInt32BE(at) != level) continue;

            // Keep detecting nested charts for warnings even when the series cannot be drawn.
            // Group indices start at zero, but both the series and summary store one-based levels.
            if (chart.Chart is { StyleCode: 0, Subtype: 0, ReportGroupIndex: 0 } && level == 2 &&
                report.Groups is [{ Level: 0 }, { Level: 1, Condition: GroupCondition.Monthly }, ..] &&
                records.Where(r => r.Tag is 284 or 287 or 288 or 285 or 229 or 127).ToArray() is
                    [{ Tag: 284, Schema: 0x700, Data: [0, 0, 1, 0, _] }, { Tag: 287, Data: [0, 0, ..] }, { Tag: 288 }, { Tag: 285 }] &&
                SumSource(part, reference, body) is { } source && PrintedSummary.PrintReads(source))
                sumField = source;
            return true;
        }
        return false;
    }

    public static NativeReportFields Read(ReportDefinitionPart part, ReportDefinition report)
    {
        var result = new NativeReportFields();
        var records = part.Records;
        int start = records.FindIndex(r => r.Tag == 111);
        if (start < 0 || records.Count(r => r.Tag == 111) != 1 || records.Count(r => r.Tag == 112) != 1) return result;
        int end = records.FindIndex(start + 1, r => r.Tag == 112);
        var head = records[start];
        if (end < 0 || head.Schema != 0x700 || part.Payload[head.StreamOffset] != 0xf8 ||
            !NativeDatabaseFields.Nested(head.Data, 110, out var census) || census.Length != 20) return result;
        var pools = records.GetRange(start + 1, end - start - 1).ToLookup(r => r.Tag);
        var formulas = report.Fields.OfType<FormulaField>().Select(f => f.Name.TrimStart('@')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var parameters = report.Fields.OfType<ParameterField>().Where(f => !f.AllowMultipleValues)
            .Select(f => f.Name.TrimStart('?')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var totals = report.Fields.OfType<RunningTotalField>().Select(f => f.Name.TrimStart('#')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var levels = report.Groups.Select(g => g.Level).ToHashSet();
        var candidates = new List<Entry>();
        // For ordinary summaries the parser keeps only the column name. Resolve
        // the table through the placement's pool-2 slot and the input's pool-0 slot.
        var summaries = pools[127].ToArray();
        if (summaries.Length > 0 && summaries.Length == BinaryPrimitives.ReadUInt16BigEndian(census.AsSpan(8)))
        {
            foreach (var chart in part.Controls.Where(c => c.Chart?.ReportGroupIndex != null))
                if (NestedSeries(part, chart, summaries, report, out var field)) result.nestedCharts.Add(chart.Start, field);
            foreach (var map in part.Controls.Where(c => c.Kind == "Map"))
                if (ReadMapValue(part, map, summaries, report) is { } value)
                    result.mapValues.Add(map.Start, value);
            foreach (int slot in part.Controls.Select(c => c.SummarySlot).OfType<int>().Distinct())
            {
                if (slot >= summaries.Length || summaries[slot].Schema != 0x700) continue;
                if (FieldType(summaries[slot], 126) is byte type) result.summaryTypes.Add(slot, type);
                if (!NativeDatabaseFields.Nested(summaries[slot].Data, 126, out var body) || NativeSummaryDefinition.Read(body) is not { } summary) continue;
                var field = Declared(summary.Summarized);
                if (field != null) result.summarySources.Add(slot, field.Source);
                if (Printed(summary, field) is { } printed)
                    result.printedSummaries.Add(slot, printed with
                    {
                        Source = field?.Source ?? (IsFormula(summary.Summarized) ? "@" + summary.Summarized.Name.TrimStart('@') : null),
                        // The entry ends in Int16 1 and the number of the group.
                        Owner = summaries[slot].Data is [.., 0, 1, var high, var low] ? high << 8 | low : null
                    });
            }
        }
        if (part.Controls.Any(c => c.GridField.HasValue))
        {
            ReadGridTypes(127, 8, 2, 126); // Summary value
            ReadGridTypes(121, 10, 4, null); // Row or column group name
        }
        // The conditions of formats and running totals, and formulas that Crystal keeps for itself, are in this list too.
        bool Condition(int slot) => part.Formulas.ElementAtOrDefault(slot) is { Purpose: not 0 };
        ReadPool(119, 4, 1, "Formula", (r, slot) => Condition(slot) ? Named(r, 118, formulas, "@") : null);
        var conditions = candidates.ToArray();
        candidates.Clear();
        ReadPool(119, 4, 1, "Formula", (r, slot) => Condition(slot) ? null : Named(r, 118, formulas, "@"));
        ReadPool(120, 6, 3, "Special", (r, slot) =>
        {
            if (Special(r) is not { } name) return null;
            result.specialNames.Add(slot, name);
            return part.Scope.Length == 0 || !MainReportOnly.Contains(name) ? name : null;
        });
        ReadPool(121, 10, 4, "Group name", (r, _) => GroupName(r, levels));
        ReadPool(122, 12, 5, "Parameter", (r, _) => Named(r, null, parameters, "?"));
        ReadPool(128, 14, 9, "Running total", (r, _) => Named(r, 126, totals, "#"));
        foreach (var group in candidates.GroupBy(e => e.Choice.Source, StringComparer.OrdinalIgnoreCase))
            if (group.Count() == 1) result.fields.Add(group.Key, group.First());
        result.conditions = conditions;
        return result;

        NativeDatabaseFields.Field? Declared(NativeSummaryDefinition.Reference reference) =>
            reference.Pool == 0 && part.DatabaseFields.FindDeclared(reference.Name) is { } found && found.Slot == reference.Slot ? found : null;

        // Print finds a formula by its name. The stored slot must hold that formula.
        bool IsFormula(NativeSummaryDefinition.Reference reference) => reference.Pool == 1 &&
            pools[119].ElementAtOrDefault(reference.Slot) is { } entry &&
            string.Equals(Named(entry, 118, formulas, "@"), "@" + reference.Name.TrimStart('@'), StringComparison.OrdinalIgnoreCase);

        // The population statistics and, for a number with a usable rank or percentile, the median, percentile, mode
        // and ranked values. The caption of a percentage leaves out the group it divides by, and a two-field
        // summary has no counterpart in the converter.
        PrintedSummary? Printed(NativeSummaryDefinition summary, NativeDatabaseFields.Field? field)
        {
            if (field == null && !IsFormula(summary.Summarized) && (summary.ShareOf != null || summary.Operation is 10 or 11 or 12))
                return new(summary.Operation, Problem: "RptStudio cannot find the field that it is stored for.");
            if (summary.ShareOf != null && summary.Hierarchical)
                return new(summary.Operation, Problem: "RptStudio does not calculate a percentage of a hierarchical summary.");
            if (summary.Hierarchical && summary.Operation is 7 or 8 or >= 10 and <= 18)
                return new(summary.Operation, Problem: "RptStudio does not calculate this statistic for hierarchical groups.");
            if (summary.Operation is 10 or 11 or 12)
            {
                if (summary.ShareOf != null) return new(summary.Operation, Problem: "RptStudio does not calculate a percentage of a summary of two fields.");
                return field is { NativeType.Type: <= 7 } && Declared(summary.Secondary) is { NativeType.Type: <= 7 } second
                    ? new(summary.Operation, Second: second.Source)
                    : new(summary.Operation, Problem: "RptStudio calculates it only from two number fields of the database.");
            }
            bool ranked = CrossTabCalculation.Find(summary.Operation) is { Code: >= 13 } calculation && field is { NativeType.Type: <= 7 } &&
                CrossTabStatistics.Supports(new("", calculation.Function) { Parameter = summary.Parameter });
            if (summary.ShareOf is int share)
                return summary.Operation is <= 6 or 9 || summary.Operation is 7 or 8 && field != null || ranked
                    ? new(summary.Operation, summary.Parameter, share)
                    : new(summary.Operation, Problem: "RptStudio calculates its percentage only from a number field of the database.");
            if (summary.Operation is 7 or 8 or >= 13 and <= 18 && summary.Summarized.Pool == 1)
            {
                if (!IsFormula(summary.Summarized))
                    return new(summary.Operation, Problem: "RptStudio cannot find the formula that it is stored for.");
                if (FormulaType(pools[119].ElementAt(summary.Summarized.Slot)) is not (6 or 7))
                    return new(summary.Operation, Problem: "RptStudio needs a numeric formula for this summary.");
                return CrossTabCalculation.Find(summary.Operation) is { } statistic &&
                    CrossTabStatistics.Supports(new("", statistic.Function) { Parameter = summary.Parameter })
                    ? new(summary.Operation, summary.Parameter)
                    : new(summary.Operation, Problem: "The stored rank or percentile is invalid.");
            }
            return field != null && (summary.Operation is 7 or 8 || ranked) ? new(summary.Operation, summary.Parameter) : null;
        }

        void ReadGridTypes(int tag, int countAt, byte pool, int? parentTag)
        {
            var entries = pools[tag].ToArray();
            if (entries.Length != BinaryPrimitives.ReadUInt16BigEndian(census.AsSpan(countAt))) return;
            for (int i = 0; i < entries.Length; i++)
                if (entries[i].Schema == 0x700 && FieldType(entries[i], parentTag) is byte type)
                {
                    result.gridTypes.Add((pool, i), type);
                    if (pool == 2 && NativeCrossTabSummary.Read(entries[i], part.DatabaseFields, type) is { } summary)
                        result.gridSummaries.Add(i, summary);
                }
        }

        void ReadPool(int tag, int countAt, byte pool, string kind, Func<TslvRecord, int, string?> sourceOf)
        {
            var entries = pools[tag].ToArray();
            if (entries.Length != BinaryPrimitives.ReadUInt16BigEndian(census.AsSpan(countAt))) return;
            for (int i = 0; i < entries.Length; i++)
            {
                var record = entries[i];
                bool supported = record.Schema == 0x700 || tag == 122 && record.Schema == 0x701;
                if (supported && part.Payload[record.StreamOffset] == 0xf8 &&
                    sourceOf(record, i) is { Length: > 0 } source && TextRecord.IsSupported(source))
                {
                    bool links = part.Children.Count > 0 || part.Scope.Length > 0;
                    var parameter = links && tag == 122 ? NativeLinkParameter.Read(record) : null;
                    byte? type = !links ? null : tag == 119 ? FormulaType(record) : parameter?.StoredType;
                    candidates.Add(new(new(kind, source), pool, i, type, parameter is { StoredType: not null, ScalarType: null }));
                }
            }
        }
    }

    private static byte? FormulaType(TslvRecord record)
    {
        byte? type = FieldType(record, 118);
        return type is 6 or 7 or 8 or 9 or 10 or 11 or 15 ? type : null;
    }

    private static byte? FieldType(TslvRecord record, int? parentTag)
    {
        var parent = parentTag is int tag ? record.ParseChildren().FirstOrDefault(r => r.Tag == tag) : record;
        var header = parent?.ParseChildren().FirstOrDefault(r => r.Tag == 113);
        return header != null && header.ReadMutf8String(0, out int used) != null && used < header.Data.Length
            ? header.Data[used] : null;
    }

    private static string? Named(TslvRecord record, int? parentTag, HashSet<string> known, string prefix)
    {
        var parent = parentTag is int tag ? record.ParseChildren().FirstOrDefault(c => c.Tag == tag) : record;
        var name = parent?.ParseChildren().FirstOrDefault(c => c.Tag == 113)?.ReadMutf8String(0, out _)?.TrimStart(prefix[0]);
        return name != null && known.Contains(name) ? prefix + name : null;
    }

    // A subreport has no summary information or path of its own, and printing would give it the whole document's page count.
    private static readonly string[] MainReportOnly = ["Total Page Count", "Report Comments", "File Author", "File Path and Name", "File Creation Date"];

    private static string? Special(TslvRecord record)
    {
        if (!NativeDatabaseFields.Nested(record.Data, 113, out var definition) || record.Data.Length != definition.Length + 9) return null;
        // These identifiers are stored separately from the slot. For example, Page
        // Number is identifier 7 at slot 17 in the public reports.
        // A placement stores the name too, so offer only names seen in reports that Crystal saved.
        return record.Data[^1] switch { 0 => "Print Date", 1 => "Print Time", 2 => "Modification Date", 3 => "Modification Time",
            4 => "Data Date", 5 => "Data Time", 6 => "Record Number", 7 => "Page Number", 8 => "Group Number", 9 => "Total Page Count",
            10 => "Report Title", 11 => "Report Comments", 12 => "Record Selection Formula", 14 => "File Path and Name",
            15 => "File Author", 16 => "File Creation Date", 17 => "Page N of M", _ => null };
    }

    private static string? GroupName(TslvRecord record, HashSet<int> levels)
    {
        if (!NativeDatabaseFields.Nested(record.Data, 113, out var definition) || record.Data.Length != definition.Length + 16) return null;
        var tail = record.Data.AsSpan(definition.Length + 8);
        int level = BinaryPrimitives.ReadUInt16BigEndian(tail[1..]);
        return tail[0] == 0 && tail[3..].SequenceEqual(new byte[] { 0, 0, 0, 1, 0 }) && levels.Contains(level)
            ? NativeGroupRecords.GroupName(level) : null;
    }
}
