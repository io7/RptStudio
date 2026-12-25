using System.Text;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using RptStudio.Core;

namespace RptStudio.Printing;

// The converter reads Crystal syntax. Of Basic it knows one assignment to Formula or one level of If, and it does not
// know a comment, a joined line or a colon from the rest of the text. A comment after a text printed "Unterminated
// string!", a joined line or WhilePrintingRecords an empty field, and an If inside another one the word False.
//
// So this is the one place that reads Basic for the converter. The print definition gets the Crystal expression with the
// same value. A formula with variables, which the converter restates by its own rules, gets one statement on each line.
// The formula engine reads Basic itself, so the layout keeps the author's text.
internal static class BasicFormulas
{
    // Each If that keeps the value so far repeats it.
    private const int LongestExpression = 64 * 1024;

    // The converter reads the start of such a text, so it gets one that prints nothing.
    internal const string NoValue = "formula = \"\"";

    private sealed class Unread : Exception;
    private sealed class TooLong : Exception;

    // Spaced: a space or a joined line stands before it.
    private readonly record struct Token(string Text, bool Spaced)
    {
        internal bool Is(string word) => Text.Equals(word, StringComparison.OrdinalIgnoreCase);
        internal bool EndsLine => Text == "\n";
        internal bool EndsStatement => Text is "\n" or ":";
        // What a bracket after it takes an element of. After a name, the bracket has arguments.
        internal bool HasElements => Text[0] is '"' or '{' or ')';
    }

    private abstract record Statement;
    private sealed record EvaluationTime(List<Token> Text) : Statement;
    private sealed record Result(List<Token> Value) : Statement;
    private sealed record Choice(List<Token> Test, List<Statement> Then, List<Statement> Else) : Statement;
    // A declaration, a loop or an assignment to a variable.
    private sealed record Step(List<Token> Text) : Statement;

    /// <summary>A record selection or a condition in Crystal syntax, or as it is where it has variables of its own. A null in a
    /// branch that is not taken loses no record.</summary>
    internal static string Condition(string text) => ForConverter(new(text, true), "Boolean", readsBranches: false) is { Basic: false } restated ? restated.Text : text;

    /// <summary>A part of a Basic formula in Crystal syntax, or as it is where it has more than one expression.</summary>
    internal static string Part(string text)
    {
        try { return InCrystal(Tokens(text), null); }
        catch (Unread) { return text; }
    }

    /// <summary>The formula as the converter reads it: in Crystal syntax, unless it has variables of its own. A selection and a
    /// condition have no name.</summary>
    internal static ReportFormula ForConverter(ReportFormula formula, string? type = null, bool readsBranches = true) =>
        formula.Basic ? Restated(formula, type, readsBranches) ?? formula : formula;

    internal static ReportFormula ForConverter(ReportFormula formula, ReportLayout layout, string name, bool readsBranches = true) =>
        ForConverter(formula, ResultType(layout, name), readsBranches);

