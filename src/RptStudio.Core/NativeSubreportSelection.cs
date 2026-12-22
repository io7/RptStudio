using System.Text;

namespace RptStudio.Core;

internal static class NativeSubreportSelection
{
    private const string And = "\r\nand\r\n";

    // RemoveAt takes the term with its separator; TermAt is the term alone, with its comments.
    internal sealed record Clause(int FieldAt, int FieldLength, int RemoveAt, int RemoveLength, int TermAt, int TermLength);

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

    // Operators that bind less tightly than And, and constructs whose last branch would take an added comparison.
    private static readonly HashSet<string> LooserThanAnd = new(StringComparer.OrdinalIgnoreCase)
        { "or", "xor", "eqv", "imp", "if", "select", "for", "while", "do" };

    /// <summary>
    /// Set one parameter's link comparison to a field, or remove it. <paramref name="links"/> are the comparisons that the
    /// stored links have now. The result is the user's own selection and then each comparison, joined with And.
    /// </summary>
    internal static string Change(string source, IReadOnlyList<(string Field, string Parameter)> links, string parameter, string? field)
    {
        // Saving normalizes line breaks, so read the text as it will be written: a lone carriage return ends a comment there.
        source = NativeFormula.NormalizeLineBreaks(source);
        var comparisons = links.ToList();
        int at = comparisons.FindIndex(c => c.Parameter.Equals(parameter, StringComparison.OrdinalIgnoreCase));
        if (at >= 0)
        {
            var clause = Find(source, comparisons[at].Field, parameter)
                ?? throw new ArgumentException("The linked comparison was edited in the record-selection formula.");
            if (field == null)
            {
                source = Remove(source, clause);
                comparisons.RemoveAt(at);
            }
            else if (!field.Equals(comparisons[at].Field, StringComparison.OrdinalIgnoreCase))
            {
                source = source.Remove(clause.FieldAt, clause.FieldLength).Insert(clause.FieldAt, "{" + field + "}");
                comparisons[at] = (field, comparisons[at].Parameter);
            }
        }
        else if (field != null)
        {
            source = Join(source, field, parameter);
            comparisons.Add((field, parameter));
        }
        if (comparisons.All(c => Filters(source, c.Field, c.Parameter))) return source;

        // A looser operator takes a comparison out of the And chain. Take them all out, wrap what the user wrote, and
        // add them again in their order, each with the comments of its term.
        var moved = new List<string>();
        foreach (var comparison in comparisons.OrderBy(c => Find(source, c.Field, c.Parameter)?.FieldAt).ToArray())
            if (Find(source, comparison.Field, comparison.Parameter) is { } clause)
            {
                moved.Add(source.Substring(clause.TermAt, clause.TermLength).TrimEnd());
                source = Remove(source, clause);
            }
        source = Wrap(source);
        foreach (string term in moved) source = Join(source, term);
        return source;
    }

    /// <summary>Add a link comparison to a selection that has none yet, so that it narrows the whole of it.</summary>
    internal static string Append(string source, string field, string parameter) => Change(source, [], parameter, field);

    // Put a new comparison at the end. The first one of an empty selection is written in parentheses, as SP40 does.
    private static string Join(string source, string field, string parameter) => LastToken(source, Scan(source)) < 0
        ? Join(source, $" (  {{{field}}} = {{?{parameter}}}  )  ")
        : Join(source, $"{{{field}}}={{?{parameter}}}");

    // Put a term at the end. It starts its own line, so a comment before it cannot take it.
    private static string Join(string source, string term)
    {
        if (string.IsNullOrWhiteSpace(source)) return term;
        var tokens = Scan(source);
        int last = LastToken(source, tokens);
        if (last < 0) return source + "\r\n" + term;
        var head = new StringBuilder(source);
        // A semicolon ends the formula, so nothing can follow it.
        for (int i = tokens.Count - 1; i > last; i--) head.Remove(tokens[i].At, tokens[i].Length);
        return head.Append(And).Append(term).ToString();
    }

    // Parenthesize the last statement, which is the value of a formula, where an added And would not cover all of it.
    // The closing parenthesis goes directly after the last token, so never behind a comment.
    private static string Wrap(string source)
    {
        var tokens = Scan(source);
        int last = LastToken(source, tokens);
        if (last < 0) return source;
        int start = last;
        while (start > 0 && !(tokens[start - 1].Is(source, ";") && tokens[start - 1].Depth == 0)) start--;
        if (!tokens.Skip(start).Take(last - start + 1).Any(t => t.Depth == 0 && t.IsLoose(source))) return source;
        return source.Insert(tokens[last].End, ")").Insert(tokens[start].At, "(");
    }

