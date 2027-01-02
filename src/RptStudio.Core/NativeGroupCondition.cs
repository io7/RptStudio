using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

/// <summary>
/// The condition of a report group (tag 229) with the fields that its order changes. A specified order
/// stores direction 3, a word that says named groups follow, and between tags 229 and 230 one tag 231 with the choice
/// for the other records and the number of groups, a tag 233 with name and condition for each group, and an empty
/// tag 232. An order by formula names its formula in the last field reference and keeps the direction stored before.
/// </summary>
internal sealed record NativeGroupCondition(TslvRecord Record, string Field, byte Pool, int Slot, int OrderSlot, int? SortFormulaSlot)
{
    internal const string SortFormulaName = "Group Sort Order Formula";
    internal const byte SortFormulaPurpose = 16;
    private int DirectionAt { get; init; }
    private int OthersAt { get; init; }
    private int OthersEnd { get; init; }
    private int NamedAt { get; init; }
    private int SortAt { get; init; }
    private int SortEnd { get; init; }
    // The choices as SAP's report model numbers them. No stored report was found with Discard, so it is only read.
    private static readonly string[] Choices = ["Together", "Discard", "Separate"];

    internal byte Interval => Record.Data[DirectionAt - 1];
    internal byte Direction => Record.Data[DirectionAt];
    internal bool HasNamedGroups => Record.Data[NamedAt + 1] == 1;
    internal int RankCountAt => OthersEnd;

