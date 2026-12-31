using System.Globalization;
using System.Text.RegularExpressions;
using Irony.Parsing;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Converter.Formula;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using RptStudio.Core;

namespace RptStudio.Printing;

// A formula that reads a null field stops there and has no value, unless it takes default values for nulls. The report
// engine goes on instead: it reads a null number as NaN, in decimals as -79,228,162,514,264,337,593,543,950,335.
//
// The converter tests the fields that a formula reads each time (NullGuard in RdlConverter). It leaves out a read that the
// formula can skip: in a branch of If or Select, to the right of And and Or, and in a formula that does so itself. It adds
// no test at all to a selection. Here the text gets that test before the converter reads it, as a condition that takes the
// same way through the formula: "If {a} > 0 Then -{b} Else 0" is null where {a} > 0 And IsNull({b}).
//
// Two more things that the converter cannot know from the text go in here: the default of an If without an Else, and that a
// text column is a text.
//
// The formula engine follows this rule itself. The test is for the formulas and conditions that stay with the report engine.
internal sealed partial class PrintNullGuards
{
    // These read no value of the record, or test for the null themselves. The converter has the same list.
    private static readonly HashSet<string> ReadNoValue = new(StringComparer.OrdinalIgnoreCase)
    {
        "IsNull", "IsNullOrEmpty", "HasValue", "PreviousIsNull", "NextIsNull", "Previous", "Next",
        "Sum", "Count", "DistinctCount", "Average", "Maximum", "Minimum", "StdDev", "PopulationStdDev",
        "Variance", "PopulationVariance", "Median", "Mode", "NthLargest", "NthSmallest", "NthMostFrequent",
        "PercentOfSum", "PercentOfCount", "PercentOfAverage", "PercentOfMaximum", "PercentOfMinimum",
        "PercentOfDistinctCount", "GroupName"
    };

    private readonly ReportDefinition report;
    private readonly HashSet<string> columns;
    private readonly Dictionary<string, string> types = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> texts;
    private readonly Dictionary<string, Formula> formulas = new(StringComparer.OrdinalIgnoreCase);

    // The formulas whose tests are being written into another one.
    private readonly HashSet<string> open = [];
    private int copied;
    // A selection is being written, for the report engine or for the formula engine.
    private bool selecting, asking;

    private sealed class Formula(FormulaField field)
    {
        internal FormulaField Field { get; } = field;
        internal string Text { get; set; } = field.FormulaText;
        internal bool Done { get; set; }
        internal Script? Script { get; set; }
        // It can have no value.
        internal bool Nullable { get; set; }
        // The converter's grammar does not read it, so nobody knows here whether it can.
        internal bool Unread { get; set; }
        // What it always reads, itself and through other formulas, and what the converter tests for it.
        internal HashSet<string> Always { get; set; } = [];
        internal HashSet<string> Tested { get; set; } = [];
        // The text for the converter, where that is another one.
        internal string? Written { get; set; }
    }

