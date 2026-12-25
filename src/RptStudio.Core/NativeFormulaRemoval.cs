using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

/// <summary>
/// Takes conditions that nothing uses any more out of a design's field list. Every edit that drops one goes through here,
/// because each formula after it moves to another slot. Most references store a name and a slot and are renumbered. A subreport
/// link in the parent design, and some running total conditions, store the slot alone: the formula that they name keeps its
/// slot, and a formula before it is emptied instead of removed, so that it reads nothing.
/// </summary>
internal static class NativeFormulaRemoval
{
    /// <summary><paramref name="payload"/> is the design's payload, or a copy that has lost entries of other pools.</summary>
    internal static byte[] Remove(ReportDefinitionPart part, byte[] payload, IEnumerable<int> candidates, ReportDefinitionPart? root)
    {
        var kind = NativeFieldPool.Formula;
        var stored = NativeFieldPool.Locate(part.Payload, part.Records)!;
        int count = stored.Count(kind);
        var entries = stored.Entries(kind);
        var removed = new HashSet<int>();
        var linked = ReportScripts.LinkedFormulaSlots(part, root);
        var fixedSlots = linked.Concat(NamelessConditions(payload)).ToHashSet();
        // Use the original ordinals until all obsolete records have been removed. A condition may omit the @ of its name.
        IEnumerable<NativeFieldPool.Reference> References(NativeFormula formula) =>
            NativeFieldPool.FindReferences(payload, "@" + formula.Name, kind.Pool, formula.Ordinal)
                .Concat(NativeFieldPool.FindReferences(payload, formula.Name, kind.Pool, formula.Ordinal));
        foreach (int slot in candidates.Distinct().OrderDescending())
        {
            // A slot whose pool entry is not this formula record is left as it is.
            if (slot >= count || slot >= entries.Count || fixedSlots.Contains(slot) ||
                part.Formulas.ElementAtOrDefault(slot) is not { Purpose: 6 or ReportScripts.RunningTotalCondition or NativeGroupCondition.SortFormulaPurpose } formula ||
                entries[slot].StreamOffset != formula.Wrapper.StreamOffset || References(formula).Any()) continue;
            var pool = NativeFieldPool.Locate(payload, TslvReader.ReadAll(payload))!;
            if (!pool.Consistent(kind)) throw new ArgumentException("The report's formula count does not match its formula fields.");
            if (fixedSlots.Any(kept => kept > slot))
            {
                if (formula.Text.Length == 0 && formula.Dependencies.Count == 0) continue;
                using var empty = new MemoryStream();
                formula.Write(empty, part.Payload, "", []);
                payload = pool.Replace(pool.Entries(kind)[slot], empty.ToArray());
                continue;
            }
            payload = pool.Remove(kind, slot);
            removed.Add(slot);
        }
        if (removed.Count == 0) return payload;
        int shift = 0;
        for (int slot = 0; slot < count; slot++)
        {
            if (removed.Contains(slot)) { shift++; continue; }
            if (shift == 0) continue;
            var formula = part.Formulas[slot] ?? throw new ArgumentException("RptStudio cannot renumber a formula in this report.");
            // A placement stores the slot twice, a condition once.
            NativeFieldPool.Renumber(payload, References(formula), slot - shift);
        }
        return payload;
    }

    // The conditions of running totals that are stored without a name to find them by.
    private static IEnumerable<int> NamelessConditions(byte[] payload) =>
        TslvReader.ReadAll(payload).Where(r => r.Tag == 128).SelectMany(NativeRunningTotals.Triggers)
            .Where(t => t is { Name.Length: 0, Pool: 1, Slot: not ushort.MaxValue }).Select(t => t.Slot);
}
