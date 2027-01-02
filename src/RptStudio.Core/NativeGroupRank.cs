using System.Buffers.Binary;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

// The N follows the first Others string in tag 229. The direction belongs to the
// summary sort (41), independently of both the group order and any detail sort.
internal sealed record NativeGroupRank(int CountOffset, int DirectionOffset)
{
    // The second count in PageSetup covers just the summary sorts. Splice at the
    // group's position among them, leaving every detail key and both field pools intact.
    internal sealed record SortChange(int CountAt, int SortCountAt, int SortCount, int Start, int End, int Slot, string Field)
    {
        internal byte[] Write(byte[] payload, int count, bool bottom)
        {
            bool remove = count == 0;
            if (remove != (End > Start) || count is < 0 or > short.MaxValue)
                throw new ArgumentException("The requested ranking does not match this group.");
            int total = SortCount + (remove ? -1 : 1);
            return NativeFieldPool.Splice(payload, [
                (CountAt, CountAt + 2, UInt16(count ^ (229 * 0x0101))),
                (SortCountAt, SortCountAt + 2, UInt16(total ^ (102 * 0x0101))),
                (Start, End, remove ? [] : SummarySort(Field, Slot, bottom))]);
        }
    }

    private static byte[] SummarySort(string field, int slot, bool bottom) =>
        NativeFieldPool.Frame(41, 0x701, [.. String(GroupSummaryFunction.Sum.Caption(field, 0)),
            GroupRanking.SummarySort, .. UInt16(slot), (byte)(bottom ? 0 : 1)]);

