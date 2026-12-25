using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;

namespace RptStudio.Core;

internal sealed record FormulaNulls(IReadOnlyDictionary<string, int> Fields, bool ConvertDatabase)
{
    internal static IReadOnlyDictionary<string, int> DatabaseTypes(List<SchemaColumn> schema, NativeDatabaseFields database)
    {
        var types = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in schema.GroupBy(c => c.Source, StringComparer.OrdinalIgnoreCase))
        {
            var codes = group.Select(c => c.Type).Distinct().Take(2).ToArray();
            if (codes is [>= 0 and <= 255]) types[group.Key] = Kind((byte)codes[0]);
        }
        foreach (var field in database.Declared) types[field.Source] = Kind(field.NativeType!.Type);
        var result = types.ToDictionary(p => p.Key.ToLowerInvariant(), p => p.Value);
        foreach (var group in types.GroupBy(p => p.Key.Split('.')[^1], StringComparer.OrdinalIgnoreCase))
            if (group.Take(2).Count() == 1) result.TryAdd(group.Key.ToLowerInvariant(), group.First().Value);
        return result;

        // A Decimal of the query (16) is a Number in the design, as in NativeTableSession.
        static int Kind(byte code) => code switch { 12 or 13 => 7, 16 => 1, _ => ReportScripts.ResultKind(code) };
    }
}

// The native document stores its local calendar day and seconds since midnight.
internal sealed record SavedReportClock(int Day, int Seconds);

// A report's database schema determines which JSON strings are dates and which
// unqualified names can be resolved to a single table.
internal sealed class FormulaInputs
{
    private const string DateTimeFormat = "yyyy-MM-dd HH:mm:ss";
    private readonly Dictionary<string, string> dateFormats = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> aliases = new(StringComparer.OrdinalIgnoreCase);

    internal static IEnumerable<(string Table, string Column, string Type)> Columns(ReportDefinition report) =>
        report.DataSources.SelectMany(s => s.Tables).SelectMany(t => t.Columns.Select(c =>
            (t.Alias.Length > 0 ? t.Alias : t.Name, c.Name, c.DataType)))
            .Concat(report.Fields.OfType<DatabaseField>().Select(f => (f.TableName, f.ColumnName, f.DataType)));

    internal FormulaNulls? Nulls { get; }
    // "Database Server is Case-Insensitive", which text comparisons follow.
    internal bool IgnoreTextCase { get; }
    internal SavedReportClock? Modification { get; }
    internal IReadOnlyDictionary<string, int> Types { get; }
    internal IReadOnlyDictionary<string, NativeParameterPrompt> Prompts { get; }
    internal FormulaInputs(ReportDefinition report, FormulaNulls? nulls = null, IEnumerable<KeyValuePair<string, int>>? referenceTypes = null,
        SavedReportClock? modification = null, IReadOnlyDictionary<string, NativeParameterPrompt>? prompts = null)
    {
        Nulls = nulls;
        IgnoreTextCase = report.CaseInsensitiveStrings;
        Modification = modification;
        Prompts = prompts ?? new Dictionary<string, NativeParameterPrompt>();
        var types = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (nulls != null)
            foreach (var field in nulls.Fields) types[field.Key] = field.Value;
        foreach (var (name, kind) in referenceTypes ?? []) types[name.ToLowerInvariant()] = kind;
        foreach (var parameter in report.Fields.OfType<ParameterField>().Where(f => !f.AllowMultipleValues))
        {
            int kind = parameter.DataType switch {
                "Currency" => 2, "Float64" when parameter.Currency => 2,
                "Float64" or "Float32" or "Int64" or "Int32" or "Int16" or "Decimal" => 1, _ => 0 };
            if (kind != 0) types["?" + parameter.Name.ToLowerInvariant()] = kind;
        }
        foreach (var prompt in Prompts.Values) types["?" + prompt.Name.ToLowerInvariant()] = prompt.FormulaType;
        Types = types;
        var nativeDates = report.Fields.OfType<DatabaseField>().Where(f => f.DataType == "DateTime")
            .GroupBy(f => f.TableName.Length == 0 ? f.ColumnName : f.TableName + "." + f.ColumnName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.All(f => f.DateOnly) ? "yyyy-MM-dd" : g.All(f => f.TimeOnly) ? "HH:mm:ss" : DateTimeFormat,
                StringComparer.OrdinalIgnoreCase);
        foreach (var group in Columns(report).GroupBy(c => c.Column, StringComparer.OrdinalIgnoreCase))
        {
            var tables = group.Where(c => c.Table.Length > 0).GroupBy(c => c.Table, StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var table in tables)
            {
                string name = table.Key + "." + group.Key;
                if (table.All(c => c.Type == "DateTime")) dateFormats[name] = nativeDates.GetValueOrDefault(name, DateTimeFormat);
            }
            if (tables.Length == 1) aliases[group.Key] = tables[0].Key + "." + group.Key;
            if (group.All(c => c.Type == "DateTime"))
                dateFormats[group.Key] = tables.Length == 1 ? dateFormats[aliases[group.Key]] : nativeDates.GetValueOrDefault(group.Key, DateTimeFormat);
        }
    }

