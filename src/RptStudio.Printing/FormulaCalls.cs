using System.Text;
using RptStudio.Core;

namespace RptStudio.Printing;

/// <summary>Finds the function calls in the text of a formula. Words in a quoted text, a comment or a field name are no calls.</summary>
internal static class FormulaCalls
{
    internal sealed record Call(string Name, string Text, string[] Arguments);

    /// <summary>An argument without the brackets around all of it.</summary>
    internal static string Unwrapped(string argument)
    {
        while (argument is ['(', .., ')']) argument = argument[1..^1].Trim();
        return argument;
    }

    /// <summary>The name of the field that an argument is, or null for one that is more or less than a field.</summary>
    internal static string? Field(string argument) =>
        Unwrapped(argument) is ['{', .., '}'] field && field.IndexOf('}') == field.Length - 1 ? field[1..^1].Trim() : null;

    /// <summary>The names of the fields that the formula reads. One in a comment or a quoted text is none.</summary>
    internal static List<string> Fields(string text, bool basic)
    {
        var names = new List<string>();
        if (text.Contains('{'))
            FormulaReferences.Rename(text, basic, name =>
            {
                names.Add(name);
                return null;
            });
        return names;
    }

    /// <summary>The formula without its comments. The line breaks after them stay. Lines that Basic joins are one line.</summary>
    internal static string WithoutComments(string text, bool basic) => Without(text, basic, texts: false);

    /// <summary>The words of the formula itself: without its comments, its quoted texts and the names of its fields.</summary>
    internal static string Words(string text, bool basic) => Without(FormulaReferences.Rename(text, basic, _ => ""), basic, texts: true);

    private static string Without(string text, bool basic, bool texts)
    {
        var result = new StringBuilder(text.Length);
        int from = 0;
        foreach (var (start, length) in Skipped(text, basic))
        {
            if (!texts && !IsComment(text, start, basic)) continue;
            result.Append(text, from, start - from);
            from = start + length;
        }
        return from == 0 ? text : result.Append(text, from, text.Length - from).ToString();
    }

    // The scanner's own parts, which are quoted texts and comments, and in Basic the underscore and the line break that join
    // two lines. By position, each with its length.
    private static SortedDictionary<int, int> Skipped(string text, bool basic)
    {
        var parts = new SortedDictionary<int, int>();
        FormulaReferences.Rename(text, basic, _ => null, (start, length) => parts.Add(start, length));
        if (!basic || !text.Contains('_')) return parts;
        for (int i = 0; i < text.Length;)
        {
            if (parts.TryGetValue(i, out int length)) { i += length; continue; }
            int close = text[i] == '{' ? text.IndexOf('}', i) : -1;
            if (close >= 0) { i = close + 1; continue; }
            int end = i + 1;
            if (text[i] == '_' && i > 0 && text[i - 1] is ' ' or '\t')
            {
                while (end < text.Length && text[end] is ' ' or '\t') end++;
                if (end < text.Length && text[end] is '\r' or '\n')
                {
                    end += text.AsSpan(end).StartsWith("\r\n") ? 2 : 1;
                    parts.Add(i, end - i);
                }
            }
            i = end;
        }
        return parts;
    }

    // Of the parts that are skipped, the others are quoted texts.
    private static bool IsComment(string text, int start, bool basic) => basic ? text[start] != '"' : text[start] == '/';

    /// <summary>The formula with blanks in place of its comments, its quoted texts and its fields, so that every other sign keeps its position.</summary>
    internal static string Blanked(string text, bool basic)
    {
        var parts = Skipped(text, basic);
        var result = text.ToCharArray();
        for (int i = 0; i < text.Length; i++)
        {
            int end = parts.TryGetValue(i, out int length) ? i + length : text[i] == '{' ? text.IndexOf('}', i) + 1 : 0;
            for (; i < end; i++) if (text[i] is not ('\r' or '\n')) result[i] = ' ';
            if (end > 0) i--;
        }
        return new(result);
    }

    /// <summary>The formula with another text for each call, field and other word that the functions give one for.</summary>
    internal static string Replace(string text, bool basic, Func<Call, string?> call, Func<string, string?>? field = null, Func<string, string?>? word = null)
    {
        var skipped = Skipped(text, basic);
        var result = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length;)
        {
            int end = Part(i);
            string? replacement = null;
            if (text[i] == '{') replacement = field?.Invoke(text[i..end]);
            else if (char.IsLetter(text[i]))
            {
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_')) end++;
                if (Read(text[i..end], i, end) is not { } found) replacement = word?.Invoke(text[i..end]);
                else if ((replacement = call(found)) != null) end = i + found.Text.Length;
            }
            result.Append(replacement ?? text[i..end]);
            i = end;
        }
        return result.ToString();

        int Part(int at)
        {
            if (skipped.TryGetValue(at, out int length)) return at + length;
            int close = text[at] == '{' ? text.IndexOf('}', at) : -1;
            return close < 0 ? at + 1 : close + 1;
        }

        Call? Read(string name, int start, int at)
        {
            while (at < text.Length && (char.IsWhiteSpace(text[at]) || skipped.ContainsKey(at) && IsComment(text, at, basic))) at = Part(at);
            if (at == text.Length || text[at] != '(') return null;
            var arguments = new List<string>();
            int from = at + 1;
            for (int depth = 0; at < text.Length; at = Part(at))
            {
                if (skipped.ContainsKey(at)) continue;
                if (text[at] is '(' or '[') depth++;
                else if (text[at] is ')' or ']') depth--;
                if (depth > 0 && (depth > 1 || text[at] != ',')) continue;
                arguments.Add(WithoutComments(text[from..at], basic).Trim());
                from = at + 1;
                if (depth == 0) return new(name, text[start..from], [.. arguments]);
            }
            return null;
        }
    }
}