    /// <summary>Null when any part of the record differs from the layout above.</summary>
    internal static NativeGroupCondition? Read(TslvRecord record, int level, int expectedRankCount = 0, bool namedCaption = false)
    {
        var data = record.Data;
        int at = 0;
        if (record.Schema != 0x700 || Reference() is not var (field, pool, slot) || field.Length == 0) return null;
        int direction = at + 1;
        at += 3;
        if (expectedRankCount > 0 && (at > data.Length || data[direction] != data[direction + 1])) return null;
        int others = at;
        if (Text() is not { Length: > 0 }) return null;
        int othersEnd = at;
        if (Word() != expectedRankCount) return null;
        int discard = Word();
        if (discard < 0 || expectedRankCount > 0 && discard > 1 || Text() == null) return null;
        // Older reports name the group's caption "Group #1" alone.
        if (Reference() is not (var name, 4, var captionSlot) || expectedRankCount > 0 && captionSlot != level ||
            name != NativeGroupRecords.GroupName(level) && name + " Name" != NativeGroupRecords.GroupName(level) ||
            Reference() is not (var order, 1, var orderSlot) || order != "@" + NativeGroupRecords.OrderName(level)) return null;
        if (Word() != ushort.MaxValue || Word() != 0 || Word() != 0) return null;
        int named = at;
        if (Word() is not (0 or 1) || Word() != 0 || Word() != 0) return null;
        if (namedCaption)
        {
            // The rank editor has verified the generated caption and its field reference.
            // It changes only the count, before the caption. Leave all caption options intact.
            if (expectedRankCount <= 0 || Reference() is not ("@GroupNameFormula", 1, _)) return null;
        }
        else if (!None()) return null;
        if (Word() != 0 || !None() || !None()) return null;
        if (namedCaption && (at >= data.Length || data[at] != 1)) return null;
        // The older caption layout ends with the enabled flag, eight reserved bytes,
        // a set option and ten reserved bytes. There is no order formula slot.
        if (namedCaption && data.Length - at == 21)
        {
            if (data.AsSpan(at + 1, 8).IndexOfAnyExcept((byte)0) >= 0 || BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at + 9)) != 1 ||
                data.AsSpan(at + 11).IndexOfAnyExcept((byte)0) >= 0) return null;
            return new(record, field, pool, slot, orderSlot, null)
                { DirectionAt = direction, OthersAt = others, OthersEnd = othersEnd, NamedAt = named };
        }
        at += 9;
        if (Word() != 0 || Word() != 0 || !None() || Word() != 0) return null;
        int sort = at;
        if (Reference() is not var (formula, formulaPool, formulaSlot)) return null;
        bool sorted = formula == "@" + SortFormulaName && formulaPool == 1;
        if (!sorted && (formula.Length > 0 || formulaSlot != ushort.MaxValue)) return null;
        // Thirteen bytes, the last of them the direction again, or one word in some reports of Crystal 14.
        if (data.Length - at is not (13 or 2)) return null;
        return new(record, field, pool, slot, orderSlot, sorted ? formulaSlot : null)
            { DirectionAt = direction, OthersAt = others, OthersEnd = othersEnd, NamedAt = named, SortAt = sort, SortEnd = at };

        int Word()
        {
            if (at > data.Length - 2) { at = data.Length; return -1; }
            at += 2;
            return BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at - 2));
        }
        string? Text()
        {
            if (at > data.Length - 4) return null;
            int size = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at));
            if (size < 1 || size > data.Length - at - 4 || data[at + 3 + size] != 0) return null;
            string? text = record.ReadMutf8String(at, out int used);
            at += used;
            return text;
        }
        (string Name, byte Pool, int Slot)? Reference()
        {
            if (Text() is not { } text || at > data.Length - 3 || data[at] >= 0x80) return null;
            byte pool = data[at++];
            return (text, pool, Word());
        }
        bool None() => Reference() is ("", _, ushort.MaxValue);
    }

    /// <summary>The record with another direction, a name for the other records, named groups or not, and a formula for the order or none.</summary>
    internal byte[] Write(byte direction, string? othersName, bool named, int? sortFormulaSlot)
    {
        var data = (byte[])Record.Data.Clone();
        data[DirectionAt] = data[DirectionAt + 1] = direction;
        data[NamedAt + 1] = (byte)(named ? 1 : 0);
        if (data.Length - SortEnd == 13) data[^1] = direction;
        byte[] others = othersName == null ? data[OthersAt..OthersEnd] : FormulaString.Native(othersName);
        byte[] sort = sortFormulaSlot is int slot ? [..String("@" + SortFormulaName), NativeFieldPool.Formula.Pool, ..UInt16(slot)] :
            [..String(""), 0, ..UInt16(ushort.MaxValue)];
        return Frame(229, [..data[..OthersAt], ..others, ..data[OthersEnd..SortAt], ..sort, ..data[SortEnd..]]);
    }

    internal static byte[] WriteNamed(string others, IReadOnlyList<(string Name, string Condition)> groups) =>
        [..Frame(231, [(byte)Array.IndexOf(Choices, others), ..UInt16(groups.Count)]),
            ..groups.SelectMany(g => Frame(233, [..FormulaString.Native(g.Name), ..FormulaString.Native(g.Condition)])), ..Frame(232, [])];

    /// <summary>A report group on this field has named groups, whose conditions compare it.</summary>
    internal static bool Compares(List<TslvRecord> records, string field)
    {
        for (int i = 0; i < records.Count; i++)
            if (records[i].Tag == 229 && NamedRecords(records, i, out _, out _) != 0 && records[i].Data.Length > 4 &&
                field.Equals(records[i].ReadMutf8String(0, out _), StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>The number of records of the named groups after a condition, 0 when none follow and -1 when they cannot be read.</summary>
    internal static int NamedRecords(List<TslvRecord> records, int start, out string others, out List<(string Name, string Condition)> groups)
    {
        others = "";
        groups = [];
        int at = start + 1;
        if (at >= records.Count || records[at].Tag != 231) return 0;
        if (records[at] is not { Schema: 0x700, Data: [var choice, var high, var low] } || choice >= Choices.Length) return -1;
        others = Choices[choice];
        for (int left = high << 8 | low; left > 0; left--)
        {
            if (++at >= records.Count || records[at] is not { Tag: 233, Schema: 0x700 } group || group.ReadMutf8String(0, out int used) is not { } name ||
                used >= group.Data.Length || group.ReadMutf8String(used, out int text) is not { } condition || used + text != group.Data.Length) return -1;
            groups.Add((name, condition));
        }
        return ++at < records.Count && records[at].Tag == 232 ? at - start : -1;
    }

    /// <summary>
    /// The text of the generated order formula: a rank below zero for each named group in its order, then 0 for the
    /// other records together or 2 for a group of its own. The first condition that is true decides.
    /// </summary>
    internal static string OrderText(string field, string others, IReadOnlyList<string> conditions)
    {
        int rest = others == "Together" ? 0 : 2;
        return $"if IsNull ({{{field}}})\r\nthen {rest}\r\n" +
            string.Concat(conditions.Select((c, i) => $"else if {c}\r\nthen -{conditions.Count + 1 - i}\r\n")) + $"else {rest}";
    }
}
