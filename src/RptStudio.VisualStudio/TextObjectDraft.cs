using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace RptStudio.VisualStudio;

// The text of Edit Text Object as a list of paragraph marks, characters and fields, as text-object.js
// has it for VS Code. The rich text box only shows it, so its document never decides what is saved,
// and typing can never split a field or turn one into text.
internal sealed class TextObjectDraft
{
    internal sealed class Style
    {
        internal Style(TemplateFont font, string? color) { Font = font; Color = color ?? ""; }
        public TemplateFont Font { get; }
        public string Color { get; }
        public bool SameAs(Style other) => ReferenceEquals(this, other) || Color == other.Color && Font.SameAs(other.Font);

        public Style With(string? family = null, double? size = null, bool? bold = null, bool? italic = null, bool? underline = null, string? color = null) =>
            new(new TemplateFont { Family = family ?? Font.Family, Size = size ?? Font.Size, Bold = bold ?? Font.Bold, Italic = italic ?? Font.Italic,
                Underline = underline ?? Font.Underline, Strikeout = Font.Strikeout }, color ?? Color);
    }

    internal sealed class Item
    {
        // One of these: a paragraph mark, a character or a field.
        public bool Mark { get; set; }
        public char Char { get; set; }
        public string? Field { get; set; }
        public string? Kind { get; set; }
        public int? Source { get; set; }
        // The stored run that the item comes from. The report keeps what the editor does not show of it.
        public int? Element { get; set; }
        // A field that was put in once more. It leaves its formulas with the one that is there already.
        public bool Again { get; set; }
        public Style Style { get; set; } = null!;
        public bool IsText => !Mark && Field == null;
        public Item Copy(Style? style = null) =>
            new() { Mark = Mark, Char = Char, Field = Field, Kind = Kind, Source = Source, Element = Element, Again = Again, Style = style ?? Style };
    }

    // Positions lie between the items. The first item is the mark of the first paragraph, so 1 is the start of the text.
    internal readonly struct Range
    {
        public Range(int anchor, int focus) { Anchor = anchor; Focus = focus; }
        public int Anchor { get; }
        public int Focus { get; }
        public int Start => Math.Min(Anchor, Focus);
        public int End => Math.Max(Anchor, Focus);
        public bool IsEmpty => Anchor == Focus;
    }

    private sealed class Step
    {
        public Step(IReadOnlyList<Item> items, Range selection) { Items = items; Selection = selection; }
        public IReadOnlyList<Item> Items { get; }
        public Range Selection { get; }
    }

    private const int MaxSteps = 200;
    private readonly List<Step> done = new(), undone = new();
    private readonly string id = Guid.NewGuid().ToString("N");
    private bool typing;
    public IReadOnlyList<Item> Items { get; private set; }
    public int End => Items.Count;

    public TextObjectDraft(TemplateTextParagraph[] paragraphs) => Items = Read(paragraphs);

    private static List<Item> Read(TemplateTextParagraph[] paragraphs)
    {
        var items = new List<Item>();
        foreach (var paragraph in paragraphs)
        {
            var first = paragraph.Runs[0];
            items.Add(new Item { Mark = true, Source = paragraph.Source, Style = new(first.Font, first.Color), Element = first.Field == null ? first.Element : null });
            foreach (var run in paragraph.Runs)
            {
                var style = new Style(run.Font, run.Color);
                if (run.Field != null) items.Add(new Item { Field = run.Field, Kind = run.FieldKind, Style = style, Element = run.Element, Again = run.Copy });
                else items.AddRange(run.Text.Select(c => new Item { Char = c, Style = style, Element = run.Element }));
            }
        }
        return items;
    }

    private void Change(IReadOnlyList<Item> next, Range selection, bool isTyping)
    {
        // Text typed in one go is one step.
        if (!isTyping || !typing) done.Add(new(Items, selection));
        if (done.Count > MaxSteps) done.RemoveAt(0);
        undone.Clear();
        typing = isTyping;
        Items = next;
    }

    public int MarkBefore(int position) { int i = position - 1; while (!Items[i].Mark) i--; return i; }
    private bool IsLineEnd(int position) => position >= Items.Count || Items[position].Mark;

    // The style and the stored run that text typed at a position gets: those of the text before it.
    public Style StyleAt(int position) => Near(position).Style;
    private Item Near(int position) => Items[position - 1].Mark && !IsLineEnd(position) ? Items[position] : Items[position - 1];

