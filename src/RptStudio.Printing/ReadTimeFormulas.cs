using System.Data;
using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

// Crystal evaluates recurring formulas in retrieval order, before local selection, sorting and grouping.
// Persist each answer on its input row so the existing renderer can filter, sort and format it.
internal sealed class ReadTimeFormulas
{
    private sealed record Field(string Name, ReportFormula Source, FormulaEngine.Check Check)
    {
        internal bool Before => Check.Identifiers.Contains("beforereadingrecords");
        internal bool Reading => Check.Identifiers.Contains("whilereadingrecords");
    }
    internal List<FormulaEngine.PrintScript> Scripts { get; } = [];
    internal List<FormulaEngine.PrintEvent> Events { get; } = [];
    internal Dictionary<string, string> Columns { get; } = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(bool Shared, string Name)> variables = [];
    internal bool Uses(bool shared, string name) => variables.Contains((shared, name.ToUpperInvariant()));

    internal static ReadTimeFormulas? Apply(ReportDefinition report, ref ReportLayout layout, RuntimeOverrides data,
        Dictionary<DataRow, JsonElement> originals, DateOnly date, IReadOnlySet<string> ranges)
    {
        var schedule = Order(report, layout, data.Data?.Rows.Count > 0);
        if (schedule == null) return null;
        var (fields, early) = schedule.Value;
        var table = data.Data ??= new DataTable();
        if ((long)table.Rows.Count * fields.Count > PrintData.AvailableCells(data))
            throw new ArgumentException("Choose fewer rows or calculated fields. Print preview can contain up to two million cells.");
        var plan = new ReadTimeFormulas();
        foreach (var field in fields)
        {
            plan.Scripts.Add(new(field.Name, field.Source, 0));
            foreach (var variable in field.Check.Variables)
                plan.variables.Add((variable.Scope == 0, variable.Name.ToUpperInvariant()));
        }
        var names = table.Columns.Cast<DataColumn>().Where(c => c.DataType != typeof(byte[])).Select(c => c.ColumnName).ToArray();
        var parameters = Parameters(report, fields, data, ranges);
        var initialResults = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        plan.ScheduleEvents(table, names, layout.Inputs, fields, early, parameters, initialResults);
        var results = FormulaEngine.EvaluatePrintEvents(plan.Scripts, [layout], plan.Events, date);
        layout = plan.BindResults(report, layout, table, names, fields, originals, initialResults, results);
        return plan;
    }

