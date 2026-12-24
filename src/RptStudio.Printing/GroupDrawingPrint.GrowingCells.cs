using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// Drawings that end in a row of cells which can grow and in which every cell prints. A band
// around such a cell would take its place, fill and borders from the grown row, and a tag on the
// cell while PrintVariables still has to mark it would switch off the report's print-time values.
// So the row stays as it is: its cells are remembered by name and get their tag after every other
// pass, and the tag is read back before any of them. All the cells of a row print from the row's
// top, and the tallest is as high as the row.
internal sealed partial class GroupDrawingPrint
{
    private sealed record GrowingRow(XElement Row, string[] Cells, bool HeightKnown);
    private sealed record CellMark(string? Stem, string Cell, int Scope, string? RowParam, string Key);

    private readonly List<CellMark> cellMarks = [];
    private readonly List<(Page Page, int PageIndex, PageItem Item, GroupKey Group, bool Piece)> cellEnds = [];

    // The text cells that show the printed top of the row. A cell that a conditional format
    // addresses or that can be hidden is left out: the formats read and move it themselves.
    private static GrowingRow? GrowingCells(XElement? band, XNamespace ns, int heightTwips, HashSet<string> formatted)
    {
        if (Only(band?.Element(ns + "TableRows")?.Elements(ns + "TableRow")) is not { } row ||
            Twips(row, "Height") != heightTwips || !Unsized(row) || HoldsRegion(row)) return null;
        var boxes = row.Element(ns + "TableCells")?.Elements(ns + "TableCell")
            .Select(cell => Only(cell.Element(ns + "ReportItems")?.Elements())).ToArray() ?? [];
        bool Marks(XElement? box) => box?.Name == ns + "Textbox" && box.Attribute("Name") != null &&
            !formatted.Contains((string)box.Attribute("Name")!) &&
            !box.Elements().Any(e => e.Name.LocalName is "Top" or "Height" or "Visibility" or "ZIndex" or "HideDuplicates");
        var names = boxes.Where(Marks).Select(box => (string)box!.Attribute("Name")!).ToArray();
        return names.Length == 0 ? null : new(row, names, row.Descendants(ns + "CanGrow")
            .Where(e => e.Value.Equals("true", StringComparison.OrdinalIgnoreCase)).All(e => boxes.Contains(e.Parent) && Marks(e.Parent)));
    }

    // Run this after every pass that reads or writes a text box's tooltip.
    internal void MarkCells(ref string rdl, Dictionary<string, string>? subreportRdls)
    {
        foreach (var group in cellMarks.GroupBy(m => m.Stem))
        {
            string text = rdl;
            if (group.Key != null && subreportRdls?.TryGetValue(group.Key, out text!) != true) continue;
            var doc = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
            var boxes = doc.Descendants(doc.Root!.Name.Namespace + "Textbox").ToLookup(b => (string?)b.Attribute("Name"));
            // All marks of a cell go on at once. PieceMark takes everything from the first one.
            foreach (var cell in group.GroupBy(m => m.Cell))
                if (Only(boxes[cell.Key]) is { } box)
                    PrintItemMarks.Append(box, string.Join(" & ", cell.Select(mark => $"\"{prefix}C|{mark.Scope.ToString(CultureInfo.InvariantCulture)}|\" & " +
                        (mark.RowParam == null ? "\"0\"" : $"Parameters!{mark.RowParam}.Value") + $" & \"|\" & ({mark.Key})")));
            text = doc.ToString(SaveOptions.DisableFormatting);
            if (group.Key == null) rdl = text;
            else subreportRdls![group.Key] = text;
        }
    }

    // The tooltip for a later piece of a cell that the object flow splits: only this pass's marks.
    internal static XElement? PieceMark(XElement? box)
    {
        if (box?.Elements().FirstOrDefault(e => e.Name.LocalName == "ToolTip") is not { } tip || CellMarks().Match(tip.Value) is not { Success: true } first) return null;
        return new(tip.Name, "=" + CellMarks().Replace(tip.Value[first.Index..], "$1p|"));
    }

    [GeneratedRegex(@"(""[0-9a-f]{32}C)\|")]
    private static partial Regex CellMarks();

    // Takes the marks off again. A cell where the drawings of two groups end holds two.
    internal void ReadCellMarks(Pages pages)
    {
        cellEnds.Clear();
        if (cellMarks.Count == 0) return;
        string start = prefix + "C";
        for (int n = 0; n < pages.Count; n++)
            foreach (PageItem item in pages[n])
                while (item.Tooltip is { } tip && tip.LastIndexOf(start, StringComparison.Ordinal) is >= 0 and var at)
                {
                    item.Tooltip = tip[..at];
                    var parts = tip[(at + start.Length)..].Split('|', 4);
                    if (parts.Length == 4 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int scope) &&
                        (uint)scope < (uint)scopes.Count && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int parentRow))
                        cellEnds.Add((pages[n], n, item, new(scope, parentRow, parts[3]), parts[0] == "p"));
                }
    }

    // One end for each printed row, at the row's place and with its height. A later piece of a split
    // row is only as high as its lines.
    private IEnumerable<(GroupKey Group, Anchor End)> CellEnds() =>
        cellEnds.GroupBy(e => (e.Group, e.PageIndex, e.Item.Y)).Select(row => (row.Key.Group, new Anchor(row.First().Page, row.Key.PageIndex,
            new PageRectangle { Y = row.Key.Y, H = Math.Max(row.Any(e => e.Piece) ? 0 : scopes[row.Key.Group.ScopeId].EndCellsHeight, row.Max(e => e.Item.H)) }, FooterAnchor)));
}