    public int Replace(int start, int end, IReadOnlyList<Item> added, Range selection, bool isTyping = false)
    {
        var next = Items.Take(start).Concat(added).Concat(Items.Skip(end)).ToList();
        int mark = MarkBefore(start);
        // From the start of a line into a later one, only the later one is left. It keeps its alignment and indents.
        if (mark == start - 1 && (!IsLineEnd(end) || Items[end - 1].Mark) && !added.Any(i => i.Mark) && Items.Skip(start).Take(end - start).LastOrDefault(i => i.Mark) is { } last) next[mark] = last;
        // An empty line keeps the style of the text that was deleted from it.
        else if (end > start && !Items[start].Mark && (mark + 1 >= next.Count || next[mark + 1].Mark))
        {
            next[mark] = Items[mark].Copy(Items[start].Style);
            next[mark].Element = Items[start].Field != null ? null : Items[start].Element;
        }
        // Without its original, a copy that stands there already is the field. A new one leaves the formulas with it.
        foreach (var item in added.Where(i => i.Again))
        {
            if (next.Any(i => i.Field != null && !i.Again && i.Element == item.Element)) continue;
            int twin = Enumerable.Range(0, next.Count).Where(i => next[i].Again && next[i].Element == item.Element)
                .OrderBy(i => i >= start && i < start + added.Count).First();
            next[twin] = next[twin].Copy();
            next[twin].Again = false;
        }
        Change(next, selection, isTyping);
        return start + added.Count;
    }

    // Text with line breaks, as items in one style. A new line continues the paragraph it starts in.
    public List<Item> TextItems(string text, int position, Style? style = null)
    {
        var near = Near(position);
        int? source = Items[MarkBefore(position)].Source;
        int? element = near.Field != null || style != null && !style.SameAs(near.Style) ? null : near.Element;
        return text.Replace("\r\n", "\n").Replace('\r', '\n').Where(c => c is '\n' or '\t' || !char.IsControl(c) && c is not ('\u2028' or '\u2029')).Select(c => c == '\n'
            ? new Item { Mark = true, Source = source, Style = style ?? near.Style }
            : new Item { Char = c, Style = style ?? near.Style, Element = element }).ToList();
    }

    public void Format(Range range, Func<Style, Style> change)
    {
        Change(Items.Select((item, i) =>
        {
            // The text of a line starts after its mark. An empty line has only the mark to hold a style.
            bool line = item.Mark && IsLineEnd(i + 1) && i >= range.Start - 1 && i < range.End;
            return line || !item.Mark && i >= range.Start && i < range.End ? item.Copy(change(item.Style)) : item;
        }).ToList(), range, false);
    }

    public IReadOnlyList<Style> Styles(Range range)
    {
        var styles = new List<Style>();
        for (int i = range.Start; i < range.End; i++)
            if (!Items[i].Mark && !styles.Any(Items[i].Style.SameAs)) styles.Add(Items[i].Style);
        if (styles.Count == 0) styles.Add(StyleAt(range.Start));
        return styles;
    }

    // Undo and redo return the selection to restore, or null when there is no step.
    public Range? Undo(Range selection) => Travel(done, undone, selection);
    public Range? Redo(Range selection) => Travel(undone, done, selection);
    private Range? Travel(List<Step> from, List<Step> to, Range selection)
    {
        if (from.Count == 0) return null;
        var step = from[from.Count - 1];
        from.RemoveAt(from.Count - 1);
        to.Add(new(Items, selection));
        Items = step.Items;
        typing = false;
        return step.Selection;
    }

    /// <summary>The next change starts a new undo step.</summary>
    public void Pause() => typing = false;

    public string Text(int start, int end)
    {
        var text = new StringBuilder();
        for (int i = start; i < end; i++)
            if (Items[i].Mark) text.Append("\r\n");
            else if (Items[i].Field != null) text.Append('{').Append(Items[i].Field).Append('}');
            else text.Append(Items[i].Char);
        return text.ToString();
    }

    // Where Backspace or Delete ends. One character for the reader can be more than one in the text.
    public int Neighbor(int position, int step, bool word = false)
    {
        int first = Next(position, step);
        if (!word || first == position || !Crossed(first).IsText) return first;
        int at = position;
        // Spaces go with the word before them.
        bool spaces = step < 0;
        for (int pass = 0; pass < 2; pass++, spaces = !spaces)
            for (int next = Next(at, step); next != at && Crossed(next).IsText && char.IsWhiteSpace(Crossed(next).Char) == spaces; next = Next(at, step)) at = next;
        return at;

        Item Crossed(int from) => Items[step < 0 ? from : from - 1];
    }

    private int Next(int position, int step)
    {
        if (step < 0 ? position <= 1 : position >= End) return position;
        int from = position, to = position;
        if (step < 0) while (Items[from - 1].IsText) from--;
        else while (to < End && Items[to].IsText) to++;
        if (from == to) return position + step;
        int[] starts = StringInfo.ParseCombiningCharacters(new string(Items.Skip(from).Take(to - from).Select(i => i.Char).ToArray()));
        return step < 0 ? from + starts[starts.Length - 1] : starts.Length > 1 ? from + starts[1] : to;
    }

