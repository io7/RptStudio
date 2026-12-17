using System.Globalization;
using System.Text.Json.Serialization;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

/// <summary>One key of the sort order that the design defines. Kind is Group, Summary (a group's
/// top or bottom N), Database or Formula (record sorts). Direction is null when RptStudio does not
/// recognize the saved value.</summary>
public sealed record LayoutRecordSort(string Kind, string Field, string? Direction)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanEditDirection { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RankedBy { get; init; }
}

/// <summary>The sort keys of one report scope in priority order: the groups by level, then the record
/// sorts in the order the file stores them. Unreadable counts the stored sort entries that are not listed.
/// This describes the design only; it does not say in which order saved rows are stored.</summary>
public sealed record RecordSortList(IReadOnlyList<LayoutRecordSort> Keys, int Unreadable)
{
    private const byte SortTag = 41;

    private readonly record struct StoredSort(string Name, byte Kind, byte Direction, int Schema, int DirectionOffset, bool Braced);

    /// <summary>Null when the scope defines no record sort, summary sort or unreadable sort entry.
    /// Reads the parsed sorts; the stored entries only confirm each saved direction.</summary>
    internal static RecordSortList? Describe(ReportDefinition report, ReportDefinitionPart part, IReadOnlyList<LayoutGroup> groups)
    {
        var stored = new List<StoredSort>();
        var unqualifiedDatabaseColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int unreadable = 0;
        for (int i = 0; i < part.Records.Count; i++)
        {
            var record = part.Records[i];
            if (record.Tag != SortTag) continue;
            string? name = record.ReadMutf8String(0, out int used);
            if (string.IsNullOrEmpty(name) || used + 4 > record.Data.Length || record.Data[used] > 2)
            {
                unreadable++;
                continue;
            }
            int end = i + 1 == part.Records.Count ? part.Payload.Length : part.Records[i + 1].StreamOffset;
            int start = end - record.Data.Length;
            byte kind = record.Data[used];
            bool braced = name.StartsWith('{') && name.EndsWith('}');
            string unbraced = braced ? name[1..^1] : name;
            if (kind == 0 && !unbraced.Contains('.')) unqualifiedDatabaseColumns.Add(unbraced);
            stored.Add(new(name, kind, record.Data[used + 3], record.Schema, start + used + 3, braced));
        }
        // A summary belongs to the next ranked group by level. The parser can discard a
        // malformed summary or an extra one. Never shift its name or direction onto another group.
        var summaries = stored.Where(s => s.Kind == 2).ToArray();
        int rankedGroups = report.Groups.Count(g => g.TopN != null);
        bool paired = summaries.Length == rankedGroups;
        if (!paired) unreadable += summaries.Length;
        if (report.SortFields.Count == 0 && rankedGroups == 0 && unreadable == 0) return null;

        var groupFields = report.Groups
            .Select(g => g.TableName.Length == 0 ? g.FieldName : g.TableName + "." + g.FieldName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tag41NameCounts = stored
            .GroupBy(NormalizedName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var keys = new List<LayoutRecordSort>();
        // Report.Groups and the described groups share one order: by level.
        int nextSummary = 0;
        for (int i = 0; i < groups.Count && i < report.Groups.Count; i++)
        {
            var group = groups[i];
            bool ranked = group.Order.StartsWith("Top ", StringComparison.Ordinal) || group.Order.StartsWith("Bottom ", StringComparison.Ordinal);
            if (report.Groups[i].TopN != null)
            {
                var summary = paired ? summaries[nextSummary++] : default;
                string? order = paired && ranked && summary.Direction is 0 or 1 ? group.Order : null;
                keys.Add(new("Summary", group.Field, order) { RankedBy = summary.Name });
            }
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
        int next = 0, sortOrdinal = 0;
        foreach (var sort in report.SortFields)
        {
            string field = sort.TableName.Length > 0 ? sort.TableName + "." + sort.FieldName : sort.FieldName;
            int match = -1;
            for (int j = next; j < stored.Count && match < 0; j++)
                if (stored[j].Kind < 2 && StoredName(stored[j]) == field) match = j;
            if (match < 0)
            {
                keys.Add(new("Record", field, null));
                sortOrdinal++;
                continue;
            }
            next = match + 1;
            var entry = stored[match];
            string? direction = entry.Direction switch
            {
                0 => "Ascending", 1 => "Descending", _ => null
            };
            bool ambiguousColumn = sort.TableName.Length > 0 && unqualifiedDatabaseColumns.Contains(sort.FieldName);
            bool writable = !part.HasSavedRecords && unreadable == 0 && entry.Schema == 0x701 && entry.Kind == 0 &&
                !entry.Braced && entry.Name.Contains('.') && !entry.Name.StartsWith('@') && direction != null &&
                !groupFields.Contains(field) && !ambiguousColumn &&
                tag41NameCounts.GetValueOrDefault(NormalizedName(entry)) == 1;
            string? id = null;
            if (writable)
            {
                id = part.Scope + ":s" + sortOrdinal.ToString(CultureInfo.InvariantCulture);
                part.RecordSortOrders.Add(id, entry.DirectionOffset);
            }
            keys.Add(new(entry.Kind == 0 ? "Database" : "Formula", field, direction)
            {
                Id = id,
                CanEditDirection = writable
            });
            sortOrdinal++;
        }
        return new(keys, unreadable);
    }

    private static string StoredName(StoredSort entry) =>
        entry.Kind == 1 && !entry.Name.StartsWith('@') ? "@" + entry.Name : entry.Name;

    private static string NormalizedName(StoredSort entry)
    {
        string text = entry.Braced ? entry.Name[1..^1].Trim() : entry.Name;
        return entry.Kind == 1 && !text.StartsWith('@') ? "@" + text : text;
    }
}
