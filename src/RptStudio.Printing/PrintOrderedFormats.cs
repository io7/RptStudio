using System.Collections;
using System.Data;
using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// The format formulas of one report that read a total, a neighboring record or the place of a record in the print. A field
// with such a formula takes the totals from the report engine and the rest from the printed order, and so does this pass: it
// runs on the selected records in that order, before the layout, and writes the answers into the columns that the layout and
// the print pass read. A linked subreport can have other records on every invocation, so it runs for each one.
internal sealed class PrintOrderedFormats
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
    internal enum Place { Record, First, Last }

    /// <param name="Title">The object or section, the property and the formula, for a message.</param>
    /// <param name="Problem">What is wrong with an answer, or null.</param>
    private sealed record Target(FormulaEngine.Rule Rule, int Level, Place Place, string Title, Func<FormulaEngine.Answer, string?> Problem,
        FormulaEngine.AdjacentField[] Neighbors, FormulaEngine.GroupField[] Names, string[] Totals);

    private sealed record Closure(bool Order, bool Print, bool Direct, FormulaEngine.AdjacentField[] Neighbors, FormulaEngine.GroupField[] Names, string[] Totals);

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

    internal bool Active => targets.Count > 0;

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

    // The field of CurrentFieldValue. A running total has its value in a helper.
    private string? Current(string? field) => field is ['#', ..] && Written(new("{" + field + "}")).Text is ['{', .. var helper, '}'] ? helper : field;

    internal Needs Of(ReportFormula formula, string? current)
    {
        var found = Close(formula, current);
        return new(found.Order, found.Print, found.Direct);
    }

    private Closure Close(ReportFormula formula, string? current)
    {
        formula = Written(formula);
        current = formula.Text.Contains("currentfieldvalue", StringComparison.OrdinalIgnoreCase) ? Current(current) : null;
        if (closures.TryGetValue((formula, current), out var known)) return known;
        var closure = new Closure(false, false, false, [], [], []);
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
                [.. checks.SelectMany(c => c.Adjacent).Distinct()], [.. checks.SelectMany(c => c.Groups).Distinct()], totals);
        }
        closures.Add((formula, current), closure);
        return closure;
    }

    internal void Add(FormulaEngine.Rule rule, int level, Place place, string title, Func<FormulaEngine.Answer, string?> problem)
    {
        var (_, _, _, neighbors, names, totals) = Close(rule.Formula, rule.Current);
        targets.Add(new(rule with { Formula = Written(rule.Formula), Current = Current(rule.Current) }, level, place, title, problem, neighbors, names, totals));
    }

    /// <param name="own">The table is a copy that belongs to this print.</param>
    internal async Task<DataTable> ApplyAsync(ReportDefinition report, string rdl, DataTable data, IDictionary? bound,
        IReadOnlyDictionary<string, object?> parameters, PrintClock clock, List<string> warnings, bool own = false)
    {
        if (data.Rows.Count == 0) return data;
        var failed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var names = targets.SelectMany(t => t.Names).Distinct().ToArray();
        var totals = targets.SelectMany(t => t.Totals).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        SelectionProbe.GroupRow?[] groups;
        try { groups = await RowsAsync(); }
        catch (Exception error) when (error is NotSupportedException or InvalidDataException)
        {
            foreach (var target in targets) Warn(target, error is NotSupportedException ? error.Message : "Print preview could not follow the printed order of the records.");
            return data;
        }
        var order = Enumerable.Range(0, groups.Length).Where(i => groups[i] != null).OrderBy(i => groups[i]!.RecordNumber).ToArray();
        if (order.Length == 0) return data;
        var result = own ? data : data.Copy();
        var declared = layout.Parameters.Select(p => p.Name).ToArray();
        var columns = data.Columns.Cast<DataColumn>().Where(c => c.ColumnName[0] is not ('\u0001' or '@') && !c.ColumnName.StartsWith("RptStudioFormatValue", StringComparison.Ordinal)).ToArray();
        var answered = JsonSerializer.SerializeToElement(parameters.ToDictionary(p => "?" + p.Key, p => p.Value));
        answered = asked.Inputs?.Bind(answered) ?? answered;
        var inputs = order.Select(index => ReadRow(data.Rows[index])).ToArray();
        // What stops the value of a total or of a neighbor on a record.
        var missing = new Dictionary<(string Input, int Position), string>();
        for (int i = 0; i < inputs.Length; ++i)
        {
            foreach (var (name, value) in groups[order[i]]!.Names) inputs[i][name] = value;
            for (int t = 0; t < totals.Length; ++t)
                if (failed.TryGetValue(totals[t], out var error) || !Read(groups[order[i]]!.Values[t], formulas[totals[t][1..]].ResultKind, out object? value, out error)) missing.Add((totals[t], i), error);
                else inputs[i][totals[t]] = value;
        }
        foreach (var level in targets.GroupBy(t => t.Level))
        {
            for (int i = 0; i < order.Length; ++i)
                inputs[i][PrintGroupNumbers.Input] = groups[order[i]]!.Levels is { Length: > 0 } levels ? levels[level.Key] : 0;
            var resolved = new HashSet<FormulaEngine.AdjacentField>();
            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var computed = totals.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var neighbor in level.SelectMany(t => t.Neighbors)) BindNeighbor(neighbor);

            foreach (var place in level.GroupBy(t => t.Place))
            {
                var positions = place.Key switch { Place.First => [0], Place.Last => [order.Length - 1], _ => Enumerable.Range(0, order.Length) };
                foreach (var (pos, answers) in Evaluate(place.Select(t => t.Rule).ToList(), positions))
                {
                    foreach (var target in place)
                    {
                        var answer = answers[target.Rule.Id];
                        string? problem = target.Totals.Concat(target.Neighbors.Select(Input)).Select(input => missing.GetValueOrDefault((input, pos))).FirstOrDefault(m => m != null);
                        if (problem != null) answers[target.Rule.Id] = answer with { Error = problem };
                        problem ??= answer.Error ?? target.Problem(answer);
                        if (problem != null) Warn(target, problem);
                    }
                    if (place.Key == Place.Record) Write(result.Rows[order[pos]], answers);
                    // The report engine takes the first row of the data for these, which can be another record.
                    else foreach (DataRow row in result.Rows) Write(row, answers);
                }
            }
            foreach (var row in inputs)
                foreach (string name in computed.Except(totals, StringComparer.OrdinalIgnoreCase)) row.Remove(name);

            void BindNeighbor(FormulaEngine.AdjacentField neighbor)
            {
                if (resolved.Contains(neighbor)) return;
                string name = neighbor.Name;
                if (name.StartsWith('@') && !computed.Contains(name) && formulas.TryGetValue(name[1..], out var formula))
                {
                    if (!active.Add(name))
                    {
                        for (int i = 0; i < inputs.Length; ++i) missing.TryAdd((Input(neighbor), i), $"Circular adjacent-record formula {name}.");
                        return;
                    }
                    var closure = Close(formula, null);
                    int kind = formula.ResultKind != 0 ? formula.ResultKind : FormulaEngine.CheckFormulas([formula], layout.Inputs?.Types, layout.Functions)[0].ResultKind;
                    foreach (var dependency in closure.Neighbors) BindNeighbor(dependency);
                    foreach (var (pos, answers) in Evaluate([new(name, formula)], Enumerable.Range(0, order.Length)).ToArray())
                    {
                        var answer = answers[name];
                        if (closure.Totals.Concat(closure.Neighbors.Select(Input)).Select(input => missing.GetValueOrDefault((input, pos))).FirstOrDefault(m => m != null) is { } stopped) missing.TryAdd((name, pos), stopped);
                        else if (answer.Error != null) missing.TryAdd((name, pos), $"{name}: {answer.Error}");
                        else inputs[pos][name] = Typed(answer, kind);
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
                    if (missing.TryGetValue((name, other), out var stopped)) missing[(Input(neighbor), i)] = stopped;
                    inputs[i][Input(neighbor)] = nullCheck ? value is null or JsonElement { ValueKind: JsonValueKind.Null } : value;
                }
                resolved.Add(neighbor);
            }
        }
        return result;

        static string Input(FormulaEngine.AdjacentField neighbor) => "\u0001" + neighbor.Operation + ":" + neighbor.Name;

        void Warn(Target target, string problem)
        {
            string warning = $"{target.Title}: {problem.TrimEnd('.')}. Print preview uses the stored setting.";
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
                var rows = batch.Select(pos => JsonSerializer.SerializeToElement(inputs[pos])).ToArray();
                var places = batch.Select(pos => new FormulaEngine.PrintPosition(pos + 1, order.Length)).ToArray();
                var answers = FormulaEngine.EvaluateRows(rows, formulas, rules, clock, true, declared, layout.Functions,
                    groupSelection: true, recordPositions: places, selections: layout.Selections, inputs: layout.Inputs);
                for (int i = 0; i < batch.Length; ++i) yield return (batch[i], answers[i]);
            }
        }

        Dictionary<string, object?> ReadRow(DataRow row)
        {
            var fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var column in columns)
            {
                var value = row[column];
                // Only a picture's presence can be used by a format formula.
                fields[column.ColumnName] = value is DBNull ? null : value is byte[] ? true : value;
            }
            var raw = JsonSerializer.SerializeToElement(fields);
            return (layout.Inputs?.Bind(raw) ?? raw).EnumerateObject().Concat(answered.EnumerateObject())
                .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(p => p.Key, p => (object?)p.Last().Value, StringComparer.OrdinalIgnoreCase);
        }
    }

    // The value of a formula as the input of another one. An answer that is a date has it as a text for people too.
    private static object? Typed(FormulaEngine.Answer answer, int kind) =>
        answer.Iso != null && DateTime.TryParse(answer.Iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var moment) ? Moment(moment, kind)
        : kind == 2 && answer.Value.ValueKind == JsonValueKind.Number ? new { currency = answer.Value } : answer.Value;

    // The kinds are the formula engine's: 1 number, 2 currency, 3 Boolean, 4 date, 5 time, 6 date and time, 7 text.
    private static object Moment(DateTime moment, int kind) =>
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
