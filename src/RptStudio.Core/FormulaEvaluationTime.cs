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
        private readonly Dictionary<string, (string[] Messages, string[] Next)> nodes = new(StringComparer.OrdinalIgnoreCase);

        internal Dictionary<string, NativeFormula> Named => named ??= RunningTotalFormulas.Named(part);

        /// <summary>What a formula field ("@name") or custom function ("()name") reads itself, as the
        /// messages name it, and the formula fields and functions it calls, read once for each allowance.</summary>
        internal (string[] Messages, string[] Next) Node(string node, Allow allow)
        {
            string key = $"{(int)allow} {node}";
            if (!nodes.TryGetValue(key, out var found)) nodes[key] = found = Read(this, node, allow);
            return found;
        }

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
    /// value is available.</summary>
    internal static string? Unavailable(ReportDefinitionPart part, ReportFormula formula, FormulaEngine.Check check, Allow allow)
    {
        var known = new Known(part);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return Own(formula, check, allow).Concat(Next(check, references: true).SelectMany(node => Reach(node, allow, known, visited)))
            .FirstOrDefault();
    }

    /// <summary>The named formula fields that read no unavailable value, also through the formula
    /// fields and custom functions they call. A formula reads an unavailable value when anything it
    /// reaches reads one itself. Formula fields are followed first, and custom functions only from
    /// the formulas still available, so the functions are checked only when a formula's own walk
    /// would check them too.</summary>
    internal static HashSet<string> Available(Known known, IReadOnlyList<string> names, Allow allow)
    {
        var unavailable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var starts = names.Select(name => "@" + name).ToArray();
        Mark(known, starts, allow, unavailable, functions: false);
        Mark(known, starts.Where(start => !unavailable.Contains(start)), allow, unavailable, functions: true);
        return names.Where(name => !unavailable.Contains("@" + name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // Adds to unavailable the nodes reached from the starts that read an unavailable value, also
    // through what they call. Each node is read once; a node that reads one itself is not followed,
    // since nothing it calls changes that.
    private static void Mark(Known known, IEnumerable<string> starts, Allow allow, HashSet<string> unavailable, bool functions)
    {
        var callers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reading = new Queue<string>();
        var pending = new Stack<string>(starts);
        while (pending.TryPop(out var node))
        {
            if (!seen.Add(node)) continue;
            if (unavailable.Contains(node) || known.Node(node, allow).Messages.Length > 0)
            {
                unavailable.Add(node);
                reading.Enqueue(node);
                continue;
            }
            foreach (string callee in known.Node(node, allow).Next)
            {
                if (!functions && callee.StartsWith("()", StringComparison.Ordinal)) continue;
                if (!callers.TryGetValue(callee, out var list)) callers[callee] = list = [];
                list.Add(node);
                pending.Push(callee);
            }
        }
        while (reading.TryDequeue(out var node))
            foreach (string caller in callers.GetValueOrDefault(node) ?? [])
                if (unavailable.Add(caller)) reading.Enqueue(caller);
    }

    // Each unavailable value with the reference of the formula's own text that reaches it, in the
    // order a message names them: its own values, then the formula fields and the custom functions
    // it calls. A value read through one reference is not the value read through another, so each
    // reference is followed on its own.
    private static IEnumerable<(string Key, string Message)> Routes(ReportFormula formula, FormulaEngine.Check check, Allow allow, Known known)
    {
        foreach (string own in Own(formula, check, allow)) yield return (own, own);
        foreach (string node in Next(check, references: true).Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (string inner in Reach(node, allow, known, new(StringComparer.OrdinalIgnoreCase)))
                yield return (node + " " + inner, inner);
    }

    // The formula fields ("@name") and custom functions ("()name") a formula calls, in text order.
    private static IEnumerable<string> Next(FormulaEngine.Check check, bool references) =>
        (references ? check.References.Select(r => r.Name).Where(n => n.StartsWith('@')) : [])
            .Concat(check.Calls.Select(c => "()" + c));

    // The unavailable values that a formula field or custom function reads, also through what it
    // calls, each named by the formula or function that reads it. Each is read once for a walk.
    private static IEnumerable<string> Reach(string start, Allow allow, Known known, HashSet<string> visited)
    {
        var pending = new Stack<string>();
        pending.Push(start);
        while (pending.TryPop(out var node))
        {
            if (!visited.Add(node)) continue;
            var (messages, next) = known.Node(node, allow);
            foreach (string message in messages) yield return message;
            for (int i = next.Length - 1; i >= 0; i--) pending.Push(next[i]);
        }
    }

    private static (string[] Messages, string[] Next) Read(Known known, string node, Allow allow)
    {
        if (node.StartsWith("()", StringComparison.Ordinal))
        {
            string name = node[2..];
            if (known.Function(name) is not var (function, functionCheck)) return ([], []);
            string label = $"the custom function {function.FunctionName ?? name}";
            if (Unchecked(functionCheck)) return ([$"{label}, which is too large for RptStudio to check"], []);
            // A custom function is followed through the functions it calls; a formula field its
            // text names, such as an optional parameter's default, is not.
            return ([.. Own(function, functionCheck, allow).Select(own => $"{label}, which uses {own}")], [.. Next(functionCheck, references: false)]);
        }
        if (!known.Named.TryGetValue(node[1..], out var called)) return ([], []);
        var check = known.Formula(called);
        string field = $"{{@{called.Name}}}";
        if (Unchecked(check)) return ([$"{field}, which is too large for RptStudio to check"], []);
        // A called formula with an error still names what it reads, as far as the engine read it.
        if (check.Error != null && !allow.HasFlag(Allow.InvalidFormulas)) return ([$"{field}, which is not a valid formula"], []);
        return ([.. Own(called.Expression, check, allow).Select(own => $"{field}, which uses {own}")], [.. Next(check, references: true)]);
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
        var values = Routes(formula, check, allow, known);
        if (!string.IsNullOrWhiteSpace(original.Text) && CheckAll(part, [original.Expression])[0] is { Error: null } stored)
        {
            // Crystal names ignore case: {#plain} is the {#Plain} the stored selection read.
            var before = Routes(original.Expression, stored, allow, known).Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            values = values.Where(v => !before.Contains(v.Key));
        }
        if (values.FirstOrDefault() is not ({ } _, { } value)) return;
        if (original.Purpose == 1)
            throw new ArgumentException($"The record selection cannot use {value}. Records are selected while they are read, before that value is known.");
        throw new ArgumentException($"The group selection cannot use {value}. Groups are selected before the report prints, before that value is known.");
    }
}
