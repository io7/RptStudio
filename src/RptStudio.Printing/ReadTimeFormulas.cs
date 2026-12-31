using System.Collections;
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

// Keep the value calculated while reading a record with that record through pagination.
// The same compiled field schedule can run with different rows and parameters for each child invocation.
internal sealed class ReadTimeFormulas
{
    private sealed record Field(string Name, ReportFormula Source, FormulaEngine.Check Check)
    {
        internal bool Before => Check.Identifiers.Contains("beforereadingrecords");
        internal bool Reading => Check.Identifiers.Contains("whilereadingrecords");
    }
    private enum Phase { Before, Reading, Printing }
    private readonly List<Field> fields;
    private readonly HashSet<Field> early;
    private readonly ReportDefinition definition;
    private readonly ReportLayout source;
    private readonly bool perInvocation;
    private readonly IReadOnlySet<DataTable> tables;
    private readonly IReadOnlyDictionary<DataRow, JsonElement> sparse;
    private readonly string? orderRdl;
    // A record selection that the report engine cannot apply.
    private readonly Field? selection;
    private readonly string[] countersBeforeSelection = [];
    private readonly ReportDefinition? orderModel;
    private readonly Dictionary<string, Type> types = new(StringComparer.OrdinalIgnoreCase);
    internal IReadOnlyList<FormulaEngine.PrintScript> Scripts { get; }
    internal Dictionary<int, List<FormulaEngine.PrintEvent>> Invocations { get; } = [];
    internal bool ReplayAtPrint { get; set; }
    internal Dictionary<string, string> Columns { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal bool UsesGlobal(string name) => fields.Any(f => f.Check.Variables.Any(v =>
        v.Scope == 1 && v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));

    // Whether a formula reads a column that is empty until its subreport opens.
    internal bool WaitsForOpening(ReportFormula formula, ReportLayout layout) => perInvocation &&
        PrintGroupSelection.Dependencies(formula, layout.Formulas, layout.Functions).Any(check => check.References.Any(r => types.ContainsKey(r.Name)));

    // Whether a name is a column of the read pass.
    internal bool IsColumn(string name) => types.ContainsKey(name);

    internal bool ReadsStoredValue(FormulaEngine.Check check, string? current) =>
        check.References.Any(r => Columns.ContainsKey(r.Name)) ||
        current != null && Columns.ContainsKey(current) && check.Identifiers.Contains("currentfieldvalue");

    // Record formulas are calculated before a subreport with a parameter opens, and its columns are empty until then. A formula
    // that needs only its own record has the same value from its own text. The others stay columns.
    internal static ReportLayout ForRecords(ReportDefinition root, ReportDefinition report, ReportLayout layout, IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading)
    {
        if (!ReadsPerChildInvocation(root, report) || reading?.GetValueOrDefault(layout) is not { } plan) return layout;
        var formulas = new Dictionary<string, ReportFormula>(layout.Formulas, StringComparer.OrdinalIgnoreCase);
        var waiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A formula comes after those that it reads.
        foreach (var field in plan.fields)
            if (field.Check.Variables.Any(v => v.Scope != 2) || field.Check.References.Any(r => r.After || r.Name.StartsWith('?') || waiting.Contains(r.Name)))
                waiting.Add("@" + field.Name);
            else formulas[field.Name] = field.Source;
        return layout with { Formulas = formulas };
    }

    private ReadTimeFormulas(ReportDefinition report, ReportLayout layout, List<Field> fields, HashSet<Field> early, IReadOnlySet<string> ranges, bool perInvocation,
        IReadOnlySet<DataTable> tables, IReadOnlyDictionary<DataRow, JsonElement> sparse, PrintClock clock, bool applySavedSelection)
    {
        this.perInvocation = perInvocation;
        this.tables = tables;
        this.sparse = sparse;
        definition = report;
        source = layout;
        this.fields = fields;
        this.early = early;
        Scripts = fields.Select(f => new FormulaEngine.PrintScript(f.Name, f.Source, 0)).ToArray();
        string? filter = PrintScripts.RecordSelection(layout);
        orderModel = ReadTimeOrder.From(report, filter == null ? null : ReportEngineFormulas.Write(filter, layout.Inputs), ranges, layout.Functions);
        if (orderModel?.RecordSelectionFormula is { } written)
        {
            var parts = new ReportFormula(new PrintNullGuards(report).Selection(filter, asks: true)!);
            var calculated = new Field("record selection", parts, FormulaEngine.CheckFormulas([parts], functions: layout.Functions)[0]);
            // The print has chosen its engine by now, and both must read the same records. The read pass does not know an answer on a record, a part
            // that an optional answer switches off, or a column by a part of its name. There it tests the text that the author wrote.
            bool known = calculated.Check.References.All(r => !r.Name.StartsWith('?') ? r.Name.Contains('.')
                : layout.Inputs?.Prompts.GetValueOrDefault(r.Name[1..])?.Optional != true && !tables.Any(t => t.Columns.Contains(r.Name)));
            // A linked parameter or a native date test can keep a joined number
            // inline. Reuse the print's conversion while ordering those rows.
            if (known && filter!.Contains('&') && PrintEngineCalls.Has(report.RecordSelectionFormula))
                orderModel.RecordSelectionFormula = PrintTimeFunctions.WithClock(report.RecordSelectionFormula!, clock);
            // The print folds HasValue with the answers that it gets. Here only the formula engine knows them.
            else if (FormulaCalls.Words(filter!, basic: false).Contains("HasValue", StringComparison.OrdinalIgnoreCase) || !ReportEngineFormulas.KnowsSelection(filter!, new(layout)) ||
                known && PrintScripts.CalculatesSelection(report) || ConvertedSelection.Lost(orderModel, ReportEngineFormulas.Write(filter!, layout.Inputs, dates: false)))
            {
                selection = calculated;
                orderModel = ReadTimeOrder.From(report, null, ranges, layout.Functions);
            }
            // The report engine has the clock of the computer, and the formula engine that of the print.
            else orderModel.RecordSelectionFormula = PrintTimeFunctions.WithClock(written, clock);
        }
        // RptStudio evaluates a formula filter after the read pass. A running
        // value can include rows that disappear from the print.
        if (filter != null && orderModel?.RecordSelectionFormula == null && selection == null &&
            !(applySavedSelection && layout.Scripts.Any(s => s.Kind == "Saved data selection" && PrintScripts.Written(s.Text) != null)))
        {
            var counters = fields.Where(f => f.Reading && f.Check.Variables.Any(v => v.Scope != 2 && v.Assigned && !v.Own)).ToArray();
            if (counters.Length != 0)
            {
                var checks = PrintGroupSelection.Dependencies(new(filter), layout.Formulas, layout.Functions).ToArray();
                // A selection that reads the counter itself needs it on every row.
                if (checks[0].References.Any(r => r.Name.StartsWith('@')) && checks.All(c => c.Error == null &&
                    !PrintScripts.NeedsPrintContext(c with { Variables = c.Variables.Where(v => v.Scope != 2).ToArray() })))
                    countersBeforeSelection = counters.Select(f => f.Name).ToArray();
            }
        }
        if (orderModel == null) return;
        PrintFieldNames.Choose(orderModel);
        orderRdl = PrintTimeFunctions.Rewrite(PrintFieldNames.ConvertReport(orderModel, () => new RdlConverter { OmitConnections = true }.Convert(orderModel)));
    }

    private static bool MayRead(ReportFormula formula) =>
        formula.Text.Contains("whilereadingrecords", StringComparison.OrdinalIgnoreCase) ||
        (formula.Basic ? formula.Text.Contains('(') && formula.Text.Contains("global", StringComparison.OrdinalIgnoreCase)
            : formula.Text.Contains("array", StringComparison.OrdinalIgnoreCase) && formula.Text.Contains("var", StringComparison.OrdinalIgnoreCase));

    internal static bool Present(ReportLayout layout) => layout.Formulas.Values.Any(MayRead) || layout.Subreports.Any(c => Present(c.Layout));

    internal static bool ReadsPerChildInvocation(ReportDefinition root, ReportDefinition scope) =>
        scope != root && scope.Fields.OfType<ParameterField>().Any();

    // Crystal's NumberArray through StringArray result kinds are 0x0f through 0x15.
    private static bool HasGlobalArray(FormulaEngine.Check check) => check.Variables.Any(v => v.Scope == 1 && v.Kind is >= 0x0f and <= 0x15);

    private static bool NeedsPrint(FormulaEngine.Check check) =>
        check.Variables.Any(v => v.Scope == 0) || FormulaDependencies.UsesPage(check) || FormulaDependencies.UsesRecord(check) ||
        check.Identifiers.Any(id => id is "whileprintingrecords" or "currentfieldvalue") ||
        check.References.Any(r => r.Summary != null || r.After || r.Name.StartsWith('#'));

    internal static bool ConstantGlobalArray(FormulaEngine.Check check) => HasGlobalArray(check) && !NeedsPrint(check) &&
        !check.Identifiers.Contains("whilereadingrecords") && check.References.All(r => r.Name.StartsWith('?'));

    internal static async Task<(ReportLayout Layout, Dictionary<ReportLayout, ReadTimeFormulas> Plans)> PrepareAsync(
        ReportDefinition report, ReportLayout layout, RuntimeOverrides data, Dictionary<DataRow, JsonElement> originals,
        PrintClock clock, IReadOnlySet<string> ranges, IReadOnlyDictionary<ReportDefinition, HashSet<string>> linkedRecords, bool applySavedSelection)
    {
        var scopes = PrintData.Scopes(report, layout, data);
        var prepared = new Dictionary<ReportDefinition, ReportLayout>();
        var plans = new Dictionary<ReportLayout, ReadTimeFormulas>(ReferenceEqualityComparer.Instance);
        long available = PrintData.AvailableCells(data);
        var updated = await Prepare([report], layout);
        return (updated, plans);

        // The places of one stored subreport share its layout. Each has a definition and can have rows of its own.
        async Task<ReportLayout> Prepare(ReportDefinition[] placements, ReportLayout scope)
        {
            var definition = placements[0];
            if (prepared.TryGetValue(definition, out var prior)) return prior;
            if (linkedRecords.Count == 0 && !Present(scope)) return scope;
            var children = new List<LayoutSubreport>();
            foreach (var child in scope.Subreports)
            {
                var places = placements.SelectMany(d => d.Sections).SelectMany(s => s.Objects).OfType<SubreportObject>().Where(p =>
                    !p.OnDemand && p.Report != null && child.Id.Split('/')[^1] == p.SubdocumentIndex.ToString(CultureInfo.InvariantCulture))
                    .Select(p => p.Report!).Distinct().ToArray();
                var nested = places.Length == 0 ? child.Layout : await Prepare(places, child.Layout);
                children.Add(ReferenceEquals(nested, child.Layout) ? child : child with { Layout = nested });
            }
            if (!children.SequenceEqual(scope.Subreports, ReferenceEqualityComparer.Instance)) scope = scope with { Subreports = children };
            var tables = placements.Length == 1 ? scopes[definition].Tables : placements.SelectMany(p => scopes[p].Tables).ToHashSet();
            var linked = placements.SelectMany(p => linkedRecords.GetValueOrDefault(p) ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string subreport = SubreportMessages.Prefix(report, definition);
            var hasRows = tables.Any(t => t.Rows.Count != 0);
            var schedule = SubreportMessages.Run(subreport, () => Order(definition, scope, hasRows, linked.Count == 0 ? null : linked));
            if (schedule is { } active)
            {
                if (definition == report && data.Data == null) tables.Add(data.Data = new DataTable());
                var scopeRanges = definition == report ? ranges : EmptyRanges;
                var plan = new ReadTimeFormulas(definition, scope, active.Fields, active.Early, scopeRanges, ReadsPerChildInvocation(report, definition),
                    tables, originals, clock, applySavedSelection);
                available -= tables.Sum(t => (long)t.Rows.Count * active.Fields.Count);
                if (available < 0) throw new ArgumentException("Choose fewer rows or calculated fields. Print preview can contain up to two million cells.");
                scope = plan.DefineColumns(placements, tables, definition == report);
                foreach (var table in tables)
                {
                    foreach (var (name, type) in plan.types) table.Columns.Add(name, type);
                    // Parent-linked parameter values are supplied when the renderer opens the child.
                    if (!ReadsPerChildInvocation(report, definition))
                    {
                        var pass = await SubreportMessages.RunAsync(subreport, () => plan.EvaluateAsync(table, data.Parameters, scopeRanges, originals, clock));
                        if (definition == report) plan.Invocations[0] = pass.Events;
                        else plan.fixedTables.Add(table, pass);
                    }
                }
                plans.Add(scope, plan);
            }
            foreach (var place in placements) prepared.Add(place, scope);
            return scope;
        }
    }

    private static readonly HashSet<string> EmptyRanges = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<DataTable, ReadPass> fixedTables = [];

    // The read pass can sort or filter the rows. The event order is the same as in BindResults.
    internal sealed record ReadPass(ReadTimeFormulas Plan, List<FormulaEngine.PrintEvent> Events, DataRow[] Rows, int Initial)
    {
        internal HashSet<(int Row, string Column)>? Supplied { get; set; }

        // Only for an empty selection that actually used a calculated column. Replay in
        // isolated state and follow the references the evaluator read, including through
        // other calculated columns. A formula scheduled for every row can be unused.
        internal string? MissingAnswer(Dictionary<string, HashSet<int>> called, IReadOnlyDictionary<string, string> missing,
            Func<ReportFormula, ReportFormula> guarded, PrintClock clock)
        {
            if (called.Count == 0 || Events.Count == 0) return null;
            var scripts = Plan.Scripts.Select(s => s with { Formula = guarded(s.Formula) }).ToArray();
            var reads = new string[Events.Count][];
            FormulaEngine.EvaluatePrintEvents(scripts, [Plan.Source], Events, clock, reads: reads);
            var dependencies = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Events.Count; i++)
            {
                var entry = Events[i];
                string? message = null;
                foreach (var input in reads[i])
                {
                    if (input.StartsWith('?') && missing.TryGetValue(input[1..], out var reason) &&
                        entry.Values.TryGetValue(input, out var value) && value is null or JsonElement { ValueKind: JsonValueKind.Null })
                        message = reason;
                    if (input.StartsWith('@')) message ??= dependencies.GetValueOrDefault(input);
                    if (input.StartsWith("get:", StringComparison.Ordinal))
                    {
                        // A declaration also loads the old value. The formula analysis knows
                        // which variables the script always sets before it uses them.
                        var variable = input[(input.LastIndexOf(':') + 1)..];
                        if (Plan.fields[entry.Script].Check.Variables.Any(v => !v.Own && variable.Equals(v.Name, StringComparison.OrdinalIgnoreCase)))
                            message ??= dependencies.GetValueOrDefault(input[4..]);
                    }
                    if (input.StartsWith("set:", StringComparison.Ordinal)) dependencies[input[4..]] = message;
                }
                string name = "@" + scripts[entry.Script].Name;
                dependencies[name] = message;
                if (message == null || !called.TryGetValue(name, out var records)) continue;
                if (i < Initial) return message;
                var row = Rows[(i - Initial) / (scripts.Length - Initial)];
                if (records.Contains(row.Table.Rows.IndexOf(row))) return message;
            }
            return null;
        }
    }

    // The layout from before the read pass, with the prompts.
    internal ReportLayout Source => source;

    internal async Task WarnBeforeSelectionAsync(string rdl, DataTable rows, IDictionary? answers, List<string> warnings, bool linkedToParent = false)
    {
        if (countersBeforeSelection.Length == 0 || rows.Rows.Count == 0) return;
        var selected = await SelectionProbe.SelectedIndicesAsync(rdl, rows, answers);
        if (selected == null || selected.Count == rows.Rows.Count) return;
        // The child table also contains other parents' rows. Its counts vary
        // per opening and cannot say how many rows the formula alone rejected.
        string omitted = linkedToParent ? "some" : $"{rows.Rows.Count - selected.Count} of {rows.Rows.Count}";
        foreach (string name in countersBeforeSelection)
            warnings.Add($"@{name} ran before the record selection left out {omitted} records. Its value can include those records.");
    }

    // Each placement has its own links. Only the record filter belongs here.
    // The saved data filter can use the counter after this pass.
    internal string? OrderFor(SubreportObject placement) => orderRdl == null || orderModel?.RecordSelectionFormula == null
        ? orderRdl : PrintSubreportParameters.RequireParentKeys(placement, orderRdl);

    internal async Task<(DataTable Rows, ReadPass Pass)> ChildRowsAsync(DataTable input,
        IReadOnlyDictionary<string, object?> parameters, IReadOnlySet<string> ranges, PrintClock clock, int instance, string rdl,
        bool checkAnswers, IReadOnlyDictionary<string, bool>? linkedAnswers, string? childOrder, IDictionary bound)
    {
        if (fixedTables.TryGetValue(input, out var fixedPass))
        {
            if (ReplayAtPrint && instance > 0) Invocations[instance] = fixedPass.Events;
            return (input, fixedPass);
        }
        var table = input.Copy();
        var pass = await EvaluateAsync(table, parameters, ranges, null, clock, rdl, linkedAnswers, childOrder, bound);
        // A row can give the value of a formula itself, also no value. The records can be a copy with more column names.
        var origin = tables.Contains(input) ? input : tables.Count == 1 ? tables.Single() : null;
        foreach (var field in fields)
            if (table.Columns["@" + field.Name] is { } given)
                for (int i = 0; i < table.Rows.Count; i++)
                    if (!table.Rows[i].IsNull(given) || origin != null && (!sparse.TryGetValue(origin.Rows[i], out var row) ||
                        row.EnumerateObject().Any(p => p.Name.Equals(given.ColumnName, StringComparison.OrdinalIgnoreCase))))
                    {
                        var column = Columns[given.ColumnName];
                        table.Rows[i][column] = table.Rows[i][given];
                        if (checkAnswers) (pass.Supplied ??= []).Add((i, column));
                    }
        if (ReplayAtPrint && instance > 0) Invocations[instance] = pass.Events;
        return (table, pass);
    }

    private async Task<ReadPass> EvaluateAsync(DataTable table, IReadOnlyDictionary<string, object?> supplied,
        IReadOnlySet<string> ranges, Dictionary<DataRow, JsonElement>? originals, PrintClock clock, string? printedRdl = null,
        IReadOnlyDictionary<string, bool>? linkedAnswers = null, string? childOrder = null, IDictionary? childAnswers = null)
    {
        var parameters = Parameters(source.Inputs, fields, supplied, ranges, linkedAnswers);
        var names = table.Columns.Cast<DataColumn>().Where(c => c.DataType != typeof(byte[]) && !types.ContainsKey(c.ColumnName))
            .Select(c => c.ColumnName).ToArray();
        var rows = table.Rows.Cast<DataRow>().ToArray();
        if (orderModel != null && rows.Length > 0)
        {
            // The renderer already bound the child parameters. Coercing them again
            // turns a missing parent key into a real zero, false or empty string.
            var bound = childAnswers ?? ParameterCoercion.Coerce(orderModel, supplied.Where(p => !ranges.Contains(p.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase)).Values;
            var ordered = await SelectionProbe.GroupRowsAsync(orderModel, childOrder ?? orderRdl!, TableJoiner.QualifyColumns(orderModel, table), bound, []);
            rows = rows.Zip(ordered).Where(pair => pair.Second != null).OrderBy(pair => pair.Second!.RecordNumber).Select(pair => pair.First).ToArray();
        }
        // The converted subreport selects its own records: the links and prompts of this placement have their values there.
        if (selection == null || printedRdl == null) rows = Selected(rows, names, supplied, ranges, clock);
        else
        {
            if (await SelectionProbe.SelectedIndicesAsync(printedRdl, table, childAnswers) is { } kept)
                rows = rows.Where(row => kept.Contains(table.Rows.IndexOf(row))).ToArray();
        }
        var initialResults = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var events = new List<FormulaEngine.PrintEvent>();
        ScheduleEvents(rows, names, source.Inputs, fields, early, parameters, initialResults, events);
        var results = FormulaEngine.EvaluatePrintEvents(Scripts, [source], events, clock);
        BindResults(rows, names, originals, initialResults, results);
        return new(this, events, rows, initialResults.Count);
    }

    private DataRow[] Selected(DataRow[] rows, string[] names, IReadOnlyDictionary<string, object?> supplied, IReadOnlySet<string> ranges, PrintClock clock)
    {
        if (selection == null || rows.Length == 0) return rows;
        var parameters = Parameters(source.Inputs, [selection], supplied, ranges);
        // An unanswered parameter lets every record through. An optional one has no value for the formula, as in the print.
        bool Optional(string name) => source.Inputs?.Prompts.GetValueOrDefault(name[1..])?.Optional == true;
        if (parameters.Any(p => p.Value == null && !Optional(p.Key))) return rows;
        var events = new List<FormulaEngine.PrintEvent>();
        ScheduleEvents(rows, names, source.Inputs, [selection], [], parameters, [], events);
        try
        {
            var keep = FormulaEngine.EvaluatePrintEvents([new(selection.Name, selection.Source, 0)], [source], events, clock);
            return rows.Where((_, i) => keep[i].ValueKind == JsonValueKind.True).ToArray();
        }
        catch (ArgumentException e) when (e.Message.StartsWith("@" + selection.Name, StringComparison.Ordinal))
        {
            throw new ArgumentException("Record selection" + e.Message[(selection.Name.Length + 1)..], e);
        }
    }

    private static (List<Field> Fields, HashSet<Field> Early)? Order(ReportDefinition report, ReportLayout layout, bool hasRows, IReadOnlySet<string>? linkedRecords)
    {
        var formulas = layout.Formulas.ToArray();
        if (linkedRecords == null && !formulas.Any(f => MayRead(f.Value))) return null;
        var checks = FormulaEngine.CheckFormulas(formulas.Select(f => f.Value).ToArray(), functions: layout.Functions);
        var byName = formulas.Select((f, i) => new Field(f.Key, f.Value, checks[i])).ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
        var objects = report.Sections.SelectMany(s => s.Objects).ToArray();
        var roots = objects.OfType<FieldObject>().Select(o => o.FieldName).Concat(PrintScripts.InText(report, layout).Select(f => f.Name))
            .Concat(report.Groups.SelectMany(g => new[] { g.FieldName, g.TopN?.FieldName ?? "" })).Concat(report.SortFields.Select(s => s.FieldName))
            .Concat(objects.OfType<CrossTabObject>().SelectMany(g => g.RowGroupFields.Concat(g.ColumnGroupFields).Concat(g.Cells.Select(c => c.FieldName))))
            .Concat(objects.OfType<ChartObject>().SelectMany(c => c.CategoryFields.Append(c.SeriesField)))
            .Concat(report.Fields.OfType<RunningTotalField>().Select(f => f.SummarizedFieldName))
            .Concat(objects.OfType<SubreportObject>().SelectMany(s => s.Links.Values));
        var conditions = report.Sections.SelectMany(s => new[] { s.SuppressFormula, s.BackColorFormula, s.NewPageBeforeFormula, s.NewPageAfterFormula })
            .Concat(report.Groups.Select(g => g.SortOrderFormula))
            .Concat(report.Fields.OfType<RunningTotalField>().SelectMany(f => new[] { f.EvaluateCondition, f.ResetCondition }));
        var usages = layout.Scripts.Where(s => s.Kind is not ("Formula field" or "Custom function") && !string.IsNullOrWhiteSpace(s.Text))
            .Select(s => new ReportFormula(s.Text, s.Syntax == "Basic"))
            .Concat(layout.Sections.SelectMany(s => s.Objects).SelectMany(o => o.AppliedFormatRules).Select(r => r.Expression))
            .Concat(conditions.OfType<string>().Where(t => t.Contains("{@", StringComparison.Ordinal)).Select(t => new ReportFormula(t)))
            .ToArray();
        var otherRefs = FormulaEngine.CheckFormulas(usages, functions: layout.Functions).SelectMany(c => c.References.Select(r => r.Name));
        var used = new HashSet<Field>();
        var queue = new Queue<string>(roots.Concat(otherRefs));
        while (queue.TryDequeue(out var name))
            if (name.StartsWith('@') && byName.TryGetValue(name[1..], out var field) && used.Add(field))
                foreach (var reference in field.Check.References) queue.Enqueue(reference.Name);
        // A Global array stays in this report or child invocation. Without a directive a formula
        // reads it once before retrieval, or once per record when it depends on a database field.
        var phases = new Dictionary<Field, Phase>();
        Phase Timing(Field field, int depth = 0)
        {
            if (phases.TryGetValue(field, out var known)) return known;
            if (depth >= 128) throw new ArgumentException($"Excessively nested record formula @{field.Name}.");
            phases[field] = Phase.Printing;
            var check = field.Check;
            if (NeedsPrint(check)) return phases[field];
            var stage = field.Reading ? Phase.Reading : Phase.Before;
            foreach (var reference in check.References)
            {
                if (reference.Name.StartsWith('?')) continue;
                var dependency = reference.Name.StartsWith('@') && byName.TryGetValue(reference.Name[1..], out var callee)
                    ? Timing(callee, depth + 1) : Phase.Reading;
                if (dependency > stage) stage = dependency;
            }
            return phases[field] = stage;
        }
        var globals = used.Where(f => HasGlobalArray(f.Check) && !NeedsPrint(f.Check)).ToHashSet();
        if (globals.Count > 0)
        {
            var callers = used.SelectMany(f => f.Check.References.Where(r => r.Name.StartsWith('@')).Select(r => (Name: r.Name[1..], Caller: f)))
                .ToLookup(r => r.Name, r => r.Caller, StringComparer.OrdinalIgnoreCase);
            var pendingGlobals = new Queue<Field>(globals);
            while (pendingGlobals.TryDequeue(out var field))
                foreach (var caller in callers[field.Name])
                    if (globals.Add(caller)) pendingGlobals.Enqueue(caller);
            globals.RemoveWhere(f => f.Before || f.Reading || Timing(f) == Phase.Printing);
        }
        bool Before(Field f) => f.Before || globals.Contains(f) && phases[f] == Phase.Before;
        bool AtRetrieval(Field f) => f.Reading || linkedRecords?.Contains(f.Name) == true || globals.Contains(f) && (hasRows || !Before(f));
        if (!used.Any(AtRetrieval)) return null;

        var order = new List<Field>();
        var pending = new HashSet<Field>();
        var complete = new HashSet<Field>();
        var early = new HashSet<Field>();
        foreach (var field in byName.Values.Where(f => used.Contains(f) && Before(f) && hasRows)) Visit(field, true);
        foreach (var field in byName.Values.Where(f => used.Contains(f) && AtRetrieval(f))) Visit(field, false);
        void Visit(Field field, bool before)
        {
            if (complete.Contains(field)) return;
            if (!pending.Add(field) || pending.Count > 128) throw new ArgumentException($"Circular or excessively nested record formula @{field.Name}.");
            if (field.Check.Error is { } error) throw new ArgumentException($"@{field.Name}: {error}");
            if (FormulaDependencies.UsesRecord(field.Check) ||
                // WhilePrintingRecords alone changes no value: the formula needs only its own record. PrintScripts has the same rule.
                field.Check.Identifiers.Any(id => id == "currentfieldvalue" || FormulaDependencies.RequiresPrintPass(id) &&
                    !(id == "whileprintingrecords" && field.Check.Variables.Count == 0)) ||
                field.Check.References.Any(r => r.Summary != null || r.Name.StartsWith('#')))
                throw new ArgumentException($"@{field.Name} needs a value that is available only when the report prints.");
            if (before && (field.Reading || field.Check.References.Any(r => !r.Name.StartsWith('@') && !r.Name.StartsWith('?'))))
                throw new ArgumentException($"@{field.Name} needs a record before one has been read.");
            foreach (var reference in field.Check.References.Where(r => r.Name.StartsWith('@')))
                if (byName.TryGetValue(reference.Name[1..], out var target) && (hasRows || !Before(target)))
                    Visit(target, before || Before(target));
            pending.Remove(field);
            if (before) early.Add(field);
            complete.Add(field);
            order.Add(field);
        }
        return (order, early);
    }

    // The conversion gives a null the value of its type, which is today for a date. A formula has no value for a parameter that nobody
    // answered. A field link counts even when empty, but only on the placement that owns the link.
    private Dictionary<string, object?> Parameters(FormulaInputs? inputs, List<Field> order,
        IReadOnlyDictionary<string, object?> values, IReadOnlySet<string> ranges, IReadOnlyDictionary<string, bool>? linkedAnswers = null)
    {
        var usedParameters = order.SelectMany(f => f.Check.References).Where(r => r.Name.StartsWith('?')).Select(r => r.Name[1..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var supplied = values.Where(p => !ranges.Contains(p.Key) && (p.Value != null || linkedAnswers?.GetValueOrDefault(p.Key) == true || inputs?.Prompts.GetValueOrDefault(p.Key)?.Multiple == true))
            .ToDictionary(StringComparer.OrdinalIgnoreCase);
        var declared = definition.Fields.OfType<ParameterField>().Where(p => usedParameters.Contains(p.Name.TrimStart('?'))).ToArray();
        foreach (var parameter in declared.Where(p => !ranges.Contains(p.Name) && !string.IsNullOrEmpty(p.DefaultValue)))
            if (linkedAnswers?.GetValueOrDefault(parameter.Name, true) != false) supplied.TryAdd(parameter.Name, parameter.DefaultValue);
        var coerced = ParameterCoercion.Coerce(definition, supplied).Values;
        var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in declared)
        {
            // The conversion takes one value, and a time gets a date there. A list keeps the value that it has.
            object? given = SubreportAnswers.Item(inputs?.Prompts.GetValueOrDefault(parameter.Name), values.GetValueOrDefault(parameter.Name));
            object? value = ranges.Contains(parameter.Name) || given != null && inputs?.Prompts.GetValueOrDefault(parameter.Name)?.Multiple == true ? given
                : coerced?[RdlConverter.ParameterRdlName(parameter)];
            if (value is DateTime civil)
                value = new { date = civil.ToString(parameter.DateOnly ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) };
            parameters["?" + parameter.Name.TrimStart('?')] = value;
        }
        return parameters;
    }

    private static void ScheduleEvents(DataRow[] rows, string[] sourceNames, FormulaInputs? inputs, List<Field> order, HashSet<Field> early,
        Dictionary<string, object?> parameters, Dictionary<string, int> initialResults, List<FormulaEngine.PrintEvent> events)
    {
        var last = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        var beforeIds = Enumerable.Range(0, order.Count).Where(i => early.Contains(order[i])).ToArray();
        var readIds = Enumerable.Range(0, order.Count).Where(i => !early.Contains(order[i])).ToArray();
        var reads = order.Select(f => f.Check.References.Select(r => r.Name).Where(n => !n.StartsWith('@')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()).ToArray();
        var answerRefs = order.Select(f => f.Check.References.Where(r => !r.After && r.Name.StartsWith('@')).Select(r => r.Name[1..]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()).ToArray();
        Dictionary<string, object?> Bound(Dictionary<string, object?> raw)
        {
            var input = JsonSerializer.SerializeToElement(raw);
            return (inputs?.Bind(input) ?? input).EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.OrdinalIgnoreCase);
        }
        var answers = beforeIds.Length == 0 ? parameters : Bound(parameters);
        foreach (int id in beforeIds)
        {
            AddEvent(id, answers);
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
        foreach (DataRow row in rows)
        {
            var raw = new Dictionary<string, object?>(parameters, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, column) in inputColumns) raw[name] = column == null || row.IsNull(column) ? null : row[column];
            var bound = Bound(raw);
            foreach (int id in readIds) AddEvent(id, bound);
        }
        void AddEvent(int id, Dictionary<string, object?> bound)
        {
            var field = order[id];
            var values = reads[id].ToDictionary(n => n, n => bound.GetValueOrDefault(n), StringComparer.OrdinalIgnoreCase);
            var refs = answerRefs[id].Length == 0 ? null : answerRefs[id].ToDictionary(n => n, n => last[n]);
            last[field.Name] = events.Count;
            events.Add(new(id, 0, values, EarlierValues: refs));
        }
    }

    private ReportLayout DefineColumns(ReportDefinition[] placements, IReadOnlySet<DataTable> tables, bool main)
    {
        var nativeFields = placements.SelectMany(p => p.Fields).OfType<FormulaField>().ToLookup(f => f.Name, StringComparer.OrdinalIgnoreCase);
        var rewritten = new Dictionary<string, ReportFormula>(source.Formulas, StringComparer.OrdinalIgnoreCase);
        var referenceTypes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (source.Inputs != null)
            foreach (var (name, kind) in source.Inputs.Types) referenceTypes[name] = kind;
        var usedNames = definition.Fields.Select(f => f.Name).Concat(tables.SelectMany(t => t.Columns.Cast<DataColumn>()).Select(c => c.ColumnName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        int suffix = 0;
        foreach (var field in fields)
        {
            var native = nativeFields[field.Name].First();
            string column;
            do { column = "RptStudioReadValue" + (++suffix).ToString(CultureInfo.InvariantCulture); } while (!usedNames.Add(column));
            string type = native.ResultType ?? "String";
            Type columnType = type switch { "DateTime" => typeof(DateTime), "Boolean" => typeof(bool),
                "Int16" or "Int32" or "Int64" or "Float32" or "Float64" or "Currency" or "Decimal" => typeof(decimal), _ => typeof(string) };
            types.Add(column, columnType);
            foreach (var placement in placements) placement.Fields.Add(new DatabaseField { Name = column, ColumnName = column, DataType = type, DateOnly = native.DateOnly });
            foreach (var copy in nativeFields[field.Name]) (copy.FormulaText, copy.Syntax) = ("{" + column + "}", FormulaSyntax.Crystal);
            rewritten[field.Name] = new(native.FormulaText) { ResultKind = field.Source.ResultKind };
            if (field.Source.ResultKind != 0) referenceTypes[column] = field.Source.ResultKind;
            Columns.Add("@" + field.Name, column);
        }
        // The answers that the next steps have are those of the main report. A parameter of a subreport can have the same name.
        return source with { Formulas = rewritten, Inputs = new(definition, source.Inputs?.Nulls, referenceTypes, source.Inputs?.Modification, main ? source.Inputs?.Prompts : null) };
    }

    private void BindResults(DataRow[] rows, string[] sourceNames, Dictionary<DataRow, JsonElement>? originals,
        Dictionary<string, int> initialResults, JsonElement[] results)
    {
        int next = initialResults.Count;
        foreach (DataRow row in rows)
        {
            var values = originals == null ? null : originals.TryGetValue(row, out var sparse)
                ? sparse.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.OrdinalIgnoreCase)
                : sourceNames.ToDictionary(n => n, n => row.IsNull(n) ? null : row[n], StringComparer.OrdinalIgnoreCase);
            foreach (var field in fields)
            {
                string column = Columns["@" + field.Name];
                var answer = results[initialResults.TryGetValue(field.Name, out int initial) ? initial : next++];
                object? value = answer.ValueKind switch {
                    JsonValueKind.Null => null, JsonValueKind.Number => answer.GetDecimal(),
                    JsonValueKind.True or JsonValueKind.False => answer.GetBoolean(), JsonValueKind.String => answer.GetString(),
                    JsonValueKind.Object when answer.TryGetProperty("iso", out var iso) => iso.GetDateTime(),
                    _ => throw new ArgumentException($"@{field.Name} must return a scalar value.") };
                row[column] = value ?? DBNull.Value;
                if (values != null) values[column] = value;
            }
            if (values != null) originals![row] = JsonSerializer.SerializeToElement(values);
        }
    }
}