    internal byte[]? Write(byte[] original, int count, bool bottom)
    {
        ushort word = (ushort)(count ^ (229 * 0x0101));
        byte direction = (byte)(41 ^ (bottom ? 0 : 1));
        if (BinaryPrimitives.ReadUInt16BigEndian(original.AsSpan(CountOffset)) == word && original[DirectionOffset] == direction)
            return null;
        var bytes = (byte[])original.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(CountOffset), word);
        bytes[DirectionOffset] = direction;
        return bytes;
    }

    // The parser pairs summary sorts with positive counts in group order. Printing
    // also resolves each summary slot to its owner. Require both readings to agree
    // across the entire block before making any of its directions writable.
    internal static void Describe(ReportDefinitionPart part, ReportDefinition report, LayoutGroup[] groups, NativeRecordSorts.Block block)
    {
        var records = part.Records;
        // A pending repair would also rewrite unrelated records on the first save.
        if (part.SummaryPool == null || part.HasPendingRepair ||
            !NativeGroupInsertion.ValidAreaPairs(records, groups.Length, records.FindIndex(r => r.Tag == 134)) ||
            NativeFieldPool.Locate(part.Payload, records) is not { } pool ||
            !pool.Consistent(NativeFieldPool.GroupName) || pool.Count(NativeFieldPool.GroupName) != groups.Length ||
            !pool.Consistent(NativeFieldPool.Summary)) return;
        var definitions = pool.Entries(NativeFieldPool.Summary);
        var captions = pool.Entries(NativeFieldPool.GroupName);
        if (definitions.Count != records.Count(r => r.Tag == 127)) return;
        var details = records.GetRange(block.First, block.DetailCount).ToLookup(r => r.ReadMutf8String(0, out _)!, StringComparer.OrdinalIgnoreCase);
        if (details.Any(d => d.Count() != 1)) return;
        var edits = new List<(int Level, NativeGroupRank Rank)>();
        var conditions = new int[groups.Length];
        int at = -1;
        for (int level = 0; level < groups.Length; level++)
        {
            at = records.FindIndex(at + 1, r => r.Tag == 229);
            if (at < 0) return;
            conditions[level] = at;
            var group = groups[level];
            var model = report.Groups[level];
            if (model.SortOrder == GroupSortOrder.OriginalOrder) return;
            if (group.Ranking == null && model.TopN == null) continue;
            var record = records[at];
            if (edits.Count >= block.SummaryCount || group.Level != level || group.HeaderSection < 0 ||
                group.Ranking is not { Count: > 0 and <= short.MaxValue, Source: GroupRanking.Origin.Definition, Summary: { } summary } rank ||
                model.TopN is not { } top || top.Count != rank.Count || top.Bottom != rank.Bottom ||
                top.DiscardOthers != rank.Discard || top.OthersName != rank.OthersName || model.SortOrderFormula != null ||
                at + 2 >= records.Count || records[at + 1].Tag != 230 || records[at + 2].Tag != 137 ||
                !OwnsCaption(captions[level], level) ||
                ReadCondition(part, group, record, rank.Count) is not { } condition ||
                details[group.Field].Any(r => r.Data[^1] != condition.Direction)) return;

            var sort = records[block.First + block.DetailCount + edits.Count];
            int slot = sort.ReadInt16BE(sort.Data.Length - 3);
            if (slot >= definitions.Count || sort.Data[^1] != (rank.Bottom ? 0 : 1) ||
                !Matches(part, top, summary, definitions[slot], level)) return;
            edits.Add((level, new(record.StreamOffset + 8 + condition.RankCountAt, sort.StreamOffset + 8 + sort.Data.Length - 1)));
        }
        if (edits.Count != block.SummaryCount) return;
        foreach (var (level, rank) in edits)
        {
            var group = groups[level];
            groups[level] = group with { EditableRankCount = group.Ranking!.Count };
            part.GroupRanks.Add(group.Id, rank);
        }
        DescribeSortChanges(part, groups, block, definitions, captions, conditions);
    }

    // Editing an existing N needs no new binding. Creating or removing a sort also
    // requires a unique, ordinary Sum and a condition recoverable by clearing N alone.
    private static void DescribeSortChanges(ReportDefinitionPart part, LayoutGroup[] groups, NativeRecordSorts.Block block,
        List<TslvRecord> definitions, List<TslvRecord> captions, int[] conditions)
    {
        var records = part.Records;
        if (definitions.Count == 0 || records.Count(r => r.Tag == 121) != groups.Length ||
            records.Count(r => r.Tag == 230) != groups.Length ||
            conditions.Any(i => i + 2 >= records.Count || records[i + 1].Tag != 230 || records[i + 2].Tag != 137) ||
            groups.Any(g => g.EditableRankCount == null && (!g.CanEditOrder || !g.CanSetOrder)) ||
            groups.DistinctBy(g => g.Field, StringComparer.OrdinalIgnoreCase).Count() != groups.Length) return;

        var sums = new List<(int Level, int Slot, string Field)>();
        for (int slot = 0; slot < definitions.Count; slot++)
        {
            var record = definitions[slot];
            if (record.Data is not [.., 0, 1, var high, var low] || (high << 8 | low) > groups.Length ||
                !NativeDatabaseFields.Nested(record.Data, 126, out var body) ||
                NativeSummaryDefinition.Read(body) is not { } summary) return;
            int level = (high << 8 | low) - 1;
            if (level >= 0 && summary.Operation == GroupSummaryFunction.Sum.Operation)
                sums.Add((level, slot, summary.Summarized.Name));
        }
        if (sums.Count == 0) return;
        var byGroup = sums.ToLookup(s => s.Level);
        var printable = NativeCrossTabLayout.Printable(part).ToDictionary(f => f.Source);
        var numeric = part.SummaryPool!.Sources.Where(s => s.Numeric && !s.RankedOnly).Select(s => s.Source).ToHashSet();
        int nextSort = block.First + block.DetailCount;
        for (int level = 0; level < groups.Length; level++)
        {
            var group = groups[level];
            var sort = records[nextSort];
            bool ranked = group.EditableRankCount != null;
            if (ranked) nextSort++;
            int count = group.EditableRankCount ?? 0;
            if (group.Level != level || group.HeaderSection < 0 || group.CaptionField != null ||
                !ranked && block.SummaryCount == ushort.MaxValue ||
                !printable.ContainsKey(group.Field) || !OwnsCaption(captions[level], level) ||
                ReadCondition(part, group, records[conditions[level]], count) is not { } condition ||
                !NativeGroupRecords.ReversibleCondition(condition, level, count) ||
                byGroup[level].ToArray() is not [var sum] || !numeric.Contains(sum.Field) ||
                !PrintedSummary.PrintReads(sum.Field) || !printable.TryGetValue(sum.Field, out var field)) continue;

            var definition = definitions[sum.Slot];
            if (!part.Payload.AsSpan(definition.StreamOffset, definition.Data.Length + 8)
                .SequenceEqual(NativeGroupRecords.Summary(field, level, GroupSummaryFunction.Sum))) continue;
            int end = sort.StreamOffset;
            if (ranked)
            {
                end = records[nextSort].StreamOffset;
                if (!part.Payload.AsSpan(sort.StreamOffset, end - sort.StreamOffset)
                    .SequenceEqual(SummarySort(sum.Field, sum.Slot, group.Ranking!.Bottom))) continue;
            }
            groups[level] = group with { RankField = ranked ? null : sum.Field, CanRemoveRank = ranked };
            part.GroupRankSorts.Add(group.Id, new(condition.Record.StreamOffset + 8 + condition.RankCountAt,
                block.CountOffset + 2, block.SummaryCount, sort.StreamOffset, end, sum.Slot, sum.Field));
        }
    }

    // The condition references caption slot "level". The caption itself (121) names
    // its owner after the value descriptor (113): kind 0 and the zero-based group.
    private static bool OwnsCaption(TslvRecord caption, int level)
    {
        if (caption.Schema != 0x700 || !NativeDatabaseFields.Nested(caption.Data, 113, out var value)) return false;
        int at = 8 + value.Length;
        return at + 3 <= caption.Data.Length && caption.Data[at] == 0 && caption.ReadInt16BE(at + 1) == level;
    }

    private static NativeGroupCondition? ReadCondition(ReportDefinitionPart part, LayoutGroup group, TslvRecord record, int count)
    {
        if (part.Payload[record.StreamOffset] != 0xf8 ||
            NativeGroupCondition.Read(record, group.Level, count, group.CaptionField != null) is not
                { Pool: 0, Direction: 0 or 1, HasNamedGroups: false, SortFormulaSlot: null } condition ||
            condition.Field != group.Field || !PrintedSummary.PrintReads(group.Field) ||
            part.DatabaseFields.FindDeclared(group.Field) is not { NativeType: { } type } field || field.Slot != condition.Slot ||
            part.Formulas.ElementAtOrDefault(condition.OrderSlot) is not { Purpose: 5, Dependencies: [var dependency] } formula ||
            formula.Name != NativeGroupRecords.OrderName(group.Level) || dependency.Name != group.Field ||
            dependency.Entry is not [.., 0, var high, var low] || (high << 8 | low) != field.Slot) return null;
        var intervals = NativeGroupRecords.IntervalsFor(type.Type);
        if (intervals.Count == 0 ? condition.Interval != 0 : group.Interval == null || !intervals.Contains(group.Interval)) return null;
        return condition;
    }

    private static bool Matches(ReportDefinitionPart part, GroupTopN top, NativeSummaryDefinition summary, TslvRecord definition, int level)
    {
        string name = top.TableName + "." + top.FieldName;
        if (summary.Summarized is not { Pool: 0 } source || source.Name != name || !PrintedSummary.PrintReads(name) ||
            part.DatabaseFields.FindDeclared(name) is not { } field || field.Slot != source.Slot ||
            part.SummaryPool!.Sources.FirstOrDefault(s => s.Source == name) is not { } measure ||
            GroupSummaryFunction.All.FirstOrDefault(f => f.Name == top.Function.ToString()) is not { Argument: null } function ||
            function.Operation != summary.Operation) return false;
        // A stored Sum of a Currency field returns Currency. Validate the existing
        // descriptor separately from the choices for inserting a new summary.
        if (function.Operation == 0 && field.NativeType is { Type: 7, Width: 8, ByteLength: 8 } currency)
        {
            var sum = new NativeSummaryDefinition("", 0, 0, source, new("", 0, ushort.MaxValue));
            var frame = NativeControlWriter.Frame(127, [.. sum.Encode(currency), 0, 1, .. NativeControlWriter.UInt16(level + 1)]);
            return part.Payload.AsSpan(definition.StreamOffset, definition.Data.Length + 8).SequenceEqual(frame);
        }
        if (!function.Takes(measure)) return false;
        // Compare the complete stored definition including result type, unused
        // references and the group number. Only the existing sort will be patched.
        var expected = NativeGroupRecords.Summary(field, level, function);
        return part.Payload.AsSpan(definition.StreamOffset, definition.Data.Length + 8).SequenceEqual(expected);
    }
}