    private static (List<Field> Fields, HashSet<Field> Early)? Order(ReportDefinition report, ReportLayout layout, bool hasRows)
    {
        var formulas = layout.Formulas.ToArray();
        if (!formulas.Any(f => f.Value.Text.Contains("whilereadingrecords", StringComparison.OrdinalIgnoreCase))) return null;
        var checks = FormulaEngine.CheckFormulas(formulas.Select(f => f.Value).ToArray(), functions: layout.Functions);
        var byName = formulas.Select((f, i) => new Field(f.Key, f.Value, checks[i])).ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
        var objects = report.Sections.SelectMany(s => s.Objects).ToArray();
        var roots = objects.OfType<FieldObject>().Select(o => o.FieldName)
            .Concat(report.Groups.Select(g => g.FieldName)).Concat(report.SortFields.Select(s => s.FieldName))
            .Concat(objects.OfType<CrossTabObject>().SelectMany(g => g.RowGroupFields.Concat(g.ColumnGroupFields).Concat(g.Cells.Select(c => c.FieldName))))
            .Concat(objects.OfType<ChartObject>().SelectMany(c => c.CategoryFields.Append(c.SeriesField)))
            .Concat(report.Fields.OfType<RunningTotalField>().Select(f => f.SummarizedFieldName))
            .Concat(objects.OfType<SubreportObject>().SelectMany(s => s.Links.Values));
        var conditions = report.Sections.SelectMany(s => new[] { s.SuppressFormula, s.BackColorFormula, s.NewPageBeforeFormula, s.NewPageAfterFormula })
            .Concat(report.Groups.Select(g => g.SortOrderFormula))
            .Concat(report.Fields.OfType<RunningTotalField>().SelectMany(f => new[] { f.EvaluateCondition, f.ResetCondition }));
        var usages = layout.Scripts.Where(s => s.Kind is not ("Formula field" or "Custom function") && !string.IsNullOrWhiteSpace(s.Text))
            .Select(s => new ReportFormula(s.Text, s.Syntax == "Basic"))
            .Concat(layout.Sections.SelectMany(s => s.Objects).SelectMany(o => o.FormatRules ?? []).Select(r => new ReportFormula(r.Formula, r.Syntax == "Basic")))
            .Concat(conditions.OfType<string>().Where(t => t.Contains("{@", StringComparison.Ordinal)).Select(t => new ReportFormula(t)))
            .ToArray();
        var otherRefs = FormulaEngine.CheckFormulas(usages, functions: layout.Functions).SelectMany(c => c.References.Select(r => r.Name));
        var used = new HashSet<Field>();
        var queue = new Queue<string>(roots.Concat(otherRefs));
        while (queue.TryDequeue(out var name))
            if (name.StartsWith('@') && byName.TryGetValue(name[1..], out var field) && used.Add(field))
                foreach (var reference in field.Check.References) queue.Enqueue(reference.Name);
        if (!used.Any(f => f.Reading)) return null;

        var order = new List<Field>();
        var pending = new HashSet<Field>();
        var complete = new HashSet<Field>();
        var early = new HashSet<Field>();
        foreach (var field in byName.Values.Where(f => used.Contains(f) && f.Before && hasRows)) Visit(field, true);
        foreach (var field in byName.Values.Where(f => used.Contains(f) && f.Reading)) Visit(field, false);
        void Visit(Field field, bool before)
        {
            if (complete.Contains(field)) return;
            if (!pending.Add(field) || pending.Count > 128) throw new ArgumentException($"Circular or excessively nested record formula @{field.Name}.");
            if (field.Check.Error is { } error) throw new ArgumentException($"@{field.Name}: {error}");
            if (PrintVariables.UsesRecord(field.Check) || field.Check.Identifiers.Any(id => id is "whileprintingrecords" or "pagenumber" or "totalpagecount" or "pagenofm" or "currentfieldvalue") ||
                field.Check.References.Any(r => r.Summary != null || r.Name.StartsWith('#')))
                throw new ArgumentException($"@{field.Name} needs a value that is available only when the report prints.");
            if (before && (field.Reading || field.Check.References.Any(r => !r.Name.StartsWith('@') && !r.Name.StartsWith('?'))))
                throw new ArgumentException($"@{field.Name} needs a record before one has been read.");
            foreach (var reference in field.Check.References.Where(r => r.Name.StartsWith('@')))
                if (byName.TryGetValue(reference.Name[1..], out var target) && (hasRows || !target.Before))
                    Visit(target, before || target.Before);
            pending.Remove(field);
            if (before) early.Add(field);
            complete.Add(field);
            order.Add(field);
        }
        return (order, early);
    }

    private static Dictionary<string, object?> Parameters(ReportDefinition report, List<Field> order,
        RuntimeOverrides data, IReadOnlySet<string> ranges)
    {
        var usedParameters = order.SelectMany(f => f.Check.References).Where(r => r.Name.StartsWith('?')).Select(r => r.Name[1..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ranges.Any(usedParameters.Contains)) throw new ArgumentException("A record-reading formula needs a scalar parameter here.");
        var supplied = new Dictionary<string, object?>(data.Parameters, StringComparer.OrdinalIgnoreCase);
        var declared = report.Fields.OfType<ParameterField>().Where(p => usedParameters.Contains(p.Name.TrimStart('?'))).ToArray();
        foreach (var parameter in declared.Where(p => !string.IsNullOrEmpty(p.DefaultValue))) supplied.TryAdd(parameter.Name, parameter.DefaultValue);
        var coerced = ParameterCoercion.Coerce(report, supplied).Values;
        var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in declared)
        {
            object? value = coerced?[RdlConverter.ParameterRdlName(parameter)];
            if (value is DateTime civil)
                value = new { date = civil.ToString(parameter.DateOnly ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) };
            parameters["?" + parameter.Name.TrimStart('?')] = value;
        }
        return parameters;
    }

