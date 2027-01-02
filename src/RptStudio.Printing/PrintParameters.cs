using System.Globalization;
using System.Text.Json;
using Irony.Parsing;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Converter.Formula;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class PrintParameters
{
    internal static void MarkPlaced(ReportDefinition report, ReportLayout layout, IReadOnlyDictionary<string, object?> parameters,
        ref PrintConditionalFormats.Plan? formats)
    {
        foreach (var band in layout.Sections)
            foreach (var obj in band.Objects)
                if (obj.PlacedParameter is { } placed && parameters.TryGetValue(placed.Prompt.Name, out var selection) &&
                    report.Sections[band.FileIndex].Objects.ElementAtOrDefault(placed.ModelIndex) is FieldObject site &&
                    site.Bounds == obj.Bounds && site.FieldName.Equals("?" + placed.Prompt.Name, StringComparison.OrdinalIgnoreCase))
                    (formats ??= new()).Target(site).LiteralText = placed.Text(selection is JsonElement value ? value : default);
    }

    internal static IEnumerable<ReportFormula> Uses(ReportDefinition report, ReportLayout layout)
    {
        var objects = layout.Sections.SelectMany(s => s.Objects);
        var names = objects.Select(o => o.Binding).Concat(report.Groups.Select(g => g.FieldName)).Concat(report.SortFields.Select(s => s.FieldName))
            .Concat(report.Sections.SelectMany(s => s.Objects).OfType<CrossTabObject>().SelectMany(g =>
                g.RowGroupFields.Concat(g.ColumnGroupFields).Concat(g.Cells.Select(c => c.FieldName))));
        foreach (string name in names.OfType<string>().Where(n => n.StartsWith('@') || n.StartsWith('?')).Distinct(StringComparer.OrdinalIgnoreCase))
            yield return new("{" + name + "}");
        foreach (var element in objects.SelectMany(o => o.TextElements ?? []))
        {
            if (element.IsField) yield return new(element.Text);
            foreach (var rule in element.FontRules) yield return rule.Expression;
        }
        foreach (var rule in objects.SelectMany(o => o.AppliedFormatRules).Concat(layout.Sections.SelectMany(s => s.StoredFormatRules ?? [])))
            yield return rule.Expression;
        foreach (var details in layout.Groups.Select(g => g.OrderDetails).OfType<GroupOrderDetails>())
        {
            if (details.Formula != null) yield return new(details.Formula, details.Syntax == "Basic");
            foreach (string condition in details.Conditions ?? []) yield return new(condition);
        }
        yield return new(layout.Selections.Record);
        yield return new(layout.Selections.Group);
    }

    internal static IReadOnlyList<RangePrompt> Apply(ReportDefinition report, RuntimeOverrides overrides,
        Dictionary<string, List<ParameterInterval>> ranges, JsonElement data, JsonElement edits = default,
        PrintScripts.RecordFormulaNames? interpreted = null, IReadOnlyDictionary<string, ReportFormula>? functions = null,
        IReadOnlyDictionary<string, NativeParameterPrompt>? prompts = null, ReportLayout? layout = null)
    {
        var fields = report.Fields.OfType<ParameterField>().ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("parameters", out var parameters)) Read(parameters);
        if (edits.ValueKind != JsonValueKind.Undefined) Read(edits);
        if (layout != null)
            ReportEngineFormulas.RestoreUnanswered(report, layout, interpreted, field => ranges.ContainsKey(field.Name) ||
                overrides.Parameters.GetValueOrDefault(field.Name) != null || prompts?.GetValueOrDefault(field.Name)?.Optional == true);
        RewriteOptionalParameters(report, overrides, ranges, recurseSubreports: false);
        if (ranges.Count == 0) return [];
        foreach (var (name, intervals) in ranges)
        {
            var field = fields[name];
            var values = intervals.Select(interval => interval.FormulaValue(field)).ToArray();
            overrides.Parameters[name] = values.Length == 1 && !field.AllowMultipleValues && prompts?.GetValueOrDefault(name)?.Multiple != true ? values[0] : values;
        }
        string BindRanges(string source) => Rewrite(source, fields, ranges, functions: functions);
        if (!string.IsNullOrWhiteSpace(report.GroupSelectionFormula))
            report.GroupSelectionFormula = BindRanges(report.GroupSelectionFormula);
        foreach (var formula in report.Fields.OfType<FormulaField>().Where(f => f.Syntax == FormulaSyntax.Crystal && interpreted?.Contains(f.Name) != true))
            formula.FormulaText = BindRanges(formula.FormulaText);
        foreach (var obj in report.Sections.SelectMany(s => s.Objects).Where(o => o.SuppressFormula != null))
            obj.SuppressFormula = BindRanges(obj.SuppressFormula!);
        for (int i = 0; i < report.Sections.Count; i++)
        {
            var section = report.Sections[i];
            string? suppress = section.SuppressFormula != null ? BindRanges(section.SuppressFormula) : null;
            string? backColor = section.BackColorFormula != null ? BindRanges(section.BackColorFormula) : null;
            if (suppress == section.SuppressFormula && backColor == section.BackColorFormula) continue;
            var replacement = new Section
            {
                Type = section.Type, GroupLevel = section.GroupLevel, HeightTwips = section.HeightTwips,
                Suppress = section.Suppress, SuppressFormula = suppress, SuppressBlank = section.SuppressBlank,
                NewPageBefore = section.NewPageBefore, NewPageBeforeFormula = section.NewPageBeforeFormula,
                NewPageAfter = section.NewPageAfter, NewPageAfterFormula = section.NewPageAfterFormula,
                NewPageAfterRecords = section.NewPageAfterRecords, NewPageAfterRecordsFormula = section.NewPageAfterRecordsFormula,
                ResetPageNumber = section.ResetPageNumber, PrintAtBottomOfPage = section.PrintAtBottomOfPage,
                Underlay = section.Underlay, KeepTogether = section.KeepTogether, RepeatGroupHeader = section.RepeatGroupHeader,
                BackColor = section.BackColor, BackColorFormula = backColor
            };
            foreach (var obj in section.Objects) replacement.Objects.Add(obj);
            report.Sections[i] = replacement;
            foreach (var shape in report.Sections.SelectMany(s => s.Objects).OfType<ShapeObject>())
                if (ReferenceEquals(shape.EndSection, section)) shape.EndSection = replacement;
        }
        if (!string.IsNullOrWhiteSpace(report.RecordSelectionFormula))
            report.RecordSelectionFormula = Rewrite(report.RecordSelectionFormula, fields, ranges, name =>
            {
                if (fields.TryGetValue(name, out var field) && !ranges.ContainsKey(field.Name) &&
                    !overrides.Parameters.ContainsKey(field.Name) && string.IsNullOrEmpty(field.DefaultValue))
                    throw new ArgumentException($"Supply '{field.Name}' in preview data to apply this record selection.");
            }, recordText: new TextRangeSelection(report, overrides));
        return ranges.Select(pair => new RangePrompt(fields[pair.Key].Name, fields[pair.Key].PromptText,
            pair.Value.FirstOrDefault()?.KindOf(fields[pair.Key]) ?? ParameterInterval.Kind(fields[pair.Key]), pair.Value)
            {
                Multiple = prompts?.GetValueOrDefault(pair.Key) is { Multiple: true, Range: true },
                Discrete = prompts?.GetValueOrDefault(pair.Key)?.Discrete == true
            }).ToArray();

        void Read(JsonElement values)
        {
            if (values.ValueKind != JsonValueKind.Object) throw new ArgumentException("Supply print parameters as a JSON object.");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in values.EnumerateObject())
            {
                if (!fields.TryGetValue(property.Name, out var field)) throw new ArgumentException($"Unknown print parameter '{property.Name}'.");
                if (!seen.Add(field.Name)) throw new ArgumentException($"Duplicate print parameter '{field.Name}'.");
                var v = property.Value;
                var prompt = prompts?.GetValueOrDefault(field.Name);
                prompt?.CheckAnswer(v);
                ParameterInterval Range(JsonElement item)
                {
                    var range = ParameterInterval.FromJson(field, item, report.CaseInsensitiveStrings);
                    // The model does not tell a date and time from a time, but the prompt does.
                    if ((prompt == null || ReportScripts.ResultKind(prompt.NativeType) != TimeValues.Kind) && range.HasTime(field)) throw new ArgumentException($"Invalid DateTime bound in '{field.Name}': supply a date and a time.");
                    return range;
                }
                if (prompt is { Multiple: true })
                {
                    if (v.ValueKind == JsonValueKind.Null)
                    {
                        if (!prompt.Optional) throw new ArgumentException($"Supply a value for required parameter '{field.Name}'.");
                        ranges.Remove(field.Name);
                        overrides.Parameters[field.Name] = null;
                        continue;
                    }
                    var items = v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().ToArray() : [v];
                    bool hasRange = items.Any(i => i.ValueKind == JsonValueKind.Object);
                    if (!prompt.Range && hasRange) throw new ArgumentException($"'{field.Name}' accepts discrete values.");
                    if (prompt.Discrete && !prompt.Range)
                    {
                        overrides.Parameters[field.Name] = prompt.BindArray(v);
                        continue;
                    }
                    if (items.Length is 0 or > 128) throw new ArgumentException($"Supply one to 128 ranges for '{field.Name}'.");
                    ranges[field.Name] = items.Select(i => i.ValueKind == JsonValueKind.Object
                        ? Range(i)
                        : prompt.Discrete ? ParameterInterval.JsonPoint(field, i, report.CaseInsensitiveStrings)
                        : throw new ArgumentException($"Supply lower and upper bounds for '{field.Name}'.")).ToList();
                    overrides.Parameters.Remove(field.Name);
                    continue;
                }
                if (v.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    var items = v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().ToArray() : [v];
                    if (items.Length is 0 or > 128 || items.Any(i => i.ValueKind != JsonValueKind.Object))
                        throw new ArgumentException($"Supply one to 128 ranges for '{field.Name}'.");
                    ranges[field.Name] = items.Select(Range).ToList();
                    overrides.Parameters.Remove(field.Name);
                }
                else if (v.ValueKind == JsonValueKind.Null)
                {
                    // An explicit null omits an optional parameter rather than failing coercion.
                    ranges.Remove(field.Name);
                    overrides.Parameters.Remove(field.Name);
                }
                else
                {
                    if (ranges.ContainsKey(field.Name)) throw new ArgumentException($"Supply lower and upper bounds for '{field.Name}'.");
                    overrides.Parameters[field.Name] = v.ValueKind switch
                    {
                        // A link of an on-demand subreport also carries its value as text, as the report engine writes it.
                        JsonValueKind.String => ParameterAnswer.Read(field.DataType, v.GetString()!),
                        JsonValueKind.Number => v.GetDecimal(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => throw new ArgumentException($"Supply a value for '{field.Name}'.")
                    };
                }
            }
        }
    }

    /// <summary>Gives the formula engine each scalar answer as the report engine reads it: "0" for a Boolean is False, and
    /// an empty text for a number is 0. Returns a warning for each answer that is not of the parameter's type. A date that
    /// neither can read stops the formula that reads it.</summary>
    internal static IReadOnlyList<string> Settle(ReportDefinition report, RuntimeOverrides overrides, IReadOnlySet<string> ranges)
    {
        var warnings = new List<string>();
        foreach (var field in report.Fields.OfType<ParameterField>().Where(f => !f.AllowMultipleValues && f.DataType != "DateTime" && !ranges.Contains(f.Name)))
        {
            var given = overrides.Parameters.GetValueOrDefault(field.Name);
            if (given is not (string or bool or int or decimal)) continue;
            var (values, said) = ParameterCoercion.Coerce(new ReportDefinition { Fields = [field] }, new Dictionary<string, object?> { [field.Name] = given });
            overrides.Parameters[field.Name] = values![RdlConverter.ParameterRdlName(field)];
            warnings.AddRange(said);
        }
        return warnings;
    }

    /// <summary>Gives each answer of a Time parameter, also of a subreport, the date that every time has in the report engine.
    /// It is read with the date of today, and can come with a date of its own.</summary>
    internal static void SettleTimes(ReportDefinition report, ReportLayout layout, RuntimeOverrides overrides)
    {
        OnDay(layout, overrides.Parameters);
        var scopes = PrintData.Scopes(report, layout, overrides);
        foreach (var placement in PrintData.Descendants(report))
            if (placement.Report != null && scopes.TryGetValue(placement.Report, out var scope)) OnDay(scope.Layout, placement.ParameterValueOverrides);

        static void OnDay(ReportLayout layout, IDictionary<string, object?> answers)
        {
            foreach (var (name, answer) in answers.ToArray())
                if (layout.Inputs?.Types.GetValueOrDefault("?" + name.TrimStart('?')) == TimeValues.Kind &&
                    (answer is string text ? string.IsNullOrWhiteSpace(text) ? TimeValues.Day : ParameterAnswer.Read("Time", text) : answer) is DateTime moment)
                    answers[name] = TimeValues.OnDay(moment);
        }
    }

    // Rewrite only real parameter expressions in the parsed Crystal formula. Text, comments,
    // surrounding Boolean operators and predicates belonging to other fields keep their meaning.
    internal static string Rewrite(string formula, IReadOnlyDictionary<string, ParameterField> fields,
        IReadOnlyDictionary<string, List<ParameterInterval>> ranges, Action<string>? requireParameter = null,
        IReadOnlyDictionary<string, ReportFormula>? functions = null, TextRangeSelection? recordText = null)
    {
        if (!ranges.Keys.Any(n => formula.Contains("{?" + n + "}", StringComparison.OrdinalIgnoreCase))) return formula;
        var tree = CrystalExpressions.Parse(formula);
        if (tree.Root == null || tree.HasErrors()) throw new ArgumentException("The formula using a range could not be parsed.");
        if (requireParameter != null)
            foreach (var token in tree.Tokens.Where(t => t.Terminal.Name == CrystalFormulaGrammar.FieldRefTerm && t.Text.StartsWith("{?", StringComparison.Ordinal)))
                requireParameter(token.Text[2..^1]);
        var changes = new List<(int Start, int Length, string Expression)>();
        Visit(tree.Root);
        foreach (var change in changes.OrderByDescending(c => c.Start))
            formula = formula.Remove(change.Start, change.Length).Insert(change.Start, change.Expression);
        return formula;

        void Visit(ParseTreeNode node, string? functionName = null)
        {
            var children = node.ChildNodes;
            if (node.Term.Name == CrystalFormulaGrammar.ExprRule && children.Count == 3)
            {
                var op = children[1].FindTokenAndGetText()?.ToLowerInvariant();
                var value = children[0];
                var param = Parameter(children[2]);
                if (param == null && op is "=" or "<>") { param = Parameter(children[0]); value = children[2]; }
                if (param != null && (op is "=" or "<>" or "in") && Parameter(value) == null)
                {
                    // Taking the operand's original span preserves function calls and parentheses.
                    var operand = "(" + formula.Substring(value.Span.Location.Position, value.Span.Length) + ")";
                    if (HasRange(value))
                        throw new ArgumentException("Comparing two print ranges is unsupported.");
                    string matches = "(" + string.Join(" Or ", ranges[param].Select(r => r.Contains(operand, fields[param]))) + ")";
                    if (recordText != null && fields[param].DataType == "String")
                    {
                        while (value.Token == null && value.ChildNodes.Count == 1) value = value.ChildNodes[0];
                        if (value.Token?.Terminal.Name == CrystalFormulaGrammar.FieldRefTerm)
                            matches = recordText.Bind(value.Token.Text, fields[param], ranges[param], matches);
                    }
                    Replace(node, op == "<>" ? "(Not " + matches + ")" : matches);
                    return;
                }
            }
            if (node.Term.Name == CrystalFormulaGrammar.FuncCallRule && children.Count == 2 &&
                Parameter(children[1]) is { } argument && ranges[argument] is [var range])
            {
                string function = children[0].FindTokenAndGetText().ToLowerInvariant();
                if (function is "minimum" or "maximum")
                {
                    string? endpoint = function == "minimum" ? range.Lower : range.Upper;
                    if (endpoint == null) throw new ArgumentException($"'{argument}' has no bound for {function}.");
                    Replace(node, ParameterInterval.Literal(fields[argument], endpoint));
                    return;
                }
            }
            if (node.Token?.Terminal.Name == CrystalFormulaGrammar.FieldRefTerm && Parameter(node) != null &&
                functionName != null && (IsBoundFunction(functionName.ToLowerInvariant()) || functions?.ContainsKey(functionName) == true))
                return;
            if (node.Token?.Terminal.Name == CrystalFormulaGrammar.FieldRefTerm && Parameter(node) is { } unhandled)
                throw new ArgumentException(functionName == null
                    ? $"The formula uses '{unhandled}' outside a supported range comparison."
                    : $"Print preview cannot pass the '{unhandled}' range to the function '{functionName}'.");
            if (node.Term.Name == CrystalFormulaGrammar.FuncCallRule && children.Count > 0)
                functionName = children[0].FindTokenAndGetText();
            foreach (var child in children) Visit(child, functionName);
        }

        bool HasRange(ParseTreeNode node) => node.Token != null ? Parameter(node) != null : node.ChildNodes.Any(HasRange);

        string? Parameter(ParseTreeNode node)
        {
            while (node.Token == null && node.ChildNodes.Count == 1) node = node.ChildNodes[0];
            var token = node.Token;
            if (token?.Terminal.Name != CrystalFormulaGrammar.FieldRefTerm ||
                !token.Text.StartsWith("{?", StringComparison.Ordinal)) return null;
            string name = token.Text[2..^1];
            return ranges.ContainsKey(name) ? name : null;
        }

        void Replace(ParseTreeNode n, string replacement) => changes.Add((n.Span.Location.Position, n.Span.Length, replacement));
    }

    internal static bool IsBoundFunction(string name) =>
        name is "haslowerbound" or "hasupperbound" or "includeslowerbound" or "includesupperbound";

    internal static Dictionary<SubreportObject, IReadOnlyDictionary<string, bool>> RewriteSubreportOptionalParameters(ReportDefinition report, RuntimeOverrides overrides,
        IReadOnlySet<string> rangeNames, Func<ReportDefinition, IReadOnlyDictionary<string, NativeParameterPrompt>?>? prompts = null)
    {
        var answers = new Dictionary<SubreportObject, IReadOnlyDictionary<string, bool>>();
        var fields = report.Fields.OfType<ParameterField>().ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        object? Answer(string name) => overrides.Parameters.GetValueOrDefault(name) ??
            (fields.TryGetValue(name, out var field) && !string.IsNullOrEmpty(field.DefaultValue) ? field.DefaultValue : null);
        foreach (var sub in report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Where(s => s.Report != null))
        {
            var own = prompts?.Invoke(sub.Report!);
            // The report engine passes the answer whatever its type is, and it stops at a text for a number.
            foreach (var field in sub.Report!.Fields.OfType<ParameterField>().Where(f => fields.ContainsKey(f.Name) && !sub.Links.ContainsKey(f.Name)))
                if (Answer(field.Name) is { } answer && !SubreportAnswers.Inherits(field, own?.GetValueOrDefault(field.Name), answer))
                    sub.ParameterValueOverrides.TryAdd(field.Name, SubreportAnswers.Own(field, own?.GetValueOrDefault(field.Name), null));
            RewriteChild(report, sub, name => rangeNames.Contains(name) || Answer(name) != null,
                field => SubreportAnswers.Inherits(field, own?.GetValueOrDefault(field.Name), Answer(field.Name)), answers);
        }
        return answers;
    }

    private static void RewriteChild(ReportDefinition parent, SubreportObject sub, Func<string, bool> parentAnswered, Func<ParameterField, bool> inherited,
        Dictionary<SubreportObject, IReadOnlyDictionary<string, bool>>? answers)
    {
        var linked = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? fieldBindings = null;
        // A parameter without a link has the answer of the same one in the report that holds the subreport.
        foreach (var field in sub.Report!.Fields.OfType<ParameterField>())
        {
            if (string.IsNullOrEmpty(field.DefaultValue) && parent.Fields.OfType<ParameterField>().Any(p => p.Name.Equals(field.Name, StringComparison.OrdinalIgnoreCase)))
                linked[field.Name] = inherited(field);
            // An implicit field link is bound per row, just like an explicit one.
            // Removed links already have an override, including a null for no answer.
            if (!field.Name.StartsWith("Pm-", StringComparison.OrdinalIgnoreCase) || sub.Links.ContainsKey(field.Name) ||
                sub.ParameterValueOverrides.ContainsKey(field.Name)) continue;
            fieldBindings ??= PrintSubreportParameters.Bindings(null, sub, parent)
                .Where(b => b.ParentExpr.StartsWith("=Fields!", StringComparison.Ordinal))
                .Select(b => b.ChildParam).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (fieldBindings.Contains(RdlConverter.ParameterRdlName(field))) linked[field.Name] = true;
        }
        foreach (var (child, source) in sub.Links)
            linked[child.TrimStart('?')] = !source.StartsWith('?') || parentAnswered(source[1..]);
        foreach (var (child, value) in sub.ParameterValueOverrides)
            linked[child.TrimStart('?')] = value != null;
        // The read pass uses the same answers as the selection and formatted fields.
        // A field link counts even for a null row value. A missing parent answer does not.
        if (answers != null) answers[sub] = linked;
        RewriteOptionalParameters(sub.Report!, new RuntimeOverrides(), new Dictionary<string, List<ParameterInterval>>(), linked, answers: answers);
    }

    // Evaluate HasValue({?param}) against the actual parameter set and prune unreachable branches
    // referencing omitted optional parameters so RdlConverter does not wrap an entire filter in
    // IsNothing(Parameters!Optional.Value) OrElse (...) and bypass unrelated required predicates.
    internal static void RewriteOptionalParameters(ReportDefinition report, RuntimeOverrides overrides,
        IReadOnlyDictionary<string, List<ParameterInterval>> ranges, IReadOnlyDictionary<string, bool>? linkedParameters = null,
        bool recurseSubreports = true, Dictionary<SubreportObject, IReadOnlyDictionary<string, bool>>? answers = null)
    {
        var fields = report.Fields.OfType<ParameterField>().ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        bool IsAnswered(string name)
        {
            if (linkedParameters != null)
            {
                if (linkedParameters.TryGetValue(name, out bool answered)) return answered;
                return fields.TryGetValue(name, out var childField) && !string.IsNullOrEmpty(childField.DefaultValue);
            }
            return ranges.ContainsKey(name) || (overrides.Parameters.TryGetValue(name, out var value) && value != null) ||
                (fields.TryGetValue(name, out var field) && !string.IsNullOrEmpty(field.DefaultValue));
        }

        if (!string.IsNullOrWhiteSpace(report.RecordSelectionFormula))
            report.RecordSelectionFormula = FoldOptional(report.RecordSelectionFormula, fields, IsAnswered);
        if (!string.IsNullOrWhiteSpace(report.GroupSelectionFormula))
            report.GroupSelectionFormula = FoldOptional(report.GroupSelectionFormula, fields, IsAnswered);
        foreach (var formula in report.Fields.OfType<FormulaField>().Where(f => f.Syntax == FormulaSyntax.Crystal))
            formula.FormulaText = FoldOptional(formula.FormulaText, fields, IsAnswered);
        foreach (var obj in report.Sections.SelectMany(s => s.Objects).Where(o => o.SuppressFormula != null))
            obj.SuppressFormula = FoldOptional(obj.SuppressFormula!, fields, IsAnswered);
        if (!recurseSubreports) return;
        foreach (var sub in report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Where(s => s.Report != null))
            RewriteChild(report, sub, IsAnswered, field => IsAnswered(field.Name), answers);
    }

    /// <summary>Where the text of a part of a formula starts and ends.</summary>
    internal static (int Start, int End) Bounds(string current, ParseTreeNode node)
    {
        int start = node.Span.Location.Position;
        int end = start + node.Span.Length;
        // Irony excludes outer punctuation. A parenthesized left or right
        // operand can leave its opening or closing delimiter outside the span.
        int depth = 0, missingOpen = 0;
        char quote = '\0';
        void Step(char ch, ref int index)
        {
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    if (index + 1 < current.Length && current[index + 1] == quote) index++;
                    else quote = '\0';
                }
                return;
            }
            if (ch is '"' or '\'') quote = ch;
            else if (ch == '(') depth++;
            else if (ch == ')')
            {
                if (depth > 0) depth--;
                else missingOpen++;
            }
        }
        for (int i = start; i < end; i++) Step(current[i], ref i);
        while (missingOpen > 0 && start > 0)
        {
            if (current[start - 1] == '(') missingOpen--;
            else if (!char.IsWhiteSpace(current[start - 1])) break;
            start--;
        }
        while (depth > 0 && end < current.Length)
        {
            int i = end;
            Step(current[i], ref i);
            end = i + 1;
        }
        return (start, end);
    }

    internal static string FoldOptional(string formula, IReadOnlyDictionary<string, ParameterField> fields, Func<string, bool> isAnswered)
    {
        if (!formula.Contains("HasValue", StringComparison.OrdinalIgnoreCase)) return formula;
        string current = formula;
        var edits = new List<(int Start, int Length, string Replacement)>();
        for (int pass = 0; pass < 8; pass++)
        {
            var tree = CrystalExpressions.Parse(current);
            if (tree.Root == null || tree.HasErrors()) return current;
            edits.Clear();
            Visit(tree.Root);
            if (edits.Count == 0) break;
            foreach (var edit in edits.OrderByDescending(e => e.Start))
                current = current.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Replacement);
        }
        return current;

        string Slice(ParseTreeNode node)
        {
            var (start, end) = Bounds(current, node);
            return current[start..end];
        }
        bool? BoolLiteral(ParseTreeNode n)
        {
            while (n.Token == null && n.ChildNodes.Count == 1) n = n.ChildNodes[0];
            var text = n.Token?.Text;
            if (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(text, "false", StringComparison.OrdinalIgnoreCase)) return false;
            return null;
        }
        string? ParamName(ParseTreeNode n)
        {
            while (n.Token == null && n.ChildNodes.Count == 1) n = n.ChildNodes[0];
            var t = n.Token;
            if (t?.Terminal.Name != CrystalFormulaGrammar.FieldRefTerm || !t.Text.StartsWith("{?", StringComparison.Ordinal)) return null;
            string name = t.Text[2..^1];
            return fields.ContainsKey(name) ? name : null;
        }
        ParseTreeNode Unwrap(ParseTreeNode n)
        {
            while (n.Token == null && n.ChildNodes.Count == 1 && n.Term.Name != CrystalFormulaGrammar.FuncCallRule)
                n = n.ChildNodes[0];
            return n;
        }
        void AddEdit(ParseTreeNode node, string replacement)
        {
            var (start, end) = Bounds(current, node);
            edits.Add((start, end - start, replacement));
        }
        void Visit(ParseTreeNode node)
        {
            if (node.Term.Name == CrystalFormulaGrammar.FuncCallRule && node.ChildNodes.Count == 2)
            {
                string fn = node.ChildNodes[0].FindTokenAndGetText().ToLowerInvariant();
                var args = node.ChildNodes[1].ChildNodes;
                if (fn == "hasvalue" && args.Count == 1 && ParamName(args[0]) is { } p)
                {
                    AddEdit(node, isAnswered(p) ? "True" : "False");
                    return;
                }
                if (fn == "iif" && args.Count == 3 && BoolLiteral(args[0]) is { } cond)
                {
                    AddEdit(node, "(" + Slice(cond ? args[1] : args[2]) + ")");
                    return;
                }
            }
            if (node.Term.Name == CrystalFormulaGrammar.IfExprRule && node.ChildNodes.Count >= 2 && BoolLiteral(node.ChildNodes[0]) is { } ifCond)
            {
                if (ifCond)
                {
                    AddEdit(node, "(" + Slice(node.ChildNodes[1]) + ")");
                    return;
                }
                if (node.ChildNodes.Count >= 3)
                {
                    AddEdit(node, "(" + Slice(node.ChildNodes[2]) + ")");
                    return;
                }
            }
            if (node.Term.Name == CrystalFormulaGrammar.ExprRule && node.ChildNodes.Count == 2 &&
                string.Equals(node.ChildNodes[0].FindTokenAndGetText(), "not", StringComparison.OrdinalIgnoreCase) &&
                BoolLiteral(node.ChildNodes[1]) is { } negated)
            {
                AddEdit(node, negated ? "False" : "True");
                return;
            }
            if (node.Term.Name == CrystalFormulaGrammar.ExprRule && node.ChildNodes.Count == 3)
            {
                var op = node.ChildNodes[1].FindTokenAndGetText()?.ToLowerInvariant();
                var left = BoolLiteral(node.ChildNodes[0]);
                var right = BoolLiteral(node.ChildNodes[2]);
                if (op == "or")
                {
                    if (left == true || right == true) { AddEdit(node, "True"); return; }
                    if (left == false) { AddEdit(node, "(" + Slice(Unwrap(node.ChildNodes[2])) + ")"); return; }
                    if (right == false) { AddEdit(node, "(" + Slice(Unwrap(node.ChildNodes[0])) + ")"); return; }
                }
                else if (op == "and")
                {
                    if (left == false || right == false) { AddEdit(node, "False"); return; }
                    if (left == true) { AddEdit(node, "(" + Slice(Unwrap(node.ChildNodes[2])) + ")"); return; }
                    if (right == true) { AddEdit(node, "(" + Slice(Unwrap(node.ChildNodes[0])) + ")"); return; }
                }
            }
            foreach (var child in node.ChildNodes) Visit(child);
        }
    }
}
