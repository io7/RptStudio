using System.Text.Json;

namespace RptStudio.Core;

internal static partial class FormulaEngine
{
    private const int PrintBatchSize = 512;

    // The evaluator owns the typed contents of each snapshot. Only the instance keys
    // and event indices are meaningful here. A displayed value loses its original type.
    private sealed record Globals(int Scope, int Instance, JsonElement Variables);
    private sealed record PrintState(JsonElement Shared, Globals[] Globals, Dictionary<int, JsonElement> Values);
    private sealed record PrintResponse(JsonElement[] Results, PrintState? State, string[][]? Reads);

    internal static JsonElement[] EvaluatePrintEvents(IReadOnlyList<PrintScript> printScripts,
        IReadOnlyList<ReportLayout> scopes, List<PrintEvent> events, PrintClock printClock,
        Action<Exception>? failed = null, Func<int, bool>? useDefaultOnError = null, string[][]? reads = null)
    {
        var results = new JsonElement[events.Count];
        var defaultScopes = printScripts.Where(s => NeedsTypes(s.Formula)).Select(s => s.Scope).ToHashSet();
        // A report that converts nulls converts those of the database only: a total without records stays a null.
        var printNulls = scopes.Select((s, i) => s.Inputs?.Nulls is { ConvertDatabase: true } n ? n : defaultScopes.Contains(i) ? WithFormulas(s) : null).ToArray();
        var shared = JsonSerializer.SerializeToElement(new { });
        var globals = new Dictionary<(int Scope, int Instance), Globals>();
        var saved = new Dictionary<int, JsonElement>();
        var lastUse = new int[events.Count];
        var lastInstance = new Dictionary<(int Scope, int Instance), int>();
        for (int i = 0; i < events.Count; i++)
        {
            var e = events[i];
            lastInstance[Instance(e)] = i;
            if (e.PlacedValue is int placed) lastUse[placed] = i;
            if (e.EarlierValues != null)
                foreach (int earlier in e.EarlierValues.Values) lastUse[earlier] = i;
        }

        for (int start = 0; start < events.Count; start += PrintBatchSize)
            Evaluate(start, Math.Min(PrintBatchSize, events.Count - start));
        return results;

        // The default value of a null formula depends on its type, as that of a field does. A total without records stays a null, also in a formula
        // that reads it and no field of a record.
        static FormulaNulls WithFormulas(ReportLayout scope)
        {
            var separated = scope.SeparatedTotals.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var formulas = scope.Formulas.Select(f => (Name: f.Key, Reads: Reads(f.Value))).ToArray();
            var ofRecord = Through(formulas.Where(f => !separated.Contains(f.Name) && f.Reads.Any(name => name is not ['@' or '?', ..])).Select(f => f.Name), separated);
            var totals = Through(separated, ofRecord);

            static List<string> Reads(ReportFormula formula)
            {
                var names = new List<string>();
                FormulaReferences.Rename(formula.Text, formula.Basic, name => { names.Add(name); return null; });
                return names;
            }

            // These formulas and each one that names one of them, also through another formula.
            HashSet<string> Through(IEnumerable<string> names, HashSet<string> except)
            {
                var found = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
                for (int before = -1; before < found.Count;)
                {
                    before = found.Count;
                    found.UnionWith(formulas.Where(f => !except.Contains(f.Name) && f.Reads.Any(name => name.StartsWith('@') && found.Contains(name[1..]))).Select(f => f.Name).ToArray());
                }
                return found;
            }

            var kinds = new Dictionary<string, int>(scope.Inputs?.Nulls?.Fields ?? new Dictionary<string, int>());
            foreach (var (name, formula) in scope.Formulas)
                if (formula.ResultKind != 0 && !totals.Contains(name)) kinds["@" + name.ToLowerInvariant()] = formula.ResultKind;
            return new(kinds, false);
        }

        (int Scope, int Instance) Instance(PrintEvent e) => (printScripts[e.Script].Scope, e.Instance);

        void Evaluate(int start, int count, bool retry = false)
        {
            int end = start + count;
            bool canRetry = false;
            try
            {
                // Keep report-wide result indices even for a split between a field and its condition.
                // Send only inputs needed by this batch and return only values needed after it.
                var batch = new List<PrintEvent>(count);
                var imports = new Dictionary<int, JsonElement>();
                var omitted = new HashSet<int>();
                bool Available(int id)
                {
                    if (id >= start) return !omitted.Contains(id);
                    if (!saved.TryGetValue(id, out var value)) return false;
                    imports[id] = value;
                    return true;
                }
                for (int i = start; i < end; i++)
                {
                    var e = events[i];
                    bool optional = useDefaultOnError?.Invoke(e.Script) == true;
                    canRetry |= optional && !retry;
                    // A missing field cannot supply a condition. Unrelated cells still run.
                    if (retry && optional || e.PlacedValue is int placed && !Available(placed) ||
                        e.EarlierValues != null && !e.EarlierValues.Values.All(Available))
                    {
                        omitted.Add(i);
                        continue;
                    }
                    batch.Add(e with { Index = i });
                }
                if (batch.Count == 0) return;
                var instances = batch.Select(Instance).Distinct();
                var state = new PrintState(shared, instances.Where(globals.ContainsKey).Select(k => globals[k]).ToArray(), imports);
                var keep = end == events.Count ? null : batch.Select(e => e.Index).Where(i => lastUse[i] >= end).ToArray();
                var response = Run(batch, state, keep);
                for (int i = 0; i < batch.Count; i++)
                {
                    results[batch[i].Index] = response.Results[i];
                    if (reads != null) reads[batch[i].Index] = response.Reads![i];
                }
                if (response.State is not { } next) return;

                shared = next.Shared;
                foreach (var instance in next.Globals)
                {
                    var key = (instance.Scope, instance.Instance);
                    if (lastInstance[key] >= end) globals[key] = instance;
                    else globals.Remove(key);
                }
                foreach (int id in imports.Keys)
                    if (lastUse[id] < end) saved.Remove(id);
                foreach (var pair in next.Values) saved.Add(pair.Key, pair.Value);
            }
            catch (Exception ex) when (count > 1 && ReachedLimit(ex))
            {
                // A trap discards the entire Wasm instance. Retry the first half with the last
                // committed state, then the second half with the first half's successful writes.
                int half = count / 2;
                Evaluate(start, half, retry);
                Evaluate(start + half, count - half, retry);
            }
            catch (Exception ex) when (failed != null && ex is ArgumentException or InvalidDataException)
            {
                // A print pass can retain the stored formatting for these slots. A read-time
                // caller needs every value and lets the error propagate instead.
                failed(ex);
                if (canRetry && ex is ArgumentException && !ReachedLimit(ex)) Evaluate(start, count, retry: true);
            }
        }

        PrintResponse Run(List<PrintEvent> batch, PrintState printState, int[]? saveValues)
        {
            var ids = new Dictionary<int, int>();
            var scripts = new List<PrintScript>();
            for (int i = 0; i < batch.Count; i++)
            {
                int id = batch[i].Script;
                if (ids.TryAdd(id, scripts.Count)) scripts.Add(printScripts[id]);
                if (ids[id] != id) batch[i] = batch[i] with { Script = ids[id] };
            }
            byte[] request = JsonSerializer.SerializeToUtf8Bytes(new
            {
                rows = Array.Empty<object>(), definitions = new Dictionary<string, ReportFormula>(), rules = Array.Empty<Rule>(),
                reportDate = printClock.Date, reportTime = printClock.Time, nowText = printClock.LocalTimeText,
                fixedPrint = printClock.Stored, preferInputs = true, printScripts = scripts, printNulls,
                printIgnoreCase = scopes.Select(s => s.Inputs?.IgnoreTextCase),
                printModifications = scopes.Select(s => s.Inputs?.Modification), printFunctions = scopes.Select(s => s.Functions),
                printSelections = scopes.Select(s => s.Selections), events = batch, culture = FormulaCulture.Current,
                printState, saveValues, traceReads = reads != null
            }, JsonSerializerOptions.Web);
            if (request.Length > MaxRequestBytes) throw AtLimit(new ArgumentException("The print formulas and their inputs exceed 4 MiB."));
            PrintRequestSent.Value?.Invoke(scripts, batch);
            var response = Call(request, root => root.Deserialize<PrintResponse>(JsonSerializerOptions.Web)!);
            if (response.Results.Length != batch.Count || saveValues != null && response.State == null ||
                reads != null && response.Reads?.Length != batch.Count)
                throw new InvalidDataException("The formula engine returned an incomplete set of print values.");
            return response;
        }
    }
}