    // Null for a column that is not declared as a date or time. A Time column has "HH:mm:ss".
    internal string? DateFormat(string column) => dateFormats.GetValueOrDefault(column);

    // A preview row can answer a parameter for itself, as {?name}. Check it as given, before
    // saved selections are added to it.
    internal void CheckRowAnswers(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object) return;
        foreach (var field in row.EnumerateObject())
            if (field.Name.StartsWith('?')) Prompts.GetValueOrDefault(field.Name[1..])?.CheckListEntries(field.Value);
    }

    internal JsonElement Bind(JsonElement record, JsonElement boundPrompts = default)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in record.EnumerateObject())
        {
            var value = field.Value;
            var prompt = field.Name.StartsWith('?') ? Prompts.GetValueOrDefault(field.Name[1..]) : null;
            if (prompt is { Multiple: true, Discrete: true, Range: false })
            {
                if (value.ValueKind != JsonValueKind.Null) value = prompt.BindArray(value, alreadyBound: true);
                else if (!prompt.Optional) throw new ArgumentException($"Supply a value for required parameter '{prompt.Name}'.");
            }
            else if (prompt is { Range: true } && value.ValueKind != JsonValueKind.Null)
                value = prompt.BindRanges(value);
            else if (prompt is { Multiple: false, Range: false, NativeType: 9 or 10 or 15 } && value.ValueKind != JsonValueKind.Null)
                value = prompt.BindTemporal(value);
            else if (prompt is { Multiple: false, Range: false } && value.ValueKind == JsonValueKind.Array)
                prompt.CheckSingleShape(value);
            else if (value.ValueKind == JsonValueKind.Number && Types.GetValueOrDefault(field.Name) == 2)
                value = JsonSerializer.SerializeToElement(new { currency = value });
            else if (value.ValueKind == JsonValueKind.String && field.Name.StartsWith('?') && Types.GetValueOrDefault(field.Name) is 1 or 2 &&
                ParameterAnswer.Number(value.GetString()!) is { } number)
                value = Types[field.Name] == 2 ? JsonSerializer.SerializeToElement(new { currency = number }) : JsonSerializer.SerializeToElement(number);
            // A time can come with a date, as from the report engine: a parameter, a formula or a computed column.
            else if (Types.GetValueOrDefault(field.Name) == TimeValues.Kind && TimeValues.TryRead(value, out var time))
                value = JsonSerializer.SerializeToElement(new { date = time.ToString("HH:mm:ss", CultureInfo.InvariantCulture) });
            else if (dateFormats.TryGetValue(field.Name, out var format) && value.ValueKind == JsonValueKind.String)
            {
                if (!value.TryGetDateTime(out var date))
                    throw new ArgumentException($"Use an ISO date for '{field.Name}'.");
                value = JsonSerializer.SerializeToElement(new { date = date.ToString(format, CultureInfo.InvariantCulture) });
            }
            if (!fields.TryAdd(field.Name, value)) throw new ArgumentException($"Duplicate input field '{field.Name}'.");
        }
        foreach (var field in record.EnumerateObject())
            if (aliases.TryGetValue(field.Name, out var qualified)) fields.TryAdd(qualified, fields[field.Name]);
        // Match print projection. Explicit row values take precedence.
        if (boundPrompts.ValueKind == JsonValueKind.Object)
            foreach (var prompt in boundPrompts.EnumerateObject()) fields.TryAdd(prompt.Name, prompt.Value);
        return JsonSerializer.SerializeToElement(fields);
    }
}

