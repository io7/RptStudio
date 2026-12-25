using System.Data;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;

namespace RptStudio.Core;

/// <summary>
/// Which groups Crystal's group selection formula keeps. The print and the cross-tab preview share this rule.
/// The caller supplies the records that the record selection keeps, and the key of each record's group at every level.
/// </summary>
internal sealed class GroupSelection
{
    // One preview or print can hold this many values.
    internal const int MaxCells = 2_000_000;

    // A text or a comment that names a summary is none, and the name of a field can have a quote.
    private const string Summary = @"\b(Sum|Count|DistinctCount|Average|Avg|Minimum|Min|Maximum|Max)\s*\(\s*\{([^{}]+)\}(?:\s*,\s*\{([^{}]+)\})?\s*\)";
    private static readonly Regex AggregateCall = new(@"\{[^{}]*\}|//[^\r\n]*|""(?:""""|[^""])*""|'(?:''|[^'])*'|" + Summary, RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BasicAggregateCall = new(@"\{[^{}]*\}|'[^\r\n]*|\bRem\b[^\r\n]*|""(?:""""|[^""])*""|" + Summary, RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed record AggregateSpec(string Key, string Function, string ValueField, int GroupLevel);

    // A summary without a group counts every record that the record selection keeps.
    private const int WholeReport = -1;
    // The formula engine's result kind of a time. Its column has a date too.
    private const int Time = 5;

    private readonly string formula;
    private readonly List<AggregateSpec> aggregates = [];
    // The formulas that the selection reads, with their summaries replaced too.
    private readonly Dictionary<string, ReportFormula> definitions;

    /// <summary>The groups at this level are kept or left out: the innermost that the formula names, in a summary or as a field, unless the caller chooses.</summary>
    internal int TargetLevel { get; set; }

    internal bool HasSummaries => aggregates.Count > 0;

    /// <summary>The fields that the formula's summaries count.</summary>
    internal IEnumerable<string> ValueFields => aggregates.Select(a => a.ValueField);

    /// <summary>The formula with its summaries replaced by inputs that the rule supplies.</summary>
    internal ReportFormula Predicate { get; }

    private GroupSelection(string formula, Dictionary<string, int> levels, IReadOnlyDictionary<string, ReportFormula> definitions, IReadOnlyDictionary<string, ReportFormula>? functions)
    {
        this.formula = formula;
        this.definitions = definitions.ToDictionary(StringComparer.OrdinalIgnoreCase);
        Predicate = WithInputs(new(formula), levels);
        var pending = new Queue<ReportFormula>([Predicate]);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryDequeue(out var part))
            foreach (var reference in FormulaEngine.CheckFormulas([part], functions: functions)[0].References.Where(r => r.Summary == null))
                // Another table can have a column with the name of the group's.
                if (levels.TryGetValue(reference.Name, out int level)) TargetLevel = Math.Max(TargetLevel, level);
                else if (reference.Name.StartsWith('@') && visited.Add(reference.Name) && definitions.TryGetValue(reference.Name[1..], out var read))
                    pending.Enqueue(this.definitions[reference.Name[1..]] = WithInputs(read, levels));
    }

    // Each summary is a value that the rule supplies.
    private ReportFormula WithInputs(ReportFormula source, Dictionary<string, int> levels) => source with
    {
        Text = (source.Basic ? BasicAggregateCall : AggregateCall).Replace(source.Text, match =>
        {
            if (!match.Groups[1].Success) return match.Value;
            string? group = match.Groups[3].Success ? match.Groups[3].Value.Trim() : null;
            int level = group == null ? WholeReport : TryResolveGroupLevel(group, levels, out int resolved) ? resolved : 0;
            TargetLevel = Math.Max(TargetLevel, level);
            string key = "__rptstudio_gagg_" + aggregates.Count.ToString(CultureInfo.InvariantCulture);
            aggregates.Add(new(key, match.Groups[1].Value, match.Groups[2].Value.Trim(), level));
            return "{" + key + "}";
        })
    };

    /// <summary>Null for a formula that keeps every group.</summary>
    internal static GroupSelection? Read(string? formula, Dictionary<string, int> levels, IReadOnlyDictionary<string, ReportFormula> definitions, IReadOnlyDictionary<string, ReportFormula>? functions) =>
        formula?.Trim() is { Length: > 0 } text && !text.Equals("true", StringComparison.OrdinalIgnoreCase) ? new(text, levels, definitions, functions) : null;

