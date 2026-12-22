using Majorsilence.Crystal.Converter.Formula;

namespace RptStudio.Core;

internal static class NativeSubreportSelection
{
    private const string And = "\r\nand\r\n";

    internal sealed record Clause(int FieldAt, int FieldLength, int RemoveAt, int RemoveLength);

    internal static NativeFormula? Formula(ReportDefinitionPart child) =>
        child.Formulas.OfType<NativeFormula>().Where(f => f.Purpose == 1 && !f.Basic).Take(2).ToArray() is [var formula] ? formula : null;

    internal static IEnumerable<SubreportLinkField> Fields(ReportDefinitionPart child)
    {
        foreach (string name in child.DatabaseFields.Sources)
        {
            var field = child.DatabaseFields.Resolve(name);
            var type = field.NativeType ?? field.Declaration?.Type;
            if (type?.Scalar == true) yield return new(name, type.Type) { Slot = field.Slot };
        }
        foreach (var field in child.ReportFields.LinkSources.Where(f => f.Pool == 1)) yield return field;
    }

    internal static string Append(string source, string field, string parameter) => string.IsNullOrWhiteSpace(source)
        ? $" (  {{{field}}} = {{?{parameter}}}  )  "
        : source + And + $"{{{field}}}={{?{parameter}}}";

    // SP40 emits the first rule in parentheses and appends later rules with an AND on
    // its own line. Keep the rest of the user's source, including comments, verbatim.
    internal static Clause? Find(string source, string field, string parameter)
    {
        string left = "{" + field + "}", right = "{?" + parameter + "}";
        HashSet<int>? references = null;
        int end = source.Length;
        while (end > 0)
        {
            int previous = source.LastIndexOf(And, end - 1, end, StringComparison.OrdinalIgnoreCase);
            int start = previous < 0 ? 0 : previous + And.Length;
            var term = source.AsSpan(start, end - start).Trim();
            while (term.Length > 1 && term[0] == '(' && term[^1] == ')') term = term[1..^1].Trim();
            if (term.StartsWith(left, StringComparison.OrdinalIgnoreCase))
            {
                var rest = term[left.Length..].TrimStart();
                if (rest.Length > 0 && rest[0] == '=' && rest[1..].Trim().Equals(right, StringComparison.OrdinalIgnoreCase))
                {
                    int at = source.IndexOf(left, start, end - start, StringComparison.OrdinalIgnoreCase);
                    // Identical text inside a string or a block comment is not a link.
                    references ??= CrystalExpressions.Parse(source).Tokens.Where(t => t.Terminal.Name == CrystalFormulaGrammar.FieldRefTerm)
                        .Select(t => t.Location.Position).ToHashSet();
                    if (references.Contains(at))
                    {
                        int removeAt = previous < 0 ? start : previous;
                        int removeEnd = previous < 0 && end < source.Length ? end + And.Length : end;
                        return new(at, left.Length, removeAt, removeEnd - removeAt);
                    }
                }
            }
            if (previous < 0) break;
            end = previous;
        }
        return null;
    }
}

public sealed partial class ReportDocument
{
    private byte[] SetLinkSelection(SubreportLinkChange change)
    {
        bool enabled = change.SelectData!.Value;
        if (change.Action is not ("Add" or "Change" or "Create") || enabled != !string.IsNullOrWhiteSpace(change.SelectionField))
            throw new ArgumentException("Choose a compatible child field when enabling subreport data selection.");

        // Capture parent binding and child formula changes in the same returned edit.
        var sourceBytes = ApplySubreportLink(change with { SelectData = null, SelectionField = null });
        var document = original.AsSpan().SequenceEqual(sourceBytes) ? this : Open(sourceBytes);
        var obj = document.controls[change.Id];
        var (child, childLayout) = document.WritableScope(obj.SubreportId!);
        var formula = NativeSubreportSelection.Formula(child) ?? throw new ArgumentException("This subreport has no editable record selection.");
        string parentScope = change.Id[..change.Id.LastIndexOf(':')];
        var (parent, parentLayout) = document.WritableScope(parentScope);
        var placements = parentLayout.Sections.SelectMany(s => s.Objects).Where(o => o.SubreportId == obj.SubreportId).ToArray();
        var links = placements.SelectMany(o => o.SubreportLinks ?? []).Where(l => l.Parameter == change.Parameter).ToArray();
        if (links.Length == 0 || links.Any(l => !l.CanSetSelection) ||
            placements.Any(o => o.OtherSubreportLinks?.Any(l => l.Parameter.Equals(change.Parameter, StringComparison.OrdinalIgnoreCase)) == true))
            throw new ArgumentException("The child parameter has a stored link that cannot change its data selection.");

        // Repeated placements of one embedded report share its record-selection formula.
        var active = links.Where(l => l.SelectData == true).Select(l => l.SelectionField).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (active.Length > 1) throw new ArgumentException("The shared subreport has conflicting selection fields for this parameter.");
        var target = childLayout.SubreportSelectionFields?.SingleOrDefault(f => f.Source.Equals(change.SelectionField, StringComparison.OrdinalIgnoreCase));
        if (enabled && (target == null || links.Any(l => NativeSubreportLink.ParameterType(l.Type) != target.ParameterType)))
            throw new ArgumentException("Choose a child field with the same value type as the linked parameter.");
        string? next = enabled ? target!.Source : null, previous = active.FirstOrDefault();
        string source = formula.Text;
        if (previous != next)
        {
            if (previous == null) source = NativeSubreportSelection.Append(source, next!, change.Parameter);
            else
            {
                var clause = NativeSubreportSelection.Find(source, previous, change.Parameter)
                    ?? throw new ArgumentException("The linked comparison was edited in the record-selection formula.");
                source = next == null ? source.Remove(clause.RemoveAt, clause.RemoveLength)
                    : source.Remove(clause.FieldAt, clause.FieldLength).Insert(clause.FieldAt, "{" + next + "}");
            }
            var script = new ScriptChange(child.Scope, formula.Name, "Crystal", "Boolean", source) { Ordinal = formula.Ordinal, Kind = "Record selection" };
            document = Open(document.SetScript(script));
            (parent, _) = document.WritableScope(parentScope);
            (child, _) = document.WritableScope(child.Scope);
        }
        var modified = links.Where(l => l.SelectData != enabled || l.SelectionField != next).ToArray();
        if (modified.Length == 0) return (byte[])document.original.Clone();
        // Writing the formula can declare a previously unused database column. Use its
        // actual slot from the revised child field manager in the parent link records.
        var field = next == null ? null : NativeSubreportSelection.Fields(child).Single(f => f.Source == next);
        return document.WriteContents(parent, NativeSubreportLink.SetSelection(parent, modified, field));
    }
}
