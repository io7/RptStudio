using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

/// <summary>One key of the sort order that the design defines. Kind is Group, Summary (a group's
/// top or bottom N), Database or Formula (record sorts). Direction is null when RptStudio does not
/// recognize the saved value.</summary>
public sealed record LayoutRecordSort(string Kind, string Field, string? Direction);

/// <summary>The sort keys of one report scope in priority order: the groups by level, then the record
/// sorts in the order the file stores them. Unreadable counts the stored sort entries that are not listed.
/// This describes the design only; it does not say in which order saved rows are stored.</summary>
public sealed record RecordSortList(IReadOnlyList<LayoutRecordSort> Keys, int Unreadable)
{
    private const byte SortTag = 41;

    /// <summary>Null when the scope defines no record sort, summary sort or unreadable sort entry.
    /// Reads the parsed sorts; the stored entries only confirm each saved direction.</summary>
    internal static RecordSortList? Describe(ReportDefinition report, ReportDefinitionPart part, IReadOnlyList<LayoutGroup> groups)
    {
        var stored = new List<(string Name, byte Kind, byte Direction)>();
        int unreadable = 0;
        foreach (var record in part.Records)
        {
            if (record.Tag != SortTag) continue;
            string? name = record.ReadMutf8String(0, out int used);
            if (string.IsNullOrEmpty(name) || used + 4 > record.Data.Length || record.Data[used] > 2) unreadable++;
            else stored.Add((name, record.Data[used], record.Data[used + 3]));
        }
        bool summaries = report.Groups.Any(g => g.TopN != null);
        if (report.SortFields.Count == 0 && !summaries && unreadable == 0) return null;

        var keys = new List<LayoutRecordSort>();
        // Report.Groups and the described groups share one order: by level.
        bool summaryDirections = stored.Where(s => s.Kind == 2).All(s => s.Direction is 0 or 1);
        for (int i = 0; i < groups.Count && i < report.Groups.Count; i++)
        {
            var group = groups[i];
            bool ranked = group.Order.StartsWith("Top ", StringComparison.Ordinal) || group.Order.StartsWith("Bottom ", StringComparison.Ordinal);
            if (report.Groups[i].TopN != null) keys.Add(new("Summary", group.Field, summaryDirections && ranked ? group.Order : null));
            else keys.Add(new("Group", group.Field, group.Order switch
            {
                "Ascending" or "Descending" => group.Order,
                "OriginalOrder" => "Original order",
                "Specified" => "Specified order",
                "Formula" => "Formula",
                _ => null
            }));
        }

        // Match each parsed record sort to the next stored database or formula sort with its name.
        int next = 0;
        foreach (var sort in report.SortFields)
        {
            string field = sort.TableName.Length > 0 ? sort.TableName + "." + sort.FieldName : sort.FieldName;
            int match = -1;
            for (int j = next; j < stored.Count && match < 0; j++)
                if (stored[j].Kind < 2 && StoredName(stored[j]) == field) match = j;
            if (match < 0)
            {
                keys.Add(new("Record", field, null));
                continue;
            }
            next = match + 1;
            var entry = stored[match];
            keys.Add(new(entry.Kind == 0 ? "Database" : "Formula", field, entry.Direction switch
            {
                0 => "Ascending", 1 => "Descending", _ => null
            }));
        }
        return new(keys, unreadable);
    }

    private static string StoredName((string Name, byte Kind, byte Direction) entry) =>
        entry.Kind == 1 && !entry.Name.StartsWith('@') ? "@" + entry.Name : entry.Name;
}
