using System.Collections;
using System.Data;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Reporting.Rdl;
using Majorsilence.Crystal.Model.Fields;
using RptStudio.Core;

namespace RptStudio.Printing;

/// <summary>
/// Filters rows by Crystal's GroupSelectionFormula over the records surviving record selection,
/// evaluating group aggregates and the predicate with the shared formula engine so optional
/// parameters, formulas, and subreport groups match design preview semantics.
/// </summary>
internal static class PrintGroupSelection
{
    private static readonly Regex AggregateCall = new(
        @"\b(Sum|Count|DistinctCount|Average|Avg|Minimum|Min|Maximum|Max)\s*\(\s*\{([^{}]+)\}(?:\s*,\s*\{([^{}]+)\})?\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed record AggregateSpec(string Key, string Function, string ValueField, int GroupLevel);

    // A child may have a different set of groups for every parent. The renderer installs
    // the actual parent link and inherited parameters just before its data-retrieval event.
    internal sealed record Linked(ReportDefinition Definition, string Rdl, DataTable Source,
        IReadOnlyDictionary<string, object?> Supplied, PrintClock Clock, ReportLayout? Layout, PrintGroupSectionFormats? Sections,
        long AvailableCells, ReadTimeFormulas? Reading = null, Action<string>? RecordError = null,
        PrintRunningTotals? RunningTotals = null, List<string>? Warnings = null)
    {
        internal async Task<DataTable> RowsAsync(Report instance, int invocation)
        {
            var bound = new Hashtable(StringComparer.OrdinalIgnoreCase);
            var native = new Dictionary<string, object?>(Supplied, StringComparer.OrdinalIgnoreCase);
            var fields = Definition.Fields.OfType<ParameterField>().ToDictionary(RdlConverter.ParameterRdlName, StringComparer.OrdinalIgnoreCase);
            foreach (UserReportParameter parameter in instance.UserReportParameters)
            {
                if (!fields.TryGetValue(parameter.Name, out var field)) continue;
                var value = await parameter.GetValueAsync().ConfigureAwait(false);
                bound[parameter.Name] = value;
                native[field.Name] = value;
            }
            var rows = Reading == null ? Source : await Reading.ChildRowsAsync(Source, native, Clock, invocation).ConfigureAwait(false);
            var prepared = await PrepareRowsAsync(Definition, Rdl, rows, bound, native, Clock, Layout, Sections, RecordError, AvailableCells).ConfigureAwait(false);
            // The instance's running totals start from nothing and read only the records it prints.
            return RunningTotals == null ? prepared :
                await RunningTotals.FillAsync(Definition, Rdl, prepared, bound, native, Clock, Warnings ?? []).ConfigureAwait(false);
        }
    }

    internal static async Task<DataTable> PrepareRowsAsync(ReportDefinition report, string rdl, DataTable data, IDictionary? bound,
        IReadOnlyDictionary<string, object?> supplied, PrintClock clock, ReportLayout? layout, PrintGroupSectionFormats? sections,
        Action<string>? recordError = null, long? availableCells = null)
    {
        if (data.HasErrors)
        {
            var selected = await SelectionProbe.SelectedIndicesAsync(rdl, data, bound);
            foreach (var row in data.GetErrors())
            {
                if (selected != null && !selected.Contains(data.Rows.IndexOf(row))) continue;
                if (recordError == null) throw new ArgumentException(row.RowError);
                recordError(row.RowError);
                break;
            }
        }
        var filtered = await FilterAsync(report, rdl, data, bound, supplied, clock, layout, availableCells);
        var ranked = await SelectionProbe.RankAsync(report, rdl, filtered, bound);
        var formatted = sections == null ? ranked : await sections.ApplyAsync(report, rdl, ranked, bound, supplied, clock);
        return await PrintCrossTabFormats.PrepareRowsAsync(report, layout, rdl, formatted, bound);
    }

    internal static async Task<DataTable> FilterAsync(ReportDefinition report, string rdl, DataTable data, IDictionary? parms,
        IReadOnlyDictionary<string, object?>? rawParameters, PrintClock printClock, ReportLayout? layout = null, long? availableCells = null)
    {
        if (string.IsNullOrWhiteSpace(report.GroupSelectionFormula) || report.Groups.Count == 0 || data.Rows.Count == 0)
            return data;

        string formula = report.GroupSelectionFormula.Trim();
        if (formula.Length == 0 || formula.Equals("true", StringComparison.OrdinalIgnoreCase))
            return data;

        // Record selection runs before group selection. Skip probing when record selection depends
        // on per-instance parent-linked parameters that are not yet bound at table-prep time.
        ISet<int>? selected = null;
        bool hasUnboundLinkParam = parms == null && !string.IsNullOrWhiteSpace(report.RecordSelectionFormula) &&
            report.RecordSelectionFormula.Contains("{?", StringComparison.Ordinal);

        DataColumn?[] groupColumns = new DataColumn?[report.Groups.Count], rankColumns = new DataColumn?[report.Groups.Count];
        var groupLevelByField = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < report.Groups.Count; i++)
        {
            var g = report.Groups[i];
            string field = g.FieldName.TrimStart('@');
            string qualified = string.IsNullOrEmpty(g.TableName) ? field : g.TableName + "." + field;
            groupColumns[i] = PrintData.FindColumn(data, qualified) ?? PrintData.FindColumn(data, field);
            // Formulas name a group in specified order by its own field.
            if (PrintGroupOrders.For(g) is { } named)
            {
                field = named.Field.TrimStart('@');
                qualified = field;
                rankColumns[i] = data.Columns[named.Rank];
                // Two numbers can print the same name.
                if (named.Value != null) groupColumns[i] = data.Columns[named.Value];
            }
            groupLevelByField.TryAdd(qualified, i);
            groupLevelByField.TryAdd(field, i);
            int dot = field.LastIndexOf('.');
            if (dot >= 0 && dot + 1 < field.Length)
                groupLevelByField.TryAdd(field[(dot + 1)..], i);
        }

        int targetLevel = 0;
        var aggregates = new List<AggregateSpec>();
        string rewritten = AggregateCall.Replace(formula, match =>
        {
            string fn = match.Groups[1].Value;
            string valueField = match.Groups[2].Value.Trim();
            string? groupField = match.Groups[3].Success ? match.Groups[3].Value.Trim() : null;
            int level = 0;
            if (groupField != null && TryResolveGroupLevel(groupField, groupLevelByField, out int resolved))
                level = resolved;
            if (level > targetLevel) targetLevel = level;
            string key = "__rptstudio_gagg_" + aggregates.Count.ToString(CultureInfo.InvariantCulture);
            aggregates.Add(new AggregateSpec(key, fn, valueField, level));
            return "{" + key + "}";
        });

        var functions = layout?.Functions;
        var predicate = new ReportFormula(rewritten);
        var definitions = report.Fields.OfType<FormulaField>()
            .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new ReportFormula(g.First().FormulaText, g.First().Syntax == FormulaSyntax.Basic) { DefaultValuesForNulls = g.First().DefaultValuesForNulls }, StringComparer.OrdinalIgnoreCase);
        SelectionProbe.GroupRow?[]? groupNumbers = null;
        if (GroupInputs(predicate, definitions, functions) is { } groupInputs)
        {
            if (hasUnboundLinkParam)
                throw new NotSupportedException("Group selection needs the subreport's bound record-selection parameters.");
            var ranked = await SelectionProbe.RankAsync(report, rdl, data, parms);
            groupNumbers = await SelectionProbe.GroupRowsAsync(report, rdl, ranked, parms, groupInputs.Names);
            targetLevel = report.Groups.Count - 1;
        }
        else if (!hasUnboundLinkParam)
            selected = await SelectionProbe.SelectedIndicesAsync(rdl, data, parms);

