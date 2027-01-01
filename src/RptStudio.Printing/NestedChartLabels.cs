namespace RptStudio.Printing;

internal static class NestedChartLabels
{
    // Bound the work before summing Arial advances or allocating lines.
    private static bool ValidLabel(string text) =>
        text.Length <= 1024 && !string.IsNullOrWhiteSpace(text) && text.IndexOfAny(['\r', '\n', '\t']) < 0;

    private static bool Positive(double points) => double.IsFinite(points) && points > 0;

    internal static string[]? Wrap(string text, double width, double fontSize, int maxLines)
    {
        if (!Positive(width) || !Positive(fontSize) || maxLines < 1 || !ValidLabel(text)) return null;

        // Accumulate thousandths of an em so an exact fit rounds just as Width does.
        double space = PrintUserColumnChart.Width(" ", 1000), advance = 0;
        var lines = new List<string>();
        int start = 0, end = 0;
        while (end < text.Length)
        {
            int word = end;
            while (word < text.Length && text[word] == ' ') word++;
            if (word == text.Length) break;
            int next = text.IndexOf(' ', word);
            if (next < 0) next = text.Length;
            double letters = PrintUserColumnChart.Width(text[word..next], 1000);
            if (letters * fontSize / 1000 > width) return null;
            if (advance == 0) start = word;
            else
            {
                advance += (word - end) * space;
                if ((advance + letters) * fontSize / 1000 > width)
                {
                    if (lines.Count + 1 >= maxLines) return null;
                    lines.Add(text[start..end]);
                    start = word;
                    advance = 0;
                }
            }
            advance += letters;
            end = next;
        }
        lines.Add(text[start..end]);
        return lines.ToArray();
    }

    internal static (int Columns, int Rows, double Width, double Pitch)? Legend(
        IReadOnlyList<string> labels, double height, double maxWidth, double fontSize)
    {
        if (labels.Count is < 1 or > 4096 || !Positive(height) || !Positive(maxWidth) || !Positive(fontSize))
            return null;

        double pitch = fontSize * 1.5;
        if (pitch > height) return null;
        int capacity = (int)Math.Min(labels.Count, Math.Floor(height / pitch));
        int columns = (labels.Count + capacity - 1) / capacity;
        int rows = (labels.Count + columns - 1) / columns;

        // Equal cells in input order, including repeated labels. Each cell reserves
        // one em for the swatch, half an em for the gap and 2.25 em for padding.
        double widest = 0;
        foreach (string label in labels)
        {
            if (!ValidLabel(label)) return null;
            widest = Math.Max(widest, PrintUserColumnChart.Width(label, fontSize));
        }
        double width = columns * (widest + 3.75 * fontSize);
        return width <= maxWidth ? (columns, rows, width, pitch) : null;
    }
}
