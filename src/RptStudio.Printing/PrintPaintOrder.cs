using System.Drawing;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// SP40 paints pages in four layers:
// 1. Section background fills (including plain-cell grid rows that inherit a section BackColor).
// 2. Boxes (BoxObject) and their drop shadows (each box's shadow immediately before its box).
// 3. Lines (LineObject).
// 4. Text/fields (with each object's own BackColor, borders and decorations), images and subreport frames.
// Within each layer, ZIndex (such as Underlay = -1) and original order are preserved.
internal sealed class PrintPaintOrder
{
    internal enum Role
    {
        SectionFill,
        Box,
        BoxShadow,
    }

    private readonly string prefix = "RptStudioPaintOrder" + Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, Role> marks = [];
    private readonly Dictionary<PageItem, Role> roles = [];
    internal bool Active { get; private set; }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_items")]
    private static extern ref List<PageItem> PageItems(Page page);

    internal bool IsBox(PageItem item) => roles.TryGetValue(item, out var role) && role == Role.Box;

    internal void ClearSectionFill(PageItem item)
    {
        if (roles.TryGetValue(item, out var role) && role == Role.SectionFill)
            roles.Remove(item);
    }

    internal void CopyMark(PageItem source, params PageItem[] derived)
    {
        if (!roles.TryGetValue(source, out var role)) return;
        foreach (var item in derived) roles[item] = role;
    }

    internal void MarkShadow(PageItem owner, params PageItem[] strips)
    {
        if (!IsBox(owner)) return;
        foreach (var strip in strips) roles[strip] = Role.BoxShadow;
    }

