using System.Text.Json;
using System.Text.RegularExpressions;

namespace RptStudio.Core;

/// <summary>
/// The values a formula reads that are not known yet at the time the formula is evaluated.
/// Crystal reads the records first: the record selection runs on each record as it is read, before
/// any group, summary, running total or page exists. The group selection runs once the groups and
/// their summaries are known, before the report prints. Running totals, page values, shared
/// variables and formulas evaluated while printing come last.
/// </summary>
internal static partial class FormulaEvaluationTime
{
    [Flags]
    internal enum Allow
    {
        None = 0,
        Summaries = 1,
        // Global and local variables; a shared variable is set while the report prints.
        Variables = 2,
        // Group names and numbers.
        Groups = 4,
        // A called formula that does not parse: the formula's own check reports it where it matters.
        InvalidFormulas = 8
    }

    // In the order a message names them, the evaluation time first.
    private static readonly (string Identifier, string Name)[] PrintValues =
    [
        ("whileprintingrecords", "WhilePrintingRecords"), ("evaluateafter", "EvaluateAfter"), ("pagenumber", "PageNumber"),
        ("totalpagecount", "TotalPageCount"), ("pagenofm", "PageNofM")
    ];

    private static readonly Dictionary<string, string> SummaryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sum"] = "Sum", ["count"] = "Count", ["average"] = "Average", ["maximum"] = "Maximum", ["minimum"] = "Minimum",
        ["distinctcount"] = "DistinctCount", ["median"] = "Median", ["mode"] = "Mode", ["stddev"] = "StdDev", ["variance"] = "Variance",
        ["popstddev"] = "PopStdDev", ["popvariance"] = "PopVariance", ["pthpercentile"] = "PthPercentile", ["nthlargest"] = "NthLargest",
        ["nthsmallest"] = "NthSmallest", ["nthmostfrequent"] = "NthMostFrequent", ["percentofsum"] = "PercentOfSum",
        ["percentofcount"] = "PercentOfCount", ["percentofaverage"] = "PercentOfAverage", ["weightedaverage"] = "WeightedAverage",
        ["correlation"] = "Correlation", ["covariance"] = "Covariance"
    };

    /// <summary>The checks of formula fields and custom functions, by name, that a walk reads instead
    /// of asking the engine again.</summary>
    internal sealed class Known(ReportDefinitionPart part)
    {
        private readonly Dictionary<string, FormulaEngine.Check> formulas = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, (ReportFormula Formula, FormulaEngine.Check Check)>? functions;
        private Dictionary<string, NativeFormula>? named;

        // What each formula field or custom function reaches, by allowance, once worked out.
        internal Dictionary<(string Node, Allow Allow), IReadOnlyList<string>> Reached { get; } = new(new NodeComparer());

        internal Dictionary<string, NativeFormula> Named => named ??= RunningTotalFormulas.Named(part);

        internal void Add(IReadOnlyList<NativeFormula> named, IReadOnlyList<FormulaEngine.Check> checks)
        {
            for (int i = 0; i < named.Count; i++) formulas[named[i].Name] = checks[i];
        }

        internal FormulaEngine.Check Formula(NativeFormula formula)
        {
            if (!formulas.TryGetValue(formula.Name, out var check))
                formulas[formula.Name] = check = CheckAll(part, [formula.Expression])[0];
            return check;
        }

        internal (ReportFormula Formula, FormulaEngine.Check Check)? Function(string name)
        {
            if (functions == null)
            {
                var all = ReportScripts.Functions(part).ToArray();
                var checks = CheckAll(part, all.Select(f => f.Value with { FunctionName = f.Key }).ToArray());
                functions = new(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < all.Length; i++) functions[all[i].Key] = (all[i].Value with { FunctionName = all[i].Key }, checks[i]);
            }
            return functions.TryGetValue(name, out var function) ? function : null;
        }
    }

    private sealed class NodeComparer : IEqualityComparer<(string Node, Allow Allow)>
    {
        public bool Equals((string Node, Allow Allow) x, (string Node, Allow Allow) y) =>
            x.Allow == y.Allow && StringComparer.OrdinalIgnoreCase.Equals(x.Node, y.Node);

        public int GetHashCode((string Node, Allow Allow) key) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(key.Node), key.Allow);
    }

    /// <summary>The engine's checks of many formulas, in requests of a bounded size. A formula that
    /// cannot fit in a request with the report's custom functions gets a check with an error.</summary>
    internal static FormulaEngine.Check[] CheckAll(ReportDefinitionPart part, IReadOnlyList<ReportFormula> formulas)
    {
        // Each request holds the custom functions and the field types, then as many formulas as fit
        // in at most 1 MiB, well below the engine's 4 MiB.
        const int MaxBatch = 1024 * 1024, MaxCount = 200, Envelope = 1024;
        var functions = ReportScripts.Functions(part);
        int context = JsonSerializer.SerializeToUtf8Bytes(new { types = part.ScriptTypes, functions }, JsonSerializerOptions.Web).Length;
        int budget = Math.Min(MaxBatch, FormulaEngine.MaxRequestBytes - context - Envelope);
        var sizes = formulas.Select(f => JsonSerializer.SerializeToUtf8Bytes(f, JsonSerializerOptions.Web).Length + 1).ToArray();
        var result = new FormulaEngine.Check[formulas.Count];
        var batch = new List<int>();
        long size = 0;
        void Send()
        {
            if (batch.Count == 0) return;
            var checks = FormulaEngine.CheckFormulas(batch.Select(i => formulas[i]).ToArray(), part.ScriptTypes, functions);
            for (int i = 0; i < batch.Count; i++) result[batch[i]] = checks[i];
            batch.Clear();
            size = 0;
        }
        for (int i = 0; i < formulas.Count; i++)
        {
            if (sizes[i] > budget)
            {
                result[i] = TooLarge;
                continue;
            }
            if (batch.Count == MaxCount || size + sizes[i] > budget) Send();
            batch.Add(i);
            size += sizes[i];
        }
        Send();
        return result;
    }

    private static readonly FormulaEngine.Check TooLarge = new("The formula is too large for RptStudio to check with this report's custom functions.",
        [], [], 0, null, [], [], [], [], null, null, false);

    // The engine's check names nothing of a formula too large to check, so the walk cannot pass it.
    private static bool Unchecked(FormulaEngine.Check check) => ReferenceEquals(check, TooLarge);

    /// <summary>The first value the formula reads that is not available, directly or through a
    /// formula field or custom function it calls, as the message should name it. Null when every
    /// value is available. <paramref name="visiting"/> names formula fields to leave out, such as the
    /// formula itself.</summary>
    internal static string? Unavailable(ReportDefinitionPart part, ReportFormula formula, FormulaEngine.Check check, Allow allow,
        Known? known = null, HashSet<string>? visiting = null)
    {
        known ??= new(part);
        var inProgress = new HashSet<string>((visiting ?? []).Select(name => "@" + name), StringComparer.OrdinalIgnoreCase);
        return Routes(part, formula, check, allow, known, inProgress).Select(r => r.Message).FirstOrDefault();
    }

    // Each unavailable value with the reference of the formula's own text that reaches it, in the
    // order a message names them: its own values, then the formula fields and the custom functions
    // it calls. A value read through one reference is not the value read through another.
    private static IEnumerable<(string Key, string Message)> Routes(ReportDefinitionPart part, ReportFormula formula, FormulaEngine.Check check,
        Allow allow, Known known, HashSet<string>? inProgress = null)
    {
        inProgress ??= new(StringComparer.OrdinalIgnoreCase);
        foreach (string own in Own(formula, check, allow)) yield return (own, own);
        foreach (string node in check.References.Where(r => r.Name.StartsWith('@')).Select(r => r.Name).Concat(check.Calls.Select(c => "()" + c)))
            foreach (string inner in Reach(part, node, allow, known, inProgress, out _))
                yield return (node + " " + inner, inner);
    }

    // The unavailable values that a formula field ("@name") or a custom function ("()name") reads,
    // also through what it calls, named by the innermost formula or function that reads them. Each
    // node is worked out once for a check; a node reached again inside itself adds nothing, and a
    // result cut short that way is not kept.
    private static IReadOnlyList<string> Reach(ReportDefinitionPart part, string node, Allow allow, Known known, HashSet<string> inProgress,
        out bool complete)
    {
        complete = true;
        if (known.Reached.TryGetValue((node, allow), out var done)) return done;
        if (!inProgress.Add(node))
        {
            complete = false;
            return [];
        }
        var found = new List<string>();
        try
        {
            bool function = node.StartsWith("()", StringComparison.Ordinal);
            string name = node[(function ? 2 : 1)..];
            ReportFormula formula;
            FormulaEngine.Check check;
            string label;
            if (function)
            {
                if (known.Function(name) is not var (stored, storedCheck)) return found;
                (formula, check, label) = (stored, storedCheck, $"the custom function {stored.FunctionName ?? name}");
                if (Unchecked(check)) return [$"{label}, which is too large for RptStudio to check"];
            }
            else
            {
                if (!known.Named.TryGetValue(name, out var called)) return found;
                (formula, check, label) = (called.Expression, known.Formula(called), $"{{@{called.Name}}}");
                if (Unchecked(check)) return [$"{label}, which is too large for RptStudio to check"];
                // A called formula with an error still names what it reads, as far as the engine read it.
                if (check.Error != null && !allow.HasFlag(Allow.InvalidFormulas)) return [$"{label}, which is not a valid formula"];
            }
            found.AddRange(Own(formula, check, allow).Select(own => $"{label}, which uses {own}"));
            var inner = check.References.Where(r => r.Name.StartsWith('@')).Select(r => r.Name).Concat(check.Calls.Select(c => "()" + c));
            foreach (string next in inner)
            {
                found.AddRange(Reach(part, next, allow, known, inProgress, out bool whole));
                complete &= whole;
            }
            var result = found.Distinct(StringComparer.Ordinal).ToArray();
            if (complete) known.Reached[(node, allow)] = result;
            return result;
        }
        finally
        {
            inProgress.Remove(node);
        }
    }

    // The unavailable values the formula's own text reads.
    private static IEnumerable<string> Own(ReportFormula formula, FormulaEngine.Check check, Allow allow)
    {
        foreach (var variable in check.Variables.Where(v => !allow.HasFlag(Allow.Variables) || v.Scope == 0))
            yield return (variable.Scope == 0 ? "the shared variable " : "the variable ") + variable.Name;
        foreach (var (identifier, name) in PrintValues)
            if (check.Identifiers.Contains(identifier, StringComparer.OrdinalIgnoreCase)) yield return name;
        if (!allow.HasFlag(Allow.Groups))
        {
            foreach (var group in check.Groups) yield return $"GroupName({{{group.Name}}})";
            if (check.Identifiers.Contains("groupnumber", StringComparer.OrdinalIgnoreCase)) yield return "GroupNumber";
        }
        foreach (var reference in check.References)
        {
            if (reference.Summary != null && !allow.HasFlag(Allow.Summaries))
                yield return $"the summary {SummaryNames.GetValueOrDefault(reference.Summary, reference.Summary)}({{{reference.Name}}})";
            if (reference.Name.StartsWith('#')) yield return $"the running total {{{reference.Name}}}";
        }
        // The engine marks a summary only when its field is the direct argument: Sum(({x})) is one
        // too. A summary of a multiple-value parameter reads no record.
        if (allow.HasFlag(Allow.Summaries) || !check.Calls.Any(SummaryNames.ContainsKey)) yield break;
        foreach (Match summary in SummaryCall().Matches(WithoutLiterals(formula)))
        {
            string field = summary.Groups[2].Value.Trim();
            if (!field.StartsWith('?')) yield return $"the summary {SummaryNames[summary.Groups[1].Value]}({{{field}}})";
        }
    }

    // The formula's text without its string literals and comments, which can name anything. A
    // field in braces stays whole, whatever its name holds.
    private static string WithoutLiterals(ReportFormula formula) => formula.Basic
        ? BasicLiterals().Replace(formula.Text, KeepFields)
        : CrystalLiterals().Replace(formula.Text, KeepFields);

    private static string KeepFields(Match match) => match.Value[0] == '{' ? match.Value : " ";

    // A summary function whose field argument sits in extra parentheses, after a rank or percentile.
    [GeneratedRegex(@"(?i)\b(sum|count|average|maximum|minimum|distinctcount|median|mode|stddev|variance|popstddev|popvariance|pthpercentile|nthlargest|nthsmallest|nthmostfrequent|percentofsum|percentofcount|percentofaverage|weightedaverage|correlation|covariance)\s*\(\s*(?:\d+(?:\.\d+)?\s*,\s*)?\(+\s*\{([^{}]+)\}")]
    private static partial Regex SummaryCall();

    [GeneratedRegex(@"\{[^{}\n]*\}|""[^""]*""|'[^']*'|//[^\n]*")]
    private static partial Regex CrystalLiterals();

    // Basic closes a string on its line; a comment starts with an apostrophe, or with Rem at the start
    // of a statement, and a comment line that ends in " _" goes on to the next line.
    [GeneratedRegex(@"(?im)\{[^{}\n]*\}|""[^""\n]*""|(?:'|(?:^|:)[ \t]*rem\b)(?:[^\n]*[ \t]_[ \t\r]*\n)*[^\n]*")]
    private static partial Regex BasicLiterals();

    /// <summary>Refuses a selection formula that reads a value its selection runs before. A value the
    /// stored formula already reads is left as it is, so an edit elsewhere in the formula, or a link
    /// that rewrites it, still saves.</summary>
    internal static void CheckSelection(ReportDefinitionPart part, NativeFormula original, ReportFormula formula, FormulaEngine.Check check)
    {
        var allow = original.Purpose == 2 ? Allow.Variables | Allow.Summaries | Allow.Groups | Allow.InvalidFormulas : Allow.Variables | Allow.InvalidFormulas;
        var known = new Known(part);
        var values = Routes(part, formula, check, allow, known);
        if (!string.IsNullOrWhiteSpace(original.Text) && CheckAll(part, [original.Expression])[0] is { Error: null } stored)
        {
            // Crystal names ignore case: {#plain} is the {#Plain} the stored selection read.
            var before = Routes(part, original.Expression, stored, allow, known).Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            values = values.Where(v => !before.Contains(v.Key));
        }
        if (values.FirstOrDefault() is not ({ } _, { } value)) return;
        if (original.Purpose == 1)
            throw new ArgumentException($"The record selection cannot use {value}. Records are selected while they are read, before that value is known.");
        throw new ArgumentException($"The group selection cannot use {value}. Groups are selected before the report prints, before that value is known.");
    }
}
