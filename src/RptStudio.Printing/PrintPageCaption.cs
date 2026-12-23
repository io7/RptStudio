namespace RptStudio.Printing;

// Writes the final page number and page count into a text that joins them with other text. A line limit
// keeps only the first lines of the text, so just the numbers change and the lines stay as they are.
// The caption is the whole text with a mark for each number. A text that does not match it, or that
// allows more than one result, stays as the engine printed it.
internal static class PrintPageCaption
{
    internal static string Fill(string text, string caption, Func<char, string> value)
    {
        int[] printed = Solid(text), whole = Solid(caption);
        // The text ends where the caption ends, or between two of its words.
        var results = Matches(0, 0).Where(m => m.End == whole.Length || m.End > 0 && whole[m.End] > whole[m.End - 1] + 1)
            .Select(m => m.Numbers.Reverse().Aggregate(text, (t, n) => t[..n.Start] + value(n.Mark) + t[(n.Start + n.Length)..])).Distinct().ToArray();
        return results is [var result] ? result : text;

        IEnumerable<(int End, (int Start, int Length, char Mark)[] Numbers)> Matches(int i, int j)
        {
            for (; i < printed.Length && j < whole.Length; i++, j++)
            {
                if (i > 0 && !SameSpace(i, j)) yield break;
                char expected = caption[whole[j]];
                if (expected is PrintVariables.PageMark or PrintVariables.CountMark)
                {
                    int start = printed[i];
                    for (int digits = 1; start + digits <= text.Length && char.IsAsciiDigit(text[start + digits - 1]); digits++)
                        foreach (var (end, rest) in Matches(i + digits, j + 1)) yield return (end, [(start, digits, expected), .. rest]);
                    yield break;
                }
                if (text[printed[i]] != expected) yield break;
            }
            if (i == printed.Length) yield return (j, []);
        }

        // The lines of a limited text are joined by line breaks, also inside a word that is longer than a line.
        bool SameSpace(int i, int j)
        {
            string space = text[(printed[i - 1] + 1)..printed[i]];
            return whole[j] > whole[j - 1] + 1 ? space.Length > 0 : space.Length == 0 || space.Contains('\n');
        }
    }

    private static int[] Solid(string text) => Enumerable.Range(0, text.Length).Where(i => !char.IsWhiteSpace(text[i])).ToArray();
}
