using System.Collections;
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// The format formulas of one report that read a total, a neighboring record or the place of a record in the print. A field
// with such a formula takes the totals from the report engine and the rest from the printed order, and so does this pass: it
// runs on the selected records in that order, before the layout, and writes the answers into the columns that the layout and
// the print pass read. A linked subreport can have other records on every invocation, so it runs for each one.
internal sealed partial class PrintOrderedFormats
{
    private const string RdlType = "RptStudio.Printing.PrintOrderedFormats";
    static PrintOrderedFormats() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintOrderedFormats));

    /// <summary>What a formula reads, itself or through the formulas that it names.</summary>
    /// <param name="Order">A total or a value that follows the printed order.</param>
    /// <param name="Print">A page or a variable. Only the print pass has those.</param>
    /// <param name="Direct">The formula itself reads the printed order, and neither a total nor another formula that does. The print
    /// pass can decide it too.</param>
    internal readonly record struct Needs(bool Order, bool Print, bool Direct);

    /// <summary>The record whose values a rule reads: its own, or the first or the last one of the report.</summary>
    internal enum Place { Record, First, Last, HeaderField }

    /// <param name="Title">The object or section, the property and the formula, for a message.</param>
    /// <param name="Problem">What is wrong with an answer, or null.</param>
    /// <param name="Native">The report engine decides this rule on a row that this pass has cleared.</param>
    /// <param name="Edge">A group header reads only the first record of its group, which has another group before it, and a footer only the last one.</param>
    /// <param name="Neighbor">The value of the record before or after, which a formula of the print pass reads.</param>
    private sealed record Target(FormulaEngine.Rule Rule, int Level, Place Place, string Title, Func<FormulaEngine.Answer, string?> Problem, bool Native, (int Level, int Step)? Edge, bool Neighbor, Closure Reads, bool StandsIn);

    private sealed record Closure(bool Order, bool Print, bool Direct, bool UsesPosition, FormulaEngine.AdjacentField[] Neighbors, FormulaEngine.GroupField[] Names, string[] Totals);

    private readonly ReportLayout layout;
    // The layout from before a read pass. The other one has no prompts then, and an answer would lose its type.
    private readonly ReportLayout asked;
    // The formulas of the report with a reference to a helper in the place of each total.
    private readonly Dictionary<string, ReportFormula> formulas;
    private readonly HashSet<string> candidates;
    private readonly Dictionary<(ReportFormula, string?), Closure> closures = [];
    private readonly List<Target> targets = [];

    /// <summary>Writes the answers of one record into the columns of its row.</summary>
    internal Action<DataRow, Dictionary<string, FormulaEngine.Answer>> Write { get; set; } = (_, _) => { };

    /// <summary>Empties the columns of the rules that the report engine can decide too.</summary>
    internal Action<DataRow> Clear { get; set; } = _ => { };

    private HashSet<string>? reads;

    internal bool Active => targets.Count > 0;

    /// <summary>An answer of the record itself to a parameter counts before the one for the whole report. A subreport has its answers from the main report.</summary>
    internal bool OwnAnswers { get; init; }

    internal PrintOrderedFormats(ReportLayout layout, ReportLayout? asked = null)
    {
        this.layout = layout;
        this.asked = asked ?? layout;
        formulas = layout.Formulas.ToDictionary(f => f.Key, f => PrintedTotals.Is(layout, f.Key) ? f.Value : PrintedTotals.FromHelpers(layout, f.Value), StringComparer.OrdinalIgnoreCase);
        candidates = formulas.Where(f => PrintedTotals.Is(layout, f.Key) || MayNeedOrder(f.Value)).Select(f => f.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int before = 0; before < candidates.Count;)
        {
            before = candidates.Count;
            foreach (var (name, formula) in formulas)
                if (!candidates.Contains(name) && NamesCandidate(formula)) candidates.Add(name);
        }
    }

    // A quick scan, which also sees the words in a comment or a quoted text.
    private static bool MayNeedOrder(ReportFormula formula) => PrintedTotals.MayReadTotal(formula) || FormulaDependencies.MayUsePrintState(formula.Text);
    private bool NamesCandidate(ReportFormula formula) => formula.Text.Contains("{@", StringComparison.Ordinal) &&
        FormulaCalls.Fields(formula.Text, formula.Basic).Any(field => field.StartsWith('@') && candidates.Contains(field[1..]));

    /// <summary>The formula with a reference to the helper of each total.</summary>
    internal ReportFormula Written(ReportFormula formula) => PrintedTotals.FromHelpers(layout, formula);

    // A name that no report has. The message of the formula engine has it where a stand-in has no input.
    private const string NoRecord = "RptStudioNoRecord";
    private static readonly JsonElement False = JsonSerializer.SerializeToElement(false);

    // The neighbors that a condition of the report engine reads, each with the name of a formula that stands for it.
    private readonly Dictionary<FormulaEngine.AdjacentField, string> standIns = [];

    // A condition of a section, a line or a box is not true where it reads a record that is not there, also in Not or beside an empty text. The formula
    // engine ends a formula at a null of another formula, but not at a missing neighbor. Without a record the stand-in has no input, and stops the formula.
    private ReportFormula EndedByNeighbors(ReportFormula formula, FormulaEngine.AdjacentField[] neighbors) => formula with { Text = FormulaCalls.Replace(formula.Text, formula.Basic, call =>
    {
        if (call.Name.ToLowerInvariant() is not ("previous" or "previousvalue" or "next" or "nextvalue") || call.Arguments.Length != 1 || FormulaCalls.Field(call.Arguments[0]) is not { } field) return null;
        var read = neighbors.FirstOrDefault(n => !n.Operation.EndsWith("IsNull", StringComparison.Ordinal) && n.Operation[0] == char.ToUpperInvariant(call.Name[0]) && n.Name.Equals(field, StringComparison.OrdinalIgnoreCase));
        if (read == null) return null;
        if (!standIns.TryGetValue(read, out var name))
        {
            name = "RptStudioNeighbor" + standIns.Count;
            while (formulas.ContainsKey(name)) name += "_";
            standIns.Add(read, name);
            formulas.Add(name, new ReportFormula("{@" + NoRecord + "}") { ResultKind = FormulaEngine.CheckFormulas([new("{" + field + "}")], layout.Inputs?.Types, layout.Functions)[0].ResultKind is not 0 and var kind ? kind
                : field[0] == '@' ? formulas.GetValueOrDefault(field[1..])?.ResultKind ?? 0 : 0 });
        }
        return "{@" + name + "}";
    }) };

    // The field of CurrentFieldValue. A running total has its value in a helper.
    private string? Current(string? field) => field is ['#', ..] && Written(new("{" + field + "}")).Text is ['{', .. var helper, '}'] ? helper : field;

    internal Needs Of(ReportFormula formula, string? current)
    {
        var found = Close(formula, current);
        return new(found.Order, found.Print, found.Direct);
    }

    internal bool ReportEngineDecides(ReportFormula formula, ReportDefinition report) =>
        Close(formula, null) is var reads && reads.Neighbors.Length == 0 && reads.Names.All(name => PrintGroupNames.Matching(name, report).Length == 1);

    // A total needs this pass even if the field's rule never asks for the print position.
    // Keep group summaries (a second field) and running totals in printed order.
    internal bool ReadsReportTotalWithoutPosition(FormulaEngine.Rule rule)
    {
        var reads = Close(rule.Formula, rule.Current);
        return !reads.UsesPosition && reads.Totals.Length != 0 && reads.Totals.All(t =>
            FormulaCalls.Fields(layout.SeparatedTotals[t[1..]], rule.Formula.Basic) is [[not '#', ..]]);
    }

    internal bool ChecksDatabaseNeighbor(ReportFormula formula, string? current) =>
        Close(formula, current).Neighbors.Any(n => n.Operation.EndsWith("IsNull", StringComparison.Ordinal) && HasDatabaseDefault(n.Name));

    // Only numbers, amounts, booleans and text have a substitute in the converted report.
    internal bool HasDatabaseDefault(string name) =>
        layout.Inputs?.Nulls?.Fields.GetValueOrDefault(name.ToLowerInvariant()) is 1 or 2 or 3 or 7;

    private Closure Close(ReportFormula formula, string? current)
    {
        formula = Written(formula);
        current = formula.Text.Contains("currentfieldvalue", StringComparison.OrdinalIgnoreCase) ? Current(current) : null;
        if (closures.TryGetValue((formula, current), out var known)) return known;
        var closure = new Closure(false, false, false, false, [], [], []);
        if (MayNeedOrder(formula) || NamesCandidate(formula) || current is ['@', ..] && candidates.Contains(current[1..]))
        {
            var checks = PrintGroupSelection.Dependencies(formula, formulas, layout.Functions).ToList();
            if (current is ['@', ..] && checks[0].Identifiers.Contains("currentfieldvalue") && formulas.TryGetValue(current[1..], out var field))
                checks.AddRange(PrintGroupSelection.Dependencies(field, formulas, layout.Functions));
            string[] totals = [.. checks.SelectMany(c => c.References).Select(r => r.Name).Append(current ?? "").Where(name => name.StartsWith('@') && PrintedTotals.Is(layout, name))
                .Distinct(StringComparer.OrdinalIgnoreCase)];
            // The helpers have the totals that could be separated. A formula with another one is calculated here too, for its message.
            closure = new(totals.Length > 0 || checks.Any(c => FormulaDependencies.UsesRecord(c) || PrintedTotals.ReadsTotal(c)),
                checks.Any(c => c.Variables.Count > 0 || FormulaDependencies.UsesPage(c) || c.References.Any(r => r.After)),
                totals.Length == 0 && !checks.Any(PrintedTotals.ReadsTotal) && !checks.Skip(1).Any(FormulaDependencies.UsesRecord),
                checks.Any(FormulaDependencies.UsesRecord),
                [.. checks.SelectMany(c => c.Adjacent).Distinct()], [.. checks.SelectMany(c => c.Groups).Distinct()], totals);
        }
        closures.Add((formula, current), closure);
        return closure;
    }

    /// <summary>The text of a formula that is one expression, without WhilePrintingRecords before it. Null for one with more statements.</summary>
    internal static string? OneExpression(string text)
    {
        text = WhilePrinting().Replace(FormulaCalls.WithoutComments(text, false), "", 1).TrimEnd(' ', '\t', '\r', '\n', ';');
        var open = text.ToCharArray();
        // A quoted text can have a semicolon too.
        FormulaReferences.Rename(text, false, _ => null, (start, length) => open.AsSpan(start, length).Fill(' '));
        return open.All(char.IsWhiteSpace) || open.Contains(';') ? null : text;
    }

    /// <summary>The expression for a print without a record, where the report engine has position 0: a heading prints there as for record 1, as a field does.
    /// No record stands before or after that one. Null for a formula that reads no position, and for one with a total: a field reads position 0 beside that.</summary>
    internal string? WithoutRecord(ReportFormula formula)
    {
        if (formula.Basic || Close(formula, null).Totals.Length > 0 || OneExpression(formula.Text) is not { } text) return null;
        var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int found = 0, read = 0;
        bool edge = false;
        string result = Read(text);
        // Formulas that name each other many times would give a text without end.
        // A row can miss its answers too, when the order could not be followed, and that one can have a record before it.
        return found == 0 || read > 1000 ? null : edge ? $"RecordNumber < 1 And ({result})" : result;

        string Read(string part) => PositionOrField().Replace(part, match =>
        {
            if (read > 1000) return match.Value;
            if (match.Groups["edge"].Success && ++found > 0 && (edge = true)) return "True";
            if (match.Groups["position"].Success && ++read > 0 && ++found > 0) return match.Value.StartsWith("on", StringComparison.OrdinalIgnoreCase) ? "(RecordNumber <= 1)" : "IIF(RecordNumber < 1, 1, RecordNumber)";
            // The report engine writes the text of a formula in the place of its name.
            if (match.Groups["formula"].Value.Trim() is not { Length: > 0 } name || !formulas.TryGetValue(name, out var called) || called.Basic || OneExpression(called.Text) is not { } inner || !open.Add(name)) return match.Value;
            read++;
            string own = Read(inner);
            open.Remove(name);
            return own == inner ? match.Value : "(" + own + ")";
        });
    }

    // A text in quotes and a field stay as they are.
    [GeneratedRegex(@"""[^""]*""|'[^']*'|\{@(?<formula>[^{}]+)\}|\{[^{}]*\}|\b(?<edge>(?:Previous|Next)IsNull\s*\(\s*\{[^{}]*\}\s*\))|\b(?<position>OnFirstRecord|RecordNumber)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PositionOrField();

    [GeneratedRegex(@"^\s*WhilePrintingRecords\s*;", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WhilePrinting();

    internal void Add(FormulaEngine.Rule rule, int level, Place place, string title, Func<FormulaEngine.Answer, string?> problem, bool native, (int Level, int Step)? edge, bool neighbor, bool ofReportEngine)
    {
        var reads = Close(rule.Formula, rule.Current);
        var formula = Written(rule.Formula);
        var written = ofReportEngine && reads.Neighbors.Length > 0 ? EndedByNeighbors(formula, reads.Neighbors) : formula;
        targets.Add(new(rule with { Formula = written, Current = Current(rule.Current) }, level, place, title, problem, native, edge, neighbor, reads, written != formula));
    }

    // The fields of the rules and of the formulas that they name.
    private HashSet<string> Reads(List<Target> targets)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<ReportFormula>();
        var pending = new Stack<ReportFormula>(targets.SelectMany(t => t.Rule.Current is { Length: > 0 } current && t.Rule.Formula.Text.Contains("currentfieldvalue", StringComparison.OrdinalIgnoreCase) ? [t.Rule.Formula, new("{" + current + "}")] : new[] { t.Rule.Formula }));
        foreach (var neighbor in targets.Where(t => t.StandsIn).SelectMany(t => t.Reads.Neighbors)) pending.Push(new("{" + neighbor.Name + "}"));
        while (pending.TryPop(out var formula))
        {
            if (!visited.Add(formula)) continue;
            foreach (var check in PrintGroupSelection.Dependencies(formula, formulas, layout.Functions))
                foreach (string name in check.References.Select(r => r.Name).Concat(check.Adjacent.Select(n => n.Name)))
                    if (!name.StartsWith('@')) found.Add(name);
                    else if (formulas.TryGetValue(name[1..], out var called)) pending.Push(called);
        }
        return found;
    }

    private static string Column(string name) => name[(name.LastIndexOf('.') + 1)..];

    /// <param name="own">The table is a copy that belongs to this print.</param>
    /// <param name="printedOnly">Leave out the records that the report does not print. A linked subreport reads all records for each of its instances.</param>
    internal async Task<DataTable> ApplyAsync(ReportDefinition report, string rdl, DataTable data, IDictionary? bound,
        IReadOnlyDictionary<string, object?> parameters, PrintClock clock, List<string> warnings, bool own = false, bool printedOnly = false)
    {
        if (data.Rows.Count == 0) return data;
        var failed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // A formula with the name of a group that the report does not have has no value. The others still have theirs.
        var targets = this.targets;
        foreach (var name in targets.SelectMany(t => t.Reads.Names).Distinct().Where(name => PrintGroupNames.Matching(name, report).Length != 1).ToArray())
        {
            foreach (var target in targets.Where(t => t.Reads.Names.Contains(name))) Warn(target, $"GroupName needs one report group matching {{{name.Name}}}.");
            targets = targets.Where(t => !t.Reads.Names.Contains(name)).ToList();
        }
        if (targets.Count == 0) return data;
        var names = targets.SelectMany(t => t.Reads.Names).Distinct().ToArray();
        var totals = targets.SelectMany(t => t.Reads.Totals).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        SelectionProbe.GroupRow?[] groups;
        try { groups = await RowsAsync(); }
        catch (Exception error) when (error is NotSupportedException or InvalidDataException)
        {
            foreach (var target in targets.Where(t => !t.Native)) Warn(target, error is NotSupportedException ? error.Message : "Print preview could not follow the printed order of the records.");
            if (!targets.Any(t => t.Native)) return data;
            var cleared = own ? data : data.Copy();
            foreach (DataRow row in cleared.Rows) Clear(row);
            return cleared;
        }
        var order = Enumerable.Range(0, groups.Length).Where(i => groups[i] != null).OrderBy(i => groups[i]!.RecordNumber).ToArray();
        if (order.Length == 0) return data;
        // A top or bottom N and a specified order leave records out of the table only. A percentage or a chart still reads them.
        bool sameRecords = report.Groups.All(g => g.TopN == null && PrintGroupOrders.For(g)?.Discard != true);
        printedOnly &= !own && sameRecords;
        var result = own ? data : printedOnly ? data.Clone() : data.Copy();
        if (printedOnly)
            foreach (int index in order.Order()) result.ImportRow(data.Rows[index]);
        var places = printedOnly ? order.Order().Select((index, i) => (index, i)).ToDictionary(p => p.index, p => p.i) : null;
        var declared = layout.Parameters.Select(p => p.Name).ToArray();
        var answered = OwnAnswers ? OfMainReport() : SubreportAnswers.Bind(report, asked, parameters);
        JsonElement OfMainReport()
        {
            var given = JsonSerializer.SerializeToElement(parameters.ToDictionary(p => "?" + p.Key, p => p.Value));
            return asked.Inputs?.Bind(given) ?? given;
        }
        var readRow = RowReader(report, data, reads ??= Reads(targets), answered.EnumerateObject());
        var inputs = order.Select(index => readRow(data.Rows[index])).ToArray();
        // What stops the value of a total or of a neighbor on a record. That input stays away, so only a formula that comes to it fails.
        var missing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < inputs.Length; ++i)
        {
            foreach (var (name, value) in groups[order[i]]!.Names) inputs[i][name] = value;
            for (int t = 0; t < totals.Length; ++t)
                if (failed.TryGetValue(totals[t], out var error) || !Read(groups[order[i]]!.Values[t], formulas[totals[t][1..]].ResultKind, out object? value, out error)) missing.Add(At(totals[t], i), error);
                else inputs[i][totals[t]] = value;
        }
        foreach (var level in targets.GroupBy(t => t.Level))
        {
            for (int i = 0; i < order.Length; ++i)
                inputs[i][PrintGroupNumbers.Input] = groups[order[i]]!.Levels is { Length: > 0 } levels ? levels[level.Key] : 0;
            var resolved = new HashSet<FormulaEngine.AdjacentField>();
            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var computed = totals.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var neighbor in level.SelectMany(t => t.Reads.Neighbors)) BindNeighbor(neighbor);

            foreach (var place in level.GroupBy(t => t.Place))
            {
                var positions = place.Key switch
                {
                    Place.First => [0],
                    Place.Last => [order.Length - 1],
                    // The header takes the first selected input, before grouping. A table-only filter
                    // can exclude that row from the ordered pass, so keep the original fallback there.
                    Place.HeaderField => [sameRecords ? Array.IndexOf(order, order.Min()) : 0],
                    _ => Enumerable.Range(0, order.Length)
                };
                foreach (var (pos, answers) in Evaluate(place.Select(t => t.Rule).ToList(), positions))
                {
                    foreach (var target in place)
                    {
                        var answer = answers[target.Rule.Id];
                        if (target.StandsIn && (answer.Error?.Contains(NoRecord, StringComparison.Ordinal) == true && Missing(target.Reads, pos) == null || answer.Error == null && !answer.Default && answer.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
                            answers[target.Rule.Id] = answer = new(False, null);
                        string? problem = answer.Error != null ? Missing(target.Reads, pos) ?? answer.Error : target.Problem(answer);
                        if (problem != null && (target.Edge is not { } edge || Group(pos, edge.Level) != Group(pos + edge.Step, edge.Level))) Warn(target, problem);
                    }
                    if (place.Key == Place.Record) Write(result.Rows[places?[order[pos]] ?? order[pos]], answers);
                    // The report engine takes the first row of the data for these, which can be another record.
                    else foreach (DataRow row in result.Rows) Write(row, answers);
                }
            }
            // The next level can number its groups in another way.
            foreach (string name in computed.Except(totals, StringComparer.OrdinalIgnoreCase).Concat(resolved.Select(Input)).Concat(standIns.Values.Select(name => "@" + name)))
                for (int i = 0; i < inputs.Length; ++i)
                {
                    inputs[i].Remove(name);
                    missing.Remove(At(name, i));
                }

            // Null beside the first and the last record.
            int? Group(int position, int group) => position >= 0 && position < order.Length ? groups[order[position]]!.Levels.ElementAtOrDefault(group) : null;

            void BindNeighbor(FormulaEngine.AdjacentField neighbor)
            {
                if (resolved.Contains(neighbor)) return;
                string name = neighbor.Name;
                if (name.StartsWith('@') && !computed.Contains(name) && formulas.TryGetValue(name[1..], out var formula))
                {
                    if (!active.Add(name))
                    {
                        for (int i = 0; i < inputs.Length; ++i) missing.TryAdd(At(Input(neighbor), i), $"Circular adjacent-record formula {name}.");
                        return;
                    }
                    var closure = Close(formula, null);
                    int kind = formula.ResultKind != 0 ? formula.ResultKind : FormulaEngine.CheckFormulas([formula], layout.Inputs?.Types, layout.Functions)[0].ResultKind;
                    foreach (var dependency in closure.Neighbors) BindNeighbor(dependency);
                    foreach (var (pos, answers) in Evaluate([new(name, formula)], Enumerable.Range(0, order.Length)).ToArray())
                    {
                        var answer = answers[name];
                        if (answer.Error != null) missing.TryAdd(At(name, pos), Missing(closure, pos) ?? $"{name}: {answer.Error}");
                        else inputs[pos][name] = Typed(answer, kind);
                    }
                    active.Remove(name);
                    computed.Add(name);
                }
                // The formula engine gives a null its default value where a formula names the field, but not where it reads a neighbor.
                object? converted = null;
                if (report.ConvertDatabaseNulls && name[0] is not ('@' or '#' or '?') && Array.FindIndex(inputs, row => Null(row.GetValueOrDefault(name))) is >= 0 and var at)
                {
                    var field = new ReportFormula("{" + name + "}");
                    if (Evaluate([new(name, field)], [at]).First().Answers[name] is { Error: null } answer)
                        converted = Typed(answer, FormulaEngine.CheckFormulas([field], layout.Inputs?.Types, layout.Functions)[0].ResultKind);
                }
                int step = neighbor.Operation.StartsWith("Previous", StringComparison.Ordinal) ? -1 : 1;
                bool nullCheck = neighbor.Operation.EndsWith("IsNull", StringComparison.Ordinal);
                for (int i = 0; i < inputs.Length; ++i)
                {
                    int other = i + step;
                    var value = other >= 0 && other < inputs.Length ? inputs[other].GetValueOrDefault(name) is var own && Null(own) ? converted : own : null;
                    if (missing.TryGetValue(At(name, other), out var stopped)) missing[At(Input(neighbor), i)] = stopped;
                    else inputs[i][Input(neighbor)] = nullCheck ? Null(value) : value;
                    if (standIns.TryGetValue(neighbor, out var standIn) && stopped == null && other >= 0 && other < inputs.Length) inputs[i]["@" + standIn] = value;
                }
                resolved.Add(neighbor);
            }
        }
        return result;

        static bool Null(object? value) => value is null or JsonElement { ValueKind: JsonValueKind.Null };
        static string At(string input, int position) => position.ToString(CultureInfo.InvariantCulture) + " " + input;
        static string Input(FormulaEngine.AdjacentField neighbor) => "\u0001" + neighbor.Operation + ":" + neighbor.Name;

        string? Missing(Closure reads, int pos) =>
            reads.Totals.Concat(reads.Neighbors.Select(Input)).Select(input => missing.GetValueOrDefault(At(input, pos))).FirstOrDefault(m => m != null);

        void Warn(Target target, string problem)
        {
            string warning = $"{target.Title}: {problem.TrimEnd('.')}. {(target.Neighbor ? "The formula reads no value there." : "Print preview uses the stored setting.")}";
            lock (warnings)
                if (!warnings.Contains(warning) && !warnings.Any(w => w.StartsWith(target.Title + ": ", StringComparison.Ordinal))) warnings.Add(warning);
        }

        // The report engine stops the whole table for one total that it cannot calculate. The others still have their values.
        async Task<SelectionProbe.GroupRow?[]> RowsAsync()
        {
            Task<SelectionProbe.GroupRow?[]> Rows(IEnumerable<string> read) => SelectionProbe.GroupRowsAsync(report, rdl, data, bound, names,
                values: [.. read.Select(total => failed.ContainsKey(total) ? "=Nothing" : $"={RdlType}.{nameof(Text)}(Fields!{RdlConverter.SubreportRdlName("", total[1..])}.Value)")], anyTable: true);
            if (totals.Length == 0) return await Rows([]);
            try { return await Rows(totals); }
            catch (Exception error) when (error is not NotSupportedException) { }
            foreach (string total in totals)
                try { await Rows([total]); }
                catch (Exception error) when (error is not NotSupportedException) { failed[total] = $"Print preview cannot calculate {layout.SeparatedTotals[total[1..]]}."; }
            return await Rows(totals);
        }

        IEnumerable<(int Position, Dictionary<string, FormulaEngine.Answer> Answers)> Evaluate(List<FormulaEngine.Rule> rules, IEnumerable<int> positions)
        {
            foreach (var batch in positions.Chunk(64))
            {
                var answers = Submit(batch);
                for (int i = 0; i < batch.Length; ++i) yield return (batch[i], answers[i]);
            }

            // The formula engine takes a limited amount at a time.
            Dictionary<string, FormulaEngine.Answer>[] Submit(int[] batch)
            {
                try
                {
                    return FormulaEngine.EvaluateRows([.. batch.Select(pos => JsonSerializer.SerializeToElement(inputs[pos]))], formulas, rules, clock, true, declared, layout.Functions,
                        groupSelection: true, recordPositions: [.. batch.Select(pos => new FormulaEngine.PrintPosition(pos + 1, order.Length))], selections: layout.Selections, inputs: layout.Inputs);
                }
                catch (Exception error) when (FormulaEngine.ReachedLimit(error))
                {
                    if (batch.Length == 1) return [rules.ToDictionary(r => r.Id, _ => new FormulaEngine.Answer(default, error.Message))];
                    int half = batch.Length / 2;
                    return [.. Submit(batch[..half]), .. Submit(batch[half..])];
                }
            }
        }
    }

    // Both the ordered pass and the converted inputs of a print-time color read the same fields.
    internal Func<DataRow, Dictionary<string, object?>> RowReader(ReportDefinition report, DataTable data, IEnumerable<string> reads, IEnumerable<JsonProperty> answered)
    {
        // A record can have long texts that no rule reads.
        var last = reads.Select(Column).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var columns = data.Columns.Cast<DataColumn>().Where(c => c.ColumnName[0] is not ('\u0001' or '@') && last.Contains(Column(c.ColumnName))).ToArray();
        // A formula can name a field without its table, or with an alias where the column has the name of the table.
        var shared = PlacedFieldBindings.SharedColumns(report, bareInput: true);
        var renamed = reads.Where(name => name is not (['@' or '#' or '?', ..] or "") && !data.Columns.Contains(name)).Select(name => (Name: name, Own: PlacedFieldBindings.Qualified(report, Column(name))))
            .Where(field => field.Name.Contains('.') ? field.Own.Contains(field.Name) : field.Own.Count > 0 && !shared.Contains(field.Name)).Select(field => (field.Name, Column:
            !field.Name.Contains('.') ? columns.FirstOrDefault(c => field.Own.Contains(c.ColumnName)) : PlacedFieldBindings.PhysicalField(report, field.Name) is { } physical
                ? columns.FirstOrDefault(c => c.ColumnName.Equals(physical.TableName + "." + physical.ColumnName, StringComparison.OrdinalIgnoreCase)) : null)).ToArray();
        var types = layout.Inputs?.Types;
        return ReadRow;

        Dictionary<string, object?> ReadRow(DataRow row)
        {
            var fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var column in columns.Where(c => c.ColumnName[0] != '?' || OwnAnswers && !row.IsNull(c)))
            {
                var value = row[column];
                // Only a picture's presence can be used by a format formula. The data can have a number as a text, as for a running total.
                fields[column.ColumnName] = value is DBNull ? null : value is byte[] ? true
                    : value is string text && column.ColumnName[0] != '?' && types?.GetValueOrDefault(column.ColumnName) is 1 or 2 && PrintRunningTotals.ReadNumber(text) is { } number ? number : value;
            }
            foreach (var (name, column) in renamed)
                if (column != null) fields[name] = fields.GetValueOrDefault(column.ColumnName);
            var raw = JsonSerializer.SerializeToElement(fields);
            var input = answered.Concat((layout.Inputs?.Bind(raw) ?? raw).EnumerateObject())
                .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(p => p.Key, p => (object?)p.Last().Value, StringComparer.OrdinalIgnoreCase);
            // A field of the report that the data does not have is a null, as in the formula of a record.
            foreach (var (name, column) in renamed)
                if (column == null) input.TryAdd(name, null);
            return input;
        }
    }

    // The value of a formula as the input of another one. An answer that is a date has it as a text for people too.
    internal static object? Typed(FormulaEngine.Answer answer, int kind) =>
        answer.Iso != null && DateTime.TryParse(answer.Iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var moment) ? Moment(moment, kind)
        : kind == 2 && answer.Value.ValueKind == JsonValueKind.Number ? new { currency = answer.Value } : answer.Value;

    // The kinds are the formula engine's: 1 number, 2 currency, 3 Boolean, 4 date, 5 time, 6 date and time, 7 text.
    internal static object Moment(DateTime moment, int kind) =>
        new { date = moment.ToString(kind switch { 4 => "yyyy-MM-dd", 5 => "HH:mm:ss", _ => "yyyy-MM-dd HH:mm:ss" }, CultureInfo.InvariantCulture) };

    /// <summary>The value of a total as a text that tells its type. The report engine calls this.</summary>
    public static string Text(object? value) => value switch
    {
        null or DBNull => "",
        bool flag => flag ? "b1" : "b0",
        DateTime moment => "d" + moment.ToString("s", CultureInfo.InvariantCulture),
        string text => "s" + text,
        _ => "n" + Convert.ToString(value, CultureInfo.InvariantCulture)
    };

    private static bool Read(string text, int kind, out object? value, out string problem)
    {
        (value, problem) = (null, "");
        if (text.Length == 0) return true;
        string rest = text[1..];
        switch (text[0], kind)
        {
            case ('n', 1 or 2) when double.TryParse(rest, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number): value = number; return true;
            case ('b', 3): value = rest == "1"; return true;
            case ('d', 4 or 5 or 6) when DateTime.TryParseExact(rest, "s", CultureInfo.InvariantCulture, DateTimeStyles.None, out var moment):
                value = Moment(moment, kind);
                return true;
            case ('s', 7): value = rest; return true;
            default: problem = "The report engine gave no usable value for a total."; return false;
        }
    }
}