        // If any group column up to targetLevel is missing from the table, we cannot partition safely.
        for (int i = 0; i <= targetLevel; i++)
            if (groupNumbers == null && groupColumns[i] == null)
                return data;

        // Partition surviving row indices by composite group key at each level 0..targetLevel.
        var levelPartitions = new Dictionary<string, List<int>>[targetLevel + 1];
        for (int lvl = 0; lvl <= targetLevel; lvl++)
            levelPartitions[lvl] = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        var rowKeys = new string[data.Rows.Count];
        var rowLevelKeys = new string[data.Rows.Count][];
        for (int r = 0; r < data.Rows.Count; r++)
        {
            if (selected != null && !selected.Contains(r) || groupNumbers != null && groupNumbers[r] == null) continue;
            var keys = new string[targetLevel + 1];
            string prefix = "";
            for (int lvl = 0; lvl <= targetLevel; lvl++)
            {
                if (groupNumbers != null)
                    prefix = groupNumbers[r]!.Levels[lvl].ToString(CultureInfo.InvariantCulture);
                else
                {
                    string part = FormatKeyPart(data.Rows[r][groupColumns[lvl]!], PrintGroupOrders.For(report.Groups[lvl])?.Condition ?? report.Groups[lvl].Condition);
                    // Another value can have the text of a named group's name.
                    if (rankColumns[lvl] is { } rank) part = data.Rows[r][rank] + "\u001e" + part;
                    prefix = lvl == 0 ? part : prefix + "\u001f" + part;
                }
                keys[lvl] = prefix;
                if (!levelPartitions[lvl].TryGetValue(prefix, out var list))
                {
                    list = [];
                    levelPartitions[lvl][prefix] = list;
                }
                list.Add(r);
            }
            rowLevelKeys[r] = keys;
            rowKeys[r] = keys[targetLevel];
        }