    /// <summary>The type of a formula's script.</summary>
    private static string? ResultType(ReportLayout layout, string name) =>
        layout.Scripts.FirstOrDefault(s => s.Kind == "Formula field" && s.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.ResultType;

    /// <summary>Whether the converter gets no expression of a Basic formula. It then prints an empty field.</summary>
    internal static bool Unreadable(ReportFormula formula, ReportLayout layout, string name) =>
        formula.Basic && Restated(formula, ResultType(layout, name), readsBranches: true) is null or { Basic: true, Text: NoValue };

    /// <summary>The formulas that would print an empty field for that reason, because they read a total or a page and the formula
    /// engine has no value for them.</summary>
    internal static IEnumerable<string> Warnings(ReportDefinition report, ReportLayout layout)
    {
        var fields = report.Fields.OfType<FormulaField>().Where(f => f.Syntax == FormulaSyntax.Basic && layout.Formulas.TryGetValue(f.Name, out var formula) && Unreadable(formula, layout, f.Name)).ToArray();
        if (fields.Length == 0) return [];
        var used = PrintScripts.Used(report, layout);
        return fields.Where(f => used.Contains(f.Name) && PrintGroupSelection.Dependencies(layout.Formulas[f.Name], layout.Formulas, layout.Functions).ToArray() is [{ Error: null, Variables.Count: 0 }, ..] checks &&
                checks.Any(PrintScripts.NeedsPrintContext))
            .Select(f => $"@{f.Name}: print preview cannot read this formula in Basic syntax. Its field is empty.");
    }

    // Null: text that is no valid Basic, or too long an expression.
    private static ReportFormula? Restated(ReportFormula formula, string? type, bool readsBranches)
    {
        try
        {
            var tokens = Tokens(FormulaCalls.WithoutComments(formula.Text, basic: true));
            var steps = new Reader(tokens).Formula();
            if (HasVariables(steps)) return formula with { Text = Lines(steps) };
            bool fractions = type == "Number" && steps.Any(step => step is Choice) && !IsPlain(formula.Text, tokens, steps);
            return formula with { Text = Expression(steps, type, fractions, readsBranches), Basic = false };
        }
        catch (Unread) { return null; }
        catch (TooLong) { return formula with { Text = NoValue }; }
    }

    /// <summary>
    /// Whether a statement can give Formula another value after an earlier one read a field. A null there ends the formula. The
    /// one expression for the converter reads each field of a statement that always runs, but not the others.
    /// </summary>
    internal static bool LeavesOutARead(ReportFormula formula)
    {
        try { return LeavesOutARead(new Reader(Tokens(FormulaCalls.WithoutComments(formula.Text, basic: true))).Formula()); }
        catch (Unread) { return false; }
    }

    private static bool LeavesOutARead(List<Statement> steps)
    {
        bool read = false;
        foreach (var step in steps.Where(s => s is not EvaluationTime))
        {
            if (read && !Extends(step) || step is Choice choice && (LeavesOutARead(choice.Then) || LeavesOutARead(choice.Else))) return true;
            read |= Contents(step).Any(t => t.Text[0] == '{' && t.Text[1] is not ('?' or '#'));
        }
        return false;

        // Formula = Formula + 1, also in each branch of an If.
        static bool Extends(Statement step) => step switch
        {
            Result { Value: [var first, { Text: "+" or "-" or "*" or "/" or "&" }, _, ..] } => first.Is("Formula"),
            Choice choice => choice.Then.Concat(choice.Else).All(Extends),
            _ => false
        };

        static IEnumerable<Token> Contents(Statement step) => step switch
        {
            Result result => result.Value,
            Step other => other.Text,
            Choice choice => choice.Test.Concat(choice.Then.Concat(choice.Else).SelectMany(Contents)),
            _ => []
        };
    }

    // An If with one value in each branch. The converter reads that itself, and its print stays as it is. Of the comments it takes
    // out those on a line of their own.
    private static bool IsPlain(string text, List<Token> tokens, List<Statement> steps)
    {
        string kept = string.Join('\n', text.Split('\n').Where(line => !line.TrimStart().StartsWith('\'')));
        return FormulaCalls.WithoutComments(kept, basic: true) == kept && !tokens.Any(t => t.Text == ":") &&
            steps is [Choice choice] && IsChain(choice) && tokens.First(t => !t.EndsStatement).Is("If");

        static bool IsChain(Choice choice) => IsOwn(choice.Test) && choice.Then is [Result then] && IsOwn(then.Value) &&
            (choice.Else is [] || choice.Else is [Result other] && IsOwn(other.Value) || choice.Else is [Choice next] && IsChain(next));

        static bool IsOwn(List<Token> value) => !value.Any(t => t.Is("Formula") || t.Is("Array"));
    }

    private static bool HasVariables(List<Statement> steps) => steps.Any(step => step is Step || step is Choice choice && (HasVariables(choice.Then) || HasVariables(choice.Else)));

    private static List<Token> Tokens(string text)
    {
        var tokens = new List<Token>();
        bool spaced = false;
        for (int i = 0, end; i < text.Length; i = end)
        {
            char c = text[i];
            end = i + 1;
            if (c is '\r' or '\n')
            {
                tokens.Add(new("\n", false));
                spaced = false;
                continue;
            }
            if (char.IsWhiteSpace(c)) { spaced = true; continue; }
            if (c == '"')
                while (true)
                {
                    end = text.IndexOf('"', end) + 1;
                    if (end == 0) throw new Unread();
                    if (end == text.Length || text[end] != '"') break;
                    end++;
                }
            else if (c == '{') end = text.IndexOf('}', i) is > 0 and var close ? close + 1 : throw new Unread();
            // The colon of a time is inside the literal. The check for divisions writes the name of a formula between the others.
            else if (c is '#' or '\u0001') end = text.IndexOf(c, end) is > 0 and var close ? close + 1 : throw new Unread();
            else if (IsName(c))
                while (end < text.Length && IsName(text[end])) end++;
            else if (c == ';') throw new Unread();
            if (text.AsSpan(i, end - i).ContainsAny('\r', '\n')) throw new Unread();
            tokens.Add(new(text[i..end], spaced));
            spaced = false;
        }
        return tokens;

        static bool IsName(char c) => char.IsLetterOrDigit(c) || c == '_';
    }

    private sealed class Reader(List<Token> tokens)
    {
        private int at;

        private bool AtEnd => at == tokens.Count;
        private bool At(string word) => !AtEnd && tokens[at].Is(word);

        private bool Take(string word)
        {
            if (!At(word)) return false;
            at++;
            return true;
        }

        private void Need(string word)
        {
            if (!Take(word)) throw new Unread();
        }

        internal List<Statement> Formula()
        {
            var steps = Block(oneLine: false);
            return AtEnd ? steps : throw new Unread();
        }

        // The statements up to one of the words, which the caller takes. A branch on the line of its If ends with that line.
        private List<Statement> Block(bool oneLine, params string[] ends)
        {
            var steps = new List<Statement>();
            while (true)
            {
                while (!AtEnd && (oneLine ? tokens[at].Text == ":" : tokens[at].EndsStatement)) at++;
                if (AtEnd || oneLine && tokens[at].EndsLine || ends.Any(At)) return steps;
                Next(steps);
                if (!AtEnd && !tokens[at].EndsStatement && !(oneLine && At("Else"))) throw new Unread();
            }
        }

        private void Next(List<Statement> steps)
        {
            if (At("WhilePrintingRecords") || At("WhileReadingRecords") || At("BeforeReadingRecords") || At("EvaluateAfter")) steps.Add(new EvaluationTime(Rest()));
            else if (Take("If")) steps.Add(If(block: false));
            else if (Take("Select")) steps.AddRange(Select());
            else if (At("Formula") && at + 1 < tokens.Count && tokens[at + 1].Text == "=")
            {
                at += 2;
                steps.Add(new Result(Rest()));
            }
            else if (At("Else") || At("ElseIf") || At("End") || At("Case")) throw new Unread();
            else steps.Add(new Step(Rest()));
        }

        // The rest of a statement. These words cannot be in one.
        private List<Token> Rest()
        {
            int from = at;
            while (!AtEnd && !tokens[at].EndsStatement && !At("Then") && !At("Else")) at++;
            return at > from ? tokens[from..at] : throw new Unread();
        }

        // After the word If. An ElseIf has its statements up to the next branch, also when they start on its line.
        private Choice If(bool block)
        {
            var test = Rest();
            Need("Then");
            if (!block && !AtEnd && !tokens[at].EndsLine)
            {
                var then = Block(oneLine: true, "Else");
                return new(test, then, Take("Else") ? Block(oneLine: true, "Else") : []);
            }
            var steps = Block(oneLine: false, "ElseIf", "Else", "End");
            if (Take("ElseIf")) return new(test, steps, [If(block: true)]);
            bool other = Take("Else");
            if (other && Take("If")) return new(test, steps, [If(block: true)]);
            var rest = other ? Block(oneLine: false, "End") : [];
            Need("End");
            Need("If");
            return new(test, steps, rest);
        }

        // After the word Select. Each case becomes an If on the subject, as the formula engine reads it.
        private List<Statement> Select()
        {
            Need("Case");
            var subject = Rest();
            if (subject.Count > 1) subject = [new("(", true), .. subject, new(")", false)];
            var cases = new List<(List<Token> Test, List<Statement> Steps)>();
            List<Statement> rest = [];
            while (true)
            {
                while (!AtEnd && tokens[at].EndsStatement) at++;
                if (!Take("Case")) break;
                bool other = Take("Else");
                var test = other ? [] : Test(subject, Rest());
                var steps = Block(oneLine: false, "Case", "End");
                if (!other) { cases.Add((test, steps)); continue; }
                rest = steps;
                break;
            }
            Need("End");
            Need("Select");
            for (int i = cases.Count - 1; i >= 0; i--) rest = [new Choice(cases[i].Test, cases[i].Steps, rest)];
            return rest;
        }

        // "Is > 5", "1 To 5" and "7", with commas between them.
        private static List<Token> Test(List<Token> subject, List<Token> values)
        {
            var test = new List<Token>();
            foreach (var value in Parts(values, ","))
            {
                if (value.Count == 0) throw new Unread();
                if (test.Count > 0) test.Add(new("Or", true));
                test.AddRange(subject);
                if (value[0].Is("Is")) value.RemoveAt(0);
                else test.Add(new(value.Any(t => t.Is("To") || t.Is("_To") || t.Is("To_") || t.Is("_To_")) ? "In" : "=", true));
                if (value.Count == 0) throw new Unread();
                test.Add(value[0] with { Spaced = true });
                test.AddRange(value.Skip(1));
            }
            return test;
        }
    }

    private static string Write(List<Token> tokens, Func<Token, int, string>? change = null)
    {
        var text = new StringBuilder();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Spaced && i > 0) text.Append(' ');
            text.Append(change == null ? tokens[i].Text : change(tokens[i], i));
        }
        return text.ToString();
    }

    private static string Lines(List<Statement> steps)
    {
        var text = new StringBuilder();
        Add(steps);
        return text.ToString();

        void Add(List<Statement> block)
        {
            foreach (var step in block)
                switch (step)
                {
                    case EvaluationTime time: text.Append(Write(time.Text)).Append('\n'); break;
                    case Step other: text.Append(Write(other.Text)).Append('\n'); break;
                    case Result result: text.Append("Formula = ").Append(Write(result.Value)).Append('\n'); break;
                    case Choice choice:
                        text.Append("If ").Append(Write(choice.Test)).Append(" Then\n");
                        Add(choice.Then);
                        if (choice.Else.Count > 0)
                        {
                            text.Append("Else\n");
                            Add(choice.Else);
                        }
                        text.Append("End If\n");
                        break;
                }
        }
    }

    // The value that the last assignment to Formula leaves. The report engine gives an If the type of its first value: beside a
    // whole number it rounds the other one, and it compares a whole number with a rounded one. With fractions, each value is one.
    private static string Expression(List<Statement> steps, string? type, bool fractions, bool readsBranches)
    {
        // What Formula has before that, as an If without an Else. The converter knows it only from a value that it can read, and
        // not from another formula or another If. A date has none.
        string? unset = type switch { "Number" => fractions ? "CDbl(0)" : "0", "Currency" => "CCur(0)", "Boolean" => "False", "String" => "\"\"", _ => null };
        string otherwise = unset == null ? "" : " Else " + unset;
        // The value where it is a sum or a text of parts already. One bracket around each step would nest too deeply.
        string? joined = null;
        var times = new StringBuilder();
        var asked = Tests(steps).SelectMany(AskedForNull).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A null field ends the formula, also where a later statement gives another value. The report engine calculates with
        // it in a branch of an If and printed -79,228,162,514,264,337,593,543,950,335. A statement of its own reads a field
        // first, unless the formula asks whether it is null. The last one does that itself, unless its fraction is an If.
        var read = new List<string>();
        var last = new List<string>();
        string value = (Value(steps, null, inBranch: false) is { } end ? fractions ? end.Fraction : end.Text : null) ?? "";
        if (value.Length == 0) return "";
        string first = !LeavesOutARead(steps) ? "" : string.Concat(read.Except(fractions ? [] : last, StringComparer.OrdinalIgnoreCase).Select(field => field + "; "));
        return times + (first.Length == 0 ? value : "(" + first + value + ")");

        Worth? Value(List<Statement> block, Worth? value, bool inBranch)
        {
            foreach (var step in block)
            {
                if (!inBranch) last.Clear();
                switch (step)
                {
                    case EvaluationTime time when !inBranch: times.Append(Write(time.Text)).Append("; "); break;
                    case Result or Choice when value != null && Added(value, step, inBranch) is { } longer:
                        value = longer;
                        joined = longer.Text;
                        break;
                    case Result result:
                        Read(result.Value, inBranch);
                        string text = InCrystal(result.Value, value?.Fraction ?? unset);
                        value = new(text, fractions ? Fraction(result.Value, text) : text);
                        break;
                    case Choice choice:
                        Read(choice.Test, inBranch);
                        string test = InCrystal(choice.Test, value?.Fraction ?? unset);
                        value = (Value(choice.Then, value, inBranch: true), Value(choice.Else, value, inBranch: true)) switch
                        {
                            (null, null) => null,
                            (null, { } other) => new($"If Not ({test}) Then {Branch(other.Fraction)}{otherwise}"),
                            ({ } then, null) => new($"If {test} Then {Branch(then.Fraction)}{otherwise}"),
                            ({ } then, { } other) => new($"If {test} Then {Branch(then.Fraction)} Else {other.Fraction}")
                        };
                        break;
                    default: throw new Unread();
                }
                if (value?.Text.Length > LongestExpression) throw new TooLong();
            }
            return value;
        }

        // The value with what a step adds to it, or null where the step does something else. Each If that repeats the value
        // doubles the text, and an address or a score has many of them. So the If chooses the part alone. Each part of a number
        // has an If of its own beside 0, where no other value decides its type. Formula keeps one type, so a plus joins texts or
        // adds numbers.
        Worth? Added(Worth value, Statement step, bool inBranch)
        {
            if (type is not ("Number" or "String") || !Adds([step], "+") && !(type == "String" && Adds([step], "&"))) return null;
            string start = value.Text == joined ? joined : $"({value.Text})";
            if (type == "String") return new($"{start} & {(step is Result result ? More(result, inBranch) : Part([step], inBranch))}");
            string sum = string.Join(" + ", Terms([step], inBranch).Prepend(start));
            return new(sum, $"CDbl({sum})");

            string More(Result result, bool inBranch)
            {
                Read(result.Value, inBranch);
                var more = result.Value[2..];
                // The converter binds a plus tighter than &, and the report engine has no sum of two characters.
                if (type == "String" && result.Value[1].Text == "+") more = [.. Parts(more, "+").SelectMany((part, i) => i == 0 ? part : part.Prepend(new("&", true)))];
                return InCrystal(more, null);
            }

            string Part(List<Statement> block, bool inBranch)
            {
                switch (block)
                {
                    case [Result result]: return "\"\" & " + More(result, inBranch);
                    case [Choice next]:
                        Read(next.Test, inBranch);
                        return $"(If {InCrystal(next.Test, null)} Then {Part(next.Then, true)} Else {Part(next.Else, true)})";
                    default: return "\"\"";
                }
            }

            IEnumerable<string> Terms(List<Statement> block, bool inBranch)
            {
                switch (block)
                {
                    case [Result result]: return [More(result, inBranch)];
                    case [Choice next]:
                        Read(next.Test, inBranch);
                        string test = InCrystal(next.Test, null);
                        return [.. Terms(next.Then, true).Select(term => $"(If {test} Then {term} Else 0)"), .. Terms(next.Else, true).Select(term => $"(If {test} Then 0 Else {term})")];
                    default: return [];
                }
            }

            bool Adds(List<Statement> block, string sign) => block switch
            {
                [] => true,
                [Result { Value: [var first, var operation, _, ..] value }] => first.Is("Formula") && operation.Text == sign && !value.Skip(1).Any(t => t.Is("Formula")) && Binds(value.Skip(2), sign, type),
                [Choice next] => !next.Test.Any(t => t.Is("Formula")) && Adds(next.Then, sign) && Adds(next.Else, sign),
                _ => false
            };
        }

        void Read(List<Token> tokens, bool inBranch)
        {
            if (inBranch && !readsBranches) return;
            var fields = Fields(tokens).Where(field => !inBranch || !asked.Contains(field)).ToArray();
            read.AddRange(fields);
            if (!inBranch) last.AddRange(fields);
        }

        // The Else after it belongs to the outer If.
        static string Branch(string value) => IsIf(value) ? "(" + value + ")" : value;

        static bool IsIf(string value) => value.StartsWith("If ", StringComparison.Ordinal);
    }

    // The value so far, and as a fraction where Formula needs one.
    private sealed record Worth(string Text, string Fraction)
    {
        internal Worth(string text) : this(text, text) { }
    }

    // CDbl makes 0 of a null. Choose keeps it and has the type of its first choice, but it returns a whole number as it is. A
    // calculation has no null, and the value so far would double the text.
    private static string Fraction(List<Token> value, string text) =>
        value.Any(t => t.Text[0] == '{') && !value.Any(t => t.Is("Formula")) && Parts(value, "+", "-", "*", "/", "\\", "^", "%", "Mod").Count() == 1
            ? $"If IsNull({text}) Then Choose(2, 0.5, {text}) Else CDbl({text})" : $"CDbl({text})";

    // The parts between the signs that stand outside each bracket.
    private static IEnumerable<List<Token>> Parts(List<Token> tokens, params string[] signs)
    {
        int from = 0, depth = 0;
        for (int i = 0; i < tokens.Count; i++)
            if (tokens[i].Text == "(") depth++;
            else if (tokens[i].Text == ")") depth--;
            else if (depth == 0 && signs.Any(tokens[i].Is))
            {
                yield return tokens[from..i];
                from = i + 1;
            }
        yield return tokens[from..];
    }

    // Whether nothing in the rest binds less than the sign. A number is one term, because another order of a sum can end in
    // another number.
    private static bool Binds(IEnumerable<Token> tokens, string sign, string? type)
    {
        int depth = 0;
        foreach (var token in tokens)
            if (token.Text == "(") depth++;
            else if (token.Text == ")") depth--;
            else if (depth == 0 && (token.Text is "=" or "<" or ">" || token.Text == "&" && sign == "+" || type == "Number" && token.Text is "+" or "-" || Loose.Contains(token.Text))) return false;
        return true;
    }

    private static readonly HashSet<string> Loose = new(StringComparer.OrdinalIgnoreCase)
        { "And", "Or", "Not", "Xor", "Eqv", "Imp", "In", "Like", "StartsWith", "To", "_To", "To_", "_To_", "UpTo", "UpTo_", "UpFrom", "UpFrom_" };

    private static IEnumerable<List<Token>> Tests(List<Statement> steps) =>
        steps.OfType<Choice>().SelectMany(choice => Tests(choice.Then).Concat(Tests(choice.Else)).Prepend(choice.Test));

    private static IEnumerable<string> AskedForNull(List<Token> test) =>
        test.Where((token, i) => token.Text[0] == '{' && i > 1 && test[i - 1].Text == "(" && test[i - 2].Is("IsNull")).Select(token => token.Text);

    // The functions that read no value of this record, as the converter has them.
    private static readonly HashSet<string> WithoutValue = new(StringComparer.OrdinalIgnoreCase)
    {
        "IsNull", "HasValue", "PreviousIsNull", "NextIsNull", "Previous", "PreviousValue", "Next", "NextValue", "Sum", "Count", "DistinctCount", "Average",
        "Maximum", "Minimum", "StdDev", "PopulationStdDev", "Variance", "PopulationVariance", "Median", "Mode", "NthLargest", "NthSmallest", "NthMostFrequent",
        "PercentOfSum", "PercentOfCount", "PercentOfAverage", "PercentOfMaximum", "PercentOfMinimum", "PercentOfDistinctCount", "GroupName"
    };

    // The fields that an expression always reads. Crystal skips the right side of And and Or once the left side decides, and
    // IIf(IsNull({a}), 0, {a}) has a value for a null.
    private static List<string> Fields(List<Token> tokens)
    {
        var fields = new List<string>();
        var asked = new List<(string Field, int Depth)>();
        // The depth inside the bracket of each call around a token. Other brackets only group.
        var calls = new Stack<int>();
        int depth = 0, skipped = int.MaxValue;
        bool decided = false;
        for (int i = 0; i < tokens.Count; i++)
        {
            string text = tokens[i].Text;
            if (text == "(")
            {
                depth++;
                if (i > 0 && char.IsLetter(tokens[i - 1].Text[0]) && !Loose.Contains(tokens[i - 1].Text) && !tokens[i - 1].Is("Mod")) calls.Push(depth);
            }
            else if (text == ")")
            {
                if (calls.TryPeek(out int inner) && inner == depth) calls.Pop();
                if (--depth < skipped) skipped = int.MaxValue;
                asked.RemoveAll(a => a.Depth > depth);
            }
            // The next argument has a value of its own.
            else if (text == "," && decided && depth == skipped) skipped = int.MaxValue;
            else if (depth >= skipped)
            {
                // For the rest of the call that IsNull is an argument of.
                if (calls.Count > 1 && tokens[i - 2].Is("IsNull")) asked.Add((text, calls.ElementAt(1)));
            }
            else if (tokens[i].Is("And") || tokens[i].Is("Or")) (skipped, decided) = (depth, true);
            else if (WithoutValue.Contains(text) && i + 1 < tokens.Count && tokens[i + 1].Text == "(") (skipped, decided) = (depth + 1, false);
            else if (text[0] == '{' && text[1] is not ('?' or '#') && !asked.Any(a => tokens[i].Is(a.Field))) fields.Add(text);
        }
        return fields;
    }

    // Crystal has square brackets around an element and around the values of a list: Array(1, 2) is [1, 2].
    private static string InCrystal(List<Token> tokens, string? value)
    {
        var closing = new Stack<string>();
        return Write(tokens, (token, i) =>
        {
            switch (token.Text)
            {
                case "(":
                    bool square = i > 0 && (tokens[i - 1].HasElements || tokens[i - 1].Is("Array"));
                    closing.Push(square ? "]" : ")");
                    return square ? "[" : "(";
                case ")": return closing.TryPop(out string? close) ? close : throw new Unread();
            }
            if (token.Is("Formula")) return value == null ? throw new Unread() : "(" + value + ")";
            return token.Is("Array") && i + 1 < tokens.Count && tokens[i + 1].Text == "(" ? "" : token.Text;
        });
    }
}
