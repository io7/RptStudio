using System.Drawing;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// Text rotation, vertical alignment, field indents and picture borders. The converter has no place
// for them, so each object that uses one is marked in the RDL and finished on the printed page.
// No print of them by Crystal Reports is on file. The behaviour follows SAP's user guide: 90 degrees
// reads upwards and 270 downwards, a turned object does not grow, a first line is indented from the
// left indent, and a line after a line break starts a new paragraph.
internal sealed class PrintObjectLooks
{
    private const string RdlType = "RptStudio.Printing.PrintObjectLooks";
    private static readonly XName Site = "RptStudioLook", CellSite = "RptStudioCellLook";
    // The mark of a cell that the engine places.
    internal const string Unplaced = "-1";
    // The frame stands outside the picture as it does around text: half its 1 pt line and 1.5 pt.
    private const float Outset = 1.5f;

    private sealed record Look(ObjectLook Stored, ReportObject Object)
    {
        internal Dictionary<string, string> Columns { get; init; } = [];
        internal bool Shadow { get; init; }
        internal bool MovesAtPrint { get; init; }
        // One matrix box prints the values and the totals of a cross-tab, with the line pitch of the values.
        internal double? PitchPerEm { get; init; }
        // The first-line indent needs its own line break when the field can grow.
        internal bool BreaksFirstLine => First != 0 && Object.Format.CanGrow;
        // A first line can hang left of the others, but not outside its object.
        internal int First => Math.Max(Stored.FirstIndent, -Math.Max(0, Stored.LeftIndent));
    }

    // Where the object is inside its item, which is a whole table cell in a detail row.
    private sealed record Placed(Look Look, float Left, float Top, float Right)
    {
        internal bool Shadow { get; set; }
        internal int DeltaX { get; init; }
        internal int DeltaWidth { get; init; }
        internal PageText? Caption { get; set; }
        // The room below the text of a cross-tab cell. The cell can be higher than in the design.
        internal float? Bottom { get; init; }

        internal double Height(PageItem item) => Bottom is { } bottom ? Math.Max(0.5, item.H - Top - bottom) : Look.Object.Bounds.Height / 20d;
    }

    // An object as it is drawn: its frame in place, and its text turned about the middle of the object.
    internal sealed record Turn(PageItem? Frame, PageItem Text, int Degrees, float X, float Y);

    private readonly string prefix = "RptStudioLook" + Guid.NewGuid().ToString("N") + "|";
    private readonly List<Look> looks = [];
    private readonly Dictionary<ReportObject, int> pictures = [];
    private readonly Dictionary<ReportObject, Dictionary<string, string>> pictureColumns = [];
    private readonly Dictionary<ReportObject, string> vertical = [];
    private readonly Dictionary<(ReportObject, string), string?> withoutRecord = [];
    private readonly Dictionary<PageItem, Placed> placed = [];
    private readonly Dictionary<PageItem, Turn> turns = [];