    /// <summary>Reads the formulas of a report as they are now.</summary>
    internal PrintNullGuards(ReportDefinition report)
    {
        this.report = report;
        columns = report.Fields.OfType<DatabaseField>().Select(f => f.ColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        texts = report.Fields.OfType<DatabaseField>().Where(f => f.DataType == "String").Select(f => f.ColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var field in report.Fields.OfType<DatabaseField>())
        {
            types.TryAdd(field.TableName + "." + field.ColumnName, field.DataType);
            types.TryAdd(field.ColumnName, field.DataType);
        }
        foreach (var field in report.Fields.OfType<FormulaField>()) formulas.TryAdd(field.Name.TrimStart('@'), new(field));
    }

    /// <summary>The text of a formula field, which has no value where it reads a null.</summary>
    internal string Value(FormulaField field) =>
        formulas.GetValueOrDefault(field.Name.TrimStart('@')) is { } formula && formula.Field == field ? Read(formula).Written ?? formula.Text : field.FormulaText;

    /// <summary>A condition that is false where it reads a null.</summary>
    internal string? Condition(string? text)
    {
        if (report.ConvertDatabaseNulls || string.IsNullOrWhiteSpace(text) || PrintEngineCalls.Has(text) || !text.Contains('{') || LooksBasic(text) || Script.Parse(text) is not { } script ||
            // The report engine takes a null for false itself.
            Reference(Unwrap(script.Root)) != null || Reaches(script, script.Root, []) is not { } reached) return text;
        // The converter looks for a comparison outside brackets, and in a section's condition for each Next and Previous.
        return NeighborCall().IsMatch(text) ? script.Guarded($"Switch(Not ({reached}), ", ", True, False)") : script.Guarded($"Not ({reached}) And (", ")");
    }

    /// <summary>
    /// A selection that takes no record because of a null. In Crystal's own evaluation, a null also ends the parts of an Or
    /// after it. A database that gets the condition has true for "null &gt; 5 Or true". A report does not tell which one it
    /// was, so each part of And and Or stands alone here, and a null in one loses no record that another part takes.
    /// The formula engine ends at a null itself (<paramref name="asks"/>). There the test goes around a part, and it asks a
    /// formula for its own value, which a record can bring with it.
    /// </summary>
    internal string? Selection(string? text, bool asks = false)
    {
        if (report.ConvertDatabaseNulls || string.IsNullOrWhiteSpace(text) || PrintEngineCalls.Has(text) || !text.Contains('{') || LooksBasic(text) || Script.Parse(text, ReportEngineFormulas.ParseForEither(text)) is not { } script ||
            Operator(Unwrap(script.Root)) is not ("and" or "or" or "not")) return asks ? text : Condition(text);
        (selecting, asking) = (true, asks);
        string taken = Reaches(script, script.Root, []) == null ? text : Taken(script.Root, false, []);
        (selecting, asking) = (false, false);
        return taken != text && taken[0] == '(' ? taken[1..^1] : taken;

        // The part is true, or false where it stands after Not, and reads no null for it.
        string Taken(ParseTreeNode node, bool negated, HashSet<string> known)
        {
            node = Unwrap(node);
            string? sign = Operator(node);
            if (sign == "not") return Taken(node.ChildNodes[1], !negated, known);
            if (sign is "and" or "or")
            {
                bool all = sign == "and" != negated;
                ParseTreeNode left = node.ChildNodes[0], right = node.ChildNodes[2];
                // After Or, the first part can also have no value. Then it tells nothing about its fields.
                HashSet<string> after = all || Reaches(script, left, known) == null ? [.. known, .. Facts(left, sign == "and")] : known;
                return $"({Taken(left, negated, known)} {(all ? "And" : "Or")} {Taken(right, negated, after)})";
            }
            string part = negated ? $"Not ({script.Text(node)})" : $"({script.Text(node)})";
            return Reaches(script, node, known) is { } reached ? $"(Not ({reached}) And {part})" : part;
        }
    }

    /// <summary>Whether a formula reads the record before or after its own.</summary>
    internal static bool ReadsNeighbor(string text) => NeighborCall().IsMatch(FormulaCalls.Words(text, basic: false));

    [GeneratedRegex(@"\b(?:Next|Previous)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NeighborCall();

    private Formula Read(Formula formula)
    {
        if (formula.Done) return formula;
        // A formula that reads itself does not get here twice.
        formula.Done = true;
        // The parser keeps an SQL expression as a formula. Its value comes with the record.
        if (formula.Field.Name.TrimStart('@').StartsWith('%') || PrintEngineCalls.Has(formula.Text)) formula.Nullable = true;
        if (formula.Nullable) return formula;
        if (formula.Field.Syntax == FormulaSyntax.Basic || LooksBasic(formula.Text) || Script.Parse(formula.Text) is not { } script)
        {
            formula.Unread = true;
            return formula;
        }
        string complete = script.WithDefaults(formula.Field.ResultType);
        if (complete != formula.Text && Script.Parse(complete) is { } completed) (formula.Text, script) = (complete, completed);
        bool converts = report.ConvertDatabaseNulls || formula.Field.DefaultValuesForNulls;
        if (!converts && WithNullTexts(script) is { } asked && Script.Parse(asked) is { } asking) (formula.Text, script) = (asked, asking);
        // Val reads "12.5" where the computer's language does not, and the formula engine does not get a formula that asks for a date.
        bool keepsTexts = texts.Count > 0 && !new TextAsNumber(Type).Calculates(script.Root, OfType(formula.Field.ResultType) == TextAsNumber.Kind.Number) &&
            !(ReportEngineFormulas.AsksForADate(new(formula.Text)) && NeedsBothForms(formula.Text));
        if (keepsTexts && CountsTexts(formula.Text)) formula.Written = script.Guarded("Switch(True, ", ", False, Null" + AsText + ")");
        if (converts) return formula;
        formula.Script = script;
        formula.Always = Facts(script.Root, null);
        formula.Tested = Facts(script.Root, null, converter: true);
        formula.Nullable = formula.Tested.Any(CanBeNull);
        copied = 0;
        // The converter tests a formula in there only for the columns that it always reads, and they are in there too.
        if (Reaches(script, script.Root, [.. formula.Tested.Where(name => name[0] != '@')]) is not { } reached) return formula;
        formula.Nullable = true;
        string before = $"Switch(Not ({reached}), ", after = !report.ConvertOtherNulls ? ", False, Null" : formula.Field.ResultType switch
        {
            "String" => ", True, \"\"",
            "Boolean" => ", True, False",
            "DateTime" or "Date" or "Time" => ", False, Null",
            _ => ", True, 0"
        };
        formula.Written = script.Guarded(before, after + ")");
        // The test can bring a minus or a text column from another formula.
        if (keepsTexts && CountsTexts(formula.Written)) formula.Written = script.Guarded(before, after + AsText + ")");
        return formula;
    }

    // SP40 takes a null for an empty text in {field} = "" and goes on. The converter ends the formula at each column that it always
    // reads, unless IsNull comes first.
    private string? WithNullTexts(Script script)
    {
        var tested = Facts(script.Root, null, converter: true);
        tested.ExceptWith(Facts(script.Root, null));
        var tests = tested.Any(CanBeNull) ? Tests(script.Root).ToArray() : [];
        return tests.Length == 0 ? null : script.With(tests);

        IEnumerable<(ParseTreeNode Node, string Text)> Tests(ParseTreeNode node)
        {
            node = Unwrap(node);
            if (EmptyText(node) is not { } name) return node.ChildNodes.SelectMany(Tests);
            string isNull = $"IsNull({{{name}}})", test = script.Text(node);
            return !tested.Contains(name) || !CanBeNull(name) ? [] : [(node, Operator(node) == "=" ? $"({isNull} Or {test})" : $"(Not {isNull} And {test})")];
        }
    }

    // In a formula with a minus, a product or a quotient, the converter reads each text column as a number: "Length({note}) - 1"
    // was 0 for each note, and IsNull({note}) never true. It does so for a column that is a number under another type, and
    // not in a formula with a quoted text. So such a text goes in here where the formula calculates with no text column.
    private const string AsText = ", False, \"\uFDD3\"";

    /// <summary>What the converter wrote, without the texts that kept it from reading text as numbers.</summary>
    internal static string Restore(string written) => written.Contains('\uFDD3') ? written.Replace(AsText, "", StringComparison.Ordinal) : written;

    /// <summary>Whether a formula has an If without an Else in a larger expression. Its value there is the default of the type,
    /// and the report engine has none. The value of the formula itself gets its default from the converter or from <see cref="Read"/>.</summary>
    internal static bool LeavesOpen(string text)
    {
        return Script.Parse(text) is { } script && Open(script.Root, true);

        static bool Open(ParseTreeNode node, bool value)
        {
            node = Unwrap(node);
            var children = node.ChildNodes;
            return node.Term.Name switch
            {
                CrystalFormulaGrammar.StmtListRule => children.Any(child => Open(child, value)),
                CrystalFormulaGrammar.IfExprRule => !value && children.Count == 2 || Open(children[0], false) || children.Skip(1).Any(child => Open(child, value)),
                CrystalFormulaGrammar.SelectExprRule => !value && children.Count == 2 && children[1].ChildNodes.All(c => c.ChildNodes.Count > 1) || Open(children[0], false) ||
                    children[1].ChildNodes.Any(c => c.ChildNodes.SkipLast(1).Any(test => Open(test, false)) || Open(c.ChildNodes[^1], value)) || children.Count > 2 && Open(children[2], value),
                _ => children.Any(child => Open(child, false))
            };
        }
    }

    /// <summary>
    /// Whether a formula needs the formula engine to read a number in a text column, "12.5" or "12,5", where the computer's language has
    /// a decimal comma. The report engine reads the second form alone. The converter puts Val around such a column, which reads the
    /// first form and makes 0 of a word, and the guard keeps it from that.
    /// </summary>
    internal bool NeedsBothForms(string text) => FormulaCulture.Current?.Decimal != null && NumberReader().IsMatch(text) &&
        Script.Parse(text) is { } script && new TextAsNumber(Type).Reads(script.Root) && CountsTexts(text);

    [GeneratedRegex(@"\b(?:tonumber|cdbl|isnumeric)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NumberReader();

    // Whether the converter puts Val around a column of the formula. It finds the text columns by their names without a table.
    private bool CountsTexts(string text)
    {
        if (Script.Parse(text) is not { } script || !Names(script.Root).Any(name => name[0] is not ('@' or '?' or '#') && Column(name, texts))) return false;
        string written = RdlCulture.Convert(() => FormulaTranspiler.ToRdlExpression(new FormulaField { Name = "", FormulaText = text }));
        return written.IndexOfAny(['"', '&']) < 0 && written.IndexOfAny(['-', '*', '/']) >= 0;

        static IEnumerable<string> Names(ParseTreeNode node) => Reference(node) is { } name ? [name] : node.ChildNodes.SelectMany(Names);
    }

    private TextAsNumber.Kind Type(string name) => name[0] switch
    {
        '@' => OfType(formulas.GetValueOrDefault(name[1..])?.Field.ResultType),
        '?' => OfType(report.Fields.OfType<ParameterField>().FirstOrDefault(p => p.Name.Equals(name[1..], StringComparison.OrdinalIgnoreCase))?.DataType),
        '#' => OfType(report.Fields.OfType<RunningTotalField>().FirstOrDefault(t => t.Name.Equals(name[1..], StringComparison.OrdinalIgnoreCase))?.DataType),
        // Two tables can have a column of one name.
        _ => OfType(types.GetValueOrDefault(name) ?? types.GetValueOrDefault(name[(name.IndexOf('.') + 1)..]) ?? types.GetValueOrDefault(name[(name.LastIndexOf('.') + 1)..]))
    };

    private static TextAsNumber.Kind OfType(string? type) => type switch
    {
        "String" => TextAsNumber.Kind.Text,
        "Float64" or "Float32" or "Currency" or "Decimal" or "Byte" or "Int16" or "Int32" or "Int64" => TextAsNumber.Kind.Number,
        _ => TextAsNumber.Kind.Unknown
    };

    // The converter takes a formula with such an assignment for Basic, whatever its syntax says.
    private static bool LooksBasic(string text) => BasicResult().IsMatch(text) && BasicResult().IsMatch(FormulaCalls.Words(text, basic: false));

    [GeneratedRegex(@"\bformula\s*=|\bend\s+(?:if|select)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BasicResult();

    private Formula? Named(string reference) => formulas.GetValueOrDefault(reference[1..]) is { } formula ? Read(formula) : null;

    private bool CanBeNull(string name) => name[0] switch
    {
        // A selection has no value of the print, so it can ask each formula.
        '@' => !report.ConvertOtherNulls && Named(name) is { } formula && (formula.Nullable || selecting && formula.Unread),
        '%' => true,
        // A parameter and a running total are never null.
        '?' or '#' => false,
        _ => Column(name, columns)
    };

    private static bool Column(string name, HashSet<string> columns) =>
        columns.Contains(name) || columns.Contains(name[(name.IndexOf('.') + 1)..]) || columns.Contains(name[(name.LastIndexOf('.') + 1)..]);

    // IsNull of a formula calculates it once more, and so on through each formula that it reads. Test what it reads instead.
    private string? Test(string name, string isNull, HashSet<string> known)
    {
        if (name[0] != '@' || asking || Named(name)?.Script is not { } script || ++copied > 200 || !open.Add(name)) return isNull;
        string? test = Reaches(script, script.Root, known);
        open.Remove(name);
        return test?.Length > 2000 ? isNull : test;
    }

    // The condition, as Crystal text, that the node reads a null that is not known to have a value, or null where it reads none.
    private string? Reaches(Script script, ParseTreeNode node, HashSet<string> known)
    {
        node = Unwrap(node);
        var children = node.ChildNodes;
        if (Reference(node) is { } name) return known.Contains(name) || !CanBeNull(name) ? null : Test(name, $"IsNull({script.Text(node)})", known);
        switch (node.Term.Name)
        {
            // An empty Sum has no value. In a division the engine coerces it to
            // zero and prints infinity. Test it on the same branch as the division.
            case CrystalFormulaGrammar.ExprRule when Operator(node) == "/" &&
                Unwrap(children[2]) is { Term.Name: CrystalFormulaGrammar.FuncCallRule } divisor &&
                divisor.ChildNodes[0].FindTokenAndGetText().Equals("Sum", StringComparison.OrdinalIgnoreCase):
                return Either(Reaches(script, children[0], known), $"IsNull({script.Text(divisor)})");
            case CrystalFormulaGrammar.FuncCallRule when ReadNoValue.Contains(children[0].FindTokenAndGetText()):
                return null;
            case CrystalFormulaGrammar.FuncCallRule when Lazy(children) is { } arguments:
                return Choice(0);

                // The first test that holds gives the value. IIf has no test before its last value.
                string? Choice(int i) => i >= arguments.Count ? null : i == arguments.Count - 1 ? Reaches(script, arguments[i], known)
                    : Branch(arguments[i], arguments[i + 1], () => Choice(i + 2));
            // Choose evaluates its number and the value that it returns.
            case CrystalFormulaGrammar.FuncCallRule when Choices(children) is { } choices:
            {
                HashSet<string> after = [.. known, .. Facts(choices[0], null)];
                var values = choices.Skip(1).Select(value => Reaches(script, value, after)).ToArray();
                string? chosen = values.All(value => value == null) ? null
                    : Number(choices[0]) is { } fixedOne ? values.ElementAtOrDefault(fixedOne - 1)
                    : $"(Select Truncate({script.Text(choices[0])}) {string.Concat(values.Select((value, i) => $"Case {i + 1}: {value ?? "False"} "))}Default: False)";
                return Either(Reaches(script, choices[0], known), chosen);
            }
            case CrystalFormulaGrammar.IfExprRule:
                return Branch(children[0], children[1], () => children.Count > 2 ? Reaches(script, children[2], known) : null);
            case CrystalFormulaGrammar.SelectExprRule:
            {
                HashSet<string> after = [.. known, .. Facts(children[0], null)];
                var clauses = children[1].ChildNodes.Select(clause => (Clause: clause, Result: clause.ChildNodes[^1])).Select(c => (c.Clause, c.Result, Null: Reaches(script, c.Result, after))).ToArray();
                string? other = children.Count > 2 ? Reaches(script, children[2], after) : null;
                var tests = clauses.Select(c => c.Clause.ChildNodes.SkipLast(1).Aggregate((string?)null, (read, test) => Either(read, Reaches(script, test, after)))).ToArray();
                if (tests.Any(test => test != null))
                {
                    // A null in a Case ends the formula where no value before it is the right one.
                    string? rest = other;
                    for (int i = clauses.Length - 1; i >= 0; i--)
                    {
                        var (clause, result, value) = clauses[i];
                        if (clause.ChildNodes.Count == 1) rest = value;
                        else if (tests[i] != null && clause.ChildNodes[0] is { Term.Name: CrystalFormulaGrammar.CaseValueListRule } list)
                            foreach (var one in list.ChildNodes.Reverse<ParseTreeNode>()) rest = Either(Reaches(script, one, after), Selected($"Case {script.Text(one)}:", value, rest));
                        else rest = Either(tests[i], Selected(script.Before(clause, result), value, rest));
                    }
                    return Either(Reaches(script, children[0], known), rest);

                    string? Selected(string start, string? value, string? rest) =>
                        value == null && rest == null ? null : $"(Select ({script.Text(children[0])}) {start} {value ?? "False"} Default: {rest ?? "False"})";
                }
                string? taken = other == null && clauses.All(c => c.Null == null) ? null
                    : $"(Select ({script.Text(children[0])}) {string.Concat(clauses.Select(c => $"{script.Before(c.Clause, c.Result)} {c.Null ?? "False"} "))}" +
                        (clauses.Any(c => c.Clause.ChildNodes.Count == 1) ? ")" : $"Default: {other ?? "False"})");
                return Either(Reaches(script, children[0], known), taken);
            }
            case CrystalFormulaGrammar.ExprRule when Operator(node) is "and" or "or":
            {
                bool and = Operator(node) == "and";
                // From the last operand to the first, so that each one is written once: a And (b And c).
                var operands = new List<ParseTreeNode> { children[2] };
                for (node = Unwrap(children[0]); Operator(node) == (and ? "and" : "or"); node = Unwrap(node.ChildNodes[0])) operands.Add(node.ChildNodes[2]);
                operands.Add(node);
                operands.Reverse();
                var seen = new List<HashSet<string>> { known };
                foreach (var operand in operands.SkipLast(1)) seen.Add([.. seen[^1], .. Facts(operand, and)]);
                string? rest = null;
                for (int i = operands.Count - 1; i >= 0; i--)
                {
                    string text = script.Text(operands[i]);
                    rest = Either(Reaches(script, operands[i], seen[i]), rest == null ? null : and ? $"(({text}) And ({rest}))" : $"(Not ({text}) And ({rest}))");
                }
                return rest;
            }
            // SP40 takes a null for an empty text in this test.
            case CrystalFormulaGrammar.ExprRule when EmptyText(node) != null:
                return null;
        }
        string? condition = null;
        foreach (var child in children)
        {
            condition = Either(condition, Reaches(script, child, known));
            known = [.. known, .. Facts(child, null)];
        }
        return condition;

        string? Branch(ParseTreeNode condition, ParseTreeNode value, Func<string?> otherwise)
        {
            var before = known;
            known = [.. before, .. Facts(condition, true)];
            string? then = Reaches(script, value, known);
            known = [.. before, .. Facts(condition, false)];
            string? other = otherwise();
            known = before;
            string test = script.Text(condition);
            return Either(Reaches(script, condition, known), (then, other) switch
            {
                (null, null) => null,
                (_, null) => $"(({test}) And ({then}))",
                (null, _) => $"(Not ({test}) And ({other}))",
                _ => $"(If ({test}) Then ({then}) Else ({other}))"
            });
        }

        static string? Either(string? first, string? second) => first == null ? second : second == null ? first : first + " Or " + second;
    }

    // IIf and Switch evaluate the value that they return, as the formula engine has it.
    private static List<ParseTreeNode>? Lazy(ParseTreeNodeList call)
    {
        if (call.Count != 2 || call[1].Term.Name != CrystalFormulaGrammar.ArgListRule) return null;
        var arguments = call[1].ChildNodes;
        return call[0].FindTokenAndGetText()?.ToLowerInvariant() switch
        {
            "iif" when arguments.Count == 3 => arguments,
            "switch" when arguments.Count % 2 == 0 => arguments,
            _ => null
        };
    }

    private static List<ParseTreeNode>? Choices(ParseTreeNodeList call) =>
        call.Count == 2 && call[1].Term.Name == CrystalFormulaGrammar.ArgListRule && call[1].ChildNodes.Count > 1 &&
        "Choose".Equals(call[0].FindTokenAndGetText(), StringComparison.OrdinalIgnoreCase) ? call[1].ChildNodes : null;

    private static int? Number(ParseTreeNode node) => int.TryParse(Unwrap(node).Token?.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : null;

    // The fields that have a value once the node has one, or has this one. The converter counts every argument of IIf, and
    // the column of {field} = "" too.
    private HashSet<string> Facts(ParseTreeNode node, bool? outcome, bool converter = false)
    {
        var facts = new HashSet<string>();
        Add(node, outcome);
        return facts;

        void Add(ParseTreeNode node, bool? outcome)
        {
            node = Unwrap(node);
            var children = node.ChildNodes;
            if (Reference(node) is { } name)
            {
                facts.Add(name);
                if (name[0] == '@' && !asking && !report.ConvertOtherNulls && Named(name) is { } formula) facts.UnionWith(converter ? formula.Tested : formula.Always);
            }
            else if (node.Term.Name is CrystalFormulaGrammar.IfExprRule or CrystalFormulaGrammar.SelectExprRule) Add(children[0], null);
            else if (node.Term.Name == CrystalFormulaGrammar.FuncCallRule && children[0].FindTokenAndGetText() is { } called && ReadNoValue.Contains(called))
            {
                if (outcome == false && called.Equals("IsNull", StringComparison.OrdinalIgnoreCase) && children.Count == 2 && Reference(Argument(children[1])) is { } tested)
                {
                    facts.Add(tested);
                    if (tested[0] == '@' && !asking && !report.ConvertOtherNulls && Named(tested) is { } formula) facts.UnionWith(formula.Always);
                }
            }
            else if (!converter && node.Term.Name == CrystalFormulaGrammar.FuncCallRule && Lazy(children) is { } arguments) Add(arguments[0], null);
            else if (!converter && node.Term.Name == CrystalFormulaGrammar.FuncCallRule && Choices(children) is { } choices)
            {
                Add(choices[0], null);
                if (Number(choices[0]) is { } fixedOne && fixedOne > 0 && fixedOne < choices.Count) Add(choices[fixedOne], outcome);
            }
            else if (Operator(node) is "and" or "or")
            {
                Add(children[0], outcome == (Operator(node) == "and") ? outcome : null);
                if (outcome == (Operator(node) == "and")) Add(children[2], outcome);
            }
            else if (Operator(node) == "not") Add(children[1], !outcome);
            else if (!converter && EmptyText(node) is { } field)
            {
                if (outcome == (Operator(node) == "<>")) facts.Add(field);
            }
            else foreach (var child in children) Add(child, null);
        }

        static ParseTreeNode Argument(ParseTreeNode list) => Unwrap(list.Term.Name == CrystalFormulaGrammar.ArgListRule && list.ChildNodes.Count == 1 ? list.ChildNodes[0] : list);
    }

    // The name that a reference has between its braces, in lower case, with @ for a formula.
    internal static string? Reference(ParseTreeNode node) => (node.Term.Name switch
    {
        CrystalFormulaGrammar.FieldRefTerm => node.Token.Text[1..^1].Trim() is { Length: > 0 } name ? name : null,
        CrystalFormulaGrammar.AtRefRule => "@" + node.ChildNodes[0].FindTokenAndGetText(),
        CrystalFormulaGrammar.DottedRefRule => string.Join('.', node.ChildNodes.Select(c => c.FindTokenAndGetText())),
        _ => null
    })?.ToLowerInvariant();

    // The operator of an expression in lower case.
    internal static string? Operator(ParseTreeNode node) => node.Term.Name != CrystalFormulaGrammar.ExprRule ? null : node.ChildNodes.Count switch
    {
        2 => node.ChildNodes[0].FindTokenAndGetText()?.ToLowerInvariant(),
        > 2 => node.ChildNodes[1].FindTokenAndGetText()?.ToLowerInvariant(),
        _ => null
    };

    // The column of {field} = "" or {field} <> "", in either order.
    private static string? EmptyText(ParseTreeNode node)
    {
        if (node.ChildNodes.Count != 3 || Operator(node) is not ("=" or "<>")) return null;
        ParseTreeNode left = Unwrap(node.ChildNodes[0]), right = Unwrap(node.ChildNodes[2]);
        if (IsEmpty(left)) (left, right) = (right, left);
        return IsEmpty(right) && Reference(left) is { } name && name[0] is not ('@' or '?' or '#') ? name : null;

        static bool IsEmpty(ParseTreeNode node) => node.Token?.Text is "\"\"" or "''";
    }

    internal static ParseTreeNode Unwrap(ParseTreeNode node)
    {
        while (node.Token == null && node.ChildNodes.Count == 1 && node.Term.Name is CrystalFormulaGrammar.ExprRule or CrystalFormulaGrammar.StmtListRule) node = node.ChildNodes[0];
        return node;
    }

    // A formula that the converter reads as one expression, with the text of each part of it.
    private sealed class Script
    {
        private readonly string text;
        private readonly Token[] tokens;

        internal ParseTreeNode Root { get; }

        private Script(string text, ParseTree tree)
        {
            this.text = text;
            Root = tree.Root;
            tokens = [.. tree.Tokens.Where(t => t.Category == TokenCategory.Content && t.Length > 0)];
        }

        internal static Script? Parse(string text) => Parse(text, CrystalExpressions.Parse(text));

        internal static Script? Parse(string text, ParseTree tree)
        {
            return tree.Root == null || tree.HasErrors() ? null : new(text, tree);
        }

        /// <summary>The text of a node with the brackets that belong to it.</summary>
        internal string Text(ParseTreeNode node)
        {
            var (start, end) = Part(node);
            return text[start..end];
        }

        /// <summary>The start of a clause, up to its result: "Case 1, 2:".</summary>
        internal string Before(ParseTreeNode clause, ParseTreeNode result)
        {
            // A bracket can stand between the colon and the result.
            var colon = tokens.Last(t => t.Text == ":" && t.Location.Position < result.Span.Location.Position);
            return text[clause.Span.Location.Position..(colon.Location.Position + 1)];
        }

        /// <summary>
        /// The formula with the value that an If without an Else, or a Select without a Default, has where no test holds. The
        /// converter knows it from the first value, but not from one in brackets. It has none for a text, and a total counts the empty one.
        /// </summary>
        internal string WithDefaults(string? resultType)
        {
            string? value = resultType switch { "Boolean" => "False", "Float64" or "Currency" => "0", "String" => "\"\"", _ => null };
            if (value == null) return text;
            var missing = new SortedDictionary<int, string>();
            Add(Value);
            return missing.Count == 0 ? text : missing.Reverse().Aggregate(text, (result, m) => result.Insert(m.Key, m.Value));

            void Add(ParseTreeNode node)
            {
                node = Unwrap(node);
                var children = node.ChildNodes;
                if (node.Term.Name == CrystalFormulaGrammar.StmtListRule) Add(children[^1]);
                else if (node.Term.Name == CrystalFormulaGrammar.IfExprRule)
                {
                    foreach (var branch in children.Skip(1)) Add(branch);
                    if (children.Count == 2) Append(" Else " + value);
                }
                else if (node.Term.Name == CrystalFormulaGrammar.SelectExprRule)
                {
                    foreach (var clause in children[1].ChildNodes) Add(clause.ChildNodes[^1]);
                    if (children.Count == 2 && children[1].ChildNodes.All(c => c.ChildNodes.Count > 1)) Append(" Default: " + value);
                    else if (children.Count == 3) Add(children[2]);
                }

                void Append(string added)
                {
                    int end = Part(node).End;
                    missing[end] = missing.GetValueOrDefault(end) + added;
                }
            }
        }

        // The last statement, which gives the value.
        private ParseTreeNode Value
        {
            get
            {
                // The statements can stand in brackets of their own.
                var last = Root;
                while (Unwrap(last) is { Term.Name: CrystalFormulaGrammar.StmtListRule } list) last = list.ChildNodes[^1];
                return last;
            }
        }

        /// <summary>The formula with these texts around its last statement.</summary>
        internal string Guarded(string before, string after)
        {
            var (start, end) = Part(Value);
            return string.Concat(text[..start], before, text[start..end], after + text[end..]);
        }

        /// <summary>The formula with other texts for these nodes.</summary>
        internal string With(IEnumerable<(ParseTreeNode Node, string Text)> parts) => parts.Select(part => (Part(part.Node).Start, Part(part.Node).End, part.Text))
            .OrderByDescending(part => part.Start).Aggregate(text, (result, part) => string.Concat(result[..part.Start], part.Text, result[part.End..]));

        // A node does not count the brackets around its first and its last part.
        private (int Start, int End) Part(ParseTreeNode node)
        {
            int start = node.Span.Location.Position, end = node.Span.EndPosition;
            int first = Array.FindIndex(tokens, t => t.Location.Position >= start), last = Array.FindLastIndex(tokens, t => t.Location.Position + t.Length <= end);
            int depth = 0, missing = 0;
            for (int i = first; i <= last; i++)
                if (tokens[i].Text is "(" or "[") depth++;
                else if (tokens[i].Text is ")" or "]" && --depth < missing) missing = depth;
            first += missing;
            last += depth - missing;
            return (tokens[first].Location.Position, tokens[last].Location.Position + tokens[last].Length);
        }
    }
}