    /// <summary>Adds the names by which a formula can mean the group at a level. The field of a group on a formula starts with "@".</summary>
    internal static void Name(Dictionary<string, int> levels, string table, string field, int level)
    {
        if (field.StartsWith('@')) levels.TryAdd(field, level);
        field = field.TrimStart('@');
        levels.TryAdd(table.Length == 0 ? field : table + "." + field, level);
        levels.TryAdd(field, level);
        int dot = field.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < field.Length) levels.TryAdd(field[(dot + 1)..], level);
    }

    /// <summary>The records that the rule reads, one table row each.</summary>
    internal sealed record Input(DataTable Data, IReadOnlyDictionary<string, ReportFormula> Definitions)
    {
        internal required PrintClock Clock { get; init; }
        internal string? PrimaryTable { get; init; }
        internal IReadOnlyList<string> Parameters { get; init; } = [];
        /// <summary>The answers of the prompts by name, without the question mark. A later one replaces an earlier one.</summary>
        internal IReadOnlyList<KeyValuePair<string, object?>> Answers { get; init; } = [];
        /// <summary>The answers that a record has itself. A general one goes first.</summary>
        internal Func<int, IEnumerable<KeyValuePair<string, object?>>>? RowAnswers { get; init; }
        internal ReportLayout? Layout { get; init; }
        internal string RecordSelection { get; init; } = "";
        internal long? AvailableCells { get; init; }
        /// <summary>The keys of every record that the summaries count, where some of them have no printed group.</summary>
        internal IReadOnlyList<string[]?>? Counted { get; init; }
        /// <summary>The numbers and names of a record's groups in the printed order, where the formula reads them.</summary>
        internal Func<int, IEnumerable<KeyValuePair<string, object?>>>? Groups { get; init; }
    }

    /// <summary>The records of the groups that are kept, or null when all are. The keys of a record name its group at
    /// each level down to TargetLevel, and are null for a record that the record selection leaves out.</summary>
    internal HashSet<int>? Keep(Input input, IReadOnlyList<string[]?> keys)
    {
        var (data, definitions, layout) = (input.Data, input.Definitions, input.Layout);
        var functions = layout?.Functions;
        var printClock = input.Clock;
        var levelPartitions = Enumerable.Range(0, TargetLevel + 1).Select(_ => new Dictionary<string, List<int>>(StringComparer.Ordinal)).ToArray();
        var counted = input.Counted ?? keys;
        for (int r = 0; r < counted.Count; r++)
            for (int level = 0; counted[r] is { } own && level <= TargetLevel; level++)
            {
                if (!levelPartitions[level].TryGetValue(own[level], out var list)) levelPartitions[level].Add(own[level], list = []);
                list.Add(r);
            }

        var targetPartitions = Enumerable.Range(0, keys.Count).Where(r => keys[r] != null).GroupBy(r => keys[r]![TargetLevel], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        if (targetPartitions.Count == 0) return [];
        int[] report = Enumerable.Range(0, counted.Count).Where(r => counted[r] != null).ToArray();
        IReadOnlyList<int> Members(int level, int record) => level == WholeReport ? report : levelPartitions[level][counted[record]![level]];
        // A time in the data has a date too. A formula can have its answers in a column of its own.
        var times = (layout?.Inputs?.Types ?? new Dictionary<string, int>()).Where(t => t.Value == Time).Select(t =>
            t.Key.StartsWith('@') && definitions.GetValueOrDefault(t.Key[1..])?.Text is ['{', .. var stored, '}'] ? stored : t.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Dictionary<string, object?> ReadRow(int index)
        {
            var row = data.Rows[index];
            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

            foreach (DataColumn col in data.Columns)
            {
                if (col.DataType == typeof(byte[])) continue;
                object? cell = row[col];
                if (cell is byte[] || (cell is string text && text.Length > 8192)) continue;
                object? val = NormalizeValue(cell is DateTime moment && times.Contains(col.ColumnName) ? TimeOnly.FromDateTime(moment) : cell);
                values[col.ColumnName] = val;
                int dot = col.ColumnName.LastIndexOf('.');
                if (dot >= 0 && dot + 1 < col.ColumnName.Length)
                    values.TryAdd(col.ColumnName[(dot + 1)..], val);
                else if (input.PrimaryTable != null)
                    values.TryAdd(input.PrimaryTable + "." + col.ColumnName, val);
            }

            foreach (var (name, value) in input.Answers) values["?" + name] = NormalizeValue(value);
            foreach (var (name, value) in input.RowAnswers?.Invoke(index) ?? []) values.TryAdd("?" + name, NormalizeValue(value));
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
                    FindColumn(data, reference.Name) == null)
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
            IEnumerable<int> indices, Func<int, JsonElement> read, List<FormulaEngine.Rule> rules, IReadOnlyDictionary<string, ReportFormula> definitions, bool groups = false)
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
                    return FormulaEngine.EvaluateRows(batch, definitions, rules, printClock, false, input.Parameters, functions,
                        groupSelection: groups, selections: layout?.Selections ?? new(input.RecordSelection, formula), inputs: layout?.Inputs);
                }
                catch (Exception ex) when (batch.Length > 1 && FormulaEngine.ReachedLimit(ex))
                {
                    int half = batch.Length / 2;
                    limit = Math.Min(limit, half);
                    return [.. Submit(batch[..half]), .. Submit(batch[half..])];
                }
            }
        }

        long remaining = input.AvailableCells ?? MaxCells - (long)data.Rows.Count * data.Columns.Count;
        foreach (var name in aggregates.Select(a => a.ValueField).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!name.StartsWith('@')) continue;
            if (!definitions.TryGetValue(name[1..], out var field))
                throw new NotSupportedException($"Group selection cannot resolve the formula field {name}.");
            foreach (var check in Dependencies(field, definitions, functions))
            {
                if (check.Error != null) throw new NotSupportedException($"Group selection: {name}: {check.Error}");
                if (!HasRecordValue(check))
                    throw new NotSupportedException($"Group selection needs {name} to be a formula calculated for each record before printing.");
                CollectOmitted(check);
            }
            remaining -= data.Rows.Count;
            if (remaining < 0)
                throw new ArgumentException("Choose fewer rows or calculated fields. Print preview can contain up to two million cells.");
            calculated.Add(name, new object?[data.Rows.Count]);
            inputs.Add(new(name, new("{" + name + "}")));
        }
        // Only the records that a summary counts: a formula can fail on another record.
        foreach (var level in inputs.GroupBy(i => aggregates.Where(a => a.ValueField.Equals(i.Id, StringComparison.OrdinalIgnoreCase)).Min(a => a.GroupLevel)))
        {
            var records = targetPartitions.Values.Select(rows => Members(level.Key, rows[0])).Distinct().SelectMany(rows => rows);
            foreach (var (index, answers) in Evaluate(records, index => BindRow(ReadRow(index)), level.ToList(), definitions))
                foreach (var (name, answer) in answers)
                {
                    if (answer.Error != null)
                        throw new ArgumentException($"Group selection: {name} on row {index + 1}: {answer.Error}");
                    calculated[name][index] = answer.Iso != null && TemporalDisplay.TryParseTemporal(answer.Iso, out var date) ? date : answer.Value.ValueKind switch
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
            foreach (var check in Dependencies(Predicate, this.definitions, functions)) CollectOmitted(check);
        var totals = new Dictionary<(string Key, string Group), object?>();
        JsonElement PredicateRow(int firstRowIndex)
        {
            var values = ReadRow(firstRowIndex);
            foreach (var agg in aggregates)
            {
                string aggKey = agg.GroupLevel == WholeReport ? "" : counted[firstRowIndex]![agg.GroupLevel];
                if (totals.TryGetValue((agg.Key, aggKey), out object? known))
                {
                    values[agg.Key] = known;
                    continue;
                }
                var aggRows = Members(agg.GroupLevel, firstRowIndex);
                var computed = calculated.GetValueOrDefault(agg.ValueField);
                var column = computed == null ? FindColumn(data, agg.ValueField) : null;
                if (computed == null && column == null && agg.ValueField.Length != 0 &&
                    layout?.Inputs?.Nulls?.Fields.ContainsKey(agg.ValueField.ToLowerInvariant()) != true)
                    throw new NotSupportedException($"Group selection cannot resolve the database field {agg.ValueField}.");
                totals[(agg.Key, aggKey)] = values[agg.Key] = ComputeAggregate(agg, data, column, aggRows, computed, layout?.Inputs);
            }

            if (input.Groups != null)
                foreach (var (name, value) in input.Groups(firstRowIndex)) values[name] = value;
            return BindRow(values);
        }

        var rules = new List<FormulaEngine.Rule> { new("keep", Predicate) };
        var keptPartitions = new HashSet<string>(StringComparer.Ordinal);
        var representatives = targetPartitions.Values.Select(rows => rows[0]);
        foreach (var (index, answers) in Evaluate(representatives, PredicateRow, rules, this.definitions, input.Groups != null))
        {
            if (!answers.TryGetValue("keep", out var answer))
                throw new InvalidDataException("The formula engine returned no group selection result.");
            if (answer.Error != null)
                throw new ArgumentException($"Group selection on row {index + 1}: {answer.Error}");
            if (IsTruthy(answer.Value))
                keptPartitions.Add(keys[index]![TargetLevel]);
        }

        return keptPartitions.Count == targetPartitions.Count ? null
            : targetPartitions.Where(p => keptPartitions.Contains(p.Key)).SelectMany(p => p.Value).ToHashSet();
    }

    /// <summary>Whether a formula has a value for each record before the report prints.</summary>
    internal static bool HasRecordValue(FormulaEngine.Check check) => check.Error == null && check.Variables.Count == 0 &&
        !FormulaDependencies.UsesRecord(check) && !FormulaDependencies.UsesPage(check) && !check.Identifiers.Contains("whileprintingrecords") &&
        !check.References.Any(r => r.After || r.Summary != null || r.Name.StartsWith('#'));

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

    internal static DataColumn? FindColumn(DataTable data, string fieldName)
    {
        string trimmed = fieldName.TrimStart('@');
        foreach (DataColumn col in data.Columns)
            if (string.Equals(col.ColumnName, trimmed, StringComparison.OrdinalIgnoreCase))
                return col;
        string underscored = trimmed.Replace('.', '_');
        foreach (DataColumn col in data.Columns)
            if (string.Equals(col.ColumnName, underscored, StringComparison.OrdinalIgnoreCase))
                return col;
        int dot = trimmed.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < trimmed.Length)
        {
            string shortName = trimmed[(dot + 1)..];
            foreach (DataColumn col in data.Columns)
                if (string.Equals(col.ColumnName, shortName, StringComparison.OrdinalIgnoreCase))
                    return col;
        }
        return null;
    }

    private static bool TryResolveGroupLevel(string field, Dictionary<string, int> byField, out int level)
    {
        string trimmed = field.TrimStart('@');
        if (byField.TryGetValue(field, out level) || byField.TryGetValue(trimmed, out level)) return true;
        int dot = trimmed.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < trimmed.Length && byField.TryGetValue(trimmed[(dot + 1)..], out level))
            return true;
        level = 0;
        return false;
    }

    /// <summary>The text that tells one group of a level from another.</summary>
    internal static string FormatKeyPart(object? value, GroupCondition condition)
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
        if (value is TimeOnly time) return time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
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
        TimeOnly t => new { date = t.ToString("HH:mm:ss", CultureInfo.InvariantCulture) },
        _ => value
    };

    /// <summary>What a database null of a field prints and counts as: null, unless the report converts such nulls. A date stays empty.</summary>
    internal static object? Empty(string field, FormulaNulls? nulls) => nulls?.ConvertDatabase != true ? null
        : nulls.Fields.GetValueOrDefault(field.ToLowerInvariant()) switch { 1 or 2 => 0d, 3 => false, 7 => "", _ => null };

    private static object? ComputeAggregate(AggregateSpec aggregate, DataTable data, DataColumn? column, IReadOnlyList<int> rows, object?[]? calculated, FormulaInputs? inputs)
    {
        string fn = aggregate.Function.ToLowerInvariant();
        if (aggregate.ValueField.Length == 0) return fn == "count" ? rows.Count : null;
        // The engine's result kind of the field or formula: 1 number, 2 currency.
        int kind = inputs?.Types.GetValueOrDefault(aggregate.ValueField) ?? 0;
        object? empty = calculated != null ? null : Empty(aggregate.ValueField, inputs?.Nulls);
        // An omitted declared column contributes the same values as a column of database nulls.
        object? Value(int index) => (calculated != null ? calculated[index] : column == null ? null : data.Rows[index][column]) switch
        {
            null or DBNull => empty,
            DateTime moment when kind == Time => TimeOnly.FromDateTime(moment),
            var value => value
        };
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
                if (v is not null and not DBNull) distinct.Add(FormatKeyPart(v, GroupCondition.EachValue));
            }
            return distinct.Count;
        }

        // The highest or lowest text or date, compared as the print engine does. It prints with the invariant culture.
        if (kind is not (1 or 2) && fn is ("minimum" or "min" or "maximum" or "max") && rows.Select(Value).FirstOrDefault(v => v != null) is string or DateTime or TimeOnly or bool)
        {
            object? extreme = null;
            foreach (object? v in rows.Select(Value))
                if (v != null && (extreme == null || (fn.StartsWith("max", StringComparison.Ordinal) ? Compare(v, extreme) > 0 : Compare(v, extreme) < 0))) extreme = v;
            return NormalizeValue(extreme);

            static int Compare(object a, object b) => (a, b) switch
            {
                (DateTime x, DateTime y) => x.CompareTo(y),
                (TimeOnly x, TimeOnly y) => x.CompareTo(y),
                (bool x, bool y) => x.CompareTo(y),
                _ => string.Compare(Convert.ToString(a, CultureInfo.InvariantCulture), Convert.ToString(b, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, CompareOptions.None)
            };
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
        var sum = new ExactSum();
        numbers.ForEach(sum.Add);
        return fn switch
        {
            "sum" => sum.Total,
            "average" or "avg" => sum.Average(numbers.Count),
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
