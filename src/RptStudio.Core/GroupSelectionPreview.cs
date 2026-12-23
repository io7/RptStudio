using System.Data;
using System.Globalization;
using System.Text.Json;

namespace RptStudio.Core;

/// <summary>
/// The records of the groups that the group selection keeps, for a preview of the cross-tab. A printed cross-tab counts
/// only those. A top or bottom N leaves its records in, as it does in the print.
/// </summary>
internal static class GroupSelectionPreview
{
    internal static IReadOnlyList<JsonElement> Filter(IReadOnlyList<JsonElement> rows, ReportLayout layout, PrintClock clock,
        IReadOnlyDictionary<string, JsonElement>? parameters)
    {
        var groups = layout.GroupLevels;
        var levels = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < groups.Count; i++)
        {
            string field = groups[i].Field.TrimStart('@');
            GroupSelection.Name(levels, field, field, i);
        }
        if (rows.Count == 0 || groups.Count == 0 || GroupSelection.Read(layout.Selections.Group, levels) is not { } selection) return rows;
        if (GroupSelection.Dependencies(selection.Predicate, layout.Formulas, layout.Functions).Any(c => c.Groups.Count > 0 || c.Identifiers.Contains("groupnumber")))
            throw Unavailable("it uses the number or the name of a group");

        // A group can be on a formula, which each record has its own value of.
        var formulas = groups.Take(selection.TargetLevel + 1).Select(g => g.Field).Where(f => f.StartsWith('@')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var table = Table(formulas.Length == 0 ? rows : RecordFormulas.Project(rows, layout, formulas, clock, promptValues: parameters));
        var columns = groups.Take(selection.TargetLevel + 1).Select(g => g.Field.StartsWith('@') ? table.Columns[g.Field] : GroupSelection.FindColumn(table, g.Field)).ToArray();
        if (Array.IndexOf(columns, null) is >= 0 and var missing) throw Unavailable($"the rows have no value for the group on {groups[missing].Field}");
        var keys = table.Rows.Cast<DataRow>().Select(row =>
        {
            var own = new string[columns.Length];
            for (int level = 0; level < own.Length; level++)
                own[level] = (level == 0 ? "" : own[level - 1] + "\u001f") + GroupSelection.FormatKeyPart(row[columns[level]!], groups[level].Condition);
            return own;
        }).ToArray();

        var tables = layout.DatabaseFields.Where(f => f.Contains('.')).Select(f => f[..f.IndexOf('.')]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var kept = selection.Keep(new(table, layout.Formulas)
        {
            Clock = clock, Layout = layout, PrimaryTable = tables is [var only] ? only : null, Parameters = layout.Parameters.Select(p => p.Name).ToArray(),
            // An answer on the row itself comes first.
            Answers = parameters?.Where(p => !table.Columns.Contains(p.Key)).Select(p => KeyValuePair.Create(p.Key.TrimStart('?'), (object?)p.Value)).ToArray() ?? []
        }, keys);
        return kept == null ? rows : rows.Where((_, index) => kept.Contains(index)).ToArray();

        static ArgumentException Unavailable(string reason) =>
            new($"The preview cannot apply the group selection: {reason}. Print the report to see this cross-tab.");
    }

    private static DataTable Table(IEnumerable<JsonElement> rows)
    {
        var table = new DataTable();
        foreach (var row in rows)
        {
            if (row.ValueKind != JsonValueKind.Object) throw new ArgumentException("Every preview row must be a JSON object.");
            var cells = table.NewRow();
            foreach (var field in row.EnumerateObject())
            {
                var column = table.Columns[field.Name] ?? table.Columns.Add(field.Name, typeof(object));
                cells[column] = Value(field.Value) ?? DBNull.Value;
            }
            table.Rows.Add(cells);
        }
        return table;
    }

    private static object? Value(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
        JsonValueKind.Null => null,
        JsonValueKind.Object when value.TryGetProperty("date", out var date) && date.ValueKind == JsonValueKind.String &&
            DateTime.TryParse(date.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var moment) => moment,
        JsonValueKind.Object when value.TryGetProperty("currency", out var amount) && amount.ValueKind == JsonValueKind.Number => amount.GetDouble(),
        _ => value.GetRawText()
    };
}
