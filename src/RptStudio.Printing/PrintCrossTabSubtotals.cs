using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// The converter totals only the outermost group of each axis: the grand totals. A cross-tab with
// several levels on an axis also totals each outer group, after its inner groups, unless the
// level has Crystal's "Suppress Subtotal" option. In RDL that is a Subtotal on each inner
// grouping. Its label is the one Crystal stores on the outer level, "Total" by default.
internal static class PrintCrossTabSubtotals
{
    internal static bool Apply(XElement matrix, CrossTabDefinition grid, CrossTabObject? model)
    {
        if (grid.Rows.Count < 2 && grid.Columns.Count < 2) return false;
        XNamespace ns = matrix.Name.Namespace;
        var taken = matrix.Document!.Descendants(ns + "Textbox").Select(t => (string?)t.Attribute("Name"))
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        int next = 0;
        bool changed = false;
        // The converter prints a grand total first when its stored cell lies above or left of the data cell.
        var arrangement = grid.PreviewArrangement();
        Add("Row", grid.Rows, model?.RowLevels, arrangement.TotalAbove);
        Add("Column", grid.Columns, model?.ColumnLevels, arrangement.TotalLeft);
        return changed;

        void Add(string kind, IReadOnlyList<CrossTabAxis> fields, List<CrossTabAxisLevel>? levels, bool totalFirst)
        {
            var axes = matrix.Element(ns + (kind + "Groupings"))?.Elements(ns + (kind + "Grouping"))
                .Select(g => g.Element(ns + ("Dynamic" + kind + "s"))).OfType<XElement>().ToArray();
            if (axes == null || axes.Length != fields.Count || fields.Count < 2) return;
            for (int k = 1; k < axes.Length; k++)
            {
                if (fields[k - 1].SuppressSubtotal) continue;
                var axis = axes[k];
                if (axis.Element(ns + "Subtotal") != null || axis.Element(ns + "Grouping") is not { } grouping) continue;
                // Copy the grand total's label box for its look, or this level's header box without one.
                var grand = axes[0].Element(ns + "Subtotal");
                var source = grand?.Element(ns + "ReportItems")?.Element(ns + "Textbox")
                    ?? axis.Element(ns + "ReportItems")?.Element(ns + "Textbox");
                if (source == null) continue;
                var box = new XElement(source);
                string name;
                do { name = "RptStudioSubtotal" + (++next).ToString(CultureInfo.InvariantCulture); } while (!taken.Add(name));
                box.SetAttributeValue("Name", name);
                string label = levels?.FirstOrDefault(l => l.Level == k)?.TotalLabel ?? "Total";
                box.SetElementValue(ns + "Value", label.StartsWith('=') ? "=\"" + label.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : label);
                var after = axis.Element(ns + "Sorting") ?? grouping;
                // A grid with its totals first ("Before") prints each subtotal before its groups too, also
                // when its grand total is suppressed and gives no position to copy.
                var subtotal = new XElement(ns + "Subtotal", new XElement(ns + "ReportItems", box));
                if (grand?.Element(ns + "Position") is { } position) subtotal.Add(new XElement(position));
                else if (grand == null && totalFirst) subtotal.Add(new XElement(ns + "Position", "Before"));
                after.AddAfterSelf(subtotal);
                changed = true;
            }
        }
    }
}