// One civil date and time for a complete preview, including all pages and subreports.
internal readonly record struct PrintClock(DateOnly? Date, TimeOnly? Time, DateTime StartedAt, SavedReportClock? Stored = null)
{
    // A later drill-down retains the main print time but evaluates Now on the workstation again.
    private DateTime EvaluatedAt { get; init; } = StartedAt;
    internal string LocalTimeText => Majorsilence.Crystal.Parser.MachineFormats.Current.ClockText(EvaluatedAt);

    // The clock as one value, for a date or time that the print engine formats itself.
    internal DateTime Moment
    {
        get
        {
            var stored = PrintDateAndTime.From(Stored);
            var date = Date ?? (stored.Date == null ? DateOnly.FromDateTime(StartedAt) : DateOnly.Parse(stored.Date, CultureInfo.InvariantCulture));
            var time = Time ?? (stored.Time == null ? TimeOnly.FromDateTime(StartedAt) : TimeOnly.Parse(stored.Time, CultureInfo.InvariantCulture));
            return date.ToDateTime(time);
        }
    }

    internal static PrintClock Read(JsonElement input = default, SavedReportClock? stored = null, DateTime? startedAt = null)
    {
        var evaluatedAt = DateTime.Now;
        var local = startedAt ?? evaluatedAt;
        DateOnly? date = stored == null ? DateOnly.FromDateTime(local) : null;
        TimeOnly? time = stored == null ? new TimeOnly(local.Hour, local.Minute, local.Second) : null;
        if (input.ValueKind == JsonValueKind.Object)
        {
            if (input.TryGetProperty("reportDate", out var day))
            {
                if (day.ValueKind != JsonValueKind.String ||
                    !DateOnly.TryParseExact(day.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                    throw new ArgumentException("Use YYYY-MM-DD for reportDate.");
                date = parsed;
            }
            if (input.TryGetProperty("reportTime", out var clock))
            {
                if (clock.ValueKind != JsonValueKind.String ||
                    !TimeOnly.TryParseExact(clock.GetString(), "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                    throw new ArgumentException("Use HH:mm:ss for reportTime.");
                time = parsed;
            }
        }
        return new(date, time, local, stored) { EvaluatedAt = evaluatedAt };
    }

    public static implicit operator PrintClock(DateOnly day) => new(day, TimeOnly.MinValue, day.ToDateTime(TimeOnly.MinValue));
}

internal static class RecordFormulas
{
    // Evaluate a report's record selection formula per input row using the same
    // typed field/prompt bindings and batching limits as formula projection.
    internal static IEnumerable<JsonElement> Filter(IEnumerable<JsonElement> records, ReportLayout? layout,
        PrintClock printClock, IReadOnlyDictionary<string, JsonElement>? promptValues = null)
    {
        if (layout == null || string.IsNullOrWhiteSpace(layout.Selections.Record) ||
            NativeFormula.IsCommentsOnly(layout.Selections.Record.ReplaceLineEndings("\n"), basic: false)) return records;
        var selection = new ReportFormula(layout.Selections.Record);
        var prompts = ValidateSelection(layout, selection);
        return FilterRows();

        IEnumerable<JsonElement> FilterRows()
        {
            var rules = new List<FormulaEngine.Rule> { new("keep", selection) };
            JsonElement boundPrompts = default;
            if (promptValues is { Count: > 0 })
            {
                var rawPrompts = JsonSerializer.SerializeToElement(promptValues);
                boundPrompts = layout.Inputs != null ? layout.Inputs.Bind(rawPrompts) : rawPrompts;
                ValidateRanges(boundPrompts, prompts, layout.Inputs?.IgnoreTextCase == true);
            }
            var evaluator = new RowEvaluator(layout, rules, printClock, boundPrompts);

            bool checkedGlobal = false;
            int offset = 0;
            bool sawRow = false;
            foreach (var batch in records.Chunk(evaluator.Window))
            {
                sawRow = true;
                var bound = new JsonElement[batch.Length];
                for (int i = 0; i < batch.Length; i++)
                {
                    if (batch[i].ValueKind != JsonValueKind.Object)
                        throw new ArgumentException("Every preview row must be a JSON object.");
                    bound[i] = BindRow(batch[i], layout.Inputs, boundPrompts);
                    if (prompts.Count == 0) continue;
                    if (batch[i].EnumerateObject().Any(field => prompts.ContainsKey(field.Name)))
                    {
                        RequireSelectionAnswers(bound[i], prompts);
                        ValidateRanges(bound[i], prompts, layout.Inputs?.IgnoreTextCase == true);
                    }
                    else if (!checkedGlobal)
                    {
                        RequireSelectionAnswers(boundPrompts, prompts);
                        checkedGlobal = true;
                    }
                }
                var results = evaluator.Evaluate(bound);
                for (int i = 0; i < batch.Length; i++)
                {
                    var answer = results[i]["keep"];
                    if (answer.Error is { } error)
                        throw new ArgumentException($"Record selection on row {offset + i + 1}: {error}");
                    if (answer.Value.ValueKind == JsonValueKind.True) yield return batch[i];
                    else if (answer.Value.ValueKind is not (JsonValueKind.False or JsonValueKind.Null))
                        throw new ArgumentException($"Record selection on row {offset + i + 1} must return a Boolean value.");
                }
                offset += batch.Length;
            }
            if (!sawRow) RequireSelectionAnswers(boundPrompts, prompts);
        }
    }

    private static JsonElement BindRow(JsonElement row, FormulaInputs? inputs, JsonElement boundPrompts)
    {
        if (inputs != null) return inputs.Bind(row, boundPrompts);
        if (boundPrompts.ValueKind != JsonValueKind.Object) return row;
        var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in row.EnumerateObject())
            if (!fields.TryAdd(field.Name, field.Value)) throw new ArgumentException($"Duplicate input field '{field.Name}'.");
        foreach (var prompt in boundPrompts.EnumerateObject()) fields.TryAdd(prompt.Name, prompt.Value);
        return JsonSerializer.SerializeToElement(fields);
    }

    // A standalone child grid has no parent row to supply a link value.
    // Check effective answers, including row overrides, before computing any totals.
    internal static void RequireSelectionAnswers(JsonElement values, Dictionary<string, NativeParameterPrompt> prompts)
    {
        if (prompts.Count == 0) return;
        var supplied = new Dictionary<string, JsonValueKind>(StringComparer.OrdinalIgnoreCase);
        if (values.ValueKind == JsonValueKind.Object)
            foreach (var field in values.EnumerateObject())
                if (prompts.ContainsKey(field.Name)) supplied[field.Name] = field.Value.ValueKind;
        foreach (var (key, prompt) in prompts)
        {
            if (!supplied.TryGetValue(key, out var kind))
            {
                if (!prompt.Optional || prompt.Multiple)
                    throw new ArgumentException($"Missing parameter values. Supply '{prompt.Name}'." + (prompt.Optional ? " Use null for No Value." : ""));
            }
            else if (!prompt.Optional && kind == JsonValueKind.Null)
                throw new ArgumentException($"Supply a value for required parameter '{prompt.Name}'.");
        }
    }

    // BindRanges has already normalized numeric and temporal endpoints.
    private static void ValidateRanges(JsonElement values, Dictionary<string, NativeParameterPrompt> prompts, bool ignoreCase)
    {
        if (prompts.Count == 0) return;
        foreach (var field in values.EnumerateObject())
        {
            if (!prompts.TryGetValue(field.Name, out var prompt) || !prompt.Range) continue;
            if (field.Value.ValueKind == JsonValueKind.Null)
            {
                if (prompt.Multiple && !prompt.Optional)
                    throw new ArgumentException($"Supply a value for required parameter '{prompt.Name}'.");
                continue;
            }
            if (prompt.Multiple)
                foreach (var interval in field.Value.EnumerateArray()) CheckBounds(interval);
            else CheckBounds(field.Value);

            void CheckBounds(JsonElement interval)
            {
                if (!interval.TryGetProperty("lower", out var lo) || lo.ValueKind == JsonValueKind.Null ||
                    !interval.TryGetProperty("upper", out var hi) || hi.ValueKind == JsonValueKind.Null) return;
                bool reversed = prompt.NativeType switch
                {
                    6 => lo.GetDecimal() > hi.GetDecimal(),
                    11 => FormulaEngine.CompareText(lo.GetString()!, hi.GetString()!, ignoreCase) > 0,
                    7 => lo.GetProperty("currency").GetDecimal() > hi.GetProperty("currency").GetDecimal(),
                    _ => string.CompareOrdinal(lo.GetProperty("date").GetString(), hi.GetProperty("date").GetString()) > 0
                };
                if (reversed) throw new ArgumentException($"The lower bound of '{prompt.Name}' exceeds its upper bound.");
            }
        }
    }

    private static Dictionary<string, NativeParameterPrompt> ValidateSelection(ReportLayout layout, ReportFormula selection)
    {
        var prompts = new Dictionary<string, NativeParameterPrompt>(StringComparer.OrdinalIgnoreCase);
        var types = layout.Inputs?.Types;
        var root = FormulaEngine.CheckFormulas([selection], types, layout.Functions)[0];
        if (root.Error is { } rootError)
            throw new ArgumentException($"Record selection: {rootError}");
        if (root.ResultKind is not (0 or 3))
            throw new ArgumentException("Record selection must return a Boolean value.");
        RejectUnsupported(root, "Record selection");

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = ReferencedFormulas(root);
        while (pending.Length > 0)
        {
            var batch = new List<(string Name, ReportFormula Formula)>();
            foreach (string name in pending)
                if (visited.Add(name) && layout.Formulas.TryGetValue(name, out var formula))
                    batch.Add((name, formula));
            if (batch.Count == 0) break;
            var checks = FormulaEngine.CheckFormulas(batch.Select(item => item.Formula).ToArray(), types, layout.Functions);
            var next = new List<string>();
            for (int i = 0; i < batch.Count; i++)
            {
                if (checks[i].Error is { } error)
                    throw new ArgumentException($"Record selection (@{batch[i].Name}): {error}");
                RejectUnsupported(checks[i], $"Record selection (@{batch[i].Name})");
                next.AddRange(ReferencedFormulas(checks[i]));
            }
            pending = next.ToArray();
        }
        return prompts;

        static string[] ReferencedFormulas(FormulaEngine.Check check) =>
            check.References.Where(r => r.Name.StartsWith('@')).Select(r => r.Name[1..])
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        void RejectUnsupported(FormulaEngine.Check check, string label)
        {
            foreach (var reference in check.References)
                if (reference.Name.StartsWith('?') && layout.Inputs?.Prompts.GetValueOrDefault(reference.Name[1..]) is { } prompt)
                {
                    bool linked = layout.IsParentParameter(prompt.Name);
                    prompts.TryAdd(reference.Name, linked ? prompt with { Optional = false } : prompt);
                }
            if (check.References.Any(r => r.Summary != null))
                throw new ArgumentException($"{label} uses a summary function, which cross-tab preview does not support.");
            if (check.References.Any(r => r.Name.StartsWith('#')))
                throw new ArgumentException($"{label} uses a running total, which cross-tab preview does not support.");
            if (check.References.Any(r => r.After))
                throw new ArgumentException($"{label} uses EvaluateAfter, which cross-tab preview does not support.");
            if (check.Variables.Count != 0)
                throw new ArgumentException($"{label} uses a report variable, which cross-tab preview does not support.");
            if (check.Adjacent.Count != 0)
                throw new ArgumentException($"{label} uses Previous or Next, which cross-tab preview does not support.");
            if (check.Groups.Count != 0 || check.Identifiers.Contains("groupnumber"))
                throw new ArgumentException($"{label} depends on report groups, which cross-tab preview does not support.");
            if (check.Identifiers.Any(id => id is "pagenumber" or "totalpagecount" or "pagenofm"
                or "recordnumber" or "onfirstrecord" or "onlastrecord"
                or "whileprintingrecords" or "whilereadingrecords" or "beforereadingrecords"))
                throw new ArgumentException($"{label} depends on print or record order, which cross-tab preview does not support.");
        }
    }

    private sealed class RowEvaluator(ReportLayout layout, List<FormulaEngine.Rule> rules, PrintClock printClock, JsonElement boundPrompts)
    {
        private readonly string[] parameters = layout.Parameters.Select(p => p.Name).ToArray();

        // Prompt answers repeat on the wire for every row.
        public int Window { get; private set; } = boundPrompts.ValueKind == JsonValueKind.Object
            ? Math.Clamp(FormulaEngine.MaxRequestBytes / boundPrompts.GetRawText().Length, 1, 64) : 64;

        public Dictionary<string, FormulaEngine.Answer>[] Evaluate(JsonElement[] rows)
        {
            // No shared variables or page state carry across calls. Retry only a
            // resource limit and keep the smaller window for subsequent batches.
            if (rows.Length <= Window)
            {
                try
                {
                    return FormulaEngine.EvaluateRows(rows, layout.Formulas, rules, printClock, true, parameters,
                        layout.Functions, selections: layout.Selections, inputs: layout.Inputs);
                }
                catch (Exception ex) when (rows.Length > 1 && FormulaEngine.ReachedLimit(ex))
                {
                    Window = rows.Length / 2;
                }
            }
            int half = rows.Length / 2;
            return [.. Evaluate(rows[..half]), .. Evaluate(rows[half..])];
        }
    }

    // Keep supplied values (including null and exact decimals). For missing
    // fields, evaluate the template's named formulas with this record's inputs.
    // A date or a time comes as its text, or with typedDates as its value beside that text.
    internal static IEnumerable<JsonElement> Project(IEnumerable<JsonElement> records, ReportLayout? layout,
        IReadOnlyList<string> fields, PrintClock printClock, Action<int, string, FormulaEngine.Answer>? onFieldError = null,
        IReadOnlyDictionary<string, JsonElement>? promptValues = null, bool typedDates = false)
    {
        if (layout == null || fields.Count == 0) return records;
        return ProjectRows();

        IEnumerable<JsonElement> ProjectRows()
        {
            var rules = fields.Select(field => new FormulaEngine.Rule(field, new("{" + field + "}"))).ToList();
            // Bind the same typed prompt answers once per preview. Keep them out
            // of projected rows and skip evaluation for supplied formula results.
            JsonElement boundPrompts = default;
            if (promptValues is { Count: > 0 } && layout.Inputs != null)
                boundPrompts = layout.Inputs.Bind(JsonSerializer.SerializeToElement(promptValues));
            var evaluator = new RowEvaluator(layout, rules, printClock, boundPrompts);

            int offset = 0;
            foreach (var batch in records.Chunk(evaluator.Window))
            {
                var missing = new List<int>();
                for (int i = 0; i < batch.Length; i++)
                {
                    if (batch[i].ValueKind != JsonValueKind.Object) throw new ArgumentException("Every preview row must be a JSON object.");
                    if (fields.Any(f => !batch[i].TryGetProperty(f, out _))) missing.Add(i);
                }
                if (missing.Count > 0)
                {
                    var bound = missing.Select(i => layout.Inputs?.Bind(batch[i], boundPrompts) ?? batch[i]).ToArray();
                    var results = evaluator.Evaluate(bound);
                    // Commit field values and error callbacks once, in the original input order.
                    for (int i = 0; i < missing.Count; i++)
                    {
                        int index = missing[i];
                        var row = batch[index].EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
                        foreach (var (field, answer) in results[i])
                        {
                            if (row.ContainsKey(field)) continue;
                            if (answer.Error is { } error)
                            {
                                if (onFieldError == null) throw new ArgumentException($"{field}: {error}");
                                onFieldError(offset + index, field, answer);
                                row.Add(field, JsonSerializer.SerializeToElement<object?>(null));
                            }
                            else row.Add(field, typedDates && answer.Iso is { } iso ? JsonSerializer.SerializeToElement(new { iso, display = answer.Value }) : answer.Value);
                        }
                        batch[index] = JsonSerializer.SerializeToElement(row);
                    }
                }
                foreach (var row in batch) yield return row;
                offset += batch.Length;
            }
        }
    }
}
