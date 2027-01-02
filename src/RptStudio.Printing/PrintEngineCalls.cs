using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Converter.Formula;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// The report engine lacks many of Crystal's functions (Sqr, Split, Pmt), Xor, loops and arrays. The formula engine has them.
// It calculates a formula that reads only its record before the print (PrintRecordFormulas), and one that shares a variable
// after it (PrintVariables). The other formulas have their values only while the report engine works: a total, a page number,
// or the parameter that a subreport gets from its place. For these, the report engine gets one call for the whole formula
// with the values that it reads as arguments, and the call has the formula engine calculate it.
//
// Such a call takes about 0.2 ms, against 0.01 ms for a record before the print. So it is only for a formula that the
// report engine is not known to calculate alike (ReportEngineFormulas.Knows).
internal static partial class PrintEngineCalls
{
    internal const string Formula = "RptStudioFormula", Input = "RptStudioInput", Later = "RptStudioLater";
    private const string RdlType = "RptStudio.Printing.PrintEngineCalls";
    static PrintEngineCalls() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintEngineCalls));

    // A formula with {v.0}, {v.1} and so on in place of what it reads. Kinds has the type of each, and Columns those that are
    // database fields. The text goes along in the call, so that no table of formulas has to outlive the print.
    internal sealed record Source(string Text, bool Basic, int Kind, int[] Kinds, int[] Columns, int[] Texts, bool DefaultValues, bool ConvertColumns, bool ConvertResult, bool IgnoreCase,
        Dictionary<string, ReportFormula>? Functions, string? Shown);

    // The summaries and the neighbors of the record, which the report engine calculates. The rest have the type of their field.
    private static readonly HashSet<string> Numbers = new(StringComparer.OrdinalIgnoreCase) { "Count", "DistinctCount" };
    private static readonly HashSet<string> Read = new(StringComparer.OrdinalIgnoreCase)
        { "Sum", "Average", "Maximum", "Minimum", "Previous", "PreviousValue", "Next", "NextValue", "PreviousIsNull", "NextIsNull", "GroupName" };
    private static readonly Dictionary<string, int> Words = new(StringComparer.OrdinalIgnoreCase)
        { ["PageNumber"] = 1, ["TotalPageCount"] = 1, ["RecordNumber"] = 1, ["OnFirstRecord"] = 3, ["OnLastRecord"] = 3 };

    // The converter ends a formula at a null that is always read. A branch is not, and here the formula engine decides. Beside
    // HasValue the print takes an If True away (PrintParameters.FoldOptional).
    private const string Always = "(If 1 = 1 Then ";

    [GeneratedRegex(@"^(?:\{(?!\?)|(?:next|previous)\s*\()", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OfARecord();

    internal static bool Has(string? text) => text != null && (text.Contains(Formula + "(", StringComparison.Ordinal) ||
        text.Contains(Later + "(", StringComparison.Ordinal) || text.Contains("RptStudioDivides(", StringComparison.Ordinal));

    // Use the field's already bound inputs and cache key. The marker asks about the
    // evaluation error, even when the field itself would display no value.
    internal static string? DivisionCondition(string text) =>
        Only(FormulaCalls.WithoutComments(text, basic: false)) is { Name: Formula, Arguments: [var values, _] }
            ? $"RptStudioDivides({values})" : null;

    /// <summary>The call as the report engine finds it, or null for another function.</summary>
    internal static string? Call(string name, string[] arguments) => (name.ToLowerInvariant(), arguments.Length) switch
    {
        ("rptstudioformula", 2) => Typed($"{RdlType}.{nameof(Calculate)}({arguments[0]})", arguments[1].Trim()),
        ("rptstudiodivides", 1) => $"{RdlType}.{nameof(Divides)}({arguments[0]})",
        ("rptstudiolater", 3) => Typed($"{RdlType}.{nameof(Missing)}({arguments[0]}, {arguments[1]})", arguments[2].Trim()),
        ("rptstudioinput", 2) => $"{RdlType}.{nameof(Add)}({arguments[0]}, {arguments[1]})",
        _ => null
    };

    // The value can be null, so the method returns an object. The report engine compares an object with nothing and gives no
    // message. IIf has the type of its first value, and a condition that is no constant stays in the expression.
    internal static string Typed(string call, string kind)
    {
        string example = kind switch { "1" => "CDbl(0)", "2" => "CDec(0)", "3" => "False", "7" => "\"\"", _ => "DateSerial(1900, 1, 1)" };
        return $"IIf({RdlType}.{nameof(Never)}(), {example}, {call})";
    }

    /// <summary>False, which the report engine cannot know before the print.</summary>
    public static bool Never() => false;

    /// <summary>
    /// What the report engine gets for a formula with a variable in a subreport, where it cannot compile the formula itself. The
    /// print pass writes the value over it. The field is there because a report without records prints none of its formulas.
    /// </summary>
    internal static string Wait(string name, ReportFormula formula, FormulaEngine.Check check, string? type) =>
        $"{Later}(\"{name.Replace("\"", "\"\"")}\", {(FormulaCalls.Fields(formula.Text, formula.Basic).FirstOrDefault(f => f is [not ('@' or '?' or '#'), ..]) is { } field ? Always + "{" + field + "})" : "0")}, {Result(check, type)})";

    public static object? Missing(object? name, object? value) => $"@{name}: print preview has no value for this formula here.";

    // The type of the field, or else what the formula gives: a kind of FormulaEngine.
    private static int Result(FormulaEngine.Check check, string? type) =>
        type switch { "Float64" => 1, "Currency" => 2, "Boolean" => 3, "String" => 7, "DateTime" when check.ResultKind == 0 => 6, _ => check.ResultKind };

    /// <summary>The formula as a call, in the converter's syntax, or null for one that needs more than its values.</summary>
    internal static string? Write(ReportFormula formula, string? type, ReportLayout layout, bool convertResult = false, bool selects = false,
        IReadOnlySet<string>? booleanFields = null)
    {
        if (layout.Inputs is not { } inputs) return null;
        var read = new List<(string Text, int Kind, bool Column)>();
        bool complete = true;
        // A date test can depend on a variable declared by this script. Leave the
        // test and its declaration together in the engine that handles the script.
        bool asksForDate = ReportEngineFormulas.AsksForADate(formula);
        bool separateDateTests = asksForDate && formula.Text.Contains('&') && !ReportEngineFormulas.HasStatements(formula);
        if (separateDateTests && formula.Basic)
        {
            // Basic may read Formula or an earlier assignment without Dim.
            // Convert the whole script before separating any calls.
            separateDateTests = FormulaEngine.CheckFormulas([formula], inputs.Types, layout.Functions)[0].JoinedNumber;
            if (separateDateTests)
            {
                var expression = BasicFormulas.ForConverter(formula, type == "Float64" ? "Number" : type, readsBranches: false);
                separateDateTests = !expression.Basic && ReportEngineFormulas.Compiles(expression);
                if (separateDateTests) formula = expression;
            }
        }
        string text = FormulaCalls.Replace(formula.Text, formula.Basic, OnCall, OnField, OnWord);
        if (!complete) return null;
        var kinds = read.Select(r => r.Kind).ToArray();
        int[] texts = [.. Enumerable.Range(0, read.Count).Where(i => IsText(read[i].Text, read[i].Kind))];
        var types = kinds.Select((kind, i) => (Name: Name(i, texts), kind)).Where(t => t.kind != 0).ToDictionary(t => t.Name, t => t.kind);
        var check = FormulaEngine.CheckFormulas([new(text, formula.Basic)], types, layout.Functions)[0];
        if (check.Error != null || check.ResultKind > 7 || check.References.Any(r => !r.Name.TrimStart('@').StartsWith("v.", StringComparison.Ordinal)) || check.Groups.Count + check.Adjacent.Count + check.Variables.Count > 0 ||
            check.Identifiers.Any(id => FormulaDependencies.IsRecordIdentifier(id) || id is "whilereadingrecords" or "beforereadingrecords" or "currentfieldvalue" or "defaultattribute") ||
            FormulaDependencies.UsesPage(check) || FormulaDependencies.UsesSelectionText(check) || PrintScripts.UsesReportClock(new(text, formula.Basic), layout)) return null;

        int result = Result(check, type);
        if (result == 0) return null;
        var functions = check.Calls.Any(layout.Functions.ContainsKey) ? layout.Functions.ToDictionary(f => f.Key, f => f.Value) : null;
        var source = new Source(text, formula.Basic, result, kinds, [.. Enumerable.Range(0, read.Count).Where(i => read[i].Column)], texts, formula.DefaultValuesForNulls,
            inputs.Nulls?.ConvertDatabase == true, convertResult, inputs.IgnoreTextCase, functions, result == 3 ? formula.Text : null);
        // The report engine says itself what it does not know, where the formula engine does not know it either.
        var row = new Dictionary<string, object?>(kinds.Select((kind, i) => KeyValuePair.Create(Name(i, texts), Example(kind))));
        string? error = Evaluate(source, row).Error;
        if (error?.StartsWith("unsupported", StringComparison.Ordinal) == true || error?.StartsWith("unknown name", StringComparison.Ordinal) == true ||
            ReportEngineFormulas.Compiles(formula) && (asksForDate && !(separateDateTests && check.JoinedNumber) ||
                HasOtherTypes(error) || HoldsOtherTypes())) return null;
        string key = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(source)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        string arguments = read.Aggregate($"\"{key}\"", (values, value) => $"{Input}({values}, {(OfARecord().IsMatch(value.Text) ? Always + value.Text + ")" : value.Text)})");
        return $"{Formula}({arguments}, {result})";

        // A call in a branch that the examples do not take.
        bool HoldsOtherTypes()
        {
            bool found = false;
            FormulaCalls.Replace(text, formula.Basic, call =>
            {
                found = found || HasOtherTypes(Evaluate(source with { Text = call.Text, Basic = false }, row).Error);
                return null;
            });
            return found;
        }

        string Add(string source, int kind, bool column = false)
        {
            // Basic can go on to the next line in a call.
            if (formula.Basic) source = FormulaCalls.WithoutComments(source, basic: true);
            int at = read.FindIndex(r => r.Text.Equals(source, StringComparison.OrdinalIgnoreCase));
            if (at < 0) { at = read.Count; read.Add((source, kind, column)); }
            return $"{{{Name(at, IsText(source, kind) ? [at] : [])}}}";
        }

        int Kind(string name) => booleanFields?.Contains(name) == true ? 3 :
            name.StartsWith('@') && layout.Formulas.TryGetValue(name[1..], out var called) ? called.ResultKind : inputs.Types.GetValueOrDefault(name.ToLowerInvariant());

        string? OnField(string field)
        {
            string name = field[1..^1].Trim();
            int kind = Kind(name);
            // The report engine has no value for a list or a range.
            if (name.Length == 0 || kind > 7 || name[0] == '?' && inputs.Prompts.GetValueOrDefault(name[1..]) is not { Multiple: false, Range: false }) complete = false;
            return Add(field, kind, name.Length > 0 && name[0] is not ('@' or '?' or '#'));
        }

        string? OnCall(FormulaCalls.Call call)
        {
            if (call.Name.Equals("EvaluateAfter", StringComparison.OrdinalIgnoreCase)) complete = false;
            // A numeric join needs the formula engine's decimal places. The report
            // engine can still test a date in its original field, including the
            // machine's short years and dates with a local month name.
            if (separateDateTests && call.Name.ToLowerInvariant() is "isdate" or "isdatetime" &&
                call.Arguments.Length == 1 && ReportEngineFormulas.Compiles(new(call.Text, formula.Basic)))
            {
                // Pass a missing result through to the formula engine. Only it
                // knows whether the branch containing the date test is reached.
                string test = call.Text;
                if (!formula.DefaultValuesForNulls && inputs.Nulls?.ConvertDatabase != true)
                {
                    var reads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var parser = CrystalFormulaParser.Instance;
                    parser.ToRdlExpression(test, reads);
                    var fields = FormulaCalls.Fields(test, basic: false).Distinct(StringComparer.OrdinalIgnoreCase).Where(field =>
                    {
                        var names = new List<string>();
                        parser.ToRdlExpression("{" + field + "}", names);
                        return reads.Overlaps(names);
                    });
                    string missing = string.Join(" Or ", fields.Select(f => $"IsNull({{{f}}})"));
                    if (missing.Length != 0) test = $"Switch(Not ({missing}), {test}, False, Null)";
                }
                return Add(Always + test + ")", 3);
            }
            if (call.Name.Equals("HasValue", StringComparison.OrdinalIgnoreCase))
            {
                // The print writes True or False here once it has the answers, and takes the part out of the text of a selection.
                if (selects) complete = false;
                else return Add(call.Text, 3);
            }
            bool number = Numbers.Contains(call.Name);
            if (!number && !Read.Contains(call.Name) || FormulaCalls.Field(call.Arguments[0]) is not { } field || field.StartsWith('?'))
            {
                // A summary of a field has no value from the record. One of a list has.
                if (ReportEngineFormulas.Summarizes(call.Name) && call.Arguments.Any(a => FormulaCalls.Field(a) != null)) complete = false;
                return null;
            }
            // Basic says NextValue, and the report engine has the word of Crystal syntax.
            string text = call.Name.EndsWith("Value", StringComparison.OrdinalIgnoreCase) ? call.Name[..^5] + call.Text[call.Name.Length..] : call.Text;
            return Add(text, number ? 1 : call.Name.EndsWith("IsNull", StringComparison.OrdinalIgnoreCase) ? 3 : call.Name.Equals("GroupName", StringComparison.OrdinalIgnoreCase) ? 7 : Kind(field));
        }

        string? OnWord(string word) => Words.TryGetValue(word, out int kind) ? Add(word, kind) : null;
    }

    // DateDiff, DateAdd and CDateTime take a time alone in the report engine, which has it as a date and time, and not in the formula
    // engine. The converter makes a number of a text column in a product. And the formula engine reads fewer forms of a date in a text:
    // the example "1" is none.
    private static bool HasOtherTypes(string? error) => error?.StartsWith("type mismatch", StringComparison.Ordinal) == true || error?.StartsWith("bad argument: cdatetime: expects", StringComparison.Ordinal) == true ||
        error?.Contains("date literal", StringComparison.Ordinal) == true;

    /// <summary>The text that takes the place of a formula, with the line breaks and tabs of that formula in a comment. The converter looks for
    /// them there: the last line break takes no room, and a tab stops where Crystal's does.</summary>
    internal static string KeepBreaks(string written, string formula) =>
        Break().Matches(formula).Select(m => m.Value == "\t" ? m.Value : string.Concat(m.Value.Where(c => !char.IsWhiteSpace(c)))).Distinct().ToArray() is { Length: > 0 } breaks ? $"{written}\n// {string.Join(' ', breaks)}" : written;

    [GeneratedRegex(@"\bchrw?\s*\(\s*(?:9|10|13)\s*\)|\bvb(?:CrLf|Lf|Cr|NewLine|Tab)\b|\t", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Break();

    /// <summary>The author's formula again, where the text is one call. Null for another text.</summary>
    internal static ReportFormula? Authored(string text)
    {
        text = FormulaCalls.WithoutComments(text, basic: false);
        if (Only(text) is not { Name: Formula } call) return null;
        var values = new Stack<string>();
        string inner = call.Arguments[0];
        while (Only(inner) is { } input)
        {
            string value = input.Arguments[1].Trim();
            if (value.StartsWith(Always, StringComparison.Ordinal))
            {
                value = value[Always.Length..^1];
                // The null guard belongs to the report engine alone. A group
                // selection needs the original test with its current field names.
                if (value.StartsWith("Switch(", StringComparison.Ordinal) &&
                    Only(value) is { Arguments: [_, var test, "False", "Null"] } &&
                    Only(test)?.Name.ToLowerInvariant() is "isdate" or "isdatetime")
                    value = test;
            }
            values.Push(value);
            inner = input.Arguments[0];
        }
        var source = Decode(inner);
        string[] read = [.. values];
        return new(FormulaCalls.Replace(source.Text, source.Basic, _ => null, field => read[int.Parse(field[(field.IndexOf('.') + 1)..^1], CultureInfo.InvariantCulture)]), source.Basic) { ResultKind = source.Kind };
    }

    // The call that is the whole text.
    private static FormulaCalls.Call? Only(string text)
    {
        FormulaCalls.Call? found = null;
        FormulaCalls.Replace(text, false, call =>
        {
            if (call.Text.Length == text.Trim().Length) found = call;
            return "";
        });
        return found;
    }

    // The engine takes a null column for an empty text in {field} = "". A null of another formula ends this one there, and so does a neighbor
    // that is missing. They go to the engine as formulas.
    private static bool IsText(string read, int kind) => kind == 7 && (read.StartsWith("{@", StringComparison.Ordinal) || PrintNullGuards.ReadsNeighbor(read));

    private static string Name(int value, int[] texts) => (texts.Contains(value) ? "@v." : "v.") + value.ToString(CultureInfo.InvariantCulture);

    private static Source Decode(string key)
    {
        key = key.Trim().Trim('"');
        return JsonSerializer.Deserialize<Source>(Convert.FromBase64String(key.Replace('-', '+').Replace('_', '/').PadRight((key.Length + 3) / 4 * 4, '=')))!;
    }

    private const char Mark = ' ';

    /// <summary>The key of a formula and the values so far, with one more.</summary>
    public static string Add(object? values, object? value) => $"{values}{Mark}{JsonSerializer.Serialize(value switch
    {
        // The report engine has these for a null number.
        null or DBNull or decimal.MinValue => null,
        double number when !double.IsFinite(number) => null,
        // One text for each type. A time has the date that every time has in the report engine.
        DateTime moment => moment.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        _ => value
    })}";

    /// <summary>The value of a formula.</summary>
    public static object? Calculate(object? values)
    {
        var value = CachedValue(values);
        if (value is not Failed failed) return value;
        if (failed.Condition == null) return failed.Message;
        Active.Value?.Failures.TryAdd($"A condition has no value: {failed.Message.TrimEnd('.')}. The condition is: {failed.Condition}", true);
        return null;
    }

    public static bool Divides(object? values) => CachedValue(values) is Failed { NativeError: true, Message: PrintDivisions.Reason };

    private static object? CachedValue(object? values)
    {
        string request = (string)values!;
        // The values are JSON. A space in a text would end one, so read them one after another.
        int end = request.IndexOf(Mark);
        string key = end < 0 ? request : request[..end], given = end < 0 ? "" : request[end..];
        if (Active.Value is not { } print)
        {
            using var alone = Begin();
            return CachedValue(values);
        }
        var (source, calculated) = print.Formulas.GetOrAdd(key, _ => (Decode(key), new()));
        // A report asks for one value more than once on a record, and for some on every record.
        var known = (CultureInfo.CurrentCulture.Name, given);
        if (!calculated.TryGetValue(known, out var value))
        {
            value = Calculate(print, source, given);
            if (calculated.Count >= 1_000) calculated.Clear();
            if (given.Length < 1_000) calculated[known] = value;
        }
        return value;
    }

    private sealed record Failed(string Message, string? Condition, bool NativeError);

    /// <summary>What the calls of one print keep. No value of a record outlives it.</summary>
    internal sealed class Print : IDisposable
    {
        internal readonly ConcurrentDictionary<string, bool> Failures = new();
        internal readonly ConcurrentDictionary<string, (Source Source, ConcurrentDictionary<(string Culture, string Given), object?> Calculated)> Formulas = new();
        private FormulaEngine.Instance? engine;
        private int uses;

        /// <summary>The conditions that could not be calculated. A field shows that itself.</summary>
        internal IEnumerable<string> Problems => Failures.Keys;

        internal FormulaEngine.Answer Evaluate(Source source, Dictionary<string, object?> row)
        {
            lock (Failures)
                try
                {
                    // The memory of an instance only grows.
                    if (++uses % 1_000 == 0) Close();
                    return PrintEngineCalls.Evaluate(source, row, engine ??= new());
                }
                // The report engine would print nothing for an exception. An instance that stopped halfway cannot go on.
                catch (Exception e) when (e is ArgumentException or InvalidDataException)
                {
                    Close();
                    return new(default, e.Message);
                }
        }

        private void Close()
        {
            engine?.Dispose();
            engine = null;
        }

        public void Dispose()
        {
            lock (Failures) Close();
            if (Active.Value == this) Active.Value = null;
        }
    }

    private static readonly AsyncLocal<Print?> Active = new();

    internal static Print Begin() => Active.Value = new();

    private static object? Calculate(Print print, Source source, string given)
    {
        var row = new Dictionary<string, object?>();
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(given), new JsonReaderOptions { AllowMultipleValues = true });
        for (int i = 0; i < source.Kinds.Length && reader.Read(); i++)
        {
            var value = JsonElement.ParseValue(ref reader);
            row.Add(Name(i, source.Texts), value.ValueKind == JsonValueKind.Null ? null : source.Kinds[i] switch
            {
                1 => Number(value),
                2 => new { currency = Number(value) },
                3 when value.ValueKind == JsonValueKind.String => bool.Parse(value.GetString()!),
                4 => Moment(value, 0, 10),
                5 => Moment(value, 11, 8),
                6 => Moment(value, 0, 19),
                _ => value
            });
        }
        var answer = print.Evaluate(source, row);
        // ToNumber of a word has no value, as on a record before the print.
        if (source.Kind != 3 && answer.Error?.EndsWith("string is not numeric", StringComparison.Ordinal) == true) return Empty();
        // Keep failures distinct from successful strings with the same text.
        if (answer.Error != null) return new Failed(answer.Error, source.Shown, answer.NativeError);
        return answer.Value.ValueKind switch
        {
            JsonValueKind.Number => source.Kind == 2 ? answer.Value.GetDecimal() : answer.Value.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when answer.Iso != null => DateTime.Parse(answer.Iso, CultureInfo.InvariantCulture),
            JsonValueKind.String => answer.Value.GetString(),
            _ => Empty()
        };

        object? Empty() => !source.ConvertResult ? null : source.Kind switch { 1 => 0d, 2 => 0m, 3 => false, 7 => "", _ => null };

        // The report engine can have the value of a parameter as text.
        static object Number(JsonElement value) => value.ValueKind == JsonValueKind.String ? decimal.Parse(value.GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture) : value;

        // The report engine has the first day for a date or a time that is null (TimeValues).
        static object? Moment(JsonElement value, int from, int length) => value.GetString() is { Length: 19 } text && !text.StartsWith("0001-01-01 00:00:00", StringComparison.Ordinal)
            ? new { date = text.Substring(from, length) } : null;
    }

    private static FormulaEngine.Answer Evaluate(Source source, Dictionary<string, object?> row, FormulaEngine.Instance? instance = null)
    {
        // The option for database nulls changes only the columns. The types also give an If without an Else its default.
        var fields = (source is { ConvertColumns: true, DefaultValues: false } ? source.Columns : Enumerable.Range(0, source.Kinds.Length)).Where(i => source.Kinds[i] != 0).ToDictionary(i => Name(i, source.Texts), i => source.Kinds[i]);
        var texts = source.Texts.ToDictionary(i => Name(i, []), _ => new ReportFormula("\"\"") { ResultKind = 7 });
        var formula = new ReportFormula(source.Text, source.Basic) { DefaultValuesForNulls = source.DefaultValues };
        return FormulaEngine.EvaluateRows([JsonSerializer.SerializeToElement(row)], texts, [new("v", formula)], PrintClock.Read(), true,
            functions: source.Functions, nulls: new(fields, source.ConvertColumns), ignoreCase: source.IgnoreCase, instance: instance, culture: FormulaCulture.WithSeparators)[0]["v"];
    }

    private static object? Example(int kind) => kind switch
    {
        2 => new { currency = 1 },
        3 => true,
        4 => new { date = "2000-01-01" },
        5 => new { date = "12:00:00" },
        6 => new { date = "2000-01-01 12:00:00" },
        7 => "1",
        _ => 1
    };
}
