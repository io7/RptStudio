namespace RptStudio.Printing;

// Writes the final page number and page count into a text that joins them with other text. A line limit
// keeps only the first lines of the text, so just the numbers change and the lines stay as they are.
// The caption is the whole text with a mark for each number. A text that does not match it stays as
// the engine printed it.
internal static class PrintPageCaption
{
    internal static string Fill(string text, string caption, Func<char, string> value)
    {
        // The lines of a limited text differ from the caption in their white space.
        int[] printed = Solid(text), whole = Solid(caption);
        foreach (bool complete in new[] { true, false })
        {
            var numbers = new Stack<(int Start, int Length, char Mark)>();
            if (!Match(0, 0)) continue;
            // The last number was found first and lies at the bottom of the stack.
            foreach (var (start, length, mark) in numbers.Reverse()) text = text[..start] + value(mark) + text[(start + length)..];
            return text;

            bool Match(int i, int j)
            {
                for (; i < printed.Length; i++, j++)
                {
                    if (j == whole.Length) return false;
                    char expected = caption[whole[j]];
                    if (expected is PrintVariables.PageMark or PrintVariables.CountMark)
                    {
                        int digits = 0;
                        while (printed[i] + digits < text.Length && char.IsAsciiDigit(text[printed[i] + digits])) digits++;
                        for (; digits > 0; digits--)
                            if (Match(i + digits, j + 1))
                            {
                                numbers.Push((printed[i], digits, expected));
                                return true;
                            }
                        return false;
                    }
                    if (text[printed[i]] != expected) return false;
                }
                // A limited text ends between two words. That tells a number from a digit that follows it.
                return j == whole.Length || !complete && (j == 0 || whole[j] > whole[j - 1] + 1);
            }
        }
        return text;
    }

    private static int[] Solid(string text) => Enumerable.Range(0, text.Length).Where(i => !char.IsWhiteSpace(text[i])).ToArray();
}