        var targetPartitions = levelPartitions[targetLevel];
        if (targetPartitions.Count == 0)
            return data.Clone();

        var declaredParameters = report.Fields.OfType<ParameterField>().Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var tables = report.DataSources.SelectMany(s => s.Tables).ToList();
        string? primaryTable = tables.Count == 1 ? (string.IsNullOrEmpty(tables[0].Alias) ? tables[0].Name : tables[0].Alias) : null;

        Dictionary<string, object?> ReadRow(int index)
        {
            var row = data.Rows[index];
            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

            foreach (DataColumn col in data.Columns)
            {
                if (col.DataType == typeof(byte[])) continue;
                object? cell = row[col];
                if (cell is byte[] || (cell is string text && text.Length > 8192)) continue;
                object? val = NormalizeValue(cell);
                values[col.ColumnName] = val;
                int dot = col.ColumnName.LastIndexOf('.');
                if (dot >= 0 && dot + 1 < col.ColumnName.Length)
                    values.TryAdd(col.ColumnName[(dot + 1)..], val);
                else if (primaryTable != null)
                    values.TryAdd(primaryTable + "." + col.ColumnName, val);
            }

            if (parms != null)
            {
                foreach (DictionaryEntry entry in parms)
                {
                    if (entry.Key is string name)
                        values["?" + name] = NormalizeValue(entry.Value);
                }
            }
            if (rawParameters != null)
            {
                foreach (var (name, val) in rawParameters)
                    values["?" + name] = NormalizeValue(val);
            }
            return values;
        }

        // Aggregates read each selected record, while the predicate below sees one
        // representative per group. Reuse a formula's values across summaries and levels.
        var calculated = new Dictionary<string, object?[]>(StringComparer.OrdinalIgnoreCase);
        var inputs = new List<FormulaEngine.Rule>();
        var omitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void CollectOmitted(FormulaEngine.Check check)
        {
            // As in record projection, only declared database fields can be absent as SQL NULL.
            foreach (var reference in check.References)
                if (layout?.Inputs?.Nulls?.Fields.ContainsKey(reference.Name.ToLowerInvariant()) == true &&
                    PrintData.FindColumn(data, reference.Name) == null)
                    omitted.Add(reference.Name);
        }

        JsonElement BindRow(Dictionary<string, object?> values)
        {
            foreach (string field in omitted) values.TryAdd(field, null);
            var raw = JsonSerializer.SerializeToElement(values);
            return layout?.Inputs?.Bind(raw) ?? raw;
        }