    /// <summary>Takes over what an input method wrote in the box itself, in the style that was chosen for it. It started to write at a position.</summary>
    public void Adopt(IReadOnlyList<Item> items, Range selection, Style? style = null, int from = int.MaxValue)
    {
        static bool Same(Item a, Item b) => a.Mark == b.Mark && a.Field == b.Field && a.Char == b.Char;
        // The box does not know the styles of what it did not write.
        int most = Math.Min(Items.Count, items.Count), start = 0, rest = 0;
        while (start < Math.Min(most, from) && Same(Items[start], items[start])) start++;
        while (rest < most - start && Same(Items[Items.Count - 1 - rest], items[items.Count - 1 - rest])) rest++;
        if (items.Count == Items.Count && start + rest == items.Count) return;
        var written = items.Skip(start).Take(items.Count - start - rest).Select(i => style == null || !i.IsText ? i : new Item { Char = i.Char, Style = style });
        Change(Items.Take(start).Concat(written).Concat(Items.Skip(Items.Count - rest)).ToList(), selection, true);
    }

    public TemplateTextClip Copy(int start, int end, bool cut = false)
    {
        var items = Items.Skip(start).Take(end - start).ToList();
        bool line = items[0].Mark;
        if (!line) items.Insert(0, new Item { Mark = true, Style = items[0].Style });
        return new TemplateTextClip { Draft = id, StartsLine = line, Cut = cut, Paragraphs = Write(items, clip: true) };
    }

    // Text from this draft keeps its styles and its fields. From another text object, a field comes along only when
    // this report has it. It never becomes text.
    public List<Item> Paste(TemplateTextClip clip, Range replaced, TemplateFieldChoice[] fields, out List<string> missing)
    {
        missing = new List<string>();
        int? paragraph = Items[MarkBefore(replaced.Start)].Source;
        // A field leaves its formulas with the original. After Cut, it is the original.
        var kept = new HashSet<int?>(Items.Where((item, i) => item.Field != null && !item.Again && (i < replaced.Start || i >= replaced.End)).Select(i => i.Element));
        var added = new List<Item>();
        foreach (var item in Read(clip.Paragraphs).Skip(clip.StartsLine ? 0 : 1))
        {
            if (clip.Draft == id) item.Again = item.Field != null && item.Element != null && (!clip.Cut || item.Again || kept.Contains(item.Element));
            else
            {
                item.Element = null;
                item.Again = false;
                if (item.Mark) item.Source = paragraph;
                if (item.Field != null)
                {
                    if (fields.FirstOrDefault(f => f.Source == item.Field && (item.Kind == null || f.Kind == item.Kind)) is not { } choice)
                    {
                        if (!missing.Contains(item.Field)) missing.Add(item.Field);
                        continue;
                    }
                    item.Kind = choice.Kind;
                }
            }
            added.Add(item);
        }
        return added;
    }

    public TemplateTextParagraph[] Paragraphs() => Write(Items);

    // In the report a copy without its original is the field. On the clipboard it stays a copy.
    private static TemplateTextParagraph[] Write(IReadOnlyList<Item> items, bool clip = false)
    {
        var used = new HashSet<int>(items.Where(i => !i.Mark && i.Element.HasValue).Select(i => i.Element!.Value));
        var kept = new HashSet<int?>(items.Where(i => i.Field != null && !i.Again).Select(i => i.Element));
        var result = new List<TemplateTextParagraph>();
        for (int i = 0; i < items.Count;)
        {
            var mark = items[i++];
            var runs = new List<TemplateTextRun>();
            while (i < items.Count && !items[i].Mark)
            {
                var first = items[i];
                var run = new TemplateTextRun { Font = first.Style.Font, Color = first.Style.Color, Element = first.Element, Field = first.Field, FieldKind = first.Kind,
                    Copy = first.Again && (clip || kept.Contains(first.Element)) };
                runs.Add(run);
                if (first.Field != null) { i++; continue; }
                var text = new StringBuilder();
                for (; i < items.Count && items[i].IsText && items[i].Element == first.Element && items[i].Style.SameAs(first.Style); i++) text.Append(items[i].Char);
                run.Text = text.ToString();
            }
            if (runs.Count == 0)
                runs.Add(new TemplateTextRun { Font = mark.Style.Font, Color = mark.Style.Color,
                    Element = mark.Element is int element && used.Add(element) ? element : null });
            result.Add(new TemplateTextParagraph { Source = mark.Source, Runs = runs.ToArray() });
        }
        return result.ToArray();
    }

    public static bool Same(TemplateTextParagraph[] a, TemplateTextParagraph[] b) => a.Length == b.Length && a.Zip(b, (x, y) => x.Source == y.Source && x.Runs.Length == y.Runs.Length &&
        x.Runs.Zip(y.Runs, (r, s) => r.Text == s.Text && r.Element == s.Element && r.Field == s.Field && r.FieldKind == s.FieldKind && r.Copy == s.Copy && r.Color == s.Color && r.Font.SameAs(s.Font)).All(same => same)).All(same => same);
}
