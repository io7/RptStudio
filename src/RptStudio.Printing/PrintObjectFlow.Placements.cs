using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

internal sealed partial class PrintObjectFlow
{
    private sealed record Piece(Position Position, int Field, Cell Cell, Slice? Slice, string Printed);
    private readonly HashSet<int> changedBands = [];
    private readonly Dictionary<PageItem, (bool? Grow, bool? Keep, bool Suppressed)> measuredLayout = [];
    private readonly Dictionary<PageItem, List<PageItem>> siblings = [];
    private readonly Dictionary<PageItem, Piece> pieces = [];

    // Only detail cells that participate in the measuring pass can accept a late-bound growing value.
    internal static bool Measures(XElement box)
    {
        XNamespace ns = box.Name.Namespace;
        var row = box.Ancestors(ns + "TableRow").FirstOrDefault();
        return box.Parent?.Parent?.Name == ns + "TableCell" && row?.Parent?.Parent?.Name == ns + "Details" &&
            row.Descendants(ns + "Textbox").Any(b => b.Attribute(GrowWhen) != null || b.Attribute(KeepWhen) != null);
    }

    internal void RecordLayout(PageItem item, bool? grow, bool? keep, bool suppressed)
    {
        if (grow.HasValue || keep.HasValue || suppressed) measuredLayout[item] = (grow, keep, suppressed);
    }

    internal void CheckVisibility(PageItem item, bool suppressed)
    {
        if (!pieces.TryGetValue(item, out var piece) || piece.Cell.Suppressed == suppressed) return;
        details[piece.Position].Cells[piece.Field] = piece.Cell with { Suppressed = suppressed };
        changedBands.Add(piece.Position.Band);
    }

    internal bool Replan()
    {
        if (changedBands.Count == 0) return false;
        foreach (int band in changedBands) bands[band].Heights.Clear();
        foreach (var (position, detail) in details)
        {
            if (!changedBands.Contains(position.Band)) continue;
            detail.Slices.Clear();
            Plan(bands[position.Band], detail);
        }
        changedBands.Clear();
        siblings.Clear();
        pieces.Clear();
        return true;
    }

    // One print event owns all slices of the same object, even when they land on different pages.
    internal void BindPieces(Pages pages)
    {
        if (!NeedsMeasurement) return;
        var groups = new Dictionary<(Position, int Field), List<(int Part, PageItem Item)>>();
        for (int p = 0; p < pages.Count; p++)
        {
            foreach (var text in pages[p].OfType<PageText>())
            {
                if (text.Bookmark?.StartsWith(prefix, StringComparison.Ordinal) != true) continue;
                var tag = text.Bookmark[prefix.Length..].Split('|', 6);
                int Number(int i) => int.Parse(tag[i], CultureInfo.InvariantCulture);
                var position = new Position(Number(0), Number(2), Number(3));
                int field = Number(1), part = Number(4);
                text.Bookmark = tag[5].Length > 0 ? tag[5] : null!;
                if (!details.TryGetValue(position, out var detail) || !detail.Cells.TryGetValue(field, out var cell)) continue;
                pieces[text] = new(position, field, cell, part < 0 ? null : detail.Slices[part], text.Text);
                if (part < 0) continue;
                if (!groups.TryGetValue((position, field), out var group)) groups.Add((position, field), group = []);
                group.Add((part, text));
            }
        }
        foreach (var group in groups.Values)
        {
            var items = group.OrderBy(p => p.Part).Select(p => p.Item).ToList();
            siblings[items[0]] = items;
        }
    }

    internal IEnumerable<PageItem> Pieces(PageItem head) =>
        siblings.TryGetValue(head, out var group) ? group : [head];

    internal void FitText(PageText text, PrintLineLimits metrics)
    {
        if (!pieces.TryGetValue(text, out var piece)) return;
        if (text.Text == piece.Cell.Source) { text.Text = piece.Printed; return; }
        // A page-number expression can change between measurement and final pagination.
        if (piece.Slice == null && piece.Cell.Limit == int.MaxValue) return;
        var lines = metrics.Lines(text);
        int count = Math.Min(piece.Cell.Limit, lines.Length);
        int first = 0, end = count;
        if (piece.Slice is { } slice)
        {
            first = Math.Min(count, FirstLine(piece.Cell with { Lines = lines }, slice.Top));
            end = Math.Min(count, FirstLine(piece.Cell with { Lines = lines }, slice.Bottom));
        }
        text.Text = string.Join("\n", lines, first, end - first);
    }
}