        // Prompt answers repeat in every bound row. Stream both passes so a large prompt
        // or wide dataset never requires materializing a copy for every group at once.
        IEnumerable<(int Row, Dictionary<string, FormulaEngine.Answer> Answers)> Evaluate(
            IEnumerable<int> indices, Func<int, JsonElement> read, List<FormulaEngine.Rule> rules, bool groups = false)
        {
            int limit = 64;
            using var source = indices.GetEnumerator();
            while (source.MoveNext())
            {
                var rows = new List<JsonElement>(limit);
                var positions = new List<int>(limit);
                int bytes = 0;
                do
                {
                    var row = read(source.Current);
                    positions.Add(source.Current);
                    rows.Add(row);
                    bytes += JsonMarshal.GetRawUtf8Value(row).Length;
                } while (rows.Count < limit && bytes < FormulaEngine.MaxRequestBytes && source.MoveNext());

                var answers = Submit(rows.ToArray());
                for (int i = 0; i < rows.Count; i++) yield return (positions[i], answers[i]);
            }

            // The serialized rules and definitions also count toward the request limit.
            // Retry only independent rows on a resource limit. A single row must fit.
            Dictionary<string, FormulaEngine.Answer>[] Submit(JsonElement[] batch)
            {
                try
                {
                    return FormulaEngine.EvaluateRows(batch, definitions, rules, printClock, false, declaredParameters, functions,
                        groupSelection: groups, selections: layout?.Selections ?? new(report.RecordSelectionFormula ?? "", formula), inputs: layout?.Inputs);
                }
                catch (Exception ex) when (batch.Length > 1 && FormulaEngine.ReachedLimit(ex))
                {
                    int half = batch.Length / 2;
                    limit = Math.Min(limit, half);
                    return [.. Submit(batch[..half]), .. Submit(batch[half..])];
                }
            }
        }

