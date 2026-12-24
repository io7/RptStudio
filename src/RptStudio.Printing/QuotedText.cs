using System.Text;
using RptStudio.Core;

namespace RptStudio.Printing;

// The converter edits the text of a formula before it reads it, and heeds no quotes. "2025. Final" lost its period and
// "the end if done" two words, "see ToText(12) here" printed an error and "CurrentFieldValue" nothing.
//
// So during a conversion a mark stands between the letters of each quoted text. The converter then finds none of its
// words there, and still has the text as one literal with its spaces and capitals. PrintFieldNames puts the marks in
// and takes them out of the result.
internal static class QuotedText
{
    // Unicode keeps these three for the inner use of a program, so they are in no report.
    private const char Mark = '\uFDD0', Opening = '\uFDD1', Closing = '\uFDD2';

    /// <summary>The formula with the marks in its quoted texts.</summary>
    internal static string Protect(string text, bool basic)
    {
        if (text.IndexOf('"') < 0 && (basic || text.IndexOf('\'') < 0) || text.Contains(Mark)) return text;
        var quoted = new List<Range>();
        bool closed = true;
        FormulaReferences.Rename(text, basic, _ => null, (start, length) =>
        {
            char quote = text[start];
            // Any other skipped part is a comment.
            if (quote != '"' && (basic || quote != '\'')) return;
            // An apostrophe over a line break starts a comment of a formula that is in Basic syntax after all.
            closed &= length > 1 && text[start + length - 1] == quote && (quote == '"' || text.IndexOf('\n', start, length) < 0);
            // The converter must know the name of a group.
            if (closed && !PrintSummaryGroups.GroupName().IsMatch(text.AsSpan(start + 1, length - 2))) quoted.Add((start + 1)..(start + length - 1));
        });
        if (!closed) return text;
        var result = new StringBuilder(text.Length * 2);
        int from = 0;
        foreach (var range in quoted)
        {
            result.Append(text, from, range.Start.Value - from);
            from = range.End.Value;
            for (int i = range.Start.Value; i < from; i++)
            {
                char c = text[i];
                result.Append(c switch { '{' => Opening, '}' => Closing, _ => c });
                // A doubled quote is one character of the text.
                if (c == text[range.Start.Value - 1]) result.Append(text[++i]);
                if (i + 1 < from && !char.IsWhiteSpace(c) && !char.IsWhiteSpace(text[i + 1]) && !char.IsHighSurrogate(c)) result.Append(Mark);
            }
        }
        return result.Append(text, from, text.Length - from).ToString();
    }

    /// <summary>What the converter wrote, without the marks.</summary>
    internal static string Restore(string written) => written.IndexOfAny([Mark, Opening, Closing]) < 0 ? written
        : written.Replace(Mark.ToString(), "", StringComparison.Ordinal).Replace(Opening, '{').Replace(Closing, '}');
}
