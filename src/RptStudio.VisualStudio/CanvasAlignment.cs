using System;
using System.Collections.Generic;

namespace RptStudio.VisualStudio;

// Native report bounds in twips, without the engine contract, so the tests can use them.
internal readonly struct AlignBox
{
    public AlignBox(int left, int top, int width, int height)
    {
        Left = left;
        Top = top;
        Width = width;
        Height = height;
    }

    public int Left { get; }
    public int Top { get; }
    public int Width { get; }
    public int Height { get; }

    public bool SameAs(AlignBox other) => Left == other.Left && Top == other.Top && Width == other.Width && Height == other.Height;
    public override string ToString() => $"{Left},{Top},{Width},{Height}";
}

// Align with Object… as in the VS Code designer (canvas.js alignBounds and its dialog).
internal static class CanvasAlignment
{
    internal static readonly (string Value, string Text)[] Edges =
    {
        ("left", "Left edges"), ("right", "Right edges"), ("center", "Horizontal centers"), ("width", "Same width")
    };

    internal const string NotSized = "Only text and field objects with a real size can be aligned.";
    internal const string UnknownPage = "The page width of this report is unknown, so nothing was aligned.";
    internal const string NoEdge = "Choose how to align the object.";
    internal const string LeftOfPage = "The object would start left of the page. Choose another alignment, or move the reference object first.";
    internal const string RightOfPage = "The object would pass the right edge of the page. Choose another alignment, or make the object narrower first.";
    internal const string AlreadyAligned = "Already aligned. Nothing was changed.";
    internal const string Changed = "The report changed. Cancel, then open Align with Object again.";

    internal static bool Sized(AlignBox b) => b.Left >= 0 && b.Top >= 0 && b.Width > 0 && b.Height > 0;

    // Only the left edge or the width changes, in native twips, so the zoom cannot change the
    // result. A result off the page is refused, not clamped: a clamped object would look aligned
    // without being aligned.
    internal static (AlignBox? Bounds, string? Error) Align(AlignBox target, AlignBox reference, string? edge, int pageWidth)
    {
        if (!Sized(target) || !Sized(reference)) return (null, NotSized);
        if (pageWidth <= 0) return (null, UnknownPage);
        long left = target.Left, width = target.Width;
        switch (edge)
        {
            case "left": left = reference.Left; break;
            case "right": left = (long)reference.Left + reference.Width - target.Width; break;
            case "center":
                // Twice the exact left edge. An odd value is a half twip, which rounds up.
                long twice = 2L * reference.Left + reference.Width - target.Width;
                left = twice < 0 ? -1 : (twice + 1) / 2;
                break;
            case "width": width = reference.Width; break;
            default: return (null, NoEdge);
        }
        if (left < 0) return (null, LeftOfPage);
        if (left > short.MaxValue || left + width > pageWidth) return (null, RightOfPage);
        return (new AlignBox((int)left, target.Top, (int)width, target.Height), null);
    }

    // The outline text, as the VS Code designer names an object: the caption of a text, else the
    // object name, else its kind; the name follows in brackets when the text differs from it.
    internal static string ObjectLabel(string kind, string name, string text)
    {
        string caption = string.Join(" ", text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        string outline = (kind is "Text" or "Field heading" || name.Length == 0) && caption.Length > 0 ? caption
            : name.Length > 0 ? name : kind;
        return outline == name || name.Length == 0 ? outline : outline + " (" + name + ")";
    }

    // References are named by section and visible text. Two that read alike get their object
    // name, then a number in canvas order.
    internal static string[] ChoiceLabels(IReadOnlyList<(string Label, string Name)> choices)
    {
        var labels = new string[choices.Count];
        for (int i = 0; i < labels.Length; i++) labels[i] = choices[i].Label;
        var counts = Count(labels);
        for (int i = 0; i < labels.Length; i++)
        {
            string name = choices[i].Name;
            if (counts[labels[i]] > 1 && name.Length > 0 && !labels[i].EndsWith("(" + name + ")", StringComparison.Ordinal))
                labels[i] += " (" + name + ")";
        }
        counts = Count(labels);
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < labels.Length; i++)
        {
            if (counts[labels[i]] < 2) continue;
            int number = (seen.TryGetValue(labels[i], out int previous) ? previous : 0) + 1;
            seen[labels[i]] = number;
            labels[i] += " #" + number;
        }
        return labels;
    }

    private static Dictionary<string, int> Count(string[] labels)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string label in labels) counts[label] = (counts.TryGetValue(label, out int count) ? count : 0) + 1;
        return counts;
    }

    // Default to the object in another section that overlaps the target the most: that is
    // usually the column it belongs to. Ties keep the first in canvas order.
    internal static int DefaultReference(AlignBox target, int homeSection, IReadOnlyList<(int Section, AlignBox Bounds)> choices)
    {
        int best = 0;
        (int Other, long Overlap) score = (-1, long.MinValue);
        for (int i = 0; i < choices.Count; i++)
        {
            var r = choices[i].Bounds;
            var next = (choices[i].Section == homeSection ? 0 : 1,
                Math.Min((long)target.Left + target.Width, (long)r.Left + r.Width) - Math.Max(target.Left, r.Left));
            if (next.Item1 > score.Other || (next.Item1 == score.Other && next.Item2 > score.Overlap))
            {
                best = i;
                score = next;
            }
        }
        return best;
    }
}