        long remaining = availableCells ?? PrintData.MaxCells - (long)data.Rows.Count * data.Columns.Count;
        foreach (var name in aggregates.Select(a => a.ValueField).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!name.StartsWith('@')) continue;
            if (!definitions.TryGetValue(name[1..], out var field))
                throw new NotSupportedException($"Group selection cannot resolve the formula field {name}.");
            foreach (var check in Dependencies(field, definitions, functions))
            {
                if (check.Error != null) throw new NotSupportedException($"Group selection: {name}: {check.Error}");
                if (check.Variables.Count > 0 || FormulaDependencies.UsesRecord(check) || FormulaDependencies.UsesPage(check) ||
                    check.Identifiers.Contains("whileprintingrecords") || check.References.Any(r => r.After || r.Summary != null || r.Name.StartsWith('#')))
                    throw new NotSupportedException($"Group selection needs {name} to be a formula calculated for each record before printing.");
                CollectOmitted(check);
            }
            remaining -= data.Rows.Count;
            if (remaining < 0)
                throw new ArgumentException("Choose fewer rows or calculated fields. Print preview can contain up to two million cells.");
            calculated.Add(name, new object?[data.Rows.Count]);
            inputs.Add(new(name, new("{" + name + "}")));
        }
        if (inputs.Count > 0)
        {
            var records = targetPartitions.Values.SelectMany(rows => rows);
            foreach (var (index, answers) in Evaluate(records, index => BindRow(ReadRow(index)), inputs))
                foreach (var (name, answer) in answers)
                {
                    if (answer.Error != null)
                        throw new ArgumentException($"Group selection: {name} on row {index + 1}: {answer.Error}");
                    calculated[name][index] = answer.Value.ValueKind switch
                    {
                        JsonValueKind.Number => answer.Value.GetDouble(),
                        JsonValueKind.True or JsonValueKind.False => answer.Value.GetBoolean(),
                        JsonValueKind.String => answer.Value.GetString(),
                        JsonValueKind.Null => null,
                        _ => throw new NotSupportedException($"Group selection needs a scalar value for {name}.")
                    };
                }
        }

        // A predicate can read fields and named formulas independently of its summaries.
        omitted.Clear();
        if (layout?.Inputs?.Nulls != null)
            foreach (var check in Dependencies(predicate, definitions, functions)) CollectOmitted(check);
        JsonElement PredicateRow(int firstRowIndex)
        {
            var values = ReadRow(firstRowIndex);
            foreach (var agg in aggregates)
            {
                string aggKey = rowLevelKeys[firstRowIndex][agg.GroupLevel];
                var aggRows = levelPartitions[agg.GroupLevel][aggKey];
                var computed = calculated.GetValueOrDefault(agg.ValueField);
                var column = computed == null ? PrintData.FindColumn(data, agg.ValueField) : null;
                if (computed == null && column == null && agg.ValueField.Length != 0 &&
                    layout?.Inputs?.Nulls?.Fields.ContainsKey(agg.ValueField.ToLowerInvariant()) != true)
                    throw new NotSupportedException($"Group selection cannot resolve the database field {agg.ValueField}.");
                values[agg.Key] = ComputeAggregate(agg, data, column, aggRows, computed);
            }

            if (groupNumbers?[firstRowIndex] is { } printed)
            {
                values[PrintGroupNumbers.Input] = printed.Levels[targetLevel];
                foreach (var (name, value) in printed.Names) values[name] = value;
            }
            return BindRow(values);
        }

        var rules = new List<FormulaEngine.Rule> { new("keep", predicate) };
        var keptPartitions = new HashSet<string>(StringComparer.Ordinal);
        var representatives = targetPartitions.Values.Select(rows => rows[0]);
        foreach (var (index, answers) in Evaluate(representatives, PredicateRow, rules, groupNumbers != null))
        {
            if (!answers.TryGetValue("keep", out var answer))
                throw new InvalidDataException("The formula engine returned no group selection result.");
            if (answer.Error != null)
                throw new ArgumentException($"Group selection on row {index + 1}: {answer.Error}");
            if (IsTruthy(answer.Value))
                keptPartitions.Add(rowKeys[index]);
        }

        if (keptPartitions.Count == targetPartitions.Count)
            return data;

        var filtered = data.Clone();
        for (int r = 0; r < data.Rows.Count; r++)
        {
            if (selected != null && !selected.Contains(r)) continue;
            if (rowKeys[r] != null && keptPartitions.Contains(rowKeys[r]))
                filtered.ImportRow(data.Rows[r]);
        }
        return filtered;
    }

    internal sealed record PrintedInputs(FormulaEngine.AdjacentField[] Neighbors, FormulaEngine.GroupField[] Names);

    internal static PrintedInputs? GroupInputs(ReportFormula selection, IReadOnlyDictionary<string, ReportFormula> definitions,
        IReadOnlyDictionary<string, ReportFormula>? functions)
    {
        static bool MayUseGroups(ReportFormula f) => f.Text.Contains("GroupNumber", StringComparison.OrdinalIgnoreCase) ||
            f.Text.Contains("GroupName", StringComparison.OrdinalIgnoreCase);
        if (!MayUseGroups(selection) && !definitions.Values.Any(MayUseGroups) && functions?.Values.Any(MayUseGroups) != true) return null;
        var checks = Dependencies(selection, definitions, functions).ToList();
        var names = checks.SelectMany(c => c.Groups).Distinct().ToArray();
        return names.Length > 0 || checks.Any(c => c.Identifiers.Contains("groupnumber")) ?
            new(checks.SelectMany(c => c.Adjacent).Distinct().ToArray(), names) : null;
    }

    internal static IEnumerable<FormulaEngine.Check> Dependencies(ReportFormula selection, IReadOnlyDictionary<string, ReportFormula> definitions,
        IReadOnlyDictionary<string, ReportFormula>? functions)
    {
        var pending = new Queue<ReportFormula>();
        var visited = new HashSet<ReportFormula>();
        pending.Enqueue(selection);
        while (pending.TryDequeue(out var formula))
        {
            if (!visited.Add(formula)) continue;
            var check = FormulaEngine.CheckFormulas([formula], functions: functions)[0];
            yield return check;
            foreach (var name in check.Calls)
                // Under its own name the engine reads a custom function as one: its parameters and variables are its own.
                if (functions?.TryGetValue(name, out var callee) == true) pending.Enqueue(callee with { FunctionName = name });
            foreach (var reference in check.References)
                if (reference.Name.StartsWith('@') && definitions.TryGetValue(reference.Name[1..], out var field))
                    pending.Enqueue(field);
        }
    }

    private static bool TryResolveGroupLevel(string field, Dictionary<string, int> byField, out int level)
    {
        string trimmed = field.TrimStart('@');
        if (byField.TryGetValue(trimmed, out level)) return true;
        int dot = trimmed.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < trimmed.Length && byField.TryGetValue(trimmed[(dot + 1)..], out level))
            return true;
        level = 0;
        return false;
    }

    private static string FormatKeyPart(object? value, GroupCondition condition)
    {
        if (value == null || value == DBNull.Value) return "\u0000";
        if (condition != GroupCondition.EachValue && TryToDateTime(value, out var dt))
        {
            return condition switch
            {
                GroupCondition.Daily => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                GroupCondition.Weekly => dt.Date.AddDays(-(int)dt.DayOfWeek).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                GroupCondition.Biweekly => FormatBiweekly(dt),
                GroupCondition.Semimonthly => FormattableString.Invariant($"{dt.Year:D4}-{dt.Month:D2}-{(dt.Day <= 15 ? 1 : 2)}"),
                GroupCondition.Monthly => dt.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                GroupCondition.Quarterly => FormattableString.Invariant($"{dt.Year:D4}-Q{(dt.Month - 1) / 3 + 1}"),
                GroupCondition.Semiannually => FormattableString.Invariant($"{dt.Year:D4}-H{(dt.Month <= 6 ? 1 : 2)}"),
                GroupCondition.Annually => dt.Year.ToString("D4", CultureInfo.InvariantCulture),
                GroupCondition.ByHour => dt.ToString("yyyy-MM-dd HH", CultureInfo.InvariantCulture),
                GroupCondition.ByMinute => dt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                GroupCondition.BySecond => dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                GroupCondition.ByAmPm => dt.ToString("yyyy-MM-dd ", CultureInfo.InvariantCulture) + (dt.Hour < 12 ? "AM" : "PM"),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
            };
        }
        // 2.0 and 2.00 are one number.
        if (value is decimal number) return number.ToString("G29", CultureInfo.InvariantCulture);
        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    }

    private static string FormatBiweekly(DateTime dt)
    {
        var weekStart = dt.Date.AddDays(-(int)dt.DayOfWeek);
        var epoch = new DateTime(1970, 1, 4); // Sunday
        int days = (int)(weekStart - epoch).TotalDays;
        int period = days >= 0 ? days / 14 : (days - 13) / 14;
        return epoch.AddDays(period * 14).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static bool TryToDateTime(object value, out DateTime dt)
    {
        if (value is DateTime d) { dt = d; return true; }
        if (value is DateOnly o) { dt = o.ToDateTime(TimeOnly.MinValue); return true; }
        if (value is string s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out dt)) return true;
        dt = default;
        return false;
    }

    private static object? NormalizeValue(object? value) => value switch
    {
        null or DBNull => null,
        decimal d => (double)d,
        DateTime dt => new { date = dt.TimeOfDay == TimeSpan.Zero ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) },
        DateOnly d => new { date = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
        _ => value
    };

    private static object? ComputeAggregate(AggregateSpec aggregate, DataTable data, DataColumn? column, List<int> rows, object?[]? calculated)
    {
        string fn = aggregate.Function.ToLowerInvariant();
        if (aggregate.ValueField.Length == 0) return fn == "count" ? rows.Count : null;
        // An omitted declared column contributes the same values as a column of database nulls.
        object? Value(int index) => calculated != null ? calculated[index] : column == null ? null : data.Rows[index][column];
        if (fn == "count")
        {
            int count = 0;
            foreach (int r in rows)
                if (Value(r) is not null and not DBNull) count++;
            return count;
        }
        if (fn == "distinctcount")
        {
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            foreach (int r in rows)
            {
                object? v = Value(r);
                if (v is not null and not DBNull)
                    distinct.Add(Convert.ToString(v, CultureInfo.InvariantCulture) ?? "");
            }
            return distinct.Count;
        }

        var numbers = new List<double>();
        foreach (int r in rows)
        {
            object? v = Value(r);
            if (v is null or DBNull) continue;
            if (v is IConvertible && double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out double d))
                numbers.Add(d);
        }
        if (numbers.Count == 0) return fn == "sum" ? 0d : null;
        return fn switch
        {
            "sum" => numbers.Sum(),
            "average" or "avg" => numbers.Average(),
            "minimum" or "min" => numbers.Min(),
            "maximum" or "max" => numbers.Max(),
            _ => null
        };
    }

    private static bool IsTruthy(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined => false,
        JsonValueKind.Number => value.TryGetDouble(out double d) && d != 0,
        JsonValueKind.String => !string.IsNullOrEmpty(value.GetString()) &&
            !string.Equals(value.GetString(), "false", StringComparison.OrdinalIgnoreCase),
        _ => false
    };
}
