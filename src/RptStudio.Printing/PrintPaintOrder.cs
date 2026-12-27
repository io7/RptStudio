using System.Drawing;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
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
internal sealed partial class PrintPaintOrder(PageLayout paper)
{
    internal enum Role
    {
        SectionFill,
        PageFill,
        Box,
        BoxShadow,
    }

    private readonly string prefix = "RptStudioPaintOrder" + Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, Role> marks = [];
    private readonly Dictionary<PageItem, Role> roles = [];
    internal const string SectionFill = "RptStudioSectionFill";
    private readonly Dictionary<PageItem, Color> underlays = [];
    internal bool Active { get; private set; }

    [GeneratedRegex(@"^Backdrop_(?:ReportHeader|PageHeader|GroupHeader|Details|GroupFooter|ReportFooter|PageFooter)_\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex GeneratedBackdropName();

    [GeneratedRegex(@"^shadow_\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex GeneratedShadowName();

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
        if (MarkDocument(report, ref mainRdl, mainReport: true)) Active = true;
        if (subreportRdls is { Count: > 0 })
        {
            var byName = new Dictionary<string, ReportDefinition>(StringComparer.Ordinal);
            CollectSubreports(report, byName, []);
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

    private static void CollectSubreports(ReportDefinition current, Dictionary<string, ReportDefinition> byName,
        HashSet<ReportDefinition> visited)
    {
        if (!visited.Add(current)) return;
        foreach (var sub in current.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
        {
            if (sub.Report == null) continue;
            byName.TryAdd(RdlConverter.SubreportRdlName("Report_", sub.SubreportName), sub.Report);
            CollectSubreports(sub.Report, byName, visited);
        }
    }

    private static string SanitizeRdlName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        Span<char> chars = stackalloc char[name.Length];
        for (int i = 0; i < name.Length; i++)
            chars[i] = char.IsLetterOrDigit(name[i]) || name[i] == '_' ? name[i] : '_';
        string sanitized = new(chars);
        return char.IsDigit(sanitized[0]) ? "_" + sanitized : sanitized;
    }

    private bool MarkDocument(ReportDefinition report, ref string rdl, bool mainReport = false)
    {
        bool hasDrawingsOrBackColor = report.Sections.Any(s =>
            !string.IsNullOrEmpty(s.BackColor) || !string.IsNullOrEmpty(s.BackColorFormula) ||
            s.Objects.Any(o => o is ShapeObject));
        if (!hasDrawingsOrBackColor) return false;

        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        bool tagged = false;

        // Page bands that read a field can be rows of the details table. Only their
        // outer backdrop spans the printable width. The objects keep their positions.
        var pageFills = new HashSet<XElement>();
        // In a multi-column layout each column repeats its own band at its own height.
        if (mainReport && doc.Root.Element(ns + "Body") is { } body && (int?)body.Element(ns + "Columns") is not > 1 &&
            body.Element(ns + "ReportItems")?.Elements(ns + "Table")
            .FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1") is { } table)
        {
            IEnumerable<XElement> Rows(string band) => table.Element(ns + band)?.Element(ns + "TableRows")?.Elements(ns + "TableRow") ?? [];
            int.TryParse(table.Element(ns + "Custom")?.Element(ns + "FooterRowsAtBottomOfPage")?.Value, out int footers);
            foreach (var row in Rows("Header").Concat(Rows("Footer").TakeLast(footers)))
                if (row.Element(ns + "TableCells")?.Element(ns + "TableCell")?.Element(ns + "ReportItems")?.Elements().FirstOrDefault() is { } wrapper &&
                    (wrapper.Name == ns + "Rectangle" || wrapper.Name == ns + "Textbox" && string.IsNullOrEmpty(wrapper.Element(ns + "Value")?.Value)))
                    pageFills.Add(wrapper);
        }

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
            string token = Token(role == Role.SectionFill && pageFills.Contains(element) ? Role.PageFill : role);
            if (element.Element(ns + "ToolTip") == null) element.SetElementValue(ns + "ToolTip", token);
            else PrintItemMarks.Append(element, $"\"{token}\"");
            tagged = true;
        }

        var authoredBoxNames = report.Sections.SelectMany(s => s.Objects)
            .OfType<BoxObject>()
            .Select(b => SanitizeRdlName(b.Name))
            .Where(n => n.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        bool IsGeneratedBackdrop(XElement rect)
        {
            if (rect.Name != ns + "Rectangle" || rect.Element(ns + "ReportItems") != null) return false;
            string name = (string?)rect.Attribute("Name") ?? "";
            if (authoredBoxNames.Contains(name) || !GeneratedBackdropName().IsMatch(name)) return false;
            var style = rect.Element(ns + "Style");
            return style?.Element(ns + "BackgroundColor") != null && style.Element(ns + "BorderStyle") == null;
        }

        bool IsGeneratedShadow(XElement rect)
        {
            if (rect.Name != ns + "Rectangle" || rect.Element(ns + "ReportItems") != null) return false;
            string name = (string?)rect.Attribute("Name") ?? "";
            if (authoredBoxNames.Contains(name) || !GeneratedShadowName().IsMatch(name)) return false;
            var style = rect.Element(ns + "Style");
            return style?.Element(ns + "BorderStyle") == null &&
                   string.Equals(style?.Element(ns + "BackgroundColor")?.Value, "#000000", StringComparison.OrdinalIgnoreCase);
        }

        // A drawn chart's columns and frames are not the report's boxes: they keep
        // their own order, over the chart's gridlines.
        bool IsLeafBox(XElement rect) =>
            rect.Name == ns + "Rectangle" && rect.Element(ns + "ReportItems") == null &&
            !IsGeneratedBackdrop(rect) && !IsGeneratedShadow(rect) &&
            ((string?)rect.Attribute("Name"))?.StartsWith(PrintChartShapes.NamePrefix, StringComparison.Ordinal) != true;

        foreach (var rect in doc.Descendants(ns + "Rectangle").ToArray())
        {
            var reportItems = rect.Element(ns + "ReportItems");
            bool hasBg = rect.Element(ns + "Style")?.Element(ns + "BackgroundColor") != null;
            if (reportItems != null)
            {
                if (hasBg && (pageFills.Contains(rect) || !reportItems.Elements(ns + "Subreport").Any()))
                    Tag(rect, Role.SectionFill);
                continue;
            }
            if (IsGeneratedBackdrop(rect))
            {
                Tag(rect, Role.SectionFill);
                continue;
            }
            if (IsGeneratedShadow(rect))
            {
                var next = rect.ElementsAfterSelf().FirstOrDefault(e => !IsGeneratedShadow(e));
                if (next != null && IsLeafBox(next))
                    Tag(rect, Role.BoxShadow);
                continue;
            }
            if (IsLeafBox(rect))
                Tag(rect, Role.Box);
        }

        // Plain table cells inherit section BackColor onto their Textbox (RdlConverter.WriteTableCell),
        // and empty coloured sections render as a single blank Textbox (WriteTableFreeFormRow).
        var sectionBackColors = report.Sections
            .Select(s => s.BackColor)
            .Where(c => !string.IsNullOrEmpty(c))
            .ToHashSet(StringComparer.OrdinalIgnoreCase)!;
        bool hasSectionBackFormula = report.Sections.Any(s => !string.IsNullOrEmpty(s.BackColorFormula));
        var explicitColoredObjects = report.Sections.SelectMany(s => s.Objects)
            .Where(o => o is TextObject or FieldObject && !string.IsNullOrEmpty(o.Format?.BackColor))
            .ToArray();

        bool MatchesExplicitObjectColor(XElement textbox, string bg)
        {
            if (explicitColoredObjects.Length == 0) return false;
            string value = textbox.Element(ns + "Value")?.Value ?? "";
            if (value.Length == 0) return false;
            foreach (var obj in explicitColoredObjects)
            {
                if (!string.Equals(obj.Format!.BackColor, bg, StringComparison.OrdinalIgnoreCase)) continue;
                if (obj is TextObject text &&
                    (string.Equals(value, text.Text, StringComparison.Ordinal) ||
                     value.StartsWith('=') && value.Contains(text.Text, StringComparison.Ordinal)))
                    return true;
                if (obj is FieldObject field && value.StartsWith('='))
                {
                    string leaf = field.FieldName.Contains('.') ? field.FieldName[(field.FieldName.LastIndexOf('.') + 1)..] : field.FieldName;
                    if (!string.IsNullOrEmpty(leaf) &&
                        (value.Contains("Fields!" + leaf, StringComparison.OrdinalIgnoreCase) ||
                         value.Contains(SanitizeRdlName(leaf), StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
            }
            return false;
        }

        if (sectionBackColors.Count > 0 || hasSectionBackFormula)
        {
            foreach (var row in doc.Descendants(ns + "TableRow"))
            {
                var cells = row.Element(ns + "TableCells")?.Elements(ns + "TableCell").ToArray();
                if (cells is not { Length: > 0 }) continue;
                var directItems = cells
                    .Select(c => c.Element(ns + "ReportItems")?.Elements().FirstOrDefault())
                    .Where(item => item != null)
                    .Select(item => GroupDrawingPrint.CellInBand(item!) ?? item!)
                    .ToArray();
                if (directItems.Length == 0) continue;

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

                // Grid row: ignore non-text/non-rectangle cells (Image, Chart, Subreport) that do not
                // carry _bandBackColor, and require every remaining cell to have a BackgroundColor.
                var bgCells = directItems.Where(item => item.Name == ns + "Textbox" || item.Name == ns + "Rectangle").ToArray();
                if (bgCells.Length == 0) continue;
                var rowColors = bgCells
                    .Select(item => item.Element(ns + "Style")?.Element(ns + "BackgroundColor")?.Value)
                    .ToArray();
                if (rowColors.Any(string.IsNullOrEmpty)) continue;

                // Determine this row's section color: framed cells always hold _bandBackColor; otherwise
                // pick the color shared across plain cells that belongs to a section background.
                string? rowSectionBg = null;
                for (int i = 0; i < bgCells.Length; i++)
                {
                    if (bgCells[i].Name == ns + "Rectangle" && bgCells[i].Element(ns + "ReportItems") != null)
                    {
                        rowSectionBg = rowColors[i];
                        break;
                    }
                }
                if (rowSectionBg == null)
                {
                    var candidates = rowColors
                        .Where(bg => bg != null && (sectionBackColors.Contains(bg) || (hasSectionBackFormula && bg.StartsWith('='))))
                        .GroupBy(bg => bg!, StringComparer.OrdinalIgnoreCase)
                        .OrderByDescending(g => g.Count())
                        .ToArray();
                    if (candidates.Length == 0) continue;
                    if (bgCells.Length > 1 && candidates[0].Count() == 1 &&
                        candidates.Length == 1 && rowColors.Any(c => !string.Equals(c, candidates[0].Key, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    rowSectionBg = candidates[0].Key;
                }

                for (int i = 0; i < bgCells.Length; i++)
                {
                    var item = bgCells[i];
                    if (item.Name != ns + "Textbox") continue;
                    string bg = rowColors[i]!;
                    if (!string.Equals(bg, rowSectionBg, StringComparison.OrdinalIgnoreCase)) continue;
                    if (MatchesExplicitObjectColor(item, bg)) continue;
                    Tag(item, Role.SectionFill);
                }
            }
        }

        // The object's background replaces the section's in a plain table cell.
        // Keep the section's own value until print-time formulas have run.
        foreach (var cell in doc.Descendants(ns + "Textbox"))
            if (cell.Attribute(SectionFill) is { } fill)
            {
                PrintItemMarks.Append(cell, $"\"{prefix}Fill\" & {fill.Value}");
                fill.Remove();
                tagged = true;
            }
        if (tagged) rdl = doc.ToString(SaveOptions.DisableFormatting);
        return true;
    }

    internal void ReadMarks(Pages pages)
    {
        if (!Active) return;
        roles.Clear();
        underlays.Clear();
        string fillMark = prefix + "Fill";
        foreach (Page page in pages)
            foreach (PageItem item in page)
            {
                if (item.Tooltip is not { } tip) continue;
                int fill = tip.LastIndexOf(fillMark, StringComparison.Ordinal);
                if (fill >= 0)
                {
                    var value = tip.AsSpan(fill + fillMark.Length);
                    if (value.Length == 7 && value[0] == '#' && int.TryParse(value[1..], System.Globalization.NumberStyles.HexNumber, null, out int rgb))
                        underlays[item] = Color.FromArgb(255, Color.FromArgb(rgb));
                    tip = tip[..fill];
                    item.Tooltip = tip.Length == 0 ? null! : tip;
                }
                if (tip.IndexOf(prefix, StringComparison.Ordinal) is not (>= 0 and var at)
                    || !marks.TryGetValue(tip[at..], out var role)) continue;
                roles[item] = role;
                item.Tooltip = at == 0 ? null! : tip[..at];
            }
    }

    internal void Apply(Pages pages, PrintSubreportEdges? edges = null)
    {
        if (!Active) return;
        foreach (var (item, color) in underlays)
            if (item.SI.BackgroundColor.A == 0)
            {
                item.SI = (StyleInfo)item.SI.Clone();
                item.SI.BackgroundColor = color;
                if (item is PageTextHtml html) html.Reset();
                roles[item] = Role.SectionFill;
            }
        foreach (Page page in pages)
        {
            var items = PageItems(page);
            foreach (var item in items)
                if (roles.GetValueOrDefault(item) == Role.PageFill)
                {
                    item.X = paper.LeftMarginTwips / 20f;
                    item.W = (paper.WidthTwips - paper.LeftMarginTwips - paper.RightMarginTwips) / 20f;
                }
            if (items.Count <= 1) continue;

            var entries = new List<(PageItem Item, int Layer, int ZIndex, int Order)>(items.Count);
            int order = 0;
            foreach (var item in items)
            {
                if (item is PageText text && roles.TryGetValue(item, out var textRole) && textRole is Role.SectionFill or Role.PageFill)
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
                Role.SectionFill or Role.PageFill => 0,
                Role.Box or Role.BoxShadow => 1,
                _ => 3,
            };
        return item is PageLine ? 2 : 3;
    }
}
