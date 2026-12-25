using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// Text rotation and vertical alignment in a cross-tab. The report model has neither, so the cells read them from the
// stored objects. One matrix box prints every intersection of a measure: its mark names the look by the groups in scope.
internal sealed partial class PrintCrossTabFormats
{
    private static bool AlignsByFormula(LayoutObject? cell) => cell?.AppliedFormatRules.Any(r => r.Property == "VerticalAlignment") == true;

    /// <summary>Whether the print has to place this cell's text itself.</summary>
    internal static bool PlacesText(LayoutObject cell) => cell.GridId != null && (cell.CellLook != null || AlignsByFormula(cell));

    private static bool PlaceValues(XElement matrix, CrossTabDefinition grid, Dictionary<int, LayoutObject> fields, XElement?[] boxes,
        string[] rowGroups, string[] columnGroups, PrintObjectLooks looks)
    {
        XNamespace ns = matrix.Name.Namespace;
        bool changed = false;
        for (int i = 0; i < boxes.Length; i++)
        {
            if (boxes[i] is not { } box || grid.CellLayouts.FirstOrDefault(c => c.RowLevel == rowGroups.Length && c.ColumnLevel == columnGroups.Length) is not { } detail ||
                grid.SummaryCell(detail, i).Format is not { } font) continue;
            var marks = new Dictionary<(int Row, int Column), string>();
            foreach (var intersection in grid.CellLayouts)
            {
                var (format, index, _) = grid.SummaryCell(intersection, i);
                if (format == null) continue;
                marks[(intersection.RowLevel, intersection.ColumnLevel)] = fields.TryGetValue(index ?? -1, out var cell) && PlacesText(cell)
                    ? Literal(looks.PlaceCell(cell.CellLook, cell.Bounds, font, box,
                        PrintLineLimits.Points(box.Ancestors(ns + "MatrixRow").First().Element(ns + "Height")?.Value), format)) : Literal(PrintObjectLooks.Unplaced);
            }
            if (marks.Values.All(m => m == Literal(PrintObjectLooks.Unplaced))) continue;
            string values = marks[(rowGroups.Length, columnGroups.Length)];
            PrintObjectLooks.MarkCell(box, Scope(rowGroups, row => Scope(columnGroups, column => marks.GetValueOrDefault((row, column)) ?? values)));
            changed = true;
        }
        return changed;
    }

    private static bool PlaceHeadings(XElement matrix, CrossTabDefinition grid, Dictionary<int, LayoutObject> fields, CrossTabObject? model, PrintObjectLooks looks)
    {
        XNamespace ns = matrix.Name.Namespace;
        bool changed = false;
        foreach (string axis in new[] { "Column", "Row" })
        {
            bool column = axis == "Column";
            var levels = column ? model?.ColumnLevels : model?.RowLevels;
            var groups = matrix.Element(ns + axis + "Groupings")?.Elements(ns + axis + "Grouping").Select(g => g.Element(ns + "Dynamic" + axis + "s")).OfType<XElement>().ToArray() ?? [];
            CrossTabAxisLevel? Level(int number) => levels?.FirstOrDefault(l => l.Level == number);
            // Each subtotal prints in the box of the grand total, or of its groups where that is hidden (see PrintCrossTabSubtotals).
            var grand = groups.FirstOrDefault()?.Element(ns + "Subtotal") == null ? null : Level(0)?.TotalLabelFormat;
            for (int level = 0; level < groups.Length; level++)
            {
                Place(groups[level], (column, level + 1, false), Level(level + 1)?.HeaderFormat);
                // A total of these groups is captioned by the level outside them, the grand total by level 0.
                if (groups[level].Element(ns + "Subtotal") is { } total) Place(total, (column, level, true), grand ?? Level(level + 1)?.HeaderFormat);
            }
        }
        return changed;

        void Place(XElement holder, (bool, int, bool) label, ObjectFormat? font)
        {
            if (holder.Element(ns + "ReportItems")?.Element(ns + "Textbox") is not { } box || !grid.Labels.TryGetValue(label, out int index) ||
                fields.GetValueOrDefault(index) is not { CellLook: { } look } cell || box.Element(ns + "Style") is not { } style) return;
            if (look.VerticalAlignment != null) style.SetElementValue(ns + "VerticalAlign", look.VerticalAlignment);
            // A heading can be as high as several rows. Its text has the same room above and below it.
            PrintObjectLooks.MarkCell(box, Literal(looks.PlaceCell(look, cell.Bounds, font ?? new(), box, null)));
            changed = true;
        }
    }
}
