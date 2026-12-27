using System.Data;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Irony.Parsing;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Converter.Formula;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class PrintSubreportParameters
{
    // SP40 AccSub prints the empty parent detail once. Its absent database
    // key supplies no linked child, even when the child has a visible border.
    // Leave the normal row and its parameter alone, including real zero keys.
    internal static HashSet<string> NumericDetailLinks(ReportDefinition report, ReportLayout? layout)
    {
        if (report.Groups.Count != 0 || report.DetailColumns != null || layout?.Inputs?.Nulls is not { ConvertDatabase: false } nulls
            || report.Sections.Where(s => s.Type == SectionType.Details).ToArray() is not [var detail]) return [];
        return detail.Objects.OfType<SubreportObject>()
            .Where(s => !s.OnDemand && s.Links.Values.ToArray() is [var field]
                && nulls.Fields.GetValueOrDefault(field.ToLowerInvariant()) == 1)
            .Select(s => RdlConverter.SubreportRdlName("Report_", s.SubreportName)).ToHashSet(StringComparer.Ordinal);
    }

    internal static string SkipMissingParentLinks(IReadOnlySet<string> children, string rdl)
    {
        if (children.Count == 0) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        bool changed = false;
        foreach (var sub in doc.Descendants(ns + "Subreport").ToArray())
        {
            if ((string?)sub.Attribute("Name") is not { } name || !name.EndsWith("_NoRows", StringComparison.Ordinal)
                || sub.Element(ns + "ReportName")?.Value is not { } child || !children.Contains(child)
                || sub.Element(ns + "Parameters")?.Elements(ns + "Parameter").ToArray() is not [var parameter]
                || parameter.Element(ns + "Value")?.Value != "=Nothing") continue;
            var slot = name[..^"_NoRows".Length];
            if (sub.Parent?.Parent is not { } frame || frame.Name != ns + "Rectangle"
                || (string?)frame.Attribute("Name") != slot + "_Frame_NoRows" || sub.Parent.Elements().Count() != 1) continue;
            // Drop an otherwise empty growth wrapper too. The section row
            // retains its native height and must still have a printable item.
            var holder = frame.Parent?.Parent is { } room && room.Name == ns + "Rectangle"
                && (string?)room.Attribute("Name") == slot + "_Room_NoRows" && frame.Parent.Elements().Count() == 1
                    ? room : frame;
            if (holder.Parent?.Elements().Count() is not > 1) continue;
            holder.Remove();
            changed = true;
        }
        return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
    }

    // Crystal can test a child field against its bound parent parameter before evaluating
    // the rest of a record selection, on either side of a top-level conjunction.
    internal static (string Link, string Other)? SeparateLink(string selection, IEnumerable<string> parameters)
    {
        var links = Links(selection, parameters);
        if (links.Count == 0) return null;
        var other = new StringBuilder(selection);
        foreach (var token in links.SelectMany(l => new[] { l.Left, l.Right }).OrderByDescending(t => t.Location.Position))
            other.Remove(token.Location.Position, token.Length).Insert(token.Location.Position, "0");
        return (string.Join(" And ", links.Select(l => $"({l.Left.Text} = {l.Right.Text})")), other.ToString());
    }

    /// <summary>The parts of a record selection that must all be true: "a And (b And c)" has three.</summary>
    internal static string[] Conditions(string selection)
    {
        var tree = CrystalExpressions.Parse(selection);
        if (tree.Root == null || tree.HasErrors()) return [selection];
        var parts = new List<string>();
        Visit(tree.Root);
        return [.. parts];

        void Visit(ParseTreeNode node)
        {
            var inner = Operand(node);
            if (inner.Term.Name == CrystalFormulaGrammar.ExprRule && inner.ChildNodes.Count == 3 && string.Equals(inner.ChildNodes[1].Token?.Text, "And", StringComparison.OrdinalIgnoreCase))
            {
                Visit(inner.ChildNodes[0]);
                Visit(inner.ChildNodes[2]);
            }
            else
            {
                var (start, end) = PrintParameters.Bounds(selection, node);
                parts.Add(selection[start..end]);
            }
        }
    }

    /// <summary>The columns and formulas that a record selection compares with a parameter in this way.</summary>
    internal static IEnumerable<(string Field, string Parameter)> LinkFields(string selection, IEnumerable<string> parameters) =>
        Links(selection, parameters, formulas: true).Select(l => l.Left.Text.StartsWith("{?", StringComparison.Ordinal) ? (l.Right.Text[1..^1], l.Left.Text[2..^1]) : (l.Left.Text[1..^1], l.Right.Text[2..^1]));

    private static List<(Token Left, Token Right)> Links(string selection, IEnumerable<string> parameters, bool formulas = false)
    {
        var links = new List<(Token Left, Token Right)>();
        var bound = parameters.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (bound.Count == 0) return links;
        var tree = CrystalExpressions.Parse(selection);
        if (tree.Root == null || tree.HasErrors()) return links;
        Visit(tree.Root);
        return links;

        void Visit(ParseTreeNode node)
        {
            node = Operand(node);
            if (node.Term.Name != CrystalFormulaGrammar.ExprRule || node.ChildNodes.Count != 3) return;
            var children = node.ChildNodes;
            string? op = children[1].Token?.Text;
            if (string.Equals(op, "And", StringComparison.OrdinalIgnoreCase))
            {
                Visit(children[0]);
                Visit(children[2]);
                return;
            }
            if (op != "=") return;
            var left = Operand(children[0]).Token;
            var right = Operand(children[2]).Token;
            if (left?.Terminal.Name != CrystalFormulaGrammar.FieldRefTerm || right?.Terminal.Name != CrystalFormulaGrammar.FieldRefTerm) return;
            var parameter = left.Text.StartsWith("{?") ? left : right;
            var field = parameter == left ? right : left;
            if (!parameter.Text.StartsWith("{?") || !bound.Contains(parameter.Text[2..^1]) || field.Text[1] is '?' or '#' || field.Text[1] == '@' && !formulas) return;
            links.Add((left, right));
        }
    }

    private static ParseTreeNode Operand(ParseTreeNode node)
    {
        while (node.ChildNodes.Count == 1 && node.Term.Name is CrystalFormulaGrammar.StmtListRule or CrystalFormulaGrammar.ExprRule)
            node = node.ChildNodes[0];
        return node;
    }

    // A parameter such as {?Pm-customer.customer_id} names the parent. The parser's
    // bare-column inference can assign that table to the child's customer_id. Recover
    // its saved child table only when the child's own schema identifies a unique owner.
    internal static void ResolveLinkedFieldTables(ReportDefinition report)
    {
        foreach (var sub in report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
        {
            if (sub.Report is not { } child) continue;
            var sources = sub.Links.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var tables = child.DataSources.SelectMany(s => s.Tables).ToArray();
            foreach (var field in child.Fields.OfType<DatabaseField>())
            {
                if (!sources.Contains(field.TableName + "." + field.ColumnName) ||
                    tables.Any(t => t.Name.Equals(field.TableName, StringComparison.OrdinalIgnoreCase) ||
                                    t.Alias.Equals(field.TableName, StringComparison.OrdinalIgnoreCase))) continue;
                var owners = tables.Where(t => t.Columns.Any(c => c.Name.Equals(field.ColumnName, StringComparison.OrdinalIgnoreCase)))
                    .Select(t => t.Alias.Length == 0 ? t.Name : t.Alias).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (owners.Length == 1) field.TableName = owners[0];
            }
            ResolveLinkedFieldTables(child);
        }
    }

    internal static void BindFormulaSources(ReportDefinition report)
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? taken = null;
        int next = 0;
        foreach (var sub in report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
        {
            foreach (var (parameter, source) in sub.Links.ToArray())
            {
                if (!aliases.TryGetValue(source, out var alias))
                {
                    var formula = LinkFormula(report, source);
                    if (formula == null) continue;
                    taken ??= report.Fields.Select(f => f.Name.TrimStart('@', '?', '#')).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    do { alias = "RptStudioLinkFormula" + ++next; } while (!taken.Add(alias));
                    report.Fields.Add(new FormulaField { Name = alias, FormulaText = formula.FormulaText, Syntax = formula.Syntax,
                        ResultType = formula.ResultType, DateOnly = formula.DateOnly, DefaultValuesForNulls = formula.DefaultValuesForNulls });
                    aliases.Add(source, alias);
                }
                sub.Links[parameter] = "@" + alias;
            }
            if (sub.Report is { } child) BindFormulaSources(child);
        }
    }

    private static FormulaField? LinkFormula(ReportDefinition report, string source)
    {
        // The converter splits a dotted source as Table.Column and trims field
        // markers. Keep those characters literal when the source is a named formula.
        if (source.StartsWith('@'))
        {
            string name = source[1..];
            if (!name.Contains('.') && name.Trim('@', '?', '$', '[', ']') == name) return null;
            var formulas = report.Fields.OfType<FormulaField>().Where(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            return formulas.Length == 1 ? formulas[0] : null;
        }
        // A direct link reads the bare column, which can belong to another
        // table. A qualified formula keeps the table specified by the link.
        if (source.StartsWith('?') || !source.Contains('.') || source.IndexOfAny(['{', '}', '\r', '\n']) >= 0) return null;
        var fields = report.Fields.OfType<DatabaseField>();
        var field = fields.FirstOrDefault(f => source.Equals(f.TableName + "." + f.ColumnName, StringComparison.OrdinalIgnoreCase));
        if (field == null || fields.First(f => f.ColumnName.Equals(field.ColumnName, StringComparison.OrdinalIgnoreCase)) == field)
            return null;
        return new FormulaField { Name = source, FormulaText = "{" + source + "}", ResultType = field.DataType, DateOnly = field.DateOnly };
    }

    internal static void Read(ReportDefinition report, JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) throw new ArgumentException("Supply subreportParameters as an object keyed by placement or report name.");
        var children = PrintData.ScopedSubreports(report).ToArray();
        foreach (var entry in input.EnumerateObject())
        {
            var matches = PrintData.ResolveSubreportKey(children, entry.Name);
            if (entry.Value.ValueKind != JsonValueKind.Object) throw new ArgumentException($"Supply an object of parameter values for '{entry.Name}'.");
            foreach (var sub in matches)
                SetValues(sub, entry.Value);
        }
    }

    private static void SetValues(SubreportObject sub, JsonElement values)
    {
        var fields = sub.Report!.Fields.OfType<ParameterField>().ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var property in values.EnumerateObject())
        {
            if (!fields.TryGetValue(property.Name, out var field)) throw new ArgumentException($"Unknown parameter '{property.Name}' in '{sub.SubreportName}'.");
            if (sub.Links.ContainsKey(field.Name)) throw new ArgumentException($"'{field.Name}' in '{sub.SubreportName}' already takes its value from a parent link.");
            if (field.AllowMultipleValues) throw new ArgumentException($"'{field.Name}' in '{sub.SubreportName}' accepts multiple values. Preview supports one scalar value.");
            object value = property.Value.ValueKind switch {
                JsonValueKind.String => ParameterAnswer.Read(field.DataType, property.Value.GetString()!),
                JsonValueKind.Number when property.Value.TryGetDecimal(out var number) => number,
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new ArgumentException($"Supply one scalar value for '{field.Name}' in '{sub.SubreportName}'.")
            };
            var (typed, warnings) = ParameterCoercion.Coerce(new ReportDefinition { Fields = [field] },
                new Dictionary<string, object?> { [field.Name] = value });
            if (warnings.Count != 0) throw new ArgumentException($"The preview value for '{field.Name}' in '{sub.SubreportName}' must have type {field.DataType}.");
            if (!sub.ParameterValueOverrides.TryAdd(field.Name, typed![RdlConverter.ParameterRdlName(field)]))
                throw new ArgumentException($"Duplicate preview value for '{field.Name}' in '{sub.SubreportName}'.");
        }
    }

    // A drill-down is rendered as a root report. An unanswered parameter there
    // normally bypasses the entire filter, including its parent comparison.
    internal static bool HasDrillSelectionValues(SubreportObject placement, ReportLayout layout,
        IReadOnlyDictionary<string, object?> values, bool savedSelection)
    {
        var fields = placement.Report!.Fields.OfType<ParameterField>().ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        if (fields.Count == 0) return true;
        bool Answered(string name) => values.GetValueOrDefault(name) != null ||
            (!placement.Links.ContainsKey(name) && !name.StartsWith("Pm-", StringComparison.OrdinalIgnoreCase) &&
             !string.IsNullOrEmpty(fields[name].DefaultValue));

        // Follow named formulas once. A guarded optional value can legitimately
        // be absent, so inspect the same reachable branches as the print pass.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>();
        // The parsed placement can still carry the original selection after an edit.
        if (layout.Selections.Record is { Length: > 0 } selection) pending.Enqueue(selection);
        if (savedSelection && layout.Scripts.FirstOrDefault(s => s.Kind == "Saved data selection")?.Text is { Length: > 0 } saved)
            pending.Enqueue(saved);
        while (pending.TryDequeue(out string? source))
        {
            // Folding "Not HasValue(key) Or ..." can erase the parent comparison.
            // A missing parent key still selects no rows, even inside a named formula.
            if (source.Contains("HasValue", StringComparison.OrdinalIgnoreCase) &&
                SelectionLinks(placement, source).Any(p => !Answered(p.Name))) return false;
            var folded = PrintParameters.FoldOptional(source, fields, Answered);
            foreach (var token in CrystalExpressions.Parse(folded).Tokens)
            {
                if (token.Terminal.Name != CrystalFormulaGrammar.FieldRefTerm || !seen.Add(token.Text)) continue;
                if (token.Text.StartsWith("{@", StringComparison.Ordinal) && layout.Formulas.TryGetValue(token.Text[2..^1], out var formula))
                    pending.Enqueue(formula.Text);
                if (!token.Text.StartsWith("{?", StringComparison.Ordinal) || !fields.TryGetValue(token.Text[2..^1], out var field)) continue;
                if (!Answered(field.Name)) return false;
                if (values.GetValueOrDefault(field.Name) is not { } value || field.DataType == "String") continue;
                // Blank and invalid numeric keys would otherwise become a real zero key.
                if (string.IsNullOrWhiteSpace(value.ToString())) return false;
                if (value is string && ParameterCoercion.Coerce(new ReportDefinition { Fields = [field] },
                    new Dictionary<string, object?> { [field.Name] = value }).Warnings.Count != 0) return false;
            }
        }
        return true;
    }

    internal static IEnumerable<ParameterField> SelectionLinks(SubreportObject placement, string? selection = null)
    {
        if (placement.Report is not { } child) yield break;
        selection ??= child.RecordSelectionFormula;
        if (selection == null || !selection.Contains("{?", StringComparison.Ordinal)) yield break;
        var references = CrystalExpressions.Parse(selection).Tokens
            .Where(t => t.Terminal.Name == CrystalFormulaGrammar.FieldRefTerm && t.Text.StartsWith("{?", StringComparison.Ordinal))
            .Select(t => t.Text[2..^1]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var field in child.Fields.OfType<ParameterField>())
            if (references.Contains(field.Name) && (placement.Links.ContainsKey(field.Name) ||
                field.Name.StartsWith("Pm-", StringComparison.OrdinalIgnoreCase)))
                yield return field;
    }

    // The converter normally treats an unanswered prompt as permission to skip
    // the whole record filter. A linked selection needs its parent key even on
    // the empty-record pass, and another prompt cannot waive that comparison.
    internal static string RequireParentKeys(SubreportObject placement, string rdl)
    {
        var keys = SelectionLinks(placement).Select(p => $"IsNothing(Parameters!{RdlConverter.ParameterRdlName(p)}.Value)").ToArray();
        if (keys.Length == 0) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var data = doc.Root.Element(ns + "DataSets")?.Elements(ns + "DataSet")
            .FirstOrDefault(d => (string?)d.Attribute("Name") == "DataSet1");
        var filter = data?.Element(ns + "Filters")?.Element(ns + "Filter")?.Element(ns + "FilterExpression");
        if (filter?.Value is not { } expression || !expression.StartsWith("=(IsNothing(Parameters!", StringComparison.Ordinal)) return rdl;
        // Replace only the leading IsNothing(...) OrElse ... wrapper. The
        // parenthesized predicate contains both the link and the child's rules.
        const string separator = " OrElse ";
        int body = expression.IndexOf(separator + "(", StringComparison.Ordinal);
        if (body < 0) return rdl;
        var wrapper = expression[..body];
        if (!keys.Any(key => wrapper.Contains(key, StringComparison.Ordinal))) return rdl;
        filter.Value = "=(Not (" + string.Join(separator, keys) + ") AndAlso " + expression[(body + separator.Length)..];
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    private static string Needs(string parameter, string place, string remedy) => $"The record selection for '{place}' needs '{parameter}'. {remedy}";
    private static string Supply(string parameter, string place) => $"Add a parent link or supply '{parameter}' for '{place}' in subreportParameters.";

    /// <summary>The message when the record selection of a place needs a parameter that the main report has with an answer of another type.
    /// It is for the opening of the subreport, because a hidden one needs no answer.</summary>
    internal static string? MissingAnswer(SubreportObject placement, string place)
    {
        var unanswered = placement.ParameterValueOverrides.Where(p => p.Value == null).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (unanswered.Count == 0 || placement.Report?.RecordSelectionFormula is not { } formula) return null;
        return CrystalExpressions.Parse(formula).Tokens.Where(t => t.Terminal.Name == CrystalFormulaGrammar.FieldRefTerm && t.Text.StartsWith("{?", StringComparison.Ordinal))
            .Select(t => t.Text[2..^1]).FirstOrDefault(unanswered.Contains) is { } name ? Needs(name, place, Supply(name, place)) : null;
    }

    // The converter lets every row through when a selection parameter is unanswered.
    // Follow the emitted bindings through nested placements, including same-name inheritance.
    internal static IEnumerable<(string Stem, SubreportObject Placement, Func<ParameterField, string?> MissingValue)> DataPlacements(ReportDefinition report, string mainRdl,
        IReadOnlyDictionary<string, string> childRdls, IReadOnlyDictionary<string, DataTable> data, SubreportCompanions? companions,
        System.Collections.IDictionary? rootValues)
    {
        string? MissingRootValue(ParameterField field)
        {
            string key = RdlConverter.ParameterRdlName(field);
            return rootValues?.Contains(key) == true && rootValues[key] == null
                ? $"Supply the parent parameter '{field.Name}' in parameters." : null;
        }
        return Visit(report, mainRdl, "Report", MissingRootValue);

        IEnumerable<(string Stem, SubreportObject Placement, Func<ParameterField, string?> MissingValue)> Visit(ReportDefinition parent, string parentRdl, string parentStem,
            Func<ParameterField, string?> missingParentValue)
        {
            XDocument? document = null;
            foreach (var sub in parent.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
            {
                if (sub.OnDemand || sub.Report is not { } child) continue;
                string stem = RdlConverter.SubreportRdlName(parentStem + "_", sub.SubreportName);
                if (!childRdls.TryGetValue(stem, out var childRdl)) continue;

                string? MissingValue(ParameterField field)
                {
                    if (sub.ParameterValueOverrides.ContainsKey(field.Name)) return null;
                    document ??= XDocument.Parse(parentRdl);
                    XNamespace ns = document.Root!.Name.Namespace;
                    var placement = document.Descendants(ns + "Subreport").FirstOrDefault(p => (string?)p.Element(ns + "ReportName") == stem);
                    if (placement == null) return null;
                    var binding = placement.Element(ns + "Parameters")?.Elements(ns + "Parameter")
                        .FirstOrDefault(p => (string?)p.Attribute("Name") == RdlConverter.ParameterRdlName(field))?.Element(ns + "Value")?.Value;
                    if (binding != null)
                    {
                        if (!binding.StartsWith("=Parameters!", StringComparison.Ordinal)) return null;
                        var source = parent.Fields.OfType<ParameterField>().FirstOrDefault(p => binding == $"=Parameters!{RdlConverter.ParameterRdlName(p)}.Value");
                        if (source != null) return missingParentValue(source);
                    }
                    if (!string.IsNullOrEmpty(field.DefaultValue)) return null;
                    return sub.Links.TryGetValue(field.Name, out var linked)
                        ? $"The parent link '{linked}' has no printable source."
                        : Supply(field.Name, companions?.PlacementName(stem) ?? sub.SubreportName);
                }

                if (data.TryGetValue(stem, out var table))
                {
                    if (table.Rows.Count > 0 && child.RecordSelectionFormula is { } formula && formula.Contains("{?", StringComparison.Ordinal))
                    {
                        var fields = child.Fields.OfType<ParameterField>().ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
                        foreach (var token in CrystalExpressions.Parse(formula).Tokens)
                            if (token.Terminal.Name == CrystalFormulaGrammar.FieldRefTerm && token.Text.StartsWith("{?", StringComparison.Ordinal) &&
                                fields.TryGetValue(token.Text[2..^1], out var field) && MissingValue(field) is { } remedy)
                                throw new ArgumentException(Needs(field.Name, companions?.PlacementName(stem) ?? sub.SubreportName, remedy));
                    }
                    yield return (stem, sub, MissingValue);
                }
                foreach (var nested in Visit(child, childRdl, stem, MissingValue))
                    yield return nested;
            }
        }
    }

    // A formula in the selection can still select records when a branch needs an unanswered parameter.
    // Check the original formulas before the read pass replaced them with columns. RowsAsync decides
    // whether the selection actually left the subreport empty.
    internal static IReadOnlyDictionary<string, string>? MissingFormulaAnswers(SubreportObject placement, string place, ReportLayout? layout,
        Func<ParameterField, string?> missingValue)
    {
        var child = placement.Report!;
        if (child.RecordSelectionFormula is not { } selection || !selection.Contains("{@", StringComparison.Ordinal)) return null;
        var fields = child.Fields.OfType<ParameterField>().ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        if (fields.Count == 0) return null;
        string? Remedy(ParameterField field) => placement.ParameterValueOverrides.TryGetValue(field.Name, out var value) && value == null
            ? Supply(field.Name, place) : missingValue(field);
        bool Answered(string name) => fields.TryGetValue(name, out var field) && Remedy(field) == null;
        string Fold(string text) => PrintParameters.FoldOptional(text, fields, Answered);

        var formulas = layout?.Formulas ?? child.Fields.OfType<FormulaField>().GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => ReportEngineFormulas.ForFormulaEngine(g.First(), null), StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>(FormulaCalls.Fields(Fold(selection), false).Where(n => n.StartsWith('@')));
        var messages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryDequeue(out var name))
        {
            if (!seen.Add(name) || !formulas.TryGetValue(name[1..], out var source)) continue;
            if (source.Basic && source.Text.Contains("HasValue", StringComparison.OrdinalIgnoreCase))
                source = BasicFormulas.ForConverter(source, readsBranches: false);
            var text = source.Basic ? source.Text : Fold(source.Text);
            foreach (var input in FormulaCalls.Fields(text, source.Basic))
            {
                if (input.StartsWith('@')) pending.Enqueue(input);
                if (input.StartsWith('?') && fields.TryGetValue(input[1..], out var field) && Remedy(field) is { } remedy)
                    messages.TryAdd(field.Name, Needs(field.Name, place, remedy));
            }
        }
        return messages.Count == 0 ? null : messages;
    }

    // A branch that no eligible record takes can mention an unanswered parameter. The engine
    // gives declared parameters without answers a null, but fails on reading an undeclared one.
    // Removing one declaration at a time identifies the answer actually read, even with several
    // missing. An unrelated error stays the same and does not implicate a parameter.
    internal static string? MissingSelectionMessage(ReportDefinition report, ReportLayout layout, DataTable rows,
        IReadOnlyDictionary<string, object?> answers, PrintClock clock, IReadOnlyDictionary<string, string> missing,
        ReadTimeFormulas.ReadPass? pass)
    {
        // HasValue tests for the absence of an answer. It must still return False during
        // the check without that declaration, including in scripts with local variables.
        ReportFormula Guarded(ReportFormula source)
        {
            if (!source.Text.Contains("HasValue", StringComparison.OrdinalIgnoreCase)) return source;
            return source with { Text = FormulaCalls.Replace(source.Text, source.Basic, call =>
                call.Name.Equals("HasValue", StringComparison.OrdinalIgnoreCase) && call.Arguments is [var argument] &&
                FormulaCalls.Field(argument) is ['?', .. var name] && missing.ContainsKey(name) ? "(False)" : null) };
        }
        var selection = Guarded(new(PrintScripts.RecordSelection(layout) ?? report.RecordSelectionFormula!));
        var formulas = layout.Formulas.ToDictionary(f => f.Key, f => Guarded(f.Value), StringComparer.OrdinalIgnoreCase);
        var linked = SubreportAnswers.MayBeLinked(report, layout, rows, answers);
        var parameters = SubreportAnswers.Bind(report, layout, answers);
        string[] names = [.. report.Fields.OfType<ParameterField>().Select(f => f.Name)];
        var references = PrintGroupSelection.Dependencies(selection, formulas, layout.Functions)
            .SelectMany(c => c.References).Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var columns = references
            .Select(name => (Name: name, Column: name[0] is '@' or '?' ? rows.Columns[name] : PrintData.FindColumn(rows, name)))
            .Where(c => c.Column != null && c.Column.DataType != typeof(byte[])).ToArray();
        JsonElement Inputs(int index)
        {
            var row = rows.Rows[index];
            var values = columns.Where(c => !row.IsNull(c.Column!) || c.Name[0] is not ('?' or '@'))
                .ToDictionary(c => c.Name, c => row.IsNull(c.Column!) ? null : row[c.Column!]);
            var raw = JsonSerializer.SerializeToElement(values);
            return layout.Inputs?.Bind(raw, parameters) ?? raw;
        }
        var eligible = Enumerable.Range(0, rows.Rows.Count).Where(i => linked(rows.Rows[i]));
        var called = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in SubreportAnswers.Batches(eligible, Inputs))
        {
            JsonElement[] inputs = [.. batch.Select(r => r.Values)];
            string?[] Errors(string[] declared, IReadOnlyDictionary<string, ReportFormula> definitions) =>
                FormulaEngine.EvaluateRows(inputs, definitions, [new("keep", selection)],
                    clock, true, declared, layout.Functions, selections: layout.Selections, inputs: layout.Inputs).Select(r => r["keep"].Error).ToArray();
            var original = Errors(names, formulas);
            foreach (var (name, message) in missing)
            {
                var without = Errors([.. names.Except([name], StringComparer.OrdinalIgnoreCase)], formulas);
                if (without.Where((error, index) => error != null && error != original[index]).Any()) return message;
            }

            // Only a call the row evaluator could not resolve needs the state of the read pass.
            // Omitting the definition leaves the result unchanged on a short-circuited branch.
            if (pass == null || original.All(e => e == null)) continue;
            foreach (var script in pass.Scripts.Where(s => references.Contains("@" + s.Name)))
            {
                var rest = new Dictionary<string, ReportFormula>(formulas, StringComparer.OrdinalIgnoreCase);
                rest.Remove(script.Name);
                var without = Errors(names, rest);
                for (int i = 0; i < batch.Count; i++)
                {
                    if (original[i] == null || original[i] == without[i]) continue;
                    if (!called.TryGetValue(script.Name, out var records)) called.Add(script.Name, records = []);
                    records.Add(batch[i].Row);
                }
            }
        }
        // The row evaluator has no variable state. For a formula that ran during the read pass
        // use that opening's event order, including earlier writes and EvaluateAfter. The probe
        // has its own state and removes only null inputs of formulas the selection references.
        if (pass != null && called.Count > 0)
        {
            var events = pass.Events;
            var scripts = pass.Scripts.Select(s => s with { Formula = Guarded(s.Formula) }).ToArray();
            foreach (var (name, message) in missing)
            {
                string key = "?" + name;
                var probe = new List<FormulaEngine.PrintEvent>(events);
                bool changed = false;
                for (int i = 0; i < events.Count; i++)
                {
                    var item = events[i];
                    if (!item.Values.TryGetValue(key, out var value) || value is not (null or JsonElement { ValueKind: JsonValueKind.Null })) continue;
                    if (!called.TryGetValue(scripts[item.Script].Name, out var records) || pass.RowOf(i) is int row && !records.Contains(row)) continue;
                    var inputs = new Dictionary<string, object?>(item.Values, StringComparer.OrdinalIgnoreCase);
                    inputs.Remove(key);
                    probe[i] = item with { Values = inputs };
                    changed = true;
                }
                if (!changed) continue;
                bool failed = false;
                FormulaEngine.EvaluatePrintEvents(scripts, [layout], probe, clock, error =>
                {
                    if (FormulaEngine.ReachedLimit(error)) throw error;
                    failed = true;
                });
                if (failed) return message;
            }
        }
        return null;
    }
}
