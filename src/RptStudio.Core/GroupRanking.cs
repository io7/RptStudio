using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

/// <summary>
/// The stored top or bottom N of a report group, or the sort of all its groups by a summary, which has the N 0. The parsed
/// model has none for a sort, and takes the summary that ranks the groups from its caption, which it reads for some functions
/// and for a database field only. The sort (tag 41) also has the slot of the summary, whose definition (tag 127) names the
/// function, the field and the group that it is for.
/// </summary>
/// <param name="Discard">The other groups are left out. Otherwise they print as one group with the name <paramref name="OthersName"/>.</param>
/// <param name="Summary">The definition of the summary that ranks the groups, for <see cref="Origin.Definition"/>.</param>
internal sealed record GroupRanking(int Count, bool Discard, string OthersName, bool Bottom, GroupRanking.Origin Source, NativeSummaryDefinition? Summary = null)
{
    internal enum Origin
    {
        Definition,
        /// <summary>A sort without a definition that can be read. The parser's reading of its caption is all there is.</summary>
        Caption,
        /// <summary>The caption of the sort names another field than its definition.</summary>
        Unclear,
        /// <summary>The N has no sort to rank by, so the group is an ordinary one.</summary>
        None
    }

    internal const byte SummarySort = 2;

    /// <summary>A stored sort by a summary: its caption, the slot of its definition and its direction, 1 for the highest first.</summary>
    internal readonly record struct Sort(string Caption, int Slot, int Direction);

    /// <summary>Null for a group without an N that no sort is for.</summary>
    /// <param name="level">0 for the outermost group.</param>
    internal static GroupRanking? Read(int count, bool discard, string othersName, int level, IReadOnlyList<Sort> sorts, IReadOnlyList<TslvRecord> summaries)
    {
        var source = Origin.None;
        foreach (var sort in sorts)
        {
            // The definition ends in Int16 1 and the number of the group.
            if (sort.Direction is not (0 or 1) || sort.Slot >= summaries.Count || summaries[sort.Slot] is not { Schema: 0x700, Data: [.., 0, 1, var high, var low] } stored ||
                !NativeDatabaseFields.Nested(stored.Data, 126, out var body) || NativeSummaryDefinition.Read(body) is not { Summarized.Name.Length: > 0 } summary)
            {
                source = Origin.Caption;
                continue;
            }
            if ((high << 8 | low) != level + 1) continue;
            // Crystal writes "Sum of @amount" for a formula, which is not "Sum of ledger.amount" or "Sum of @amount paid". It writes
            // "Weighted average of X with Y" for two fields. A report converted from Crystal Reports 8.5 has only the first.
            string name = $@"(?<![\w.@]){Regex.Escape(summary.Summarized.Name)}", other = Regex.Escape(summary.Secondary.Name);
            return Regex.IsMatch(sort.Caption, other.Length == 0 ? $@"{name}\s*$" : $@"{name}[\s,]+(\w+[\s,]+)?{other}\s*$|^[^.@]*{name}\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                ? new(count, discard, othersName, sort.Direction == 0, Origin.Definition, summary) : new(count, discard, othersName, sort.Direction == 0, Origin.Unclear);
        }
        // Without an N, a sort that cannot be read can be for another group.
        return count > 0 ? new(count, discard, othersName, false, source) : null;
    }
}