    private static int LastToken(string source, List<Token> tokens)
    {
        int last = tokens.Count - 1;
        while (last >= 0 && tokens[last].Is(source, ";")) last--;
        return last;
    }

    // Whether a comparison narrows the whole selection: it is in the last statement, and neither it nor a group around it
    // stands beside a looser operator. A comparison that is not there as written is left to the user.
    private static bool Filters(string source, string field, string parameter)
    {
        if (Find(source, field, parameter) is not { } clause) return true;
        var tokens = Scan(source);
        int at = tokens.FindIndex(t => t.At == clause.FieldAt);
        for (int depth = tokens[at].Depth; depth >= 0; depth--)
        {
            bool Inside(int i) => tokens[i].Depth > depth || tokens[i].Depth == depth && !tokens[i].Is(source, ";");
            int from = at, to = at;
            while (from > 0 && Inside(from - 1)) from--;
            while (to < tokens.Count - 1 && Inside(to + 1)) to++;
            for (int i = from; i <= to; i++)
                if (tokens[i].Depth == depth && tokens[i].IsLoose(source)) return false;
            for (int i = to + 1; i < tokens.Count && tokens[i].Depth >= depth; i++)
                if (!tokens[i].Is(source, ";")) return false;
        }
        return true;
    }

    // Removing a term must not move what follows it onto the line of a comment.
    private static string Remove(string source, Clause clause)
    {
        string before = source[..clause.RemoveAt], after = source[(clause.RemoveAt + clause.RemoveLength)..];
        // A mark after the text is swallowed when that text ends inside a comment.
        if (after.Length > 0 && after[0] is not ('\r' or '\n') && !Scan(before + "~").Any(t => t.End > before.Length))
            before += "\r\n";
        return before + after;
    }

    // SP40 emits the first rule in parentheses and appends later rules with an AND on
    // its own line. Keep the rest of the user's source, including comments, verbatim.
    internal static Clause? Find(string source, string field, string parameter) =>
        Find(source, Scan(source), 0, source.Length, "{" + field + "}", "{?" + parameter + "}");

    // Searches the And terms of one range, and the inside of a term that is parenthesized as a whole.
    private static Clause? Find(string source, List<Token> tokens, int from, int to, string left, string right)
    {
        var inside = tokens.Where(t => t.At >= from && t.End <= to).ToList();
        if (inside.Count == 0) return null;
        int depth = inside.Min(t => t.Depth);
        var separators = inside.Where(t => t.Depth == depth && t.Is(source, "and") && t.At - 2 >= from && t.End + 2 <= to &&
            source.AsSpan(t.At - 2, 2).SequenceEqual("\r\n") && source.AsSpan(t.End, 2).SequenceEqual("\r\n"))
            .Select(t => t.At - 2).ToList();
        for (int i = separators.Count; i >= 0; i--)
        {
            int start = i == 0 ? from : separators[i - 1] + And.Length;
            int end = i == separators.Count ? to : separators[i];
            var term = inside.Where(t => t.At >= start && t.End <= end).ToList();
            int open = 0, close = term.Count - 1;
            while (open < close && term[open].Is(source, "(") && Closing(source, term, open) == close) (open, close) = (open + 1, close - 1);
            if (close - open == 2 && term[open].Is(source, left) && term[open + 1].Is(source, "=") && term[open + 2].Is(source, right))
            {
                // The first term takes the separator after it. Comments before that term stay.
                int removeAt = i > 0 ? separators[i - 1] : source.AsSpan(start, term[0].At - start).Trim().IsEmpty ? start : term[0].At;
                int removeEnd = i == 0 && separators.Count > 0 ? end + And.Length : end;
                int termAt = i > 0 ? start : removeAt;
                return new(term[open].At, left.Length, removeAt, removeEnd - removeAt, termAt, end - termAt);
            }
            if (open > 0 && Find(source, tokens, term[open - 1].End, term[close + 1].At, left, right) is { } nested) return nested;
        }
        return null;
    }

