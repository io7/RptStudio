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

        /// <summary>The checks with a new text of one formula field or custom function.</summary>
        internal static Known With(ReportDefinitionPart part, NativeFormula edited, ReportFormula formula, FormulaEngine.Check check)
        {
            var known = new Known(part);
            if (edited.Purpose != 11) known.formulas[edited.Name] = check;
            else if (known.Function(edited.Name) != null) known.functions![edited.Name] = (formula with { FunctionName = edited.Name }, check);
            return known;
        }

        /// <summary>Whether a formula field has its value on each record before the report prints, also through what it calls.
        /// A total in a selection needs that. The print calculates a formula with a directive while it reads the records, and
        /// then totals the result.</summary>
        internal bool HasRecordValue(string field)
        {
            var pending = new Queue<(string Node, Pass Pass)>([("@" + field, Pass.None)]);
            var visited = new HashSet<(string Node, Pass Pass)>();
            while (pending.TryDequeue(out var next))
            {
                var (node, pass) = next;
                if (!visited.Add((node.ToLowerInvariant(), pass))) continue;
                var check = node[0] == '@' ? Named.TryGetValue(node[1..], out var called) ? Formula(called) : null : Function(node[2..])?.Check;
                if (check == null) continue;
                pass = PassOf(node, check, pass);
                // Without the directive, a formula with a shared variable waits for the print.
                var variables = check.Variables.Where(v => pass == Pass.None || pass == Pass.List && v.Scope == 0).ToArray();
                if (!GroupSelection.HasRecordValue(check with { Error = null, Variables = variables })) return false;
                foreach (string inner in Next(check, references: node[0] == '@')) pending.Enqueue((inner, pass));
            }
            return true;
        }

        /// <summary>Why the print calculates a formula while it reads the records.</summary>
        internal enum Pass { None, List, Directive }

        /// <summary>The same for a formula field ("@name") or custom function that one with a pass of its own can call.</summary>
        internal Pass PassOf(string node, FormulaEngine.Check check, Pass caller)
        {
            if (check.Identifiers.Contains("whilereadingrecords")) return Pass.Directive;
            if (caller != Pass.None || node[0] != '@' || check.Identifiers.Contains("beforereadingrecords")) return caller;
            return ReadsList(node[1..]) ? Pass.List : Pass.None;
        }

        // Without a directive the print also calculates a formula with a global list there, and each formula that reads it.
        // It leaves out one that waits for the print, itself or in a formula that it reads.
        private bool ReadsList(string field)
        {
            bool list = false;
            var pending = new Queue<string>([field]);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (pending.TryDequeue(out var name))
            {
                if (!visited.Add(name) || !Named.TryGetValue(name, out var formula)) continue;
                var check = Formula(formula);
                if (check.Variables.Any(v => v.Scope == 0) || check.Identifiers.Contains("currentfieldvalue") ||
                    !GroupSelection.HasRecordValue(check with { Error = null, Variables = [] })) return false;
                list |= check.Variables.Any(v => v.Scope == 1 && v.Kind is >= 0x0f and <= 0x15);
                foreach (var reference in check.References.Where(r => r.Name.StartsWith('@'))) pending.Enqueue(reference.Name[1..]);
            }
            return list;
        }

        /// <summary>What a formula field ("@name") or custom function ("()name") reads itself, as the
        /// messages name it, and the formula fields and functions it calls, read once for each allowance.</summary>
        internal (string[] Messages, string[] Next) Node(string node, Allow allow)
        {
            string key = $"{(int)allow} {node}";
            if (!nodes.TryGetValue(key, out var found)) nodes[key] = found = Read(this, node, allow);
            return found;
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
    internal static FormulaEngine.Check[] CheckAll(ReportDefinitionPart part, IReadOnlyList<ReportFormula> formulas,
        IReadOnlyDictionary<string, int>? types = null, IReadOnlyDictionary<string, ReportFormula>? functions = null)
    {
        // Each request holds the custom functions and the field types, then as many formulas as fit
        // in at most 1 MiB, well below the engine's 4 MiB.
        const int MaxBatch = 1024 * 1024, MaxCount = 200, Envelope = 1024;
        types ??= part.ScriptTypes;
        functions ??= ReportScripts.Functions(part);
        int context = JsonSerializer.SerializeToUtf8Bytes(new { types, functions }, JsonSerializerOptions.Web).Length;
        int budget = Math.Min(MaxBatch, FormulaEngine.MaxRequestBytes - context - Envelope);
        var sizes = formulas.Select(f => JsonSerializer.SerializeToUtf8Bytes(f, JsonSerializerOptions.Web).Length + 1).ToArray();
        var result = new FormulaEngine.Check[formulas.Count];
        var batch = new List<int>();
        long size = 0;
        void Send()
        {
            if (batch.Count == 0) return;
            var checks = FormulaEngine.CheckFormulas(batch.Select(i => formulas[i]).ToArray(), types, functions);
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
    internal static IEnumerable<string> Next(FormulaEngine.Check check, bool references) =>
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
    internal static string WithoutLiterals(ReportFormula formula) => formula.Basic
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

    /// <summary>The first value that a selection reads before the print has it, directly or through the formulas and custom
    /// functions that it uses, or null. An edit of any of those can bring one in, long after the selection was checked,
    /// so the print asks this about the report as it is. A formula that is settled needs nothing that an earlier record
    /// left in its global variables. The selection itself has true as the second argument.</summary>
    internal static string? LateValue(ReportLayout layout, string selection, bool groups, Func<ReportFormula, bool, bool>? settled = null)
    {
        if (string.IsNullOrWhiteSpace(selection)) return null;
        var allow = groups ? Allow.Variables | Allow.Summaries | Allow.Groups : Allow.Variables;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<(string? Name, ReportFormula Formula)> pending = [(null, new(selection))];
        while (pending.Count > 0)
        {
            var checks = FormulaEngine.CheckFormulas(pending.Select(p => p.Formula).ToArray(), layout.Inputs?.Types, layout.Functions);
            var next = new List<(string? Name, ReportFormula Formula)>();
            for (int i = 0; i < checks.Length; i++)
            {
                var (name, formula) = pending[i];
                if (Own(formula, checks[i], allow).Concat(PrintOnly(formula, checks[i], name == null)).FirstOrDefault() is { } value)
                    return name == null ? value : $"{name}, which uses {value}";
                foreach (string node in Next(checks[i], references: formula.FunctionName == null).Where(visited.Add))
                    if (node[0] == '@' && layout.Formulas.TryGetValue(node[1..], out var field)) next.Add(($"{{{node}}}", field));
                    else if (node[0] == '(' && layout.Functions.FirstOrDefault(f => f.Key.Equals(node[2..], StringComparison.OrdinalIgnoreCase)) is { Key: { } called, Value: var function })
                        next.Add(($"the custom function {called}", function with { FunctionName = called }));
            }
            pending = next;
        }
        return null;

        // Crystal can calculate these while it reads the records. RptStudio calculates them in the print, after the selection.
        IEnumerable<string> PrintOnly(ReportFormula formula, FormulaEngine.Check check, bool root)
        {
            if (check.Identifiers.Contains("currentfieldvalue")) yield return "CurrentFieldValue";
            // A formula field with this directive is calculated as the records are read. The selection itself is not.
            if (groups || !root && check.Identifiers.Any(id => id is "whilereadingrecords" or "beforereadingrecords")) yield break;
            if (check.Variables.FirstOrDefault(v => v.Scope == 1) is { } variable && settled?.Invoke(formula, root) != true) yield return $"the global variable {variable.Name}";
            foreach (var adjacent in check.Adjacent) yield return $"the value of {{{adjacent.Name}}} in another record";
        }
    }

    /// <summary>Refuses a selection formula that reads a value its selection runs before. A value the
    /// stored formula already reads is left as it is, so an edit elsewhere in the formula, or a link
    /// that rewrites it, still saves.</summary>
    internal static void CheckSelection(ReportDefinitionPart part, NativeFormula original, bool groups, ReportFormula formula, FormulaEngine.Check check)
    {
        var allow = groups ? Allow.Variables | Allow.Summaries | Allow.Groups | Allow.InvalidFormulas : Allow.Variables | Allow.InvalidFormulas;
        var known = new Known(part);
        var values = Routes(formula, check, allow, known);
        if (!string.IsNullOrWhiteSpace(original.Text) && CheckAll(part, [original.Expression])[0] is { Error: null } stored)
        {
            // Crystal names ignore case: {#plain} is the {#Plain} the stored selection read.
            var before = Routes(original.Expression, stored, allow, known).Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            values = values.Where(v => !before.Contains(v.Key));
        }
        string selection = groups ? "group selection" : "record selection";
        if (values.FirstOrDefault() is ({ } _, { } value))
            throw new ArgumentException(groups
                ? $"The group selection cannot use {value}. Groups are selected before the report prints, before that value is known."
                : $"The record selection cannot use {value}. Records are selected while they are read, before that value is known.");
        var uncalculated = Uncalculated(formula, check, known, groups);
        if (uncalculated.Count == 0) return;
        if (!string.IsNullOrWhiteSpace(original.Text) && CheckAll(part, [original.Expression])[0] is { Error: null } saved)
            uncalculated = Added(uncalculated, Uncalculated(original.Expression, saved, known, groups));
        if (uncalculated.FirstOrDefault() is { } first) throw new ArgumentException($"The {selection} cannot use {first.Value}. {first.Reason}");
    }

    /// <summary>Refuses a new text of a formula field or custom function that gives a selection a value that RptStudio cannot
    /// calculate there. What the selection could not use before the edit is left as it is.</summary>
    internal static void CheckSelectionsWith(ReportDefinitionPart part, NativeFormula edited, ReportFormula formula, FormulaEngine.Check check)
    {
        int listed = StoredFormulaFields.Listed(part);
        var selections = part.Formulas.OfType<NativeFormula>().Where(f => StoredFormulaFields.Selects(f, listed) != 0 && !string.IsNullOrWhiteSpace(f.Text)).ToArray();
        if (selections.Length == 0) return;
        var texts = CheckAll(part, selections.Select(f => f.Expression).ToArray());
        Known known = Known.With(part, edited, formula, check), stored = new(part);
        for (int i = 0; i < selections.Length; i++)
        {
            var (selection, groups) = (selections[i], StoredFormulaFields.Selects(selections[i], listed) == 2);
            var values = Uncalculated(selection.Expression, texts[i], known, groups);
            if (values.Count > 0) values = Added(values, Uncalculated(selection.Expression, texts[i], stored, groups));
            if (values.FirstOrDefault() is { } first)
                throw new ArgumentException($"The {(groups ? "group" : "record")} selection uses this {(edited.Purpose == 11 ? "function" : "formula")} and cannot use {first.Value}. {first.Reason}");
        }
    }

    private static List<Missing> Added(List<Missing> values, List<Missing> before)
    {
        var known = before.Select(v => v.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return values.Where(v => !known.Contains(v.Key)).ToList();
    }

    /// <summary>A value that a print has not got for a selection. The key tells which formula field or custom function reads it.</summary>
    private sealed record Missing(string Key, string Value, string Reason);

    private const string NoValue = "RptStudio cannot calculate it there, and the print of a record would stop.",
        OneRecord = "It has a value for one record, and the selection reads a group.",
        NoGlobals = "RptStudio keeps no global variables there, and every print would stop. Declare it as Local.",
        NoRecordValue = "RptStudio totals a formula there only when it has its value on each record before the report prints.";

    // Functions and special fields that RptStudio has no value for in a selection, so that every print stops. It has none
    // for most of them in any formula. Crystal's own rule for these is unmeasured.
    private static readonly string[] WithoutValue =
    [
        "AlertMessage", "ContentLocale", "CountHierarchicalChildren", "CurrentCEUserID", "CurrentCEUserName", "CurrentCEUserTimeZone",
        "CurrentColumnIndex", "CurrentPageOrientation", "CurrentRowIndex", "CurrentSummaryIndex", "DataDate", "DataTime", "DataTimeZone",
        "DrillDownGroupLevel", "FileAuthor", "FileCreationDate", "Filename", "GetColumnGroupIndexOf", "GetColumnPathIndexOf", "GetNumColumns",
        "GetNumRows", "GetNumSummaries", "GetRowGroupIndexOf", "GetRowPathIndexOf", "GetTotalValueFor", "GetValueDescriptions", "GridLabelAt",
        "GridRowColumnValue", "GridValueAt", "InRepeatedGroupHeader", "IsAlertEnabled", "IsAlertTriggered", "PrintTimeZone", "ReportComments",
        "ReportTitle", "Rnd", "RowCounter", "RowNumber", "SelectionLocale", "Timer", "ToXmlData", "UrlEncode"
    ];
    // The group selection asks about a whole group, which has no place among the records.
    private static readonly string[] OfOneRecord = ["CurrentFieldValue", "OnFirstRecord", "OnLastRecord", "RecordNumber"];

    private static List<Missing> Uncalculated(ReportFormula selection, FormulaEngine.Check selectionCheck, Known known, bool groups)
    {
        return Walk(selection, selectionCheck).ToList();

        // The values of the selection's own text, and those of each formula field and custom function that it calls.
        IEnumerable<Missing> Walk(ReportFormula root, FormulaEngine.Check rootCheck)
        {
            foreach (var (name, reason) in Values(rootCheck, root: true, total: false, Known.Pass.None)) yield return new(name, name, reason);
            var visited = new HashSet<(string Node, bool Total, Known.Pass Pass)>();
            var pending = new Queue<(string Node, bool Total, Known.Pass Pass)>(Called(rootCheck, references: root.FunctionName == null, total: false, Known.Pass.None));
            while (pending.TryDequeue(out var next))
            {
                var (node, total, pass) = next;
                if (!visited.Add((node.ToLowerInvariant(), total, pass))) continue;
                FormulaEngine.Check called;
                string label;
                if (node[0] == '@')
                {
                    if (!known.Named.TryGetValue(node[1..], out var field)) continue;
                    (called, label) = (known.Formula(field), $"{{@{field.Name}}}");
                }
                else if (known.Function(node[2..]) is var (function, functionCheck)) (called, label) = (functionCheck, $"the custom function {function.FunctionName ?? node[2..]}");
                else continue;
                pass = known.PassOf(node, called, pass);
                foreach (var (name, reason) in Values(called, root: false, total, pass)) yield return new(node + " " + name, $"{label}, which uses {name}", reason);
                foreach (var inner in Called(called, references: node[0] == '@', total, pass)) pending.Enqueue(inner);
            }
        }

        // A total reads its formula on each record. A record selection has no totals.
        IEnumerable<(string Node, bool Total, Known.Pass Pass)> Called(FormulaEngine.Check read, bool references, bool total, Known.Pass pass) =>
            Next(read with { References = [.. read.References.Where(r => r.Summary == null)] }, references).Select(node => (node, total, pass))
                .Concat(read.References.Where(r => groups && references && r.Summary != null && r.Name.StartsWith('@')).Select(r => (r.Name, true, pass)));

        IEnumerable<(string Name, string Reason)> Values(FormulaEngine.Check read, bool root, bool total, Known.Pass pass)
        {
            // A variable, a parameter or a custom function can have one of these names.
            bool Reads(string name) => read.Identifiers.Contains(name, StringComparer.OrdinalIgnoreCase) &&
                !read.Declared.Concat(read.Variables.Select(v => v.Name)).Contains(name, StringComparer.OrdinalIgnoreCase) && known.Function(name) == null;
            foreach (string name in WithoutValue.Where(Reads)) yield return (name, NoValue);
            // The converter has these for the selection's own text.
            if (!(groups && root) && Reads("DefaultAttribute")) yield return ("DefaultAttribute", NoValue);
            foreach (string name in new[] { "GroupingLevel", "HierarchyLevel" }) if ((groups || !root) && Reads(name)) yield return (name, NoValue);
            if (total && Reads("CurrentFieldValue")) yield return ("CurrentFieldValue", NoValue);
            if (!groups || total) yield break;
            foreach (string name in OfOneRecord.Where(Reads)) yield return (name, OneRecord);
            if (pass == Known.Pass.None)
                foreach (var variable in read.Variables.Where(v => v.Scope == 1)) yield return ($"the global variable {variable.Name}", NoGlobals);
            foreach (var adjacent in read.Adjacent) yield return ($"the value of {{{adjacent.Name}}} in another record", OneRecord);
            foreach (var summary in read.References.Where(r => r.Summary != null && r.Name.StartsWith('@') && !known.HasRecordValue(r.Name[1..])))
                yield return ($"the summary {SummaryNames.GetValueOrDefault(summary.Summary!, summary.Summary!)}({{{summary.Name}}})", NoRecordValue);
        }
    }
}
