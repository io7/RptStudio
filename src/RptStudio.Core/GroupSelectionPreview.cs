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
        for (int i = 0; i < groups.Count; i++) GroupSelection.Name(levels, "", groups[i].Field, i);
        if (rows.Count == 0 || groups.Count == 0 || GroupSelection.Read(layout.Selections.Group, levels) is not { } selection) return rows;
        var input = rows;
        parameters = parameters?.ToDictionary(p => p.Key, p => Typed(p.Key, p.Value));
        rows = rows.Select(row => row.ValueKind == JsonValueKind.Object && row.EnumerateObject().Any(f => IsAnswer(f.Name, layout) && f.Value.ValueKind == JsonValueKind.String)
            ? JsonSerializer.SerializeToElement(row.EnumerateObject().DistinctBy(f => f.Name).ToDictionary(f => f.Name, f => IsAnswer(f.Name, layout) ? Typed(f.Name, f.Value) : f.Value)) : row).ToArray();
        if (GroupSelection.Dependencies(selection.Predicate, layout.Formulas, layout.Functions).Any(c => c.Groups.Count > 0 || c.Identifiers.Contains("groupnumber")))
            throw Unavailable("it uses the number or the name of a group");

        var used = groups.Take(selection.TargetLevel + 1).ToArray();
        // The records of a named group are chosen by its conditions, not by the value of the field.
        if (used.Where((_, i) => i < layout.Groups.Count && layout.Groups[i].OrderDetails?.Conditions != null).Select(g => g.Field).FirstOrDefault() is { } named)
            throw Unavailable($"the group on {named} is in specified order");

        var own = rows.Select(row => row.ValueKind != JsonValueKind.Object ? throw new ArgumentException("Every preview row must be a JSON object.")
            : row.EnumerateObject().Where(field => IsAnswer(field.Name, layout)).ToArray()).ToArray();
        // A group can be on a formula, which each record has its own value of. The rows can have that value already.
        var formulas = used.Select(g => g.Field).Where(f => f.StartsWith('@')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        RequireAnswers(own, layout, parameters, [selection.Predicate, .. selection.ValueFields.Where(f => f.StartsWith('@')).Select(f => new ReportFormula("{" + f + "}"))]);
        foreach (string formula in formulas)
            RequireAnswers(own.Where((_, index) => !rows[index].TryGetProperty(formula, out JsonElement _)), layout, parameters, [new("{" + formula + "}")]);

        // The records make other groups in original order, also of a group inside one. A formula that does not give ascending or
        // descending can mean that.
        bool runsPossible = used.Any(g => g.Original), original = false;
        for (int i = 0; i < used.Length && i < layout.Groups.Count; i++)
        {
            if (layout.Groups[i].OrderDetails is { Formula: { } text } order)
            {
                var formula = new ReportFormula(text, order.Syntax == "Basic");
                RequireAnswers(own, layout, parameters, [formula]);
                if (!Sorts(formula, own[0])) throw Unavailable($"a formula sets the order of the group on {used[i].Field}");
            }
            else if (used[i].Original && !original && layout.Groups[i].Order is "Formula" or "Unknown") throw Unavailable($"RptStudio cannot read the order of the group on {used[i].Field}");
            else original |= layout.Groups[i].Order == "OriginalOrder";
            used[i] = used[i] with { Original = runsPossible && original };
        }

        var table = Table(formulas.Length == 0 ? rows : RecordFormulas.Project(rows, layout, formulas, clock, promptValues: parameters), layout);
        var columns = used.Select(g => g.Field.StartsWith('@') ? table.Columns[g.Field] : GroupSelection.FindColumn(table, g.Field)).ToArray();
        if (Array.IndexOf(columns, null) is >= 0 and var missing) throw Unavailable($"the rows have no value for the group on {used[missing].Field}");
        // A group in original order, and one inside it, starts again when its value changes, so one value can have two groups.
        var runs = new Dictionary<(int Level, string Outer), (string Value, int Number)>();
        var keys = table.Rows.Cast<DataRow>().Select(row =>
        {
            var names = new string[columns.Length];
            for (int level = 0; level < names.Length; level++)
            {
                string outer = level == 0 ? "" : names[level - 1] + "\u001f", value = GroupSelection.FormatKeyPart(row[columns[level]!] is var cell and not DBNull ? cell : GroupSelection.Empty(used[level].Field, layout.Inputs?.Nulls), used[level].Condition);
                if (used[level].Original)
                {
                    if (!runs.TryGetValue((level, outer), out var run) || run.Value != value) runs[(level, outer)] = run = (value, run.Number + 1);
                    value += FormattableString.Invariant($"\u001e{run.Number}");
                }
                names[level] = outer + value;
            }
            return names;
        }).ToArray();

        var tables = layout.DatabaseFields.Where(f => f.Contains('.')).Select(f => f[..f.IndexOf('.')]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var kept = selection.Keep(new(table, layout.Formulas)
        {
            Clock = clock, Layout = layout, PrimaryTable = tables is [var only] ? only : null, Parameters = layout.Parameters.Select(p => p.Name).ToArray(),
            Answers = parameters?.Select(p => KeyValuePair.Create(p.Key.TrimStart('?'), (object?)p.Value)).ToArray() ?? [],
            RowAnswers = index => own[index].Select(p => KeyValuePair.Create(p.Name[1..], (object?)p.Value))
        }, keys);
        return kept == null ? input : input.Where((_, index) => kept.Contains(index)).ToArray();

        bool Sorts(ReportFormula formula, JsonProperty[] first)
        {
            var answers = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in parameters ?? new Dictionary<string, JsonElement>()) answers["?" + name.TrimStart('?')] = value;
            foreach (var answer in first) answers.TryAdd(answer.Name, answer.Value);
            var record = JsonSerializer.SerializeToElement(answers);
            var result = FormulaEngine.EvaluateRows([layout.Inputs?.Bind(record) ?? record], layout.Formulas, [new("order", formula)], clock, false,
                parameters: layout.Parameters.Select(p => p.Name).ToArray(), functions: layout.Functions, selections: layout.Selections, inputs: layout.Inputs)[0]["order"];
            return result is { Error: null, Value.ValueKind: JsonValueKind.Number } && result.Value.GetDouble() is 0 or 1;
        }

        // The print reads "1" as the answer to a prompt for a number.
        JsonElement Typed(string name, JsonElement value) => value.ValueKind == JsonValueKind.String &&
            layout.Inputs?.Prompts.GetValueOrDefault(name.TrimStart('?')) is { Multiple: false, Range: false, FormulaType: 1 or 2 } &&
            double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ? JsonSerializer.SerializeToElement(number) : value;

        static ArgumentException Unavailable(string reason) =>
            new($"The preview cannot apply the group selection: {reason}. Print the report to see this cross-tab.");
    }

    private static bool IsAnswer(string field, ReportLayout layout) =>
        field.StartsWith('?') && layout.Parameters.Any(p => p.Name.Equals(field[1..], StringComparison.OrdinalIgnoreCase));

    // As for the record selection of a preview: without an answer the selection would leave groups out without a word.
    // A value that the parent report gives to a subreport is needed too.
    private static void RequireAnswers(IEnumerable<JsonProperty[]> own, ReportLayout layout, IReadOnlyDictionary<string, JsonElement>? parameters, ReportFormula[] formulas)
    {
        if (layout.Inputs is not { Prompts.Count: > 0 } inputs) return;
        var prompts = formulas.SelectMany(f => GroupSelection.Dependencies(f, layout.Formulas, layout.Functions)).SelectMany(c => c.References)
            .Where(r => r.Name.StartsWith('?')).Select(r => inputs.Prompts.GetValueOrDefault(r.Name[1..])).OfType<NativeParameterPrompt>().Distinct()
            .ToDictionary(p => "?" + p.Name, p => layout.IsParentParameter(p.Name) ? p with { Optional = false } : p, StringComparer.OrdinalIgnoreCase);
        if (prompts.Count == 0) return;
        foreach (var answers in own.DistinctBy(row => string.Join('\n', row.Select(a => a.Name + (a.Value.ValueKind == JsonValueKind.Null)))))
        {
            var all = new Dictionary<string, JsonElement>(parameters ?? new Dictionary<string, JsonElement>(), StringComparer.OrdinalIgnoreCase);
            foreach (var answer in answers) all.TryAdd(answer.Name, answer.Value);
            RecordFormulas.RequireSelectionAnswers(JsonSerializer.SerializeToElement(all), prompts);
        }
    }

    // The same values as the print has: exact numbers, and a date for a column that is declared as one.
    private static DataTable Table(IEnumerable<JsonElement> rows, ReportLayout layout)
    {
        var table = new DataTable();
        foreach (var row in rows)
        {
            var cells = table.NewRow();
            foreach (var field in row.EnumerateObject().Where(f => !IsAnswer(f.Name, layout)))
            {
                var column = table.Columns[field.Name] ?? table.Columns.Add(field.Name, typeof(object));
                cells[column] = Value(field.Value, layout.Inputs?.DateFormat(field.Name)) ?? DBNull.Value;
            }
            table.Rows.Add(cells);
        }
        // A lookup of {sales.amount} takes a column "sales_amount" before "amount". That can be a column of its own.
        foreach (string field in layout.DatabaseFields.Where(f => !table.Columns.Contains(f) && table.Columns.Contains(f.Replace('.', '_'))).ToArray())
        {
            var bare = table.Columns[Bare(field)];
            // The rows that are left can all lack the column.
            if (bare == null && !layout.DatabaseFields.Any(f => Bare(f).Equals(field.Replace('.', '_'), StringComparison.OrdinalIgnoreCase))) continue;
            var full = table.Columns.Add(field, typeof(object));
            foreach (DataRow row in bare == null ? [] : table.Rows.Cast<DataRow>()) row[full] = row[bare!];
        }
        return table;

        static string Bare(string field) => field[(field.LastIndexOf('.') + 1)..];
    }

    // The day that the print gives a time without a date.
    private static readonly DateTime TimeOnlyDay = new(1899, 12, 30);

    private static object? Value(JsonElement value, string? date) => value.ValueKind switch
    {
        JsonValueKind.Number => value.TryGetDecimal(out var exact) ? exact : value.GetDouble(),
        JsonValueKind.String when date == "HH:mm:ss" => TimeOnly.TryParse(value.GetString(), CultureInfo.InvariantCulture, out var time) ? TimeOnlyDay + time.ToTimeSpan()
            : value.TryGetDateTime(out var moment) ? TimeOnlyDay + moment.TimeOfDay : value.GetString(),
        JsonValueKind.String => date != null && value.TryGetDateTime(out var day) ? day : value.GetString(),
        JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
        JsonValueKind.Null => null,
        JsonValueKind.Object when value.TryGetProperty("date", out var stored) && stored.ValueKind == JsonValueKind.String &&
            DateTime.TryParse(stored.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var parsed) => parsed,
        JsonValueKind.Object when value.TryGetProperty("currency", out var amount) && amount.ValueKind == JsonValueKind.Number => Value(amount, null),
        _ => value.GetRawText()
    };
}