    private void ScheduleEvents(DataTable table, string[] sourceNames, FormulaInputs? inputs, List<Field> order, HashSet<Field> early,
        Dictionary<string, object?> parameters, Dictionary<string, int> initialResults)
    {
        var last = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        var beforeIds = Enumerable.Range(0, order.Count).Where(i => early.Contains(order[i])).ToArray();
        var readIds = Enumerable.Range(0, order.Count).Where(i => !early.Contains(order[i])).ToArray();
        var reads = order.Select(f => f.Check.References.Select(r => r.Name).Where(n => !n.StartsWith('@')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()).ToArray();
        var answerRefs = order.Select(f => f.Check.References.Where(r => !r.After && r.Name.StartsWith('@')).Select(r => r.Name[1..]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()).ToArray();
        foreach (int id in beforeIds)
        {
            AddEvent(id, parameters);
            initialResults.Add(order[id].Name, last[order[id].Name]);
        }
        var inputColumns = reads.SelectMany(names => names).Where(n => !n.StartsWith('?')).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(n => n, n => Resolve(n), StringComparer.OrdinalIgnoreCase);
        string? Resolve(string name)
        {
            var exact = sourceNames.FirstOrDefault(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
            var leaf = name.Split('.')[^1];
            var matches = sourceNames.Where(n => n.Split('.')[^1].Equals(leaf, StringComparison.OrdinalIgnoreCase) &&
                (!n.Contains('.') || !name.Contains('.'))).Take(2).ToArray();
            return matches.Length switch { 0 => null, 1 => matches[0], _ => throw new ArgumentException($"Record formula field {name} is ambiguous.") };
        }
        foreach (DataRow row in table.Rows)
        {
            var raw = new Dictionary<string, object?>(parameters, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, column) in inputColumns) raw[name] = column == null || row.IsNull(column) ? null : row[column];
            var input = JsonSerializer.SerializeToElement(raw);
            var bound = (inputs?.Bind(input) ?? input).EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.OrdinalIgnoreCase);
            foreach (int id in readIds) AddEvent(id, bound);
        }
        void AddEvent(int id, Dictionary<string, object?> bound)
        {
            var field = order[id];
            var values = reads[id].ToDictionary(n => n, n => bound.GetValueOrDefault(n), StringComparer.OrdinalIgnoreCase);
            var refs = answerRefs[id].Length == 0 ? null : answerRefs[id].ToDictionary(n => n, n => last[n]);
            last[field.Name] = Events.Count;
            Events.Add(new(id, 0, values, EarlierValues: refs));
        }
    }

    private ReportLayout BindResults(ReportDefinition report, ReportLayout layout, DataTable table, string[] sourceNames, List<Field> order,
        Dictionary<DataRow, JsonElement> originals, Dictionary<string, int> initialResults, JsonElement[] results)
    {
        var nativeFields = report.Fields.OfType<FormulaField>().ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
        var rewritten = new Dictionary<string, ReportFormula>(layout.Formulas, StringComparer.OrdinalIgnoreCase);
        var usedNames = report.Fields.Select(f => f.Name).Concat(table.Columns.Cast<DataColumn>().Select(c => c.ColumnName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int suffix = 0;
        foreach (var field in order)
        {
            var native = nativeFields[field.Name];
            string column;
            do { column = "RptStudioReadValue" + (++suffix).ToString(CultureInfo.InvariantCulture); } while (!usedNames.Add(column));
            string type = native.ResultType ?? "String";
            Type columnType = type switch { "DateTime" => typeof(DateTime), "Boolean" => typeof(bool),
                "Int16" or "Int32" or "Int64" or "Float32" or "Float64" or "Currency" or "Decimal" => typeof(decimal), _ => typeof(string) };
            table.Columns.Add(column, columnType);
            report.Fields.Add(new DatabaseField { Name = column, ColumnName = column, DataType = type, DateOnly = native.DateOnly });
            native.FormulaText = "{" + column + "}";
            native.Syntax = FormulaSyntax.Crystal;
            rewritten[field.Name] = new(native.FormulaText);
            Columns.Add("@" + field.Name, column);
        }
        int next = initialResults.Count;
        foreach (DataRow row in table.Rows)
        {
            var source = originals.TryGetValue(row, out var sparse)
                ? sparse.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.OrdinalIgnoreCase)
                : sourceNames.ToDictionary(n => n, n => row.IsNull(n) ? null : row[n], StringComparer.OrdinalIgnoreCase);
            foreach (var field in order)
            {
                string column = Columns["@" + field.Name];
                var answer = results[initialResults.TryGetValue(field.Name, out int initial) ? initial : next++];
                object? value = answer.ValueKind switch {
                    JsonValueKind.Null => null, JsonValueKind.Number => answer.GetDecimal(),
                    JsonValueKind.True or JsonValueKind.False => answer.GetBoolean(), JsonValueKind.String => answer.GetString(),
                    JsonValueKind.Object when answer.TryGetProperty("iso", out var iso) => iso.GetDateTime(),
                    _ => throw new ArgumentException($"@{field.Name} must return a scalar value.") };
                row[column] = value ?? DBNull.Value;
                source[column] = value;
            }
            originals[row] = JsonSerializer.SerializeToElement(source);
        }
        return layout with { Formulas = rewritten, Inputs = new(report, layout.Inputs?.Nulls) };
    }
}