    static PrintObjectLooks() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintObjectLooks));

    internal bool Active => looks.Count > 0;
    internal bool HasFormulas => pictureColumns.Count > 0 || vertical.Count > 0;

    // The rules that frame or move a picture. A picture's Suppress and link have their own path.
    internal static bool FramesPicture(string property) => property is "LeftLine" or "RightLine" or "TopLine" or "BottomLine" or
        "BorderColor" or "BackColor" or "DropShadow" or "DeltaX" or "DeltaWidth";

    internal static bool FramesSubreport(string property) => FramesPicture(property) && property is not ("DeltaX" or "DeltaWidth");
    internal static bool MovesCaption(ReportObject obj, string property) => obj is SubreportObject { OnDemand: true } && property is "DeltaX" or "DeltaWidth";
    // One on demand prints its caption, as a text in a frame or, in a table cell, as a text alone.
    internal static bool PrintsInPlace(ReportObject obj) => obj is SubreportObject { OnDemand: false };

    internal void AddPictureColumns(ReportObject picture, Dictionary<string, string> columns) => pictureColumns[picture] = columns;

    // The result of a formula when the report has no rows to carry it.
    internal void SetVertical(ReportObject obj, string value) => vertical[obj] = value;

    // What a formula for a subreport's frame gives without a record: its result when it reads none, or else the stored setting.
    internal void SetWithoutRecord(ReportObject subreport, string property, FormulaEngine.Answer? answer)
    {
        var stored = subreport.Format;
        string? result = null;
        try { if (answer is { Error: null }) result = FormatResult.Value(property, answer); }
        catch (ArgumentException) { }
        withoutRecord[(subreport, property)] = result ?? property switch
        {
            "LeftLine" => Line(stored.BorderLeft), "RightLine" => Line(stored.BorderRight), "TopLine" => Line(stored.BorderTop), "BottomLine" => Line(stored.BorderBottom),
            "BorderColor" => stored.BorderColor ?? "#000000", "DropShadow" => stored.DropShadow ? "true" : "false", _ => stored.BackColor
        };
    }

    private static IEnumerable<(ReportDefinition Report, ReportLayout Layout, ReportObject Object, LayoutObject Design)> Objects(
        IEnumerable<KeyValuePair<ReportDefinition, ReportLayout>> scopes) => Objects(scopes, design => design.Look is { Prints: true } ||
            design.AppliedFormatRules.Any(r => r.Property == "VerticalAlignment" || ObjectLook.IsPicture(design.Kind) && FramesPicture(r.Property)));

    /// <summary>Whether a text prints in one box, although the converter would give each of its fonts a box.</summary>
    internal static bool KeepsOneBox(LayoutObject design) => design.Look is { Rotation: not 0 } or { VerticalAlignment: not null } ||
        // The result of a formula for the box comes after its runs are chosen, and belongs to all lines together.
        design.AppliedFormatRules.Any(r => r.Property is "VerticalAlignment" or "BackColor" ||
            // Without its runs, one box would lose lines that boxes of their own keep.
            design.LostElements != null && r.Property is "LeftLine" or "RightLine" or "TopLine" or "BottomLine" or "DropShadow");

    private static IEnumerable<(ReportDefinition Report, ReportLayout Layout, ReportObject Object, LayoutObject Design)> Objects(
        IEnumerable<KeyValuePair<ReportDefinition, ReportLayout>> scopes, Func<LayoutObject, bool> included)
    {
        foreach (var (report, layout) in scopes)
            foreach (var band in layout.Sections)
            {
                if (band.FileIndex < 0 || band.FileIndex >= report.Sections.Count) continue;
                foreach (var design in band.Objects)
                {
                    // The grid positions its cells separately from the objects of the section.
                    if (design.GridId != null || !included(design)) continue;
                    var matches = report.Sections[band.FileIndex].Objects.Where(o => o.Name == design.Name && o.Bounds == design.Bounds).Take(2).ToArray();
                    if (matches is [var obj]) yield return (report, layout, obj, design);
                }
            }
    }

    // Runs before the conditional formats read the model, so a formula's default is the stored value.
    internal static void Prepare(IReadOnlyCollection<KeyValuePair<ReportDefinition, ReportLayout>> scopes)
    {
        foreach (var (_, _, obj, design) in Objects(scopes))
        {
            if (obj is ImageObject)
            {
                if (design.Look?.Frame is not { } frame) continue;
                obj.Format = obj.Format with
                {
                    BorderLeft = Code(frame.Left), BorderRight = Code(frame.Right), BorderTop = Code(frame.Top), BorderBottom = Code(frame.Bottom),
                    BorderColor = frame.Color, BackColor = frame.Fill, DropShadow = frame.Shadow
                };
                continue;
            }
            if (design.Look is { Rotation: not 0 }) obj.Format = obj.Format with { CanGrow = false, MaxLines = 0 };
        }
        // The converter splits lines in different fonts into stacked boxes, except for an object with
        // a highlighting rule. This rule has no colour, so it only keeps the object in one box.
        foreach (var (_, _, obj, _) in Objects(scopes, KeepsOneBox))
            if (obj is TextObject { Runs.Count: > 1 } && !obj.Format.CanGrow && obj.Format.Conditions.Count == 0)
                obj.Format = obj.Format with { Conditions = [new(ConditionalOperator.LessThan, 0, null, null)] };
    }

    internal static byte Code(string? line) => line switch { "Solid" => 1, "Double" => 2, "Dashed" => 3, "Dotted" => 4, _ => 0 };
    private static string Line(byte code) => code switch { 1 => "Solid", 2 => "Double", 3 => "Dashed", 4 => "Dotted", _ => "None" };

    // Runs after the conditional formats, whose columns the marks refer to.
    internal static void Mark(IReadOnlyCollection<KeyValuePair<ReportDefinition, ReportLayout>> scopes, ref PrintConditionalFormats.Plan? plan)
    {
        foreach (var (_, _, obj, design) in Objects(scopes))
        {
            plan ??= new();
            var marks = plan.Looks;
            int index = marks.looks.Count;
            var look = design.Look ?? new();
            if (obj is ImageObject)
            {
                marks.looks.Add(new(look, obj) { Columns = marks.pictureColumns.GetValueOrDefault(obj) ?? [], Shadow = obj.Format.DropShadow });
                obj.Format = obj.Format with { DropShadow = false };
                marks.pictures[obj] = index;
            }
            else if (obj is TextObject or FieldObject)
            {
                if (marks.vertical.TryGetValue(obj, out var align)) look = look with { VerticalAlignment = align == "Top" ? null : align };
                marks.looks.Add(new(look, obj));
                plan.Target(obj).Look = index;
            }
        }
        if (scopes.SelectMany(s => s.Value.Sections).SelectMany(s => s.Objects).Any(PrintCrossTabFormats.PlacesText)) plan ??= new();
        // The converter draws the shadow of a subreport at its size in the design, and the subreport grows.
        foreach (var (_, _, obj, _) in Objects(scopes, design => design.Kind == "Subreport"))
        {
            var target = plan?.StyleTokens.GetValueOrDefault(obj.Format.ForeColor ?? "");
            bool inPlace = PrintsInPlace(obj);
            if (!(inPlace && obj.Format.DropShadow) && target == null) continue;
            target = (plan ??= new()).Target(obj);
            target.Frame = plan.Looks.looks.Count;
            if (!inPlace)
            {
                plan.Looks.looks.Add(new(new(), obj)
                {
                    Columns = target.Columns,
                    // A position formula can be skipped. Preserve the saved shadow until a rule overrides it.
                    Shadow = target.StaticDropShadow || target.Conditions.Any(c => c.DropShadowDefault && MovesCaption(obj, c.Property)),
                    MovesAtPrint = target.Conditions.Any(c => MovesCaption(obj, c.Property))
                });
                continue;
            }
            plan.Looks.looks.Add(new(new(), obj) { Columns = target.Columns, Shadow = obj.Format.DropShadow });
            obj.Format = obj.Format with { DropShadow = false };
        }
    }

    internal bool Marks(ReportObject picture) => pictures.ContainsKey(picture);

    // Pictures carry no text colour to mark, so they are found by the name the converter gives them.
    internal void FramePicture(ReportObject picture, XElement image, bool withoutRecords = false)
    {
        if (!pictures.TryGetValue(picture, out int index)) return;
        XNamespace ns = image.Name.Namespace;
        var look = looks[index];
        var format = look.Object.Format;
        var style = image.Element(ns + "Style");
        if (style == null) image.Add(style = new XElement(ns + "Style"));
        // Without records the stored settings stand in for a formula. The format has the column of a fill by then.
        string? fill = withoutRecords && look.Columns.ContainsKey("BackColor") ? look.Stored.Frame?.Fill : format.BackColor;
        string Value(string property, string stored) => !withoutRecords && look.Columns.TryGetValue(property, out var column) ? $"=Fields!{column}.Value" : stored;
        style.SetElementValue(ns + "BorderStyle", "");
        style.Element(ns + "BorderStyle")!.ReplaceNodes(
            new XElement(ns + "Left", Value("LeftLine", Line(format.BorderLeft))), new XElement(ns + "Right", Value("RightLine", Line(format.BorderRight))),
            new XElement(ns + "Top", Value("TopLine", Line(format.BorderTop))), new XElement(ns + "Bottom", Value("BottomLine", Line(format.BorderBottom))));
        style.SetElementValue(ns + "BorderColor", "");
        style.Element(ns + "BorderColor")!.ReplaceNodes(new XElement(ns + "Default", Value("BorderColor", format.BorderColor ?? "#000000")));
        style.SetElementValue(ns + "BorderWidth", "");
        style.Element(ns + "BorderWidth")!.ReplaceNodes(new XElement(ns + "Default", "1pt"));
        if (fill != null) style.SetElementValue(ns + "BackgroundColor", Value("BackColor", fill));
        image.SetAttributeValue(Site, $"{index},0,0,0");
    }

    // The converter gives a subreport's frame its lines, and leaves out the background color.
    internal static string FillSubreports(ReportDefinition report, string rdl)
    {
        var fills = report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Where(s => s.Format?.BackColor is ['#', ..])
            .GroupBy(s => RdlConverter.SubreportRdlName("", s.Name) + "_Frame").ToDictionary(g => g.Key, g => g.First().Format.BackColor!);
        if (fills.Count == 0) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        foreach (var frame in doc.Descendants(ns + "Rectangle"))
        {
            if (FrameName(frame) is not { } name || !fills.TryGetValue(name, out var color)) continue;
            if (frame.Element(ns + "Style") == null) frame.Add(new XElement(ns + "Style"));
            frame.Element(ns + "Style")!.SetElementValue(ns + "BackgroundColor", color);
        }
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    // The converter's copy for an empty result has the same frame.
    private static bool WithoutRecords(XElement item) => ((string?)item.Attribute("Name"))?.EndsWith("_NoRows", StringComparison.Ordinal) == true;
    internal static string? FrameName(XElement frame) => (string?)frame.Attribute("Name") is not { } name ? null : WithoutRecords(frame) ? name[..^"_NoRows".Length] : name;

    internal static bool IsFramed(XElement? box) => box?.Parent?.Parent?.Attribute(Site) != null;

    // The converter has written the fixed lines, and FillSubreports the fixed color. A formula replaces those that it gives.
    internal void FrameSubreport(int index, XElement frame)
    {
        XNamespace ns = frame.Name.Namespace;
        // Without a stored line the converter leaves the color out, which a line by formula has all the same.
        if (looks[index].Object.Format.BorderColor is { } color && Child(frame, "Style").Element(ns + "BorderColor") == null)
            Child(Child(Child(frame, "Style"), "BorderColor"), "Default").Value = color;
        foreach (var (property, column) in looks[index].Columns)
        {
            if (property == "DropShadow" || !FramesSubreport(property)) continue;
            string? stands = withoutRecord[(looks[index].Object, property)];
            if (stands == null && WithoutRecords(frame)) continue;
            var (part, side) = property switch
            {
                "LeftLine" => ("BorderStyle", "Left"), "RightLine" => ("BorderStyle", "Right"), "TopLine" => ("BorderStyle", "Top"),
                "BottomLine" => ("BorderStyle", "Bottom"), "BorderColor" => ("BorderColor", "Default"), _ => ("BackgroundColor", null)
            };
            var style = Child(frame, "Style");
            if (part == "BorderStyle" && style.Element(ns + "BorderWidth") == null) Child(Child(style, "BorderWidth"), "Default").Value = "1pt";
            var setting = Child(style, part);
            if (side != null) setting = Child(setting, side);
            string otherwise = stands == null ? "Nothing" : $"\"{stands}\"";
            setting.Value = WithoutRecords(frame) ? stands! : $"=IIf(IsNothing(Fields!{column}.Value), {otherwise}, Fields!{column}.Value)";
        }
        frame.SetAttributeValue(Site, $"{index},0,0,0");
        // The caption fills its frame. Give both the same adjustments and leave the caption's bookmark for drill-down.
        var look = looks[index];
        if (look.Object is SubreportObject { OnDemand: true } && (look.MovesAtPrint || look.Columns.ContainsKey("DeltaX") || look.Columns.ContainsKey("DeltaWidth")))
            frame.Element(ns + "ReportItems")?.Element(ns + "Textbox")?.SetAttributeValue(Site, $"{index},0,0,0");

        XElement Child(XElement parent, string name)
        {
            if (parent.Element(ns + name) is { } child) return child;
            parent.Add(child = new XElement(ns + name));
            return child;
        }
    }

    // A formula that gives a side of a subreport the same line for every record that prints is the fixed setting. Below a fixed
    // bottom line the converter leaves 2 points in the child, which every record has. So a line that only some
    // have changes nothing there, and neither does one that waits for the print.
    internal static async Task<string> SettleFramesAsync(string main, Dictionary<string, string> children, System.Data.DataTable? rows, Func<Task<ISet<int>?>> select)
    {
        if (rows == null || !main.Contains(Site.LocalName, StringComparison.Ordinal)) return main;
        var doc = XDocument.Parse(main, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        IEnumerable<int>? printed = rows.Rows.Count == 0 ? [] : null; // A group selection has taken them out.
        bool changed = false;
        var settled = new HashSet<string>();
        var frames = doc.Descendants(ns + "Rectangle").Where(frame => frame.Attribute(Site) != null && !WithoutRecords(frame)).ToArray();
        foreach (var frame in frames)
            foreach (var side in frame.Elements(ns + "Style").Elements(ns + "BorderStyle").Elements())
            {
                if (Regex.Match(side.Value, """^=IIf\(IsNothing\(Fields!(\w+)\.Value\), "(\w+)",""") is not { Success: true } formula || rows.Columns[formula.Groups[1].Value] is not { } column) continue;
                printed ??= await select() ?? Enumerable.Range(0, rows.Rows.Count);
                var lines = printed.Select(row => rows.Rows[row][column] as string).DefaultIfEmpty(formula.Groups[2].Value).Distinct().Take(2).ToArray();
                if (lines is not [{ Length: > 0 } line]) continue;
                side.Value = line;
                changed = true;
                if (side.Name.LocalName == "Bottom") settled.UnionWith(Children(frame));
            }
        foreach (string name in settled.Where(children.ContainsKey))
        {
            var bottoms = frames.Where(frame => Children(frame).Contains(name)).Select(frame => frame.Element(ns + "Style")?.Element(ns + "BorderStyle")?.Element(ns + "Bottom")?.Value ?? "None").ToArray();
            if (bottoms.All(line => line == "None")) children[name] = SetRoom(children[name], false);
            else if (bottoms.Any(line => line != "None" && !line.StartsWith('='))) children[name] = SetRoom(children[name], true);
        }
        return changed ? doc.ToString(SaveOptions.DisableFormatting) : main;

        IEnumerable<string> Children(XElement frame) => frame.Descendants(ns + "ReportName").Select(n => n.Value);
    }

    // The converter gives a child under a stored bottom line an empty last row in its last table.
    private static string SetRoom(string child, bool wanted)
    {
        var doc = XDocument.Parse(child, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        if (doc.Root.Element(ns + "Body")?.Element(ns + "ReportItems")?.Elements(ns + "Table").LastOrDefault() is not { } table) return child;
        var footer = table.Element(ns + "Footer");
        var last = footer?.Element(ns + "TableRows");
        var room = last?.Elements().FirstOrDefault(row => row.Descendants(ns + "Textbox")
            .Any(t => t.Element(ns + "Value")?.Value == "" && Regex.IsMatch((string?)t.Attribute("Name") ?? "", "^Textbox_[0-9]+_Room$")));
        if (wanted == (room != null)) return child;
        if (room != null)
        {
            room.Remove();
            if (!last!.HasElements) footer!.Remove();
            return doc.ToString(SaveOptions.DisableFormatting);
        }
        if (footer == null) (table.Element(ns + "Details") ?? table.Element(ns + "TableGroups") ?? table.Elements().Last()).AddAfterSelf(footer = new XElement(ns + "Footer"));
        if (last == null) footer.AddFirst(last = new XElement(ns + "TableRows"));
        int columns = table.Element(ns + "TableColumns")?.Elements(ns + "TableColumn").Count() ?? 1;
        last.Add(new XElement(ns + "TableRow", new XElement(ns + "Height", "2pt"), new XElement(ns + "TableCells", new XElement(ns + "TableCell",
            columns > 1 ? new XElement(ns + "ColSpan", columns) : null,
            new XElement(ns + "ReportItems", new XElement(ns + "Textbox", new XAttribute("Name", "RptStudioFrame_Room"), new XElement(ns + "Value", "")))))));
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    // Called for each textbox of a marked object, before its conditional columns are written.
    internal void Place(int index, XElement box, XElement style)
    {
        XNamespace ns = box.Name.Namespace;
        var (look, obj, first) = (looks[index].Stored, looks[index].Object, looks[index].First);
        double Pad(string key) => style.Element(ns + key)?.Value is { } value &&
            PrintFontSize.Points(Regex.Match(value, """, "(-?[\d.]+pt)"\)$""") is { Success: true } choice ? choice.Groups[1].Value : value, out var points) ? points : 0;
        double width = obj.Bounds.Width / 20d, height = obj.Bounds.Height / 20d;
        double left = 0, right, top;
        if (box.Element(ns + "Width") is { } size)
        {
            // A free object's item is its frame. Each side with a border stands outside the object.
            static double Side(double room, bool first, bool second) => Math.Max(0, !first ? 0 : second ? room - Outset : room);
            double acrossRoom = PrintLineLimits.Points(size.Value) - width, downRoom = PrintLineLimits.Points(box.Element(ns + "Height")?.Value) - height;
            left = Side(acrossRoom, obj.Format.BorderLeft != 0, obj.Format.BorderRight != 0);
            right = Math.Max(0, acrossRoom - left);
            top = obj.Format.BorderTop == 0 ? 0 : Side(Math.Min(downRoom, 2 * Outset), true, obj.Format.BorderBottom != 0);
        }
        else
        {
            right = Math.Max(0, PrintLineLimits.FrameWidth(box) - width);
            top = Math.Max(0, Pad("PaddingTop") - PrintFontSize.BaselineDrop(obj.Format));
        }
        if (look.VerticalAlignment is { } align) style.SetElementValue(ns + "VerticalAlign", align);
        if (look.Indented && look.Rotation == 0)
        {
            // The padding ends where the leftmost line starts. A field on one line has only a first line.
            int start = look.LeftIndent + (looks[index].BreaksFirstLine ? Math.Min(0, first) : first);
            style.SetElementValue(ns + "PaddingLeft", FormattableString.Invariant($"{Pad("PaddingLeft") + Math.Max(0, start) / 20d:0.###}pt"));
            style.SetElementValue(ns + "PaddingRight", FormattableString.Invariant($"{Pad("PaddingRight") + look.RightIndent / 20d:0.###}pt"));
        }
        box.SetAttributeValue(Site, FormattableString.Invariant($"{index},{left:0.###},{top:0.###},{right:0.###}"));
    }

    // The object stands in its cell inside the margins of the grid. Without the height of a row the room below is the room above.
    // The converter has placed the text by the font of the box, which the object can replace with its own.
    internal string PlaceCell(ObjectLook? look, ObjectBounds bounds, ObjectFormat font, XElement box, double? height, ObjectFormat? own = null)
    {
        XNamespace ns = box.Name.Namespace;
        double Pad(string key) => PrintLineLimits.Points(box.Element(ns + "Style")?.Element(ns + key)?.Value);
        double top = Pad("PaddingTop") - PrintFontSize.BaselineDrop(font);
        looks.Add(new(look ?? new(), new FieldObject { Bounds = bounds, Format = own ?? font }) { PitchPerEm = own == null ? null : PrintFontSize.PitchPerEm(own) });
        return FormattableString.Invariant($"{looks.Count - 1},{Pad("PaddingLeft"):0.###},{top:0.###},{Pad("PaddingRight"):0.###},0,0,0,{(height is { } row ? row - top - bounds.Height / 20d : top):0.###}");
    }

    internal static void MarkCell(XElement box, string expression) => box.SetAttributeValue(CellSite, expression);

    // A box that sets its own first line also applies its line limit, against that shorter line.
    internal bool LimitsLines(int index) => looks[index].BreaksFirstLine;

    // The marks go on last, so they are the first read after pagination.
    internal void Finish(ref string main, Dictionary<string, string> children)
    {
        if (!Active) return;
        main = Finish(main);
        foreach (var name in children.Keys.ToList()) children[name] = Finish(children[name]);
    }

    private string Finish(string rdl)
    {
        if (!rdl.Contains(Site.LocalName, StringComparison.Ordinal) && !rdl.Contains(CellSite.LocalName, StringComparison.Ordinal)) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        foreach (var cell in doc.Descendants().Where(e => e.Attribute(CellSite) != null).ToArray())
        {
            PrintItemMarks.Append(cell, $"\"{prefix}\" & {(string)cell.Attribute(CellSite)!}");
            cell.Attribute(CellSite)!.Remove();
        }
        foreach (var item in doc.Descendants().Where(e => e.Attribute(Site) != null).ToArray())
        {
            string site = (string)item.Attribute(Site)!;
            item.Attribute(Site)!.Remove();
            int index = int.Parse(site.AsSpan(0, site.IndexOf(',')), CultureInfo.InvariantCulture);
            var look = looks[index];
            if (look.BreaksFirstLine && item.Element(ns + "Style") is { } style)
            {
                if (SplitsRecord(item) || Repeats(item)) LevelLines(item, style, look);
                else IndentFirstLine(item, style, look);
            }
            bool withoutRecords = WithoutRecords(item);
            string Column(string property, string text, string fallback) => !withoutRecords && look.Columns.TryGetValue(property, out var column) ? $"IIf(IsNothing(Fields!{column}.Value), {fallback}, {string.Format(CultureInfo.InvariantCulture, text, $"Fields!{column}.Value")})" : fallback;
            bool shadow = look.Shadow;
            if (look.Object is SubreportObject && look.Columns.ContainsKey("DropShadow")) shadow = withoutRecord[(look.Object, "DropShadow")] == "true";
            else if (withoutRecords && look.Object is ImageObject && look.Columns.ContainsKey("DropShadow")) shadow = look.Stored.Frame?.Shadow == true;
            PrintItemMarks.Append(item, $"\"{prefix}{site},\" & " + Column("DropShadow", "IIf({0}, \"1\", \"0\")", shadow ? "\"1\"" : "\"0\"") +
                " & \",\" & " + Column("DeltaX", "CStr({0})", "\"0\"") + " & \",\" & " + Column("DeltaWidth", "CStr({0})", "\"0\""));
        }
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    // A record that can split at a page break is measured in plain lines (PrintObjectFlow), which have
    // no indent of their own. Its fields keep their left and right indents.
    private static bool SplitsRecord(XElement box) =>
        box.Ancestors(box.Name.Namespace + "TableRow").FirstOrDefault() is { } row && row.Descendants(box.Name.Namespace + "Textbox")
            .Any(b => b.Attribute(PrintObjectFlow.GrowWhen) != null || b.Attribute(PrintObjectFlow.KeepWhen) != null) || box.Attribute(PrintObjectFlow.GrowWhen) != null;

    // A subreport that runs over several pages repeats the rows above and below it on each of them, as plain
    // text (PrintSubreportContinuation).
    private static bool Repeats(XElement box) => box.Ancestors().FirstOrDefault(e => e.Name.LocalName is "Header" or "Footer") is { Parent: { Name.LocalName: "Table" } table } &&
        table.Descendants(box.Name.Namespace + "Subreport").Any();

    private static void LevelLines(XElement box, XElement style, Look look)
    {
        XNamespace ns = box.Name.Namespace;
        if (look.First < 0 && PrintFontSize.Points(style.Element(ns + "PaddingLeft")?.Value ?? "0pt", out var points))
            style.SetElementValue(ns + "PaddingLeft", FormattableString.Invariant($"{points - look.First / 20d:0.###}pt"));
        if (look.Object.Format.MaxLines > 0) PrintLineLimits.Apply(box, style, look.Object.Format.MaxLines);
    }

    private static void IndentFirstLine(XElement box, XElement style, Look look)
    {
        XNamespace ns = box.Name.Namespace;
        if (box.Element(ns + "Value") is not { } value) return;
        static string Expression(string text) => text.StartsWith('=') ? text[1..] : "\"" + text.Replace("\"", "\"\"") + "\"";
        string Argument(string key, string fallback) => Expression(style.Element(ns + key)?.Value ?? fallback);
        bool html = style.Element(ns + "Format")?.Value == "html";
        value.Value = "=" + RdlType + ".Paragraphs(" + string.Join(", ", Expression(value.Value),
            look.First.ToString(CultureInfo.InvariantCulture), html ? "True" : "False",
            look.Object.Format.MaxLines.ToString(CultureInfo.InvariantCulture),
            PrintLineLimits.FrameWidth(box).ToString("R", CultureInfo.InvariantCulture),
            Argument("PaddingLeft", "0pt"), Argument("PaddingRight", "0pt"), Expression(box.Element(ns + "Custom")?.Element(ns + "WrapInset")?.Value ?? "0pt"),
            Expression(box.Element(ns + "Custom")?.Element(ns + "TabStopInterval")?.Value ?? "36pt"),
            Argument("FontFamily", "Arial"), Argument("FontSize", "10pt"), Argument("FontWeight", "Normal"), Argument("FontStyle", "Normal")) + ")";
        style.SetElementValue(ns + "Format", "html");
    }

    // The RDL expression parser binds registered static methods by their public signatures.
    public static object? Paragraphs(object? value, int first, bool html, int limit, double width, string left, string right, string wrap, string tabs,
        string family, string size, string weight, string fontStyle)
    {
        if (value is not string { Length: > 0 } text) return value;
        if (html) return Tag(first) + text + "</div>";
        if (limit > 0)
            text = PrintLineLimits.LimitIndented(text, Markup(text, first), limit, PrintLineLimits.ContentWidth(width, left, right, wrap), tabs, family, size, weight, fontStyle);
        return Markup(text, first);
    }

    private static string Tag(int first) => FormattableString.Invariant(
        $"<div style=\"{(first < 0 ? $"margin-left:{(-first / 20d).ToString("0.##", CultureInfo.InvariantCulture)}pt;" : "")}text-indent:{first / 20d:0.##}pt\">");

    private static string Markup(string text, int first) => string.Concat(text.ReplaceLineEndings("\n").Split('\n').Select(line => Tag(first) +
        (string.IsNullOrWhiteSpace(line) ? "&nbsp;" : Regex.Replace(line.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;"), "^ | (?= )", "&nbsp;").Replace("\t", "<tab>")) + "</div>"));

    // A value that is known only on the printed page replaces the laid out text of its field.
    internal string FieldText(PageItem item, string text, StyleInfo style, int widen, PrintLineLimits? metrics)
    {
        if (item is not PageTextHtml html || placed.GetValueOrDefault(item) is not { Look: { BreaksFirstLine: true } look } ||
            look.Object is not FieldObject { Format: { InterpretsHtml: false, MaxLines: var limit } }) return text;
        string markup = Markup(text, look.First);
        return limit <= 0 || metrics == null ? markup : Markup(metrics.LimitIndented(text, markup, limit, html, html.W + widen / 20f, style), look.First);
    }

    // The engine has measured the lines of the text and font that this item had before the print formulas.
    internal void Rebuild(PageItem item)
    {
        if (item is PageTextHtml html && placed.GetValueOrDefault(item) is { Look.BreaksFirstLine: true }) html.Reset();
    }

    // The length of a turned line is the height of its object.
    internal double? LineRoom(PageItem item) =>
        placed.GetValueOrDefault(item) is { Look.Stored.Rotation: not 0 } mark ? mark.Height(item) : null;

    // The shadow of a picture or a subreport follows its frame, which is known only once every format is applied.
    internal bool SetShadow(PageItem item, bool? shadow)
    {
        if (item is not (PageImage or PageRectangle) || !placed.TryGetValue(item, out var mark)) return false;
        mark.Shadow = shadow ?? mark.Shadow;
        return true;
    }

    internal void ReadMarks(Pages pages)
    {
        if (!Active) return;
        placed.Clear();
        turns.Clear();
        foreach (Page page in pages)
            foreach (PageItem item in page)
            {
                if (item.Tooltip is not { } tip || tip.IndexOf(prefix, StringComparison.Ordinal) is not (>= 0 and var at)) continue;
                var mark = tip[(at + prefix.Length)..].Split(',');
                item.Tooltip = at == 0 ? null! : tip[..at];
                float Number(int i) => mark.Length > i && float.TryParse(mark[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float number) ? number : 0;
                // The engine writes a record's own number in the culture of the print.
                int Twips(int i) => mark.Length > i && int.TryParse(mark[i], NumberStyles.Integer, CultureInfo.CurrentCulture, out int twips) ? twips : 0;
                if (Number(0) < 0) continue;
                placed[item] = new(looks[(int)Number(0)], Number(1), Number(2), Number(3))
                    { Shadow = mark.ElementAtOrDefault(4) == "1", DeltaX = Twips(5), DeltaWidth = Twips(6), Bottom = mark.Length > 7 ? Number(7) : null };
            }
        // The converter puts one caption at the origin of each frame. Pair repeated placements
        // on their original page before a print formula can change their horizontal order.
        if (!looks.Any(look => look.MovesAtPrint)) return;
        foreach (var group in placed.Where(p => p.Value.Look.MovesAtPrint).GroupBy(p => (p.Key.Page, p.Value.Look.Object)))
        {
            var items = group.Select(p => p.Key).OrderBy(item => item.Y).ThenBy(item => item.X).ToArray();
            foreach (var (frame, caption) in items.OfType<PageRectangle>().Zip(items.OfType<PageText>()))
                placed[frame].Caption = caption;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_items")]
    private static extern ref List<PageItem> Items(Page page);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_WrapInset")]
    private static extern void SetWrapInset(PageText text, float points);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_NoWrap")]
    private static extern void SetNoWrap(PageText text, bool value);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ClipSides")]
    private static extern void SetClipSides(PageText text, bool value);

    // Every value, font and position on the page is final here.
    internal async Task Apply(Pages pages, PrintLineLimits metrics, PrintSubreportEdges edges, PrintPaintOrder paintOrder)
    {
        foreach (Page page in pages)
            foreach (var item in page.Cast<PageItem>().Where(placed.ContainsKey).ToArray())
            {
                var mark = placed[item];
                if (mark.Look.Object is SubreportObject { OnDemand: true })
                {
                    if (item is PageText && mark.Look.MovesAtPrint) continue;
                    AdjustBounds(item, mark);
                    if (item is PageText) continue;
                    if (mark.Caption is { } caption)
                    {
                        caption.X = item.X;
                        caption.W = item.W;
                    }
                }
                if (item is PageImage picture) Frame(page, picture, mark, edges, paintOrder);
                // A subreport over several pages has a frame on each of them, and its shadow with it.
                else if (item is PageRectangle subreport)
                {
                    // The engine paints a fill without a color white.
                    if (!subreport.SI.BackgroundColor.IsEmpty && subreport.SI.BackgroundColor.A == 0)
                    {
                        subreport.SI = (StyleInfo)subreport.SI.Clone();
                        subreport.SI.BackgroundColor = Color.Empty;
                    }
                    Shadow(page, subreport, mark, edges, paintOrder, new(subreport.X, subreport.Y, subreport.W, subreport.H));
                }
                else if (item is PageText text)
                {
                    if (mark.Look.Stored.Rotation != 0) text = TurnText(text, mark);
                    if (text.SI.VerticalAlign is VerticalAlignEnum.Middle or VerticalAlignEnum.Bottom)
                        await Lower(text, mark, metrics, pages);
                }
            }
    }

    // The engine places middle and bottom text against the item. A detail cell is taller than its object, and
    // a box that may not grow has padding that limits its lines, so move the lines down by the room they leave.
    private static async Task Lower(PageText text, Placed mark, PrintLineLimits metrics, Pages pages)
    {
        var style = (StyleInfo)text.SI.Clone();
        bool middle = style.VerticalAlign == VerticalAlignEnum.Middle;
        style.VerticalAlign = VerticalAlignEnum.Top;
        text.SI = style;
        // One part of an object that a page break splits holds no more than that part.
        double height = mark.Look.Stored.Rotation != 0 ? text.H : Math.Min(mark.Height(text), text.H - mark.Top);
        double lines;
        if (mark.Look.PitchPerEm is { } own) style.LineHeight = (float)(own * style.FontSize);
        double pitch = Pitch(style);
        if (text is PageTextHtml html)
        {
            html.Reset();
            await html.Build(pages.G);
            lines = html.TotalHeight;
            html.Reset();
        }
        else lines = metrics.Lines(text).Length * pitch;
        // Of lines in several fonts, each one that fits in the box prints (see PrintTextLines.Fit).
        if (!text.CanGrow) lines = Math.Min(lines, MixesFonts(mark) ? height : RdlLines(height, pitch) * pitch);
        double room = height - lines;
        if (room <= 0) return;
        float shift = (float)(middle ? room / 2 : room);
        style.PaddingTop += shift;
        style.PaddingBottom -= shift;
    }

    private static bool MixesFonts(Placed mark) => mark.Look.Object is TextObject text && PrintTextLines.MixesFonts(text);
    private static double Pitch(StyleInfo style) => style.LineHeight > 0 ? style.LineHeight : style.FontSize * 1.15;
    private static int RdlLines(double height, double pitch) => PrintFontSize.LinesIn(height, pitch);

    // The renderer wraps, aligns and clips the text in an upright box as long as the object is tall.
    private PageText TurnText(PageText item, Placed mark)
    {
        var obj = mark.Look.Object;
        float x = item.X + mark.Left, y = item.Y + mark.Top;
        float width = Math.Max(0.5f, item.W - mark.Left - mark.Right), height = (float)mark.Height(item);
        var frame = new PageText("")
        {
            Page = item.Page, X = item.X, Y = item.Y, W = item.W, H = item.H, ZIndex = item.ZIndex,
            SI = (StyleInfo)item.SI.Clone(), HyperLink = item.HyperLink, Tooltip = item.Tooltip
        };
        var text = (PageText)((ICloneable)item).Clone();
        text.X = x + (width - height) / 2;
        text.Y = y + (height - width) / 2;
        text.W = height;
        text.H = width;
        text.HyperLink = text.Tooltip = text.Bookmark = null!;
        var style = (StyleInfo)item.SI.Clone();
        style.BackgroundColor = Color.Empty;
        style.BackgroundImage = null!;
        style.BStyleLeft = style.BStyleRight = style.BStyleTop = style.BStyleBottom = BorderStyleEnum.None;
        float drop = style.PaddingTop - mark.Top;
        double pitch = Pitch(style);
        bool oneLine = obj is FieldObject || RdlLines(width, pitch) == 1;
        var (left, right) = oneLine ? (0, 0) : PrintFontSize.LineRoom(obj.Format, obj.Bounds.Height);
        SetWrapInset(text, 0);
        if (style.TextAlign == TextAlignEnum.Justified && right > 0) { SetWrapInset(text, right / 20f); right = 0; }
        var first = obj is TextObject { Paragraphs: [{ Start: 0, Indented: true } paragraph, ..] } && text is not PageTextHtml ? paragraph : null;
        int start = first == null ? mark.Look.Stored.LeftIndent + mark.Look.First : first.LeftIndentTwips + first.FirstLineIndentTwips;
        style.PaddingLeft = (left + Math.Max(0, start)) / 20f;
        style.PaddingRight = (right + (first?.RightIndentTwips ?? mark.Look.Stored.RightIndent)) / 20f;
        style.PaddingTop = drop;
        style.PaddingBottom = MixesFonts(mark) ? -drop : -drop + width - (float)PrintFontSize.LinesHeight(obj.Format, width, pitch, style.FontSize);
        text.SI = style;
        text.CanGrow = false;
        SetNoWrap(text, oneLine);
        SetClipSides(text, true);
        if (text is PageTextHtml html) html.Reset();
        turns[item] = new(frame, text, mark.Look.Stored.Rotation, x + width / 2, y + height / 2);
        return text;
    }

    private static void AdjustBounds(PageItem item, Placed mark)
    {
        if (mark.DeltaX != 0) item.X = Math.Max(0, item.X + mark.DeltaX / 20f);
        if (mark.DeltaWidth != 0) item.W = Math.Max(0.5f, item.W + mark.DeltaWidth / 20f);
    }

    private void Frame(Page page, PageImage picture, Placed mark, PrintSubreportEdges edges, PrintPaintOrder paintOrder)
    {
        AdjustBounds(picture, mark);
        var line = picture.SI;
        if (picture.W <= 0 || picture.H <= 0) return;
        float left = line.BStyleLeft == BorderStyleEnum.None ? 0 : Outset, right = line.BStyleRight == BorderStyleEnum.None ? 0 : Outset;
        float top = line.BStyleTop == BorderStyleEnum.None ? 0 : Outset, bottom = line.BStyleBottom == BorderStyleEnum.None ? 0 : Outset;
        bool filled = !line.BackgroundColor.IsEmpty && line.BackgroundColor.A > 0;
        if (left + right + top + bottom == 0 && !filled && !mark.Shadow) return;
        var frame = new PageRectangle
        {
            Page = page, X = picture.X - left, Y = picture.Y - top, W = picture.W + left + right, H = picture.H + top + bottom,
            ZIndex = picture.ZIndex, SI = (StyleInfo)line.Clone()
        };
        if (!filled) frame.SI.BackgroundColor = Color.Empty;
        frame.SI.BackgroundImage = null!;
        var items = Items(page);
        items.Insert(items.IndexOf(picture), frame);
        edges.CopyMark(picture, frame);
        picture.SI = (StyleInfo)line.Clone();
        picture.SI.BackgroundColor = Color.Empty;
        picture.SI.BStyleLeft = picture.SI.BStyleRight = picture.SI.BStyleTop = picture.SI.BStyleBottom = BorderStyleEnum.None;
        Shadow(page, frame, mark, edges, paintOrder, new(picture.X, picture.Y, picture.W, picture.H));
    }

    private static void Shadow(Page page, PageItem frame, Placed mark, PrintSubreportEdges edges, PrintPaintOrder paintOrder, RectangleF box)
    {
        if (!mark.Shadow) return;
        box.Inflate(Outset, Outset);
        PrintConditionalFormats.Plan.InsertDropShadow(page, frame, edges, paintOrder, box);
    }

    internal Turn? TurnOf(PageItem item) => turns.GetValueOrDefault(item);

    // A line drawn for a turned caption, in the caption's own upright position.
    internal void TurnWith(PageItem owner, PageItem line)
    {
        if (turns.TryGetValue(owner, out var turn)) turns[line] = turn with { Frame = null, Text = line };
    }
}
