using System.Collections;
using System.Data;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using RptStudio.Core;

namespace RptStudio.Printing;

// Section conditions run before pagination, with the records and groups of this particular
// report instance. A linked subreport can have a different first group on every invocation.
internal sealed class PrintGroupSectionFormats(ReportLayout layout)
{
    private sealed record Target(int Level, string Property, FormulaEngine.Rule Rule, PrintGroupSelection.PrintedInputs Inputs);
    private readonly List<Target> targets = [];

    internal void Add(int level, string property, FormulaEngine.Rule rule, PrintGroupSelection.PrintedInputs inputs) =>
        targets.Add(new(level, property, rule, inputs));

    internal async Task<DataTable> ApplyAsync(ReportDefinition report, string rdl, DataTable data, IDictionary? bound,
        IReadOnlyDictionary<string, object?> parameters, PrintClock clock)
    {
        if (data.Rows.Count == 0) return data;
        var names = targets.SelectMany(t => t.Inputs.Names).Distinct().ToArray();
        var groups = await SelectionProbe.GroupRowsAsync(report, rdl, data, bound, names);
        var order = Enumerable.Range(0, groups.Length).Where(i => groups[i] != null).OrderBy(i => groups[i]!.RecordNumber).ToArray();
        var result = data.Copy();
        var declared = layout.Parameters.Select(p => p.Name).ToArray();
        var columns = data.Columns.Cast<DataColumn>().Where(c => !c.ColumnName.StartsWith('\u0001')).ToArray();
        var inputs = order.Select(index => ReadRow(data.Rows[index])).ToArray();
        for (int i = 0; i < inputs.Length; ++i)
            foreach (var (name, value) in groups[order[i]]!.Names) inputs[i][name] = value;
        foreach (var level in targets.GroupBy(t => t.Level))
        {
            for (int i = 0; i < order.Length; ++i)
                inputs[i][PrintGroupNumbers.Input] = level.Key < 0 ? 0 : groups[order[i]]!.Levels[level.Key];
            var resolved = new HashSet<FormulaEngine.AdjacentField>();
            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var computed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var neighbor in level.SelectMany(t => t.Inputs.Neighbors)) BindNeighbor(neighbor);

            foreach (var (pos, answers) in Evaluate(level.Select(t => t.Rule).ToList()))
            {
                var row = result.Rows[order[pos]];
                foreach (var target in level)
                {
                    var answer = answers[target.Rule.Id];
                    if (answer.Error != null) throw new NotSupportedException($"Section {target.Property}: {answer.Error}");
                    bool color = target.Property == "SectionBackColor";
                    string? value = FormatResult.Value(color ? "BackColor" : "Suppress", answer);
                    if (value != null) row[target.Rule.Id] = color ? (value == "transparent" ? "Transparent" : value) : value == "true";
                }
            }

            void BindNeighbor(FormulaEngine.AdjacentField neighbor)
            {
                if (resolved.Contains(neighbor)) return;
                string name = neighbor.Name;
                if (name.StartsWith('@') && !computed.Contains(name) && layout.Formulas.TryGetValue(name[1..], out var formula))
                {
                    if (!active.Add(name)) throw new NotSupportedException($"Circular adjacent-record formula {name}.");
                    foreach (var check in PrintGroupSelection.Dependencies(formula, layout.Formulas, layout.Functions))
                        foreach (var dependency in check.Adjacent) BindNeighbor(dependency);
                    foreach (var (pos, answers) in Evaluate([new(name, formula)]))
                    {
                        var answer = answers[name];
                        if (answer.Error != null) throw new NotSupportedException($"{name}: {answer.Error}");
                        inputs[pos][name] = answer.Value;
                    }
                    active.Remove(name);
                    computed.Add(name);
                }
                int step = neighbor.Operation.StartsWith("Previous", StringComparison.Ordinal) ? -1 : 1;
                bool nullCheck = neighbor.Operation.EndsWith("IsNull", StringComparison.Ordinal);
                for (int i = 0; i < inputs.Length; ++i)
                {
                    int other = i + step;
                    var value = other >= 0 && other < inputs.Length ? inputs[other].GetValueOrDefault(name) : null;
                    inputs[i]["\u0001" + neighbor.Operation + ":" + name] = nullCheck ? value is null or JsonElement { ValueKind: JsonValueKind.Null } : value;
                }
                resolved.Add(neighbor);
            }
        }
        return result;

        IEnumerable<(int Position, Dictionary<string, FormulaEngine.Answer> Answers)> Evaluate(List<FormulaEngine.Rule> rules)
        {
            foreach (var batch in Enumerable.Range(0, order.Length).Chunk(64))
            {
                var rows = batch.Select(pos => JsonSerializer.SerializeToElement(inputs[pos])).ToArray();
                var positions = batch.Select(pos => new FormulaEngine.PrintPosition(pos + 1, order.Length)).ToArray();
                var answers = FormulaEngine.EvaluateRows(rows, layout.Formulas, rules, clock, false, declared, layout.Functions,
                    groupSelection: true, recordPositions: positions, selections: layout.Selections, inputs: layout.Inputs);
                for (int i = 0; i < batch.Length; ++i) yield return (batch[i], answers[i]);
            }
        }

        Dictionary<string, object?> ReadRow(DataRow row)
        {
            var fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var column in columns)
            {
                var value = row[column];
                // Only a picture's presence can be used by a section formula.
                fields[column.ColumnName] = value is DBNull ? null : value is byte[] ? true : value;
            }
            foreach (var (name, value) in parameters) fields["?" + name] = value;
            var raw = JsonSerializer.SerializeToElement(fields);
            return (layout.Inputs?.Bind(raw) ?? raw).EnumerateObject()
                .ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.OrdinalIgnoreCase);
        }
    }
}