    private static int Closing(string source, List<Token> term, int open)
    {
        for (int i = open + 1; i < term.Count; i++)
            if (term[i].Depth == term[open].Depth && term[i].Is(source, ")")) return i;
        return -1;
    }

    // A token outside comments. A bracket has the depth of the text around it.
    private readonly record struct Token(int At, int Length, int Depth)
    {
        internal int End => At + Length;
        internal bool Is(string source, string text) => source.AsSpan(At, Length).Equals(text, StringComparison.OrdinalIgnoreCase);
        internal bool IsLoose(string source) => LooserThanAnd.Contains(source.Substring(At, Length));
    }

    // Split as the lexer of the formula engine does (vendor/rpt-formula/src/lexer.rs): a number ends before a letter,
    // words are ASCII, and strings, dates and references hide their text. The formula parser of Core does not read every
    // Crystal statement, so the writer does not depend on it. Block comments are comments to the print converter.
    private static List<Token> Scan(string source)
    {
        var tokens = new List<Token>();
        int depth = 0;
        for (int at = 0; at < source.Length;)
        {
            char c = source[at], next = at + 1 < source.Length ? source[at + 1] : '\0';
            if (c is ' ' or '\t' or '\r' or '\n') { at++; continue; }
            if (c == '/' && next is '/' or '*')
            {
                int stop = next == '/' ? source.IndexOf('\n', at) : source.IndexOf("*/", at + 2, StringComparison.Ordinal);
                at = stop < 0 ? source.Length : next == '/' ? stop : stop + 2;
                continue;
            }
            int end = at + 1;
            if (c is '"' or '\'')
            {
                // A doubled quote is a quote inside the string.
                for (; end < source.Length; end++)
                {
                    if (source[end] != c) continue;
                    if (end + 1 < source.Length && source[end + 1] == c) { end++; continue; }
                    end++;
                    break;
                }
            }
            else if (c is '{' or '#')
            {
                // A reference or a date ends on its own line. Otherwise the mark stands alone.
                int close = source.IndexOfAny([c == '{' ? '}' : '#', '\n'], end);
                if (close >= 0 && source[close] != '\n') end = close + 1;
            }
            else if (char.IsAsciiDigit(c) || c == '.' && char.IsAsciiDigit(next))
            {
                end = at;
                while (end < source.Length && char.IsAsciiDigit(source[end])) end++;
                if (end < source.Length && source[end] == '.')
                    for (end++; end < source.Length && char.IsAsciiDigit(source[end]); end++) { }
            }
            else if (char.IsAsciiLetter(c) || c == '_')
                while (end < source.Length && (char.IsAsciiLetterOrDigit(source[end]) || source[end] == '_')) end++;
            else if (c == ':' && next == '=' || c == '<' && next is '>' or '=' || c == '>' && next == '=' || char.IsSurrogatePair(c, next))
                end++;
            if (c is ')' or ']') depth--;
            tokens.Add(new(at, end - at, depth));
            if (c is '(' or '[') depth++;
            at = end;
        }
        return tokens;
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
        var links = placements.SelectMany(o => Links(o, change.Parameter)).ToArray();
        if (links.Length == 0 || links.Any(l => !l.CanSetSelection) ||
            placements.Any(o => o.OtherSubreportLinks?.Any(l => l.Parameter.Equals(change.Parameter, StringComparison.OrdinalIgnoreCase)) == true))
            throw new ArgumentException("The child parameter has a stored link that cannot change its data selection.");

        // Crystal parameter names ignore case. The formula takes the stored spelling.
        string name = links[0].Parameter;

        // Repeated placements of one embedded report share its record-selection formula.
        var active = links.Where(l => l.SelectData == true).Select(l => l.SelectionField).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (active.Length > 1) throw new ArgumentException("The shared subreport has conflicting selection fields for this parameter.");
        // A field that another link already selects on stays valid, also one that no new selection offers.
        var stored = links.FirstOrDefault(l => l.Selection?.Source.Equals(change.SelectionField, StringComparison.OrdinalIgnoreCase) == true)?.Selection;
        var target = childLayout.SubreportSelectionFields?.SingleOrDefault(f => f.Source.Equals(change.SelectionField, StringComparison.OrdinalIgnoreCase)) ?? stored;
        if (enabled && (target == null || links.Any(l => NativeSubreportLink.ParameterType(l.Type) != target.ParameterType)))
            throw new ArgumentException("Choose a child field with the same value type as the linked parameter.");
        string? next = enabled ? target!.Source : null, previous = active.FirstOrDefault();
        // The comparisons of every filtered link stay together after the user's own selection.
        var comparisons = placements.SelectMany(o => o.SubreportLinks ?? []).Where(l => l.SelectData == true && l.SelectionField != null)
            .GroupBy(l => l.Parameter, StringComparer.OrdinalIgnoreCase).Select(g => (g.First().SelectionField!, g.Key)).ToArray();
        // An edit that neither has nor gets a comparison for this parameter leaves the formula alone.
        string source = previous == null && next == null ? formula.Text
            : NativeSubreportSelection.Change(formula.Text, comparisons, name, next);
        if (source != formula.Text)
        {
            var script = new ScriptChange(child.Scope, formula.Name, "Crystal", "Boolean", source) { Ordinal = formula.Ordinal, Kind = "Record selection" };
            document = Open(document.SetScript(script));
            (parent, _) = document.WritableScope(parentScope);
            (child, _) = document.WritableScope(child.Scope);
        }
        var modified = links.Where(l => l.SelectData != enabled || l.SelectionField != next).ToArray();
        if (modified.Length == 0) return (byte[])document.original.Clone();
        // Writing the formula can declare a previously unused database column. Use its
        // actual slot from the revised child field manager in the parent link records.
        var field = next == null ? null : NativeSubreportSelection.Fields(child).SingleOrDefault(f => f.Source == next) ?? stored;
        return document.WriteContents(parent, NativeSubreportLink.SetSelection(parent, modified, field));
    }