    internal void Mark(ReportDefinition report, ref string mainRdl, Dictionary<string, string>? subreportRdls)
    {
        if (MarkDocument(report, ref mainRdl)) Active = true;
        if (subreportRdls is { Count: > 0 })
        {
            var byName = new Dictionary<string, ReportDefinition>(StringComparer.Ordinal);
            foreach (var sub in report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
            {
                if (sub.Report == null) continue;
                byName.TryAdd(RdlConverter.SubreportRdlName("Report_", sub.SubreportName), sub.Report);
            }
            foreach (var name in subreportRdls.Keys.ToList())
            {
                if (!byName.TryGetValue(name, out var subReport)) continue;
                string child = subreportRdls[name];
                if (MarkDocument(subReport, ref child))
                {
                    subreportRdls[name] = child;
                    Active = true;
                }
            }
        }
    }

    private bool MarkDocument(ReportDefinition report, ref string rdl)
    {
        bool hasDrawingsOrBackColor = report.Sections.Any(s =>
            !string.IsNullOrEmpty(s.BackColor) || !string.IsNullOrEmpty(s.BackColorFormula) ||
            s.Objects.Any(o => o is ShapeObject));
        if (!hasDrawingsOrBackColor) return false;

        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        bool tagged = false;

        string Token(Role role)
        {
            foreach (var (key, value) in marks)
                if (value == role) return key;
            string token = prefix + marks.Count;
            marks.Add(token, role);
            return token;
        }

        void Tag(XElement element, Role role)
        {
            string token = Token(role);
            if (element.Element(ns + "ToolTip") == null) element.SetElementValue(ns + "ToolTip", token);
            else PrintItemMarks.Append(element, $"\"{token}\"");
            tagged = true;
        }

        static bool IsLeafBox(XElement rect, XNamespace ns)
        {
            if (rect.Name != ns + "Rectangle" || rect.Element(ns + "ReportItems") != null) return false;
            string name = (string?)rect.Attribute("Name") ?? "";
            return !name.StartsWith("Backdrop_", StringComparison.Ordinal) &&
                   !name.StartsWith("Band_", StringComparison.Ordinal) &&
                   !name.StartsWith("shadow_", StringComparison.Ordinal);
        }

        foreach (var rect in doc.Descendants(ns + "Rectangle").ToArray())
        {
            string name = (string?)rect.Attribute("Name") ?? "";
            var reportItems = rect.Element(ns + "ReportItems");
            bool hasBg = rect.Element(ns + "Style")?.Element(ns + "BackgroundColor") != null;
            if (reportItems != null)
            {
                if (hasBg && !reportItems.Elements(ns + "Subreport").Any())
                    Tag(rect, Role.SectionFill);
                continue;
            }
            if (name.StartsWith("Backdrop_", StringComparison.Ordinal))
            {
                if (hasBg) Tag(rect, Role.SectionFill);
                continue;
            }
            if (name.StartsWith("shadow_", StringComparison.Ordinal))
            {
                var next = rect.ElementsAfterSelf()
                    .FirstOrDefault(e => !(((string?)e.Attribute("Name"))?.StartsWith("shadow_", StringComparison.Ordinal) == true));
                if (next != null && IsLeafBox(next, ns))
                    Tag(rect, Role.BoxShadow);
                continue;
            }
            if (IsLeafBox(rect, ns))
                Tag(rect, Role.Box);
        }

        // Plain table cells inherit section BackColor onto their Textbox (RdlConverter.WriteTableCell),
        // and empty coloured sections render as a single blank Textbox (WriteTableFreeFormRow).
        var sectionBackColors = report.Sections
            .Select(s => s.BackColor)
            .Where(c => !string.IsNullOrEmpty(c))
            .ToHashSet(StringComparer.OrdinalIgnoreCase)!;
        bool hasSectionBackFormula = report.Sections.Any(s => !string.IsNullOrEmpty(s.BackColorFormula));
        var objectOwnColors = report.Sections.SelectMany(s => s.Objects)
            .Select(o => o.Format?.BackColor)
            .Where(c => !string.IsNullOrEmpty(c) && !sectionBackColors.Contains(c!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase)!;

        if (sectionBackColors.Count > 0 || hasSectionBackFormula)
        {
            foreach (var row in doc.Descendants(ns + "TableRow"))
            {
                var cells = row.Element(ns + "TableCells")?.Elements(ns + "TableCell").ToArray();
                if (cells is not { Length: > 0 }) continue;
                var directItems = cells
                    .Select(c => c.Element(ns + "ReportItems")?.Elements().FirstOrDefault())
                    .ToArray();
                if (directItems.Any(item => item == null)) continue;

                // Empty coloured band: single cell holding an empty unbordered Textbox with BackgroundColor.
                if (directItems is [{ } single] && single.Name == ns + "Textbox" &&
                    string.IsNullOrEmpty(single.Element(ns + "Value")?.Value) &&
                    single.Element(ns + "Style") is { } singleStyle &&
                    singleStyle.Element(ns + "BackgroundColor") != null &&
                    singleStyle.Element(ns + "BorderStyle") == null)
                {
                    Tag(single, Role.SectionFill);
                    continue;
                }

                // Grid row: every cell carries a BackgroundColor (either on a framed Rectangle or plain Textbox).
                var rowColors = directItems
                    .Select(item => item!.Element(ns + "Style")?.Element(ns + "BackgroundColor")?.Value)
                    .ToArray();
                if (rowColors.Any(string.IsNullOrEmpty)) continue;

                for (int i = 0; i < directItems.Length; i++)
                {
                    var item = directItems[i]!;
                    if (item.Name != ns + "Textbox") continue;
                    string bg = rowColors[i]!;
                    if (objectOwnColors.Contains(bg)) continue;
                    bool matchesSection = sectionBackColors.Contains(bg) ||
                        (hasSectionBackFormula && bg.StartsWith('=') &&
                         (directItems.Length == 1 || rowColors.Count(c => string.Equals(c, bg, StringComparison.OrdinalIgnoreCase)) > 1));
                    if (matchesSection) Tag(item, Role.SectionFill);
                }
            }
        }

        if (tagged) rdl = doc.ToString(SaveOptions.DisableFormatting);
        return true;
    }

    internal void ReadMarks(Pages pages)
    {
        if (!Active) return;
        roles.Clear();
        foreach (Page page in pages)
            foreach (PageItem item in page)
            {
                if (item.Tooltip is not { } tip || tip.IndexOf(prefix, StringComparison.Ordinal) is not (>= 0 and var at)
                    || !marks.TryGetValue(tip[at..], out var role)) continue;
                roles[item] = role;
                item.Tooltip = at == 0 ? null! : tip[..at];
            }
    }

    internal void Apply(Pages pages, PrintSubreportEdges? edges = null)
    {
        if (!Active) return;
        foreach (Page page in pages)
        {
            var items = PageItems(page);
            if (items.Count <= 1) continue;

            var entries = new List<(PageItem Item, int Layer, int ZIndex, int Order)>(items.Count);
            int order = 0;
            foreach (var item in items)
            {
                if (item is PageText text && roles.TryGetValue(item, out var textRole) && textRole == Role.SectionFill)
                {
                    // Split the inherited section fill off the Textbox so it paints in Layer 1
                    // behind boxes and lines while the text and any borders remain in Layer 4.
                    if (text.SI is { } si && !si.BackgroundColor.IsEmpty && si.BackgroundColor.A > 0 && text.W > 0 && text.H > 0)
                    {
                        var fill = new PageRectangle
                        {
                            Page = page,
                            X = text.X,
                            Y = text.Y,
                            W = text.W,
                            H = text.H,
                            ZIndex = text.ZIndex,
                            SI = new StyleInfo { BackgroundColor = si.BackgroundColor }
                        };
                        var cleared = (StyleInfo)si.Clone();
                        cleared.BackgroundColor = Color.Empty;
                        text.SI = cleared;
                        if (text is PageTextHtml html) html.Reset();
                        edges?.CopyMark(text, fill);
                        entries.Add((fill, 0, fill.ZIndex, order++));
                    }
                    entries.Add((text, 3, text.ZIndex, order++));
                    continue;
                }

                int layer = LayerOf(item);
                entries.Add((item, layer, item.ZIndex, order++));
            }

            entries.Sort(static (a, b) =>
            {
                int cmp = a.Layer.CompareTo(b.Layer);
                if (cmp != 0) return cmp;
                cmp = a.ZIndex.CompareTo(b.ZIndex);
                return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
            });

            items.Clear();
            for (int i = 0; i < entries.Count; i++)
            {
                var item = entries[i].Item;
                item.ItemNumber = i;
                items.Add(item);
            }
        }
    }

    private int LayerOf(PageItem item)
    {
        if (roles.TryGetValue(item, out var role))
            return role switch
            {
                Role.SectionFill => 0,
                Role.Box or Role.BoxShadow => 1,
                _ => 3,
            };
        return item is PageLine ? 2 : 3;
    }
}
