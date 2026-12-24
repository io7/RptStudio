using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

/// <summary>
/// The stored top or bottom N of a report group. The parsed model takes the summary that ranks the groups from its
/// caption, which it reads for some functions and for a database field only. The sort (tag 41) also has the slot of the
/// summary, whose definition (tag 127) names the function, the field and the group that it is for.
/// </summary>
/// <param name="Discard">The other groups are left out. Otherwise they print as one group with the name <paramref name="OthersName"/>.</param>
/// <param name="Summary">The definition of the summary, or null when a stored sort cannot be matched to its definition.</param>
internal sealed record GroupRanking(int Count, bool Discard, string OthersName, bool Bottom, NativeSummaryDefinition? Summary)
{
    internal const byte SummarySort = 2;

    /// <summary>A stored sort by a summary: its caption, the slot of its definition and its direction, 1 for the highest first.</summary>
    internal readonly record struct Sort(string Caption, int Slot, int Direction);

    /// <summary>Null for a group whose N has no sort to rank by. Such a group prints as if it had none.</summary>
    /// <param name="level">0 for the outermost group.</param>
    internal static GroupRanking? Read(int count, bool discard, string othersName, int level, IReadOnlyList<Sort> sorts, IReadOnlyList<TslvRecord> summaries)
    {
        bool unknown = false;
        foreach (var sort in sorts)
        {
            // The definition ends in Int16 1 and the number of the group.
            if (sort.Direction is not (0 or 1) || sort.Slot >= summaries.Count || summaries[sort.Slot] is not { Schema: 0x700, Data: [.., 0, 1, var high, var low] } stored ||
                !NativeDatabaseFields.Nested(stored.Data, 126, out var body) || NativeSummaryDefinition.Read(body) is not { Summarized.Name.Length: > 0 } summary ||
                !sort.Caption.Contains(summary.Summarized.Name.TrimStart('@'), StringComparison.OrdinalIgnoreCase)) unknown = true;
            else if ((high << 8 | low) == level + 1) return new(count, discard, othersName, sort.Direction == 0, summary);
        }
        return unknown ? new(count, discard, othersName, false, null) : null;
    }
}
