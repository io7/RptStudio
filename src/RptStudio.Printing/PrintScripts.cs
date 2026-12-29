using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Converter.Formula;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static partial class PrintScripts
{
    private const string ClockFunction = @"(?:Modification(?:Date|Time)|Current(?:DateTime|Date|Time)|Print(?:Date|Time)|Today|Now)";

    [GeneratedRegex(@"\b" + ClockFunction + @"\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClockToken();

    // A direct numeric comparison in the RDL filter can coerce a database
    // null to zero. SP40 AccSub selects no rows for a missing key <= 10.
    // Guard only a complete, single comparison against a numeric literal.
    [GeneratedRegex(@"\A\s*\{([^{}]+)\}\s*(?:<=|>=|<>|=|<|>)\s*[+-]?[0-9]+(?:\.[0-9]+)?\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex NumericComparison();

    [GeneratedRegex(@"\A\s*(?<basic>Formula\s*=\s*)?IIf\s*\(\s*IsNull\s*\(\s*\{(?<field>[^{}]+)\}\s*\)\s*,\s*" +
        @"(?<fallback>-?[0-9]+(?:\.[0-9]+)?)\s*,\s*\{(?<value>[^{}]+)\}\s*\)\s*;?\s*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GuardedNumber();

    // The converter counts both IIf branches as unconditional reads. Its null check
    // then blanks the fallback and propagates to callers. Express this single-field
    // guard as If so the converter skips the same read as the row interpreter.
    private static void PreserveNullGuard(FormulaField field, FormulaNulls nulls)
    {
        var match = GuardedNumber().Match(field.FormulaText);
        if (!match.Success || match.Groups["basic"].Success != (field.Syntax == FormulaSyntax.Basic)) return;
        string name = match.Groups["field"].Value;
        if (!name.Equals(match.Groups["value"].Value, StringComparison.OrdinalIgnoreCase) ||
            nulls.Fields.GetValueOrDefault(name.ToLowerInvariant()) is not (1 or 2)) return;
        string reference = "{" + name + "}";
        field.FormulaText = $"If IsNull({reference}) Then {match.Groups["fallback"].Value} Else {reference}";
        field.Syntax = FormulaSyntax.Crystal;
    }

    // One with variables stays in Basic syntax, with each statement on a line of its own.
    private static ReportFormula BasicSelection(string text) => BasicFormulas.ForConverter(new(text, true), "Boolean", readsBranches: false);

    internal static string? RecordSelection(ReportLayout layout)
    {
        string? selection = Written(layout.Selections.Record);
        // Some files store the selection as a formula field, which can have Basic syntax.
        if (selection != null && layout.Scripts.Any(s => s is { Kind: "Formula field", Syntax: "Basic" } && s.Text.Trim() == selection.Trim()))
            selection = BasicSelection(selection).Text;
        if (selection == null || layout.Inputs?.Nulls is not { ConvertDatabase: false } nulls) return selection;
        var match = NumericComparison().Match(selection);
        if (!match.Success) return selection;
        string field = match.Groups[1].Value;
        return nulls.Fields.GetValueOrDefault(field.ToLowerInvariant()) is 1 or 2
            ? $"Not IsNull({{{field}}}) And ({selection})" : selection;
    }

    // A selection of nothing but comments selects every record.
    internal static string? Written(string? selection) =>
        selection == null || ConvertedSelection.Operand(selection).Length == 0 ? null : selection;

    // The evaluator supplies both the print's clock and the owning document's saved clock.
    // A condition can reach either one through named formulas and custom functions.
    internal static bool UsesReportClock(ReportFormula source, ReportLayout layout, bool independentOnly = false)
    {
        if (!ClockToken().IsMatch(source.Text) && !layout.Formulas.Values.Any(f => ClockToken().IsMatch(f.Text)) &&
            !layout.Functions.Values.Any(f => ClockToken().IsMatch(f.Text))) return false;
        var checks = PrintGroupSelection.Dependencies(source, layout.Formulas, layout.Functions).ToArray();
        return checks.Any(UsesReportClock) && (!independentOnly || checks.All(check => RecordIndependent(check, layout)));
    }

    private static bool UsesReportClock(FormulaEngine.Check check)
    {
        return check.Identifiers.Any(ClockToken().IsMatch) || check.Calls.Any(ClockToken().IsMatch);
    }

    internal static bool RecordIndependent(ReportFormula formula, ReportLayout layout) =>
        PrintGroupSelection.Dependencies(formula, layout.Formulas, layout.Functions).All(check => RecordIndependent(check, layout));

    private static bool RecordIndependent(FormulaEngine.Check check, ReportLayout layout) =>
        check.Error == null && check.Variables.Count == 0 && !FormulaDependencies.UsesRecord(check) && !FormulaDependencies.UsesPage(check) &&
        !check.Identifiers.Any(t => t is "currentfieldvalue" or "whilereadingrecords" or "whileprintingrecords") &&
        check.References.All(r => r.Name.StartsWith('@') && layout.Formulas.ContainsKey(r.Name[1..]) && !r.After && r.Summary == null);

    // An on-demand subreport prints its caption alone.
    internal static bool Opens(ReportDefinition report, ReportDefinition definition) =>
        PrintData.Descendants(report).Any(s => s.Report == definition && !s.OnDemand);

    // A formula of constants and parameters alone.
    private static bool ReadsNoRecord(ReportFormula formula, ReportLayout layout) =>
        PrintGroupSelection.Dependencies(formula, layout.Formulas, layout.Functions).All(check => !NeedsPrintContext(check) &&
            RecordIndependent(check with { References = check.References.Where(r => !r.Name.StartsWith('?')).ToArray() }, layout));

    /// <summary>Whether a heading can print a formula although the selection keeps no record: one of constants and parameters. WhilePrintingRecords
    /// alone changes no value.</summary>
    /// <param name="answered">The parameters with an answer of their own in the records.</param>
    internal static bool IsHeading(ReportFormula formula, ReportLayout layout, IReadOnlySet<string> answered) => PrintGroupSelection.Dependencies(formula, layout.Formulas, layout.Functions).All(check =>
        RecordIndependent(check with { References = [.. check.References.Where(r => !r.Name.StartsWith('?') || answered.Contains(r.Name))], Identifiers = [.. check.Identifiers.Where(t => t != "whileprintingrecords")] }, layout));

    /// <summary>What comparisons show when no record is selected, such as "No sales" after IsNull, as literals of a formula.</summary>
    internal static Dictionary<string, string> WithoutRecord(IReadOnlyCollection<FormulaField> fields, ReportLayout layout, IEnumerable<string> columns, PrintClock clock,
        IReadOnlyDictionary<string, object?> parameters)
    {
        var literals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (fields.Count == 0) return literals;
        var raw = JsonSerializer.SerializeToElement(columns.Select(name => (Name: name, Value: (object?)null)).Concat(parameters.Select(p => (Name: "?" + p.Key.TrimStart('?'), p.Value)))
            .DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(p => p.Name, p => p.Value));
        var answers = FormulaEngine.EvaluateRows([layout.Inputs?.Bind(raw) ?? raw], layout.Formulas, fields.Select(f => new FormulaEngine.Rule(f.Name, layout.Formulas[f.Name])).ToList(),
            clock, false, parameters: layout.Parameters.Select(p => p.Name).ToArray(), functions: layout.Functions, selections: layout.Selections, inputs: layout.Inputs)[0];
        foreach (var field in fields)
            if (answers[field.Name] is { Error: null } answer && Literal(field, answer.Value) is { } literal) literals.Add(field.Name, literal);
        return literals;
    }

    private static string? Literal(FormulaField field, JsonElement value) => value.ValueKind switch {
        JsonValueKind.True => "True", JsonValueKind.False => "False", JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.String when field.ResultType == "String" => Quote(value.GetString()!),
        _ => null };

    // The converter edits a formula before it reads it, also inside a quoted text. It drops the period after a number, the
    // words End If, and a line that starts as a Basic comment, and reads no formula with CurrentFieldValue. A text in two
    // parts has none of these.
    private static string Quote(string text) => EditedText().Replace("\"" + text.Replace("\"", "\"\"") + "\"", "\" & \"");

    [GeneratedRegex(@"(?<=\d)(?=\.(?![\d\w]))|(?<=\bend)(?=\s+(?:if|select)\b)|(?<=\bformula)(?=\s*=)|(?<=\bcurrent)(?=fieldvalue\b)|(?<=\n)(?=\s*')", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EditedText();

    internal static bool NeedsPrintContext(FormulaEngine.Check check) => check.Variables.Count != 0 || NeedsOtherRecords(check) ||
        check.Identifiers.Any(t => t is "whileprintingrecords" or "whilereadingrecords" or "beforereadingrecords");

    // What one record cannot tell: a summary, a place in the print, or a variable that other formulas share.
    internal static bool NeedsOtherRecords(FormulaEngine.Check check) => check.Variables.Any(v => v.Scope != 2) || FormulaDependencies.UsesRecord(check) ||
        FormulaDependencies.UsesPage(check) || check.References.Any(r => r.After || r.Summary != null || r.Name.StartsWith('#'));

    // Use the row-preview interpreter when Crystal types or record-level scripts affect the result.
    // The print engine supplies values that depend on a page, summary or linked subreport.
    // The formulas of a report that the formula engine evaluates for each record before the print.
    private const string TypedSelection = "RptStudioRecordSelection";

    /// <summary>Whether the formula engine selects the records of the print. It leaves out some that the report engine takes, such as one without the time that is compared.</summary>
    internal static bool CalculatesSelection(ReportDefinition report) => report.RecordSelectionFormula is { } selection &&
        (selection.Contains("{@" + TypedSelection, StringComparison.Ordinal) || selection.Contains("{@" + ReportEngineFormulas.LostSelection, StringComparison.Ordinal));

    internal sealed class RecordFormulaNames() : HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // Those that are here only for a text comparison or a text position.
        internal HashSet<string> Compared { get; } = new(StringComparer.OrdinalIgnoreCase);
        // Those that the report engine would calculate too, with another value.
        internal HashSet<string> Added { get; } = new(StringComparer.OrdinalIgnoreCase);
        // The formula engine finds a division by zero in these. The report engine still prints their value.
        internal HashSet<string> Divided { get; } = new(StringComparer.OrdinalIgnoreCase);
        // The names that the helper formula of the record selection got. A formula of the report can have a similar one.
        internal string? ComparedSelection { get; set; }
        internal string? LostSelection { get; set; }
    }

    internal static Dictionary<ReportDefinition, RecordFormulaNames> Configure(ReportDefinition report, ReportLayout layout, bool savedRows,
        Dictionary<ReportDefinition, HashSet<string>>? linkedRecords = null)
    {
        var needsInterpreter = new Dictionary<ReportDefinition, RecordFormulaNames>();
        var visited = new HashSet<ReportDefinition>();
        Visit(report, layout);
        return needsInterpreter;

        void Visit(ReportDefinition definition, ReportLayout scope)
        {
            if (!visited.Add(definition)) return;
            PrintChartFields.Apply(definition, scope);
            PrintCrossTabFormats.BindFieldTables(definition, scope);
            PrintGroupNames.NoteTimeFormulas(definition, scope);
            definition.RecordSelectionFormula = RecordSelection(scope);
            definition.GroupSelectionFormula = scope.Selections.Group;
            var savedFilter = Written(scope.Scripts.FirstOrDefault(s => s.Kind == "Saved data selection")?.Text);
            if (savedRows && !string.IsNullOrWhiteSpace(savedFilter))
                definition.RecordSelectionFormula = string.IsNullOrWhiteSpace(definition.RecordSelectionFormula)
                    ? savedFilter : $"({ConvertedSelection.Operand(definition.RecordSelectionFormula)}) And ({ConvertedSelection.Operand(savedFilter)})";
            var fields = definition.Fields.OfType<FormulaField>().Where(f => scope.Formulas.ContainsKey(f.Name)).ToArray();
            var scripts = scope.Scripts.Where(s => s.Kind == "Formula field").ToLookup(s => s.Name, StringComparer.OrdinalIgnoreCase);
            // The formula engine evaluates the ones that the converter gets no expression of.
            var unreadable = fields.Where(f => BasicFormulas.Unreadable(scope.Formulas[f.Name], scope, f.Name)).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var authored = new List<(FormulaField Field, string Text)>();
            foreach (var field in fields)
            {
                var formula = scope.Formulas[field.Name];
                var converted = BasicFormulas.ForConverter(new(field.FormulaText, formula.Basic), scope, field.Name);
                if (converted.Text != field.FormulaText) authored.Add((field, field.FormulaText));
                (field.FormulaText, field.Syntax) = (converted.Text, converted.Basic ? FormulaSyntax.Basic : FormulaSyntax.Crystal);
                if (!definition.ConvertDatabaseNulls && !formula.DefaultValuesForNulls && scope.Inputs?.Nulls is { } nulls)
                    PreserveNullGuard(field, nulls);
                if (scripts[field.Name].FirstOrDefault() is { } script)
                {
                    field.ResultType = script.ResultType switch {
                        "Number" => "Float64", "Currency" => "Currency", "Boolean" => "Boolean", "String" => "String",
                        "Date" or "Time" or "DateTime" => "DateTime", _ => field.ResultType };
                    field.DateOnly = script.ResultType == "Date";
                }
            }
            // The report engine reads a selection in Basic syntax itself, where it could not be restated.
            string selection = scope.Scripts.Any(s => s is { Kind: "Formula field", Syntax: "Basic" } && BasicSelection(s.Text) is { Basic: true } kept &&
                kept.Text.Trim() == definition.RecordSelectionFormula?.Trim())
                ? "" : definition.RecordSelectionFormula ?? "";
            bool HasDateLiteral(FormulaField field) => PrintTimeFunctions.HasDateLiteral(scope.Formulas[field.Name].Text, scope.Formulas[field.Name].Basic);
            string Condition(string text) => scope.BasicConditions.Contains(text) ? BasicFormulas.Condition(text) : text;
            var numbers = new WholeNumbers(scope);
            string? Called(string text) => new ReportFormula(text, scope.BasicConditions.Contains(text)) is var condition &&
                (!ReportEngineFormulas.Knows(condition, numbers) || ReportEngineFormulas.LosesARead(condition) || ReportEngineFormulas.Lacks(condition) ||
                 text.Contains('&') && FormulaEngine.CheckFormulas([condition], scope.Inputs?.Types, scope.Functions)[0].JoinedNumber)
                ? PrintEngineCalls.Write(condition, "Boolean", scope) : null;
            bool ConvertsNulls(FormulaField field) => !definition.ConvertDatabaseNulls && scope.Formulas[field.Name].DefaultValuesForNulls;
            // The converter gets the value of a Basic formula in Crystal syntax. Which engine calculates it depends on the author's words.
            string Source(FormulaField field) => scope.Formulas[field.Name] is { Basic: true } formula ? FormulaCalls.WithoutComments(formula.Text, basic: true) : field.FormulaText;
            var sources = fields.Select(Source).Append(selection).ToArray();
            bool checkScripts = scope.Functions.Count != 0 || scope.Inputs?.Prompts.Values.Any(p => p.NeedsInterpreter) == true || fields.Any(f => ConvertsNulls(f) || f.ResultType == "Currency") ||
                sources.Any(text => InterpreterToken().Matches(text).Any(m => m.Groups[1].Success)) || fields.Any(HasDateLiteral) || PrintTimeFunctions.HasDateLiteral(selection, false);
            bool checkNumberText = sources.Any(text => text.Contains('&'));
            bool checkOperations = sources.Any(MayNeedOperations);
            // The formulas that the report engine is not known to calculate as Crystal does.
            var guards = new PrintNullGuards(definition);
            var unknown = fields.Where(f => !ReportEngineFormulas.Knows(scope.Formulas[f.Name], numbers) || ReportEngineFormulas.LosesARead(scope.Formulas[f.Name]) ||
                f.Syntax != FormulaSyntax.Basic && guards.NeedsBothForms(ReportEngineFormulas.Write(f.FormulaText, scope.Inputs))).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // The report engine keeps a formula that asks for a date. One that reads it gets a call, and the answer of the report engine.
            bool ReadsADate(ReportFormula formula, HashSet<string> seen) => ReportEngineFormulas.AsksForADate(formula) && ReportEngineFormulas.Compiles(formula) ||
                FormulaCalls.Fields(formula.Text, formula.Basic).Any(f => f.StartsWith('@') && seen.Add(f) && scope.Formulas.TryGetValue(f[1..], out var read) && ReadsADate(read, seen));
            bool knownSelection = ReportEngineFormulas.KnowsSelection(selection, numbers);
            // The formula engine has the types and the nulls of the author's text. It applies the selections that the report engine
            // would lose as they are written, also where that has a value now.
            bool applied = string.IsNullOrWhiteSpace(selection) || !ConvertedSelection.Lost(definition, selection, asWritten: false);
            bool lost = !string.IsNullOrWhiteSpace(selection) && (!applied || LostAsWritten()) && !PrintLateSelections.IsLate(scope, selection);
            bool LostAsWritten()
            {
                var converted = authored.Select(a => (a.Field, a.Field.FormulaText, a.Field.Syntax)).ToArray();
                foreach (var (field, text) in authored) (field.FormulaText, field.Syntax) = (text, FormulaSyntax.Basic);
                try { return ConvertedSelection.Lost(definition, selection); }
                finally { foreach (var (field, text, syntax) in converted) (field.FormulaText, field.Syntax) = (text, syntax); }
            }
            bool Opened(ReportDefinition part) => part == report || Opens(report, part);
            // Steps with local variables need no other record, and a selection always runs while the records are read.
            bool ForOneRecord(FormulaEngine.Check check) => !NeedsChildParameter(check) && !NeedsPrintContext(check with { Variables = check.Variables.Where(v => v.Scope != 2).ToArray(),
                Identifiers = check.Identifiers.Where(t => t is not ("whilereadingrecords" or "beforereadingrecords")).ToArray() });
            bool NeedsChildParameter(FormulaEngine.Check check) => definition != report && check.References.Any(r => r.Name.StartsWith('?'));

            // WhilePrintingRecords alone changes no value: the formula reads the record that it stands beside. The print has the clock, and a formula
            // that the report engine does not know, or one with the text of a number, has its call there. A test for a date stays with the report engine.
            bool IsForItsRecord(FormulaEngine.Check check) => !UsesReportClock(check) && check.Identifiers.Contains("whileprintingrecords") &&
                !NeedsPrintContext(check with { Identifiers = check.Identifiers.Where(t => t != "whileprintingrecords").ToArray() });

            bool NeedsRecordInterpreter(FormulaEngine.Check check, bool convertNulls = false, bool currencyResult = false) =>
                NeedsTextRule(check) || NeedsCrystalTypes(check, convertNulls, currencyResult);
            bool NeedsCrystalTypes(FormulaEngine.Check check, bool convertNulls = false, bool currencyResult = false)
            {
                // Check the individual expression when only a subscript or typed concatenation enabled parsing.
                if (!checkScripts) return check.ArrayOperation || check.NumericText;
                if (check.References.Any(r => r.Name.StartsWith('?') && scope.Inputs?.Prompts.GetValueOrDefault(r.Name[1..])?.NeedsInterpreter == true)) return true;
                if (FormulaDependencies.UsesSelectionText(check) || UsesReportClock(check) ||
                    check.Identifiers.Any(t => t is "for" or "while" or "do" or "select") || check.Calls.Any(scope.Functions.ContainsKey)) return true;
                return currencyResult || check.Calls.Contains("ccur") || check.Identifiers.Any(t => t is "currency" or "currencyvar") ||
                    check.References.Any(r => r.Name.StartsWith('@') ? scope.Formulas.GetValueOrDefault(r.Name[1..])?.ResultKind == 2
                        : scope.Inputs?.Nulls?.Fields.GetValueOrDefault(r.Name.ToLowerInvariant()) == 2) ||
                    check.NumericText || check.ArrayOperation || convertNulls || check.Calls.Any(PrintParameters.IsBoundFunction) ||
                    // The report engine has no TimeSerial: "Function TimeSerial is not known" printed in its place.
                    check.Calls.Any(t => t is "date" or "time" or "datetime" or "cdate" or "ctime" or "cdatetime" or "datevalue" or "timevalue" or "datetimevalue" or "timeserial");
            }
            if (checkScripts || checkNumberText || checkOperations || lost || unknown.Count + unreadable.Count > 0 || !knownSelection || fields.Any(f => scope.Formulas[f.Name].Basic && BasicSubscript().Matches(Source(f)).Any(m => m.Groups[1].Success)))
            {
                var checks = FormulaEngine.CheckFormulas(fields.Select(f => scope.Formulas[f.Name]).ToArray(), scope.Inputs?.Types, scope.Functions);
                var callers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var interpret = new RecordFormulaNames();
                var divided = interpret.Divided;
                var crystalTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var printOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var whileReading = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var interpretAfterRead = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var childParameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var printText = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var timed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // The formula engine gets these only because the report engine is not known to calculate them alike.
                var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < fields.Length; i++)
                {
                    // A joined number needs the formula engine's default places. Its extra column, like
                    // other expressions the report engine handles differently, takes no input cell.
                    if (checks[i].JoinedNumber) unknown.Add(fields[i].Name);
                    if (NeedsChildParameter(checks[i])) childParameters.Add(fields[i].Name);
                    if (checks[i].NumericText || UsesReportClock(checks[i]) ||
                        checks[i].Calls.Any(name => scope.Functions.TryGetValue(name, out var function) && UsesReportClock(function, scope)))
                        interpretAfterRead.Add(fields[i].Name);
                    if (checks[i].Identifiers.Contains("whilereadingrecords")) whileReading.Add(fields[i].Name);
                    else if (NeedsPrintContext(checks[i]) && (unknown.Contains(fields[i].Name) || checks[i].NumericText || !IsForItsRecord(checks[i]) ||
                        ReadsADate(scope.Formulas[fields[i].Name], new(StringComparer.OrdinalIgnoreCase)))) printOnly.Add(fields[i].Name);
                    else if (NeedsRecordInterpreter(checks[i], ConvertsNulls(fields[i]) || HasDateLiteral(fields[i]), fields[i].ResultType == "Currency") || unreadable.Contains(fields[i].Name) && checks[i].Error == null)
                        interpret.Add(fields[i].Name);
                    else if (unknown.Contains(fields[i].Name)) added.Add(fields[i].Name);
                    // Localize ToText on numbers without changing the currency format of
                    // the report engine. A conversion such as CCur(ToText(n)) still formats n.
                    if (checks[i].FormatsNumber || checks[i].NumericText && FormulaCulture.Current?.Decimal == null ||
                        checks[i].ArrayOperation || ConvertsNulls(fields[i])) printText.Add(fields[i].Name);
                    if (checks[i].Identifiers.Contains("whilereadingrecords")) timed.Add(fields[i].Name);
                    if (checks[i] is { Error: null, ZeroDivisor: true }) divided.Add(fields[i].Name);
                    // The formula engine knows what a date literal is, as it does for the function that makes the same value.
                    if (NeedsCrystalTypes(checks[i], ConvertsNulls(fields[i]) || HasDateLiteral(fields[i]), fields[i].ResultType == "Currency") || unreadable.Contains(fields[i].Name)) crystalTypes.Add(fields[i].Name);
                    foreach (var reference in checks[i].References.Where(r => r.Name.StartsWith('@')))
                    {
                        if (!callers.TryGetValue(reference.Name[1..], out var names)) callers.Add(reference.Name[1..], names = []);
                        names.Add(fields[i].Name);
                    }
                }
                // A caller needs every callee's context. Linked parameters are bound for each child invocation.
                IncludeCallers(interpret);
                IncludeCallers(added);
                added.RemoveWhere(name => scope.Formulas.TryGetValue(name, out var formula) && ReadsADate(formula, new(StringComparer.OrdinalIgnoreCase)));
                added.ExceptWith(interpret);
                interpret.UnionWith(added);
                IncludeCallers(crystalTypes);
                IncludeCallers(divided);
                IncludeCallers(printOnly);
                interpret.ExceptWith(printOnly);
                // Retrieval writes these values to the current row before ordinary formula projection.
                // Numeric text and saved-clock expressions can read those columns with the interpreter.
                interpret.ExceptWith(whileReading);
                if (whileReading.Count > 0)
                {
                    IncludeCallers(whileReading);
                    IncludeCallers(interpretAfterRead);
                    interpret.RemoveWhere(name => whileReading.Contains(name) && !interpretAfterRead.Contains(name));
                    // A parameterized child fills its read-time columns for each placement.
                    if (ReadTimeFormulas.ReadsPerChildInvocation(report, definition))
                        childParameters.UnionWith(whileReading);
                }
                IncludeCallers(childParameters);
                // A column of the read pass changes every formula that shares one with it. A comparison alone does not need that:
                // it stays with the report engine.
                var bound = interpret.Where(name => childParameters.Contains(name) && crystalTypes.Contains(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (bound.Count > 0) linkedRecords?.Add(definition, bound);
                interpret.ExceptWith(childParameters);
                foreach (var context in new[] { interpret, printOnly, whileReading, childParameters }) divided.ExceptWith(context);
                // A formula that nothing prints or reads needs no column of its own.
                var read = Roots(definition, scope, selection);
                foreach (var (name, users) in callers)
                    if (users.Any(user => !interpret.Contains(user))) read.Add(name);
                interpret.Compared.UnionWith(interpret.Where(name => !crystalTypes.Contains(name)));
                interpret.ExceptWith(interpret.Where(name => (interpret.Compared.Contains(name) || unreadable.Contains(name)) && !read.Contains(name)).ToArray());
                interpret.Compared.IntersectWith(interpret);
                interpret.Added.UnionWith(interpret.Where(added.Contains));
                divided.IntersectWith(read);

                void IncludeCallers(HashSet<string> names)
                {
                    var pending = new Queue<string>(names);
                    while (pending.TryDequeue(out var name))
                        if (callers.TryGetValue(name, out var references))
                            foreach (string caller in references)
                                if (names.Add(caller)) pending.Enqueue(caller);
                }
                if (selection.Length != 0)
                {
                    var filter = FormulaEngine.CheckFormulas([new(selection)], scope.Inputs?.Types, scope.Functions)[0];
                    string? link = null;
                    if (NeedsChildParameter(filter) && PrintSubreportParameters.SeparateLink(selection,
                        PrintData.Descendants(report).Where(s => s.Report == definition).SelectMany(s => s.Links.Keys)) is { } parts)
                    {
                        link = parts.Link;
                        selection = parts.Other;
                        filter = FormulaEngine.CheckFormulas([new(selection)], scope.Inputs?.Types, scope.Functions)[0];
                    }
                    var references = filter.References.Where(r => r.Name.StartsWith('@')).Select(r => r.Name[1..]).ToArray();
                    // A null field ends the formula, also in {field} <> "text". The report engine's filter keeps that record.
                    bool interpreted = NeedsRecordInterpreter(filter) || filter is { Error: null, ExcludedText: true } || references.Any(name => interpret.Contains(name) && !added.Contains(name)) ||
                        // Only the main report's own filter can be checked beside the report engine. An error in an
                        // on-demand subreport waits until someone opens it.
                        definition != report && Opened(definition) && (filter is { Error: null, ZeroDivisor: true } || references.Any(divided.Contains));
                    // An inline comparison must join numbers as a formula field does, including a parent link key.
                    if (filter.JoinedNumber) knownSelection = false;
                    if (lost && Opened(definition) && PrintGroupSelection.Dependencies(new(selection), scope.Formulas, scope.Functions).All(ForOneRecord) ||
                        !NeedsPrintContext(filter) && !NeedsChildParameter(filter) && !references.Any(n => printOnly.Contains(n) || whileReading.Contains(n) || childParameters.Contains(n)) &&
                        (interpreted || (!knownSelection || references.Any(added.Contains)) && !ReadsADate(new(selection), new(StringComparer.OrdinalIgnoreCase))))
                    {
                        // The read pass must select the same records before it fills
                        // WhileReadingRecords columns. A plain comparison would
                        // let that pass join numbers with the report engine.
                        bool typed = filter.JoinedNumber || NeedsCrystalTypes(filter) || references.Any(crystalTypes.Contains);
                        string name = typed ? TypedSelection
                            : lost ? ReportEngineFormulas.LostSelection : ReportEngineFormulas.ComparedSelection;
                        while (definition.Fields.Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) name += "_";
                        // The formula engine stops at a null. In one part of an Or that loses no record.
                        definition.Fields.Add(new FormulaField { Name = name, FormulaText = new PrintNullGuards(definition).Selection(selection, asks: true)!, ResultType = "Boolean" });
                        string helper = "{@" + name + "}";
                        definition.RecordSelectionFormula = link == null ? helper : ReportEngineFormulas.Write(link, scope.Inputs) + " And " + helper;
                        interpret.Add(name);
                        if (!lost && !interpreted) interpret.Added.Add(name);
                        if (!typed)
                        {
                            interpret.Compared.Add(name);
                            // Without an answer to a parameter, a lost selection lets every record through.
                            if (lost) interpret.LostSelection = name;
                            if (applied || !lost) interpret.ComparedSelection = name;
                        }
                    }
                    else
                    {
                        if (definition == report && !NeedsPrintContext(filter) && (filter is { Error: null, ZeroDivisor: true } || references.Any(divided.Contains)))
                        {
                            string name = ReportEngineFormulas.DividedSelection;
                            while (definition.Fields.Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) name += "_";
                            definition.Fields.Add(new FormulaField { Name = name, FormulaText = selection, ResultType = "Boolean" });
                            divided.Add(name);
                        }
                        // The report engine tests the link first, so it makes no call for the records of the other parents.
                        string? call = !knownSelection ? PrintEngineCalls.Write(new(new PrintNullGuards(definition).Selection(selection, asks: true)!), "Boolean", scope, selects: true) : null;
                        definition.RecordSelectionFormula = call == null ? ReportEngineFormulas.Write(definition.RecordSelectionFormula!, scope.Inputs)
                            : link == null ? call : ReportEngineFormulas.Write(link, scope.Inputs) + " And " + call;
                    }
                }
                // The report engine also gets the text of an interpreted formula, where there is no record or none has a value. That is the
                // author's text, unless the converter lacks a word of it or the formula engine does.
                foreach (var (field, check) in fields.Zip(checks))
                    if (!interpret.Contains(field.Name) && !bound.Contains(field.Name) && !timed.Contains(field.Name) &&
                        (unknown.Contains(field.Name) || printText.Contains(field.Name) || unreadable.Contains(field.Name)) &&
                        PrintEngineCalls.Write(scope.Formulas[field.Name], field.ResultType, scope, definition.ConvertOtherNulls) is { } call)
                        (field.FormulaText, field.Syntax) = (PrintEngineCalls.KeepBreaks(call, field.FormulaText), FormulaSyntax.Crystal);
                    else if (definition != report && check.Error == null && unknown.Contains(field.Name) && check.Variables.Any(v => v.Scope != 2) && !ReportEngineFormulas.Compiles(scope.Formulas[field.Name]))
                        (field.FormulaText, field.Syntax) = (PrintEngineCalls.Wait(field.Name, scope.Formulas[field.Name], check, field.ResultType), FormulaSyntax.Crystal);
                    else if (!interpret.Contains(field.Name) && !bound.Contains(field.Name) || check.Error != null || ReportEngineFormulas.Lacks(scope.Formulas[field.Name]) ||
                        ReportEngineFormulas.CalculatesWithDates(scope.Formulas[field.Name], scope.Inputs))
                    {
                        bool basic = field.Syntax == FormulaSyntax.Basic;
                        string text = check.NumericText ? ReportEngineFormulas.RoundedTexts(field.FormulaText, basic) : field.FormulaText;
                        if (ConvertsNulls(field) && check.Error == null) text = ReportEngineFormulas.WithZeros(text, basic, scope.Inputs);
                        field.FormulaText = basic ? ReportEngineFormulas.WriteBasic(text, scope.Inputs) : ReportEngineFormulas.Write(text, scope.Inputs);
                    }
                if (interpret.Count + divided.Count > 0) needsInterpreter.Add(definition, interpret);
            }
            // Nothing else to decide, but the report engine cannot calculate with dates and times as they are written.
            else foreach (var field in fields.Where(f => f.Syntax != FormulaSyntax.Basic)) field.FormulaText = ReportEngineFormulas.Write(field.FormulaText, scope.Inputs);
            foreach (var obj in definition.Sections.SelectMany(s => s.Objects).Where(o => o.SuppressFormula != null))
                obj.SuppressFormula = Called(obj.SuppressFormula!) ?? ReportEngineFormulas.Write(Condition(obj.SuppressFormula!), scope.Inputs);
            for (int i = 0; i < definition.Sections.Count; i++)
                if (definition.Sections[i].SuppressFormula is { } condition && (Called(condition) ?? Condition(condition)) is var restated && restated != condition)
                    PrintConditionalFormats.ReplaceSection(definition, i, definition.Sections[i].Suppress, restated, definition.Sections[i].BackColorFormula);
            foreach (var sub in definition.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
                if (sub.Report != null && scope.Subreports.FirstOrDefault(s => s.Id.Split('/')[^1] ==
                    sub.SubdocumentIndex.ToString(CultureInfo.InvariantCulture)) is { } child) Visit(sub.Report, child.Layout);
        }
    }

    // The report engine orders text by the machine's culture, heeds case and trailing spaces in some forms and drops
    // others. It also prints the infinity sign for a division by zero and loses rows after an invalid text position.
    internal static bool NeedsTextRule(FormulaEngine.Check check) =>
        check.Error == null && (check.TextComparison || check.ComputedPosition ||
            // The report engine takes the upper case of a field in the computer's language. In Turkish, that of i is not I.
            check.LiteralEquality && CultureInfo.CurrentCulture.TextInfo.ToUpper('i') != 'I');

    /// <summary>The formulas that the print of a report reads, directly or through another one.</summary>
    internal static HashSet<string> Used(ReportDefinition definition, ReportLayout scope)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(Roots(definition, scope, ""));
        while (pending.TryPop(out var name))
            if (scope.Formulas.TryGetValue(name, out var formula) && used.Add(name))
                foreach (string field in FormulaCalls.Fields(formula.Text, formula.Basic))
                    if (field.StartsWith('@')) pending.Push(field[1..]);
        return used;
    }

    // The formulas that the report shows, groups, sorts, selects or formats by. The others matter only to a formula.
    private static HashSet<string> Roots(ReportDefinition definition, ReportLayout scope, string selection)
    {
        var objects = definition.Sections.SelectMany(s => s.Objects).ToArray();
        var designs = scope.Sections.SelectMany(s => s.Objects).ToArray();
        var totals = scope.RunningTotalDefinitions;
        var bindings = objects.OfType<FieldObject>().Select(o => o.FieldName)
            .Concat(objects.OfType<CrossTabObject>().SelectMany(g => g.RowGroupFields.Concat(g.ColumnGroupFields).Concat(g.Cells.Select(c => c.FieldName))))
            .Concat(objects.OfType<SubreportObject>().SelectMany(s => s.Links.Values.Append(s.OnDemand ? s.OnDemandCaptionFormula ?? "" : "")))
            .Concat(designs.Where(o => o.SubreportFormat?.OnDemand == true).Select(o => o.PreviewTabCaptionField ?? "")).Concat(objects.OfType<ImageObject>().Select(o => o.FieldName))
            .Concat(objects.OfType<ChartObject>().SelectMany(c => c.CategoryFields.Append(c.SeriesField)))
            .Concat(definition.Groups.SelectMany(g => new[] { g.FieldName, g.TopN?.FieldName ?? "" })).Concat(definition.SortFields.Select(s => s.FieldName))
            .Concat(designs.SelectMany(o => o.Chart?.FormulaInputs ?? []))
            .Concat(totals.SelectMany(t => new[] { t.Summarized, t.Secondary, t.Evaluate.Field, t.Reset.Field }).OfType<string>());
        var texts = objects.OfType<TextObject>().Select(o => o.Text);
        var formulas = scope.Sections.SelectMany(s => s.StoredFormatRules ?? []).Concat(designs.SelectMany(o => o.StoredFormatRules ?? [])).Select(r => r.Expression)
            .Concat(designs.Select(o => o.StoredSuppression)).Concat(totals.SelectMany(t => new[] { t.Evaluate.Formula, t.Reset.Formula })).OfType<ReportFormula>()
            .Concat(objects.Select(o => o.SuppressFormula).Concat(definition.Groups.Select(g => g.SortOrderFormula)).OfType<string>().Select(text => new ReportFormula(text, scope.BasicConditions.Contains(text))))
            .Append(new(selection)).Append(new(definition.RecordSelectionFormula ?? "")).Append(new(definition.GroupSelectionFormula ?? ""));
        return bindings.Concat(InText(definition, scope).Select(f => f.Name)).Concat(texts.SelectMany(text => FormulaReference().Matches(text).Select(m => m.Groups[1].Value)))
            .Concat(formulas.SelectMany(f => FormulaCalls.Fields(f.Text, f.Basic)))
            .Where(name => name.StartsWith('@')).Select(name => name[1..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The formulas that the text objects show as "@Name", themselves or as a total ({Sum of @Name}).</summary>
    internal static IEnumerable<(string Name, bool Total)> InText(ReportDefinition report, ReportLayout layout)
    {
        // Only a text without fields of its own has the names in its words. Two texts can have one name and place.
        var designs = layout.Sections.SelectMany(s => s.Objects).ToLookup(o => (o.Name, o.Bounds), o => o.TextElements);
        return report.Sections.SelectMany(s => s.Objects).OfType<TextObject>().SelectMany(o => designs[(o.Name, o.Bounds)].DefaultIfEmpty()
                .SelectMany(elements => elements == null ? [o.Text] : elements.Where(e => e.IsField).Select(e => e.Text)))
            .SelectMany(text => ShownFormula().Matches(text)).Select(m => (m.Groups[2].Value, m.Groups[1].Success));
    }

    // The converter's names for a total in a text.
    [GeneratedRegex("""\{\s*(?:(Sum|Count|DistinctCount|Distinct Count|Average|Avg|Maximum|Max|Minimum|Min) of )?\s*(@[^}]*?)\s*\}""", RegexOptions.CultureInvariant)]
    private static partial Regex ShownFormula();

    [GeneratedRegex("""\{(@[^}]*)\}""", RegexOptions.CultureInvariant)]
    private static partial Regex FormulaReference();

    // A comment in Basic syntax begins with the mark that begins a text in Crystal syntax.
    internal static bool MayNeedOperations(ReportFormula formula) => MayNeedOperations(formula.Basic ? FormulaCalls.WithoutComments(formula.Text, basic: true) : formula.Text);

    internal static bool MayNeedOperations(string source) => OperationToken().Matches(source).Any(m => m.Groups[1].Success);

    internal static IEnumerable<int> PercentSigns(string source) =>
        OperationToken().Matches(source).Where(m => m.Groups[1].Value == "%").Select(m => m.Index);

    // Skip quoted literals, comments and field references, as for the scripts below.
    [GeneratedRegex("""//[^\r\n]*|"(?:""|[^"])*"|'(?:''|[^'])*'|\{[^}]*\}|([=<>/\\%]|\b(?:in|startswith|mod|like|select|mid|left|right|instr|instrrev|strcmp)\b)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OperationToken();

    // Skip quoted literals, comments and field references before starting a WASM parser for print.
    [GeneratedRegex("""//[^\r\n]*|"(?:""|[^"])*"|'(?:''|[^'])*'|\{[^}]*\}|(\[|\b(?:dim|redim|array|for|while|do|select|recordselection|groupselection|""" + ClockFunction + """|currencyvar|currency|(?:(?:has|includes)(?:lower|upper)bound|ccur|totext|cstr|c?date(?:time)?|c?time|date(?:time)?value|timevalue|timeserial)(?=\s*\())\b)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InterpreterToken();

    // Dim'd array/string names are already caught by InterpreterToken. A field, literal or returned
    // value can also be subscripted directly in Basic. Ordinary function arguments do not trigger it.
    [GeneratedRegex("""'[^\r\n]*|\bRem\b[^\r\n]*|(?:\{[^}]*\}|"(?:""|[^"])*"|\))(\s*\()?""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BasicSubscript();

    internal static void FoldConstants(ReportDefinition report, ReportLayout layout, HashSet<string> names, PrintClock clock,
        IReadOnlyDictionary<string, object?> parameters, Dictionary<FieldObject, string> civilText, bool independentOnly = false, Dictionary<FieldObject, string>? errors = null, IReadOnlySet<string>? compared = null, string subreport = "", IReadOnlySet<string>? headings = null)
    {
        if (names.Count == 0) return;
        var fields = report.Fields.OfType<FormulaField>().Where(f => names.Contains(f.Name)).ToArray();
        if (independentOnly)
        {
            // A constant of this print has a value without a record too, as the clock has.
            bool hasClock = layout.Formulas.Values.Concat(layout.Functions.Values)
                .Any(f => ClockToken().IsMatch(f.Text));
            fields = fields.Where(field =>
            {
                if (layout.ConstantFormulas.ContainsKey(field.Name) || compared?.Contains(field.Name) == true && ReadsNoRecord(layout.Formulas[field.Name], layout) ||
                    headings?.Contains(field.Name) == true) return true;
                var formula = layout.Formulas[field.Name];
                bool selection = FormulaDependencies.MayUseSelectionText(formula.Text);
                if (!selection && !hasClock) return false;
                var checks = PrintGroupSelection.Dependencies(formula, layout.Formulas, layout.Functions).ToArray();
                return (checks.Any(UsesReportClock) || selection && checks.Any(FormulaDependencies.UsesSelectionText)) &&
                    checks.All(check => RecordIndependent(check, layout));
            }).ToArray();
        }
        if (fields.Length == 0) return;
        var raw = JsonSerializer.SerializeToElement(parameters.ToDictionary(p => "?" + p.Key.TrimStart('?'), p => p.Value));
        var row = layout.Inputs?.Bind(raw) ?? raw;
        var rules = fields.Select(f => new FormulaEngine.Rule(f.Name, layout.Formulas[f.Name])).ToList();
        var answers = FormulaEngine.EvaluateRows([row], layout.Formulas, rules, clock, false, parameters: layout.Parameters.Select(p => p.Name).ToArray(),
            functions: layout.Functions, selections: layout.Selections, inputs: layout.Inputs)[0];
        foreach (var field in fields)
        {
            var answer = answers[field.Name];
            if (answer.Error != null)
            {
                if (errors != null && answer.NativeError)
                {
                    string diagnostic = Quote($"{subreport}@{field.Name}: {answer.Error}");
                    foreach (var site in report.Sections.SelectMany(s => s.Objects).OfType<FieldObject>()
                        .Where(o => o.FieldName.Equals("@" + field.Name, StringComparison.OrdinalIgnoreCase)))
                        errors[site] = diagnostic;
                }
                continue;
            }
            string? literal = answer.Iso is { } iso && field.ResultType == "DateTime"
                ? TemporalLiteral(field, iso, answer.Value.GetString()!)
                : Literal(field, answer.Value);
            if (literal == null) continue;
            field.FormulaText = PrintEngineCalls.KeepBreaks(literal, field.FormulaText);
            field.Syntax = FormulaSyntax.Crystal;
            if (independentOnly) names.Remove(field.Name);
        }

        string TemporalLiteral(FormulaField field, string iso, string display)
        {
            bool representable = DateTime.TryParseExact(iso, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _);
            string binding = "@" + field.Name;
            foreach (var band in layout.Sections)
            {
                var sites = band.Objects.Where(o => o.TemporalFormat != null && binding.Equals(o.Binding, StringComparison.OrdinalIgnoreCase))
                    .ToLookup(o => (o.Name, o.Bounds));
                foreach (var site in report.Sections[band.FileIndex].Objects.OfType<FieldObject>()
                    .Where(o => binding.Equals(o.FieldName, StringComparison.OrdinalIgnoreCase)))
                {
                    string? pattern = sites[(site.Name, site.Bounds)].Select(o => o.TemporalFormat).FirstOrDefault();
                    if (pattern == null) continue;
                    if (representable) site.Format = site.Format with { FormatString = pattern };
                    else
                    {
                        // RDL cannot represent BC dates or a Julian leap day. Ask Crystal's evaluator
                        // to format the original value at this placement, preserving its callers' result.
                        var formatted = new FormulaEngine.Rule(field.Name, new("ToText({" + binding + "}, " + Quote(pattern) + ")"));
                        var value = FormulaEngine.EvaluateRows([row], layout.Formulas, [formatted], clock, false,
                            functions: layout.Functions, selections: layout.Selections, inputs: layout.Inputs)[0][field.Name];
                        civilText[site] = value.Error == null && value.Value.ValueKind == JsonValueKind.String ? value.Value.GetString()! : display;
                    }
                }
            }
            return representable ? "CDate(" + Quote(iso) + ")" : Quote(display);
        }
    }
}