    // Placements of one embedded report share its record selection, so a comparison filters every one of them. An edit that
    // turns one on, or moves it to another field, needs a link to that parameter on each placement. Each link records the
    // selection too, so a link that joins a filtered parameter is stored like the others.
    private byte[] SettleSharedSelections(IReadOnlyList<SubreportLinkChange> changes, byte[] bytes)
    {
        var result = Open(bytes);
        foreach (var change in changes)
        {
            string child = controls[change.Id].SubreportId!, scope = change.Id[..change.Id.LastIndexOf(':')];
            var placements = result.Placements(scope, child);
            var links = placements.SelectMany(o => Links(o, change.Parameter)).ToArray();
            var before = SelectionFields(Placements(scope, child), change.Parameter);
            if (SelectionFields(placements, change.Parameter).Except(before, StringComparer.OrdinalIgnoreCase).Any() &&
                placements.Any(o => !Links(o, change.Parameter).Any()))
                throw new ArgumentException($"Another placement uses this subreport and has no link to '{change.Parameter}', " +
                    "so selecting data with it would filter that placement too. Link it on every placement of the subreport, " +
                    "or clear Select data in subreport based on field.");

            var direct = links.Where(l => l.SelectData != true).ToArray();
            var shared = links.Where(l => l.SelectData == true && l.CanSetSelection)
                .DistinctBy(l => l.SelectionField, StringComparer.OrdinalIgnoreCase).ToArray();
            // A new link, or a new source, takes the shared state. So does a mix that an earlier version stored.
            bool settles = change.Action is "Add" or "Create" || change.Action == "Change" &&
                Links(controls[change.Id], change.Parameter).Any(l => !l.Source.Equals(change.Source, StringComparison.OrdinalIgnoreCase));
            if (!settles || direct.Length == 0 || shared.Length != 1) continue;
            var (part, _) = result.WritableScope(scope);
            bytes = result.WriteContents(part, NativeSubreportLink.SetSelection(part, direct, shared[0].Selection!));
            result = Open(bytes);
        }
        return bytes;
    }

    private LayoutObject[] Placements(string scope, string child) =>
        WritableScope(scope).Layout.Sections.SelectMany(s => s.Objects).Where(o => o.SubreportId == child).ToArray();

    private static IEnumerable<SubreportFieldLink> Links(LayoutObject placement, string parameter) =>
        (placement.SubreportLinks ?? []).Where(l => l.Parameter.Equals(parameter, StringComparison.OrdinalIgnoreCase));

    private static string?[] SelectionFields(IEnumerable<LayoutObject> placements, string parameter) =>
        placements.SelectMany(o => Links(o, parameter)).Where(l => l.SelectData == true).Select(l => l.SelectionField).ToArray();
}
