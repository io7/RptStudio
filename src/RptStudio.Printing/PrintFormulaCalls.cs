using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// One report scope. A value reference may call a named formula, read a prepared column,
// or refer to a field that runs at its own placement. The two print passes use the same
// rules to discover calls but need different information when a call cannot run.
internal sealed class PrintFormulaCalls(ReportLayout layout, IReadOnlySet<string> placed,
    IReadOnlyDictionary<string, string>? columns, IReadOnlyList<PrintDrilldowns.TabField>? tabs = null)
{
    // A named formula called for its value. SP40 evaluates it once in each section and record, even
    // when the branch that references it is skipped. It can also have a placement in another band.
    internal sealed record Helper(string Name, ReportFormula Source, FormulaEngine.Check Check, string[] Callees, string? Error);

    // The formulas a script names for their value, in source order. Previous, Next, GroupName,
    // EvaluateAfter and summaries use a formula in another way.
    private static IEnumerable<string> Plain(FormulaEngine.Check check)
    {
        var ordered = check.References.Where(r => r.After).Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return check.References.Where(r => r.Name.StartsWith('@') && !r.After && r.Summary == null && !ordered.Contains(r.Name))
            .GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > check.Adjacent.Count(a => a.Name.Equals(g.Key, StringComparison.OrdinalIgnoreCase)) +
                check.Groups.Count(a => a.Name.Equals(g.Key, StringComparison.OrdinalIgnoreCase)))
            .Select(g => g.Key[1..]);
    }

    // A placed formula explicitly assigned to the print pass can also be evaluated from another band, and so can one
    // that reads a neighbor or GroupNumber: the report engine takes the neighbor from the order of the data.
    // A plain page count has the same final value everywhere. Reading it from
    // a placed dataset column would give its provisional value of one.
    // Other placed formulas keep their existing read-time or ordered-value bindings.
    private static bool ExplicitPrintFormula(ReportLayout layout, string name) =>
        layout.Formulas[name].Text.Contains("whileprintingrecords", StringComparison.OrdinalIgnoreCase) ||
        layout.Formulas[name].Text.Trim().Equals("TotalPageCount", StringComparison.OrdinalIgnoreCase) ||
        PrintedTotals.FollowPrint(layout).Contains(name);

    internal static string? ValueSource(ReportObject obj) => obj switch
    {
        FieldObject field => field.FieldName,
        SubreportObject { OnDemand: true } sub => sub.OnDemandCaptionFormula,
        _ => null
    };

    internal static HashSet<string> PlacedSources(ReportDefinition report) => report.Sections.SelectMany(s => s.Objects)
        .Select(ValueSource).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    // A field can also use print state through the named formulas its text references, directly or through another one.
    // SP40 runs bare {@HiddenUpdate} and {@Bridge} -> {@HiddenUpdate} at the field's print position. A read-time
    // formula keeps its own pass, so it does not make the field a print formula.
    internal static bool MayUsePrintState(ReportDefinition report, ReportLayout layout, string source)
    {
        if (FormulaDependencies.MayUsePrintState(source)) return true;
        if (!source.Contains("{@", StringComparison.Ordinal)) return false;
        var placed = PlacedSources(report);
        var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>();
        pending.Enqueue(source);
        while (pending.TryDequeue(out var text))
            foreach (var (name, formula) in layout.Formulas)
            {
                if (!text.Contains("{@" + name + "}", StringComparison.OrdinalIgnoreCase) || !named.Add(name) ||
                    placed.Contains("@" + name) && !ExplicitPrintFormula(layout, name) ||
                    Says(formula, "whilereadingrecords") || Says(formula, "beforereadingrecords")) continue;
                if (FormulaDependencies.MayUsePrintState(formula.Text)) return true;
                pending.Enqueue(formula.Text);
            }
        return false;
    }

    private static bool Says(ReportFormula formula, string word) => formula.Text.Contains(word, StringComparison.OrdinalIgnoreCase) &&
        FormulaCalls.Words(formula.Text, formula.Basic).Contains(word, StringComparison.OrdinalIgnoreCase);

    private bool ReadColumn(string name) => PrintedTotals.Is(layout, name) || columns?.ContainsKey("@" + name) == true;

    internal bool CanCall(string name) => layout.Formulas.ContainsKey(name) &&
        (!placed.Contains("@" + name) || ExplicitPrintFormula(layout, name)) && !ReadColumn(name) &&
        tabs?.Any(t => t.Field.TrimStart('@').Equals(name, StringComparison.OrdinalIgnoreCase)) != true;

    // Check each name once per traversal, in batches of equal depth. Stop enumerating
    // early if formatting falls back to the original field.
    private IEnumerable<Helper> Discover(IEnumerable<FormulaEngine.Check> callers)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = callers.SelectMany(Plain).Where(CanCall).Where(seen.Add).ToArray();
        while (names.Length != 0)
        {
            var sources = names.Select(name => layout.Formulas[name]).ToArray();
            var checks = FormulaEngine.CheckFormulas(sources, functions: layout.Functions);
            var next = new List<string>();
            for (int i = 0; i < names.Length; i++)
            {
                var helper = Describe(names[i], sources[i], checks[i]);
                yield return helper;
                next.AddRange(helper.Callees.Where(seen.Add));
            }
            names = next.ToArray();
        }
    }

    private Helper Describe(string name, ReportFormula source, FormulaEngine.Check check)
    {
        string? error = UnsupportedCall(check) is { } reason ? $"@{name}: {reason}" : null;
        var callees = new List<string>();
        foreach (string other in Plain(check))
        {
            if (ReadColumn(other)) continue;
            if (CanCall(other)) callees.Add(other);
            else error ??= $"@{name} refers to @{other}, which the report prints or reads separately. A placed formula must use WhilePrintingRecords to run at the caller's print position.";
        }
        return new(name, source, check, callees.ToArray(), error);
    }

    // These shapes need an evaluation phase or a value that the caller's print event does not have.
    private static string? UnsupportedCall(FormulaEngine.Check check)
    {
        if (check.Error != null) return $"{check.Error}";
        if (check.Identifiers.Any(id => id is "beforereadingrecords" or "whilereadingrecords"))
            return "a formula that a field calls at print time cannot use BeforeReadingRecords or WhileReadingRecords.";
        if (check.Groups.Count != 0)
            return "print preview cannot give GroupName values to a formula that a field calls.";
        if (check.References.Any(r => r.After || r.Summary != null))
            return "print preview cannot give EvaluateAfter or summary values to a formula that a field calls.";
        return null;
    }

    // A formatting rule uses the field's original references. Only its evaluation
    // phase depends on the state and functions of the named formulas it calls.
    internal FormulaEngine.Check ForFormatting(FormulaEngine.Check own)
    {
        var closure = new List<FormulaEngine.Check>();
        foreach (var helper in Discover([own]))
        {
            // A rule keeps its own evaluation when a formula that it calls reads a neighbor.
            if (helper.Error != null || helper.Check.Adjacent.Count != 0) return own;
            closure.Add(helper.Check);
        }
        return closure.Count == 0 ? own : IncludeState(own, closure);
    }

    // The value of a formula in a text object. One that calls a formula with a neighbor or GroupNumber needs the print
    // pass, or its message.
    internal FormulaEngine.Check ForValue(FormulaEngine.Check own)
    {
        var closure = Discover([own]).ToArray();
        if (!closure.Any(h => PrintedTotals.FollowPrint(layout).Contains(h.Name))) return ForFormatting(own);
        var combined = IncludeState(own, closure.Select(h => h.Check));
        return combined with
        {
            Adjacent = own.Adjacent.Concat(closure.SelectMany(h => h.Check.Adjacent)).ToArray(),
            // A called formula of the read pass gives a message. It does not move this one there.
            Identifiers = combined.Identifiers.Where(id => id is not ("whilereadingrecords" or "beforereadingrecords") || own.Identifiers.Contains(id)).ToArray()
        };
    }

    private static FormulaEngine.Check IncludeState(FormulaEngine.Check own, IEnumerable<FormulaEngine.Check> closure) =>
        own with
        {
            Identifiers = own.Identifiers.Union(closure.SelectMany(check => check.Identifiers)).ToArray(),
            Calls = own.Calls.Union(closure.SelectMany(check => check.Calls)).ToArray(),
            Variables = own.Variables.Concat(closure.SelectMany(check => check.Variables)).Distinct().ToArray()
        };

    internal Plan ForPrinting(IEnumerable<FormulaEngine.Check> callers) =>
        new(Discover(callers).ToDictionary(h => h.Name, StringComparer.OrdinalIgnoreCase));

    internal readonly record struct Resolution(FormulaEngine.Check Check, string[] Direct, Helper[] Ordered, string? Error);

    internal sealed class Plan(Dictionary<string, Helper> called)
    {
        internal Resolution? Resolve(FormulaEngine.Check own)
        {
            var direct = Plain(own).Where(called.ContainsKey).ToArray();
            if (direct.Length == 0) return null;
            var closure = new List<Helper>();
            var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? error = null;
            // Visit every callee after a failure. Print preview must exclude any
            // other scripts that depend on the same variables.
            foreach (string name in direct)
            {
                string? visitError = Visit(called[name]);
                error ??= visitError;
            }
            // The caller inherits input fields from all callees. A call to a helper is
            // a print event, not an input column. EvaluateAfter orders its owner only.
            bool IsCall(FormulaEngine.Reference r) =>
                r.Name.StartsWith('@') && !r.After && r.Summary == null && completed.Contains(r.Name[1..]);
            var inputs = closure.SelectMany(h => h.Check.References.Where(r => !r.After));
            var combined = IncludeState(own, closure.Select(h => h.Check)) with
            {
                References = own.References.Concat(inputs).Where(r => !IsCall(r)).ToArray(),
                // Only the print pass knows the neighbors, so the caller belongs to it and binds those of its callees.
                Adjacent = own.Adjacent.Concat(closure.SelectMany(h => h.Check.Adjacent)).ToArray()
            };
            return new(combined, direct, closure.ToArray(), error);

            // Callees first, then in the order the text names them.
            string? Visit(Helper helper)
            {
                if (completed.Contains(helper.Name)) return null;
                if (!visiting.Add(helper.Name)) return $"@{helper.Name} refers to itself through another formula.";
                string? failure = helper.Error;
                foreach (string name in helper.Callees)
                {
                    string? inner = Visit(called[name]);
                    failure ??= inner;
                }
                visiting.Remove(helper.Name);
                completed.Add(helper.Name);
                closure.Add(helper);
                return failure;
            }
        }
    }
}
