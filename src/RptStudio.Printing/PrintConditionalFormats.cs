using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

/// <summary>
/// Evaluates stored Crystal and Basic conditional font/color and section rules with the same
/// formula engine used by design preview, binds per-row results as synthetic columns, and
/// applies them to the generated RDL without altering reports that have no conditional rules.
/// </summary>
internal static class PrintConditionalFormats
{
    private const string SentinelPrefix = "__RPTSTUDIO_FMT_";

    // Use the pinned converter's GDI cell-to-em conversion for the same points as a static font.
    private static readonly Func<string?, double, bool, bool, double> EmPoints =
        typeof(Majorsilence.Crystal.Converter.RdlConverter).GetMethod("EmPointsFor", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .CreateDelegate<Func<string?, double, bool, bool, double>>();
    private static readonly Func<ReportObject, ReportDefinition?, string?> ObjectSuppress =
        typeof(Majorsilence.Crystal.Converter.RdlConverter).GetMethod("ObjectSuppressExpression", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .CreateDelegate<Func<ReportObject, ReportDefinition?, string?>>();
    private static readonly System.Text.RegularExpressions.Regex BareFormatValue =
        new(@"(""(?:[^""]|"""")*"")|(?<!First\()Fields!(RptStudioFormatValue\d+)\.Value", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex CurrentFieldValue =
        new(@"\bCurrentFieldValue\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly string[] DataRegions = ["Table", "List", "Matrix", "Chart", "Tablix", "CustomReportItem"];

    // An item outside every data region reads a field from the report's only dataset. A
    // subreport also has the one-row dataset the print gives it, so there the reference
    // names no dataset and does not compile: a static heading with a conditional format
    // stopped the whole subreport. Name the dataset that holds the value; its first row is
    // what the bare reference reads in a report with one dataset.
    internal static string ScopeOutsideDataRegions(string rdl)
    {
        if (!rdl.Contains("Fields!RptStudioFormatValue", StringComparison.Ordinal)) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var dataSets = doc.Root.Element(ns + "DataSets")?.Elements(ns + "DataSet").ToList() ?? [];
        if (dataSets.Count < 2 || doc.Root.Element(ns + "Body") is not { } body) return rdl;
        var owner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var set in dataSets)
            foreach (var field in set.Element(ns + "Fields")?.Elements(ns + "Field") ?? [])
                if ((string?)field.Attribute("Name") is { } name && (string?)set.Attribute("Name") is { } setName)
                    owner.TryAdd(name, setName);
        bool changed = false;
        // Only an expression reads a field, and never inside one of its string literals.
        string Scope(string text) => BareFormatValue.Replace(text, m =>
        {
            if (m.Groups[1].Success || !owner.TryGetValue(m.Groups[2].Value, out string? set)) return m.Value;
            changed = true;
            return $"First({m.Value}, \"{set}\")";
        });
        foreach (var text in body.DescendantNodes().OfType<XText>().ToList())
        {
            if (!text.Value.TrimStart().StartsWith('=') ||
                text.Parent!.AncestorsAndSelf().Any(a => DataRegions.Contains(a.Name.LocalName))) continue;
            text.Value = Scope(text.Value);
        }
        return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
    }

    internal static double FontEmPoints(string? family, double points, bool bold, bool italic) => EmPoints(family, points, bold, italic);
    // The converter writes a formula's decimal numbers in the current culture (RdlCulture).
    /// <param name="page">The object is in a page header or footer, where an ordinary group stays without a name.</param>
    internal static string? ObjectSuppressExpression(ReportObject obj, ReportDefinition? report, bool page = false)
    {
        string? source = obj.SuppressFormula;
        // The converter puts the field's name in for CurrentFieldValue. A field with a print name of its own needs that one.
        string? own = source != null && obj is FieldObject { SummaryFunction: null } field && PrintFieldNames.Own(report, field.FieldName) != null
            ? CurrentFieldValue.Replace(source, _ => "{" + field.FieldName + "}") : source;
        if (own != null) obj.SuppressFormula = PrintFieldNames.Text(report, report == null ? own : PrintSummaryGroups.Bind(report, own, false, every: !page));
        try { return RdlCulture.Convert(() => ObjectSuppress(obj, report)) is { } written ? QuotedText.Restore(written) : null; }
        finally { obj.SuppressFormula = source; }
    }
    private static string FontPoints(ObjectFormat font, double points) =>
        FontEmPoints(font.FontName, points, font.Bold, font.Italic).ToString("0.###", CultureInfo.InvariantCulture) + "pt";

    internal sealed record PrintCondition(string Property, ReportFormula Source, FormulaEngine.Check Check, string? Field, int Section, ReportObject Object, ObjectLinkFormat? Link = null)
    {
        internal PrintTextElements.ElementStyle? TextElement { get; init; }
        internal bool DuplicateDefault { get; init; }
        internal PrintDisplayTarget? DisplayFormat { get; init; }
        internal bool GrowDefault { get; init; }
        internal bool KeepTogether { get; init; }
        internal bool UsesPrintedField { get; init; }
        internal bool DropShadowDefault { get; init; }
        // A stored setting has no formula. The print pass supplies DefaultAttribute for each occurrence.
        internal bool Static { get; init; }
    }
    internal sealed record FormulaPlacement(string Name, int Section, bool Suppressed, int Order);
    internal sealed record ConditionalCell(string Name, string? OriginalValue, IReadOnlyList<PrintCondition> Rules, string Element = "Textbox")
    {
        internal FormulaPlacement? FormulaField { get; init; }
        internal bool RecordNumber { get; init; }
        internal bool Suppressed { get; init; }
        internal string? SuppressedExpression { get; init; }
    }

    internal sealed class Plan
    {
        internal sealed record FormatTarget(string? Foreground, Dictionary<string, string> Columns)
        {
            internal ReportObject? GrowingFont { get; init; }
            internal int? Frame { get; set; }
            internal FormulaPlacement? FormulaField { get; set; }
            internal int MaxLines { get; set; }
            // The mark of an object that is turned, placed or indented on the page.
            internal int? Look { get; set; }
            internal bool KeepTogether { get; init; }
            internal bool? NeighborKeep { get; set; }
            internal string? Hyperlink { get; set; }
            internal string? LiteralText { get; set; }
            internal bool RecordNumber { get; set; }
            internal bool SuppressEmptyCounter { get; set; }
            internal bool PopulationStatistic { get; set; }
            internal string? RecordErrorExpression { get; set; }
            internal bool RecordErrorValue { get; set; }
            internal bool RecordErrorSuppressed { get; set; }
            internal bool Suppressed { get; set; }
            internal string? SuppressedExpression { get; set; }
            internal bool StaticDropShadow { get; set; }
            internal List<PrintCondition> Conditions { get; } = [];
        }
        internal List<string> Warnings { get; } = [];
        internal PrintObjectLooks Looks { get; } = new();
        // The format columns of the page header and the page footer whose formula reads no record. They have their value without one too.
        internal HashSet<string> Constants { get; } = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ReportObject, List<PrintCondition>> printConditions = [];
        private readonly Dictionary<ReportObject, string> suppressedColumns = [];
        private string? recordErrorPrefix;
        internal bool HasRecordErrors => recordErrorPrefix != null;
        private string? geometryPrefix;
        internal bool HasDynamicGeometry => geometryPrefix != null;

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_items")]
        private static extern ref List<Majorsilence.Reporting.Rdl.PageItem> PageItems(Majorsilence.Reporting.Rdl.Page page);

        internal static void InsertDropShadow(Majorsilence.Reporting.Rdl.Page page, Majorsilence.Reporting.Rdl.PageItem item,
            PrintSubreportEdges? edges = null, PrintPaintOrder? paintOrder = null, System.Drawing.RectangleF? bounds = null)
        {
            const float shadowOffset = 62f / 20f;
            var box = bounds ?? new(item.X, item.Y, item.W, item.H);
            if (box.Width <= 0 || box.Height <= 0) return;
            var items = PageItems(page);
            int idx = items.IndexOf(item);
            if (idx < 0) return;
            var black = new Majorsilence.Reporting.Rdl.StyleInfo { BackgroundColor = System.Drawing.Color.Black };
            var bottom = new Majorsilence.Reporting.Rdl.PageRectangle
            {
                Page = page,
                X = box.X + shadowOffset,
                Y = box.Bottom,
                W = box.Width,
                H = shadowOffset,
                SI = black,
                ZIndex = item.ZIndex
            };
            var right = new Majorsilence.Reporting.Rdl.PageRectangle
            {
                Page = page,
                X = box.Right,
                Y = box.Y + shadowOffset,
                W = shadowOffset,
                H = box.Height,
                SI = (Majorsilence.Reporting.Rdl.StyleInfo)black.Clone(),
                ZIndex = item.ZIndex
            };
            items.Insert(idx, right);
            items.Insert(idx, bottom);
            edges?.CopyMark(item, bottom, right);
            paintOrder?.MarkShadow(item, bottom, right);
        }

        internal List<(Majorsilence.Reporting.Rdl.Page Page, Majorsilence.Reporting.Rdl.PageItem Item)>? ApplyGeometry(Majorsilence.Reporting.Rdl.Pages pages)
        {
            if (geometryPrefix == null) return null;
            List<(Majorsilence.Reporting.Rdl.Page Page, Majorsilence.Reporting.Rdl.PageItem Item)>? shadows = null;
            for (int p = 0; p < pages.Count; p++)
            {
                var page = pages[p];
                foreach (Majorsilence.Reporting.Rdl.PageItem item in page)
                {
                    if (item.Bookmark?.StartsWith(geometryPrefix, StringComparison.Ordinal) != true) continue;
                    int end = item.Bookmark.IndexOf('|', geometryPrefix.Length);
                    if (end < 0) continue;
                    string payload = item.Bookmark[geometryPrefix.Length..end];
                    string rest = item.Bookmark[(end + 1)..];
                    item.Bookmark = rest.Length == 0 ? null! : rest;
                    var parts = payload.Split(',');
                    if (parts.Length != 3 ||
                        !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int dx) ||
                        !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int dw) ||
                        !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int shadow))
                        continue;
                    if (dx != 0)
                    {
                        float shift = dx / 20f;
                        item.X = Math.Max(0f, item.X + shift);
                        if (item is Majorsilence.Reporting.Rdl.PageLine ln) ln.X2 = Math.Max(0f, ln.X2 + shift);
                    }
                    if (dw != 0)
                    {
                        float delta = dw / 20f;
                        if (item is Majorsilence.Reporting.Rdl.PageLine ln) ln.X2 = Math.Max(ln.X + 0.5f, ln.X2 + delta);
                        else item.W = Math.Max(0.5f, item.W + delta);
                    }
                    if (shadow == 1) (shadows ??= []).Add((page, item));
                }
            }
            return shadows;
        }

        internal void MarkRecordError(FieldObject obj, string column) =>
            MarkRecordErrorExpression(obj, $"Fields!{column}.Value");

        // The field's own value is the error. The report engine also shows a text for a function that it lacks.
        internal void MarkRecordErrorValue(FieldObject obj)
        {
            MarkRecordErrorExpression(obj, "");
            Target(obj).RecordErrorValue = true;
        }

        /// <summary>An object of a band that prints when the band does, or null.</summary>
        internal ReportObject? ErrorCarrier(Section section) => section.Objects
            .Where(o => (o is FieldObject || o is TextObject text && !string.IsNullOrWhiteSpace(text.Text)) && o.SuppressOverride != true)
            .OrderBy(o => o is FieldObject { FieldName: var source } && PrintSpecialFields.IsName(source)).FirstOrDefault();

        // The object gets its mark after all its formats have theirs.
        private readonly List<(ReportObject Carrier, string Column)> carriedErrors = [];
        internal void CarryError(ReportObject carrier, string column) => carriedErrors.Add((carrier, column));

        internal void MarkRecordErrorExpression(ReportObject obj, string expression)
        {
            recordErrorPrefix ??= "RptStudioFormulaError" + Guid.NewGuid().ToString("N");
            var target = Target(obj);
            target.RecordErrorExpression = target.RecordErrorExpression is { Length: > 0 } other && other != expression
                ? $"IIf(IsNothing({other}), {(expression.Length == 0 ? "Nothing" : expression)}, {other})" : expression;
            target.RecordErrorSuppressed = obj.SuppressOverride == true;
            if (target.RecordErrorSuppressed) obj.SuppressOverride = null;
        }

        internal void CheckRecordErrors(Majorsilence.Reporting.Rdl.Pages pages)
        {
            if (recordErrorPrefix == null) return;
            for (int p = 0; p < pages.Count; p++)
                foreach (Majorsilence.Reporting.Rdl.PageItem item in pages[p])
                    // The mark of a page count goes before it.
                    if (item.Bookmark?.IndexOf(recordErrorPrefix, StringComparison.Ordinal) is int start and >= 0)
                        throw new ArgumentException(item.Bookmark[(start + recordErrorPrefix.Length)..].Split('\t')[0]);
        }

        internal bool MarksRecordError(string bookmark) => recordErrorPrefix != null && bookmark.Contains(recordErrorPrefix, StringComparison.Ordinal);
        internal sealed record ObjectLink(ObjectLinkFormat Format)
        {
            internal string? Column { get; set; }
        }
        internal Dictionary<ReportObject, ObjectLink> Links { get; } = [];
        private readonly Dictionary<ReportObject, string> imageLinks = [];
        internal bool HasImageLinks => imageLinks.Count > 0;
        internal PrintTextElements TextElements { get; } = new();
        internal Dictionary<string, List<ConditionalCell>> Cells { get; } = [];

        internal Dictionary<ReportLayout, PrintGroupSectionFormats> GroupSections { get; } = new(ReferenceEqualityComparer.Instance);

        // Two placements of one subreport share its layout, and each has pictures and format columns of its own.
        private readonly Dictionary<ReportObject, List<PrintCondition>> imageConditions = [];
        internal bool HasImageConditions => imageConditions.Count > 0;
        internal Dictionary<string, List<ConditionalCell>> Images { get; } = [];

        internal Dictionary<ReportObject, bool> NeighborKeeps { get; } = [];
        internal bool UsesObjectFlow(ReportObject obj) => StyleTokens.TryGetValue(obj.Format.ForeColor ?? "", out var target) &&
            (target.NeighborKeep.HasValue || target.Columns.ContainsKey("CanGrow") || target.Columns.ContainsKey("KeepTogether") ||
             target.Conditions.Any(r => r.Property is "CanGrow" or "KeepTogether"));
        internal bool WaitsForNamedFormula { get; private set; }

        internal void AddPrintCondition(ReportObject obj, PrintCondition condition)
        {
            WaitsForNamedFormula |= condition.Check.References.Any(r => r.After);
            if (obj is ImageObject)
            {
                // A picture's own shadow is in its mark, so a formula that moves it says nothing about the shadow.
                if (!imageConditions.TryGetValue(obj, out var images)) imageConditions.Add(obj, images = []);
                images.Add(condition.Property is "DeltaX" or "DeltaWidth" ? condition with { DropShadowDefault = false } : condition);
            }
            else
            {
                if (!printConditions.TryGetValue(obj, out var rules)) printConditions.Add(obj, rules = []);
                rules.Add(condition);
            }
            if (condition.Property == "CanGrow") obj.Format = obj.Format with { CanGrow = true };
            if (condition.Property == "Suppress") { obj.SuppressFormula = null; obj.SuppressOverride = null; }
            if (obj is not ImageObject && !PrintObjectLooks.PrintsInPlace(obj) && (condition.Property == "DropShadow" || condition.Property is "DeltaX" or "DeltaWidth" && obj.Format.DropShadow))
                obj.Format = obj.Format with { DropShadow = false };
        }

        internal void AddSuppressedColumn(ReportObject obj, string column) => suppressedColumns[obj] = column;

        internal bool TryGetNumericFormatTarget(ReportObject obj, out FormatTarget target) =>
            StyleTokens.TryGetValue(obj.Format.ForeColor ?? "", out target!) &&
            target.Conditions.Any(c => PrintDisplayFormats.IsFormatProperty(c.Property));

        internal void MarkPrintConditions()
        {
            foreach (var (carrier, column) in carriedErrors) MarkRecordErrorExpression(carrier, $"Fields!{column}.Value");
            foreach (var (obj, keep) in NeighborKeeps) Target(obj).NeighborKeep = keep;
            foreach (var (obj, column) in suppressedColumns) Target(obj).SuppressedExpression = $"Fields!{column}.Value";
            foreach (var (obj, link) in Links)
            {
                var address = link.Column == null ? link.Format.Address(link.Format.Target) : $"=Fields!{link.Column}.Value";
                if (address == null) continue;
                if (obj is ImageObject) imageLinks[obj] = address;
                else Target(obj).Hyperlink = address;
            }
            foreach (var (obj, rules) in printConditions)
            {
                var target = Target(obj);
                // A record-level DropShadow column draws the shadow through the geometry bookmark. A print-time
                // DeltaX or DeltaWidth then only moves or widens the item and must not draw the static shadow too.
                target.Conditions.AddRange(target.Columns.ContainsKey("DropShadow")
                    ? rules.Select(rule => rule with { DropShadowDefault = false }) : rules);
            }
        }

        internal FormatTarget Target(ReportObject obj)
        {
            if (StyleTokens.TryGetValue(obj.Format.ForeColor ?? "", out var target)) return target;
            string token = NextToken();
            StyleTokens.Add(token, target = new(obj.Format.ForeColor, []));
            obj.Format = obj.Format with { ForeColor = token };
            return target;
        }

        private readonly Dictionary<string, Dictionary<string, int>> lineLimits = new(StringComparer.Ordinal);

        internal bool HasLineLimits => StyleTokens.Values.Any(target => target.MaxLines > 0);

        internal string NextToken() => SentinelPrefix + (StyleTokens.Count + 1).ToString(CultureInfo.InvariantCulture) + "__";
        internal Dictionary<string, FormatTarget> StyleTokens { get; } = new(StringComparer.Ordinal);

        internal bool IsPopulationStatistic(string? color)
        {
            if (string.IsNullOrEmpty(color) || !color.Contains(SentinelPrefix, StringComparison.Ordinal)) return false;
            foreach (var (token, target) in StyleTokens)
                if (target.PopulationStatistic && color.Contains(token, StringComparison.Ordinal))
                    return true;
            return false;
        }

        // A rule that hides a cell can read a total. It stands in the cell while the totals of the report are bound (PrintAllRecords).
        // The converter's copies of a cell, and the places of one subreport, can have totals of their own.
        private const string HiddenWhen = "RptStudioHiddenWhen";
        private readonly Dictionary<(string Scope, string Box, string Token), string> boundSuppress = [];

        private string? SuppressRule(string token, string scope, XElement? box) => StyleTokens[token].SuppressedExpression is not { } rule ? null :
            boundSuppress.GetValueOrDefault((scope, (string?)box?.Attribute("Name") ?? "", token), rule);

        /// <summary>Places the rules of every report. Those of a report with records are bound to its totals later.</summary>
        internal void PlaceSuppress(string main, IReadOnlyDictionary<string, string> children)
        {
            foreach (var (scope, rdl) in children.Prepend(new("Report", main))) ReleaseSuppress(HoldSuppress(rdl), scope);
        }

        internal string HoldSuppress(string rdl)
        {
            var rules = StyleTokens.Where(t => t.Value.SuppressedExpression is { } rule && PrintTopN.Calls(rule).Any() && rdl.Contains(t.Key, StringComparison.Ordinal)).ToArray();
            if (rules.Length == 0) return rdl;
            var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
            XNamespace ns = doc.Root!.Name.Namespace;
            foreach (var color in doc.Descendants(ns + "Color").ToArray())
                foreach (var (token, target) in rules.Where(r => color.Value.Contains(r.Key, StringComparison.Ordinal)))
                {
                    // The rule names the group of each total but that of the whole report. The engine knows a group only in the table that
                    // has it, so not in a page section, and not in a report header, which has a table of its own.
                    string rule = target.SuppressedExpression!;
                    var groups = color.Ancestors().Any(e => e.Name == ns + "PageHeader" || e.Name == ns + "PageFooter") ? []
                        : color.Ancestors(ns + "Table").Descendants(ns + "Grouping").Select(g => (string?)g.Attribute("Name")).ToHashSet();
                    foreach (var (_, end, second, group) in PrintTopN.Calls(rule).Reverse())
                        if (group != null && PrintSummaryGroups.GroupName().IsMatch(group) && !groups.Contains(group)) rule = rule[..(second - 1)] + rule[(end - 1)..];
                    color.Ancestors(ns + "Textbox").FirstOrDefault()?.Add(new XElement(ns + HiddenWhen, new XAttribute("Token", token), "=" + PrintTopN.OverAllRecords(rule, "DataSet1")));
                }
            return doc.ToString(SaveOptions.DisableFormatting);
        }

        internal string ReleaseSuppress(string rdl, string scope)
        {
            if (!rdl.Contains(HiddenWhen, StringComparison.Ordinal)) return rdl;
            var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
            foreach (var held in doc.Descendants(doc.Root!.Name.Namespace + HiddenWhen).ToArray())
            {
                boundSuppress[(scope, (string)held.Parent!.Attribute("Name")!, (string)held.Attribute("Token")!)] = held.Value[1..];
                held.Remove();
            }
            return doc.ToString(SaveOptions.DisableFormatting);
        }

        internal void RewriteRdl(ref string mainRdl, Dictionary<string, string>? subreportRdls)
        {
            if (StyleTokens.Count == 0) return;
            if (mainRdl.Contains(SentinelPrefix, StringComparison.Ordinal))
                mainRdl = RewriteOne("Report", mainRdl);
            if (subreportRdls == null) return;
            foreach (var key in subreportRdls.Keys.ToList())
                if (subreportRdls[key].Contains(SentinelPrefix, StringComparison.Ordinal))
                    subreportRdls[key] = RewriteOne(key, subreportRdls[key]);
        }

        // The line cap measures the final conditional font, including record-dependent
        // changes made after the renderer's table and field names have been resolved.
        internal void ApplyLineLimits(ref string main, Dictionary<string, string>? children)
        {
            foreach (var (scope, limits) in lineLimits)
            {
                var doc = XDocument.Parse(scope == "Report" ? main : children![scope], LoadOptions.PreserveWhitespace);
                XNamespace ns = doc.Root!.Name.Namespace;
                foreach (var box in doc.Descendants(ns + "Textbox"))
                    if ((string?)box.Attribute("Name") is { } name && limits.TryGetValue(name, out var count) && box.Element(ns + "Style") is { } style)
                        PrintLineLimits.Apply(box, style, count);
                string updated = doc.ToString(SaveOptions.DisableFormatting);
                if (scope == "Report") main = updated; else children![scope] = updated;
            }
        }

        internal bool Frames(SubreportObject subreport) => StyleTokens.GetValueOrDefault(subreport.Format?.ForeColor ?? "")?.Frame != null;

        private (int Look, string Name, FormatTarget Target)[] Frames(ReportDefinition report) => [.. report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>()
            .Select(s => (Target: StyleTokens.GetValueOrDefault(s.Format.ForeColor ?? ""), Name: Majorsilence.Crystal.Converter.RdlConverter.SubreportRdlName("", s.Name) + "_Frame"))
            .Where(s => s.Target?.Frame != null).Select(s => (s.Target!.Frame!.Value, s.Name, s.Target!))];

        // The converter leaves a suppressed picture out, with nothing for its formulas to change.
        internal string ApplyImages(ReportDefinition report, string scope, string rdl)
        {
            var pictures = report.Sections.SelectMany(s => s.Objects).OfType<ImageObject>()
                .Where(p => imageLinks.ContainsKey(p) || imageConditions.ContainsKey(p) || Looks.Marks(p)).ToLookup(PictureName);
            var frames = Frames(report);
            if (pictures.Count == 0 && frames.Length == 0) return rdl;
            var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
            void AddConditions(string name, IEnumerable<PrintCondition> conditions, string element)
            {
                foreach (var condition in conditions)
                {
                    if (!Images.TryGetValue(scope, out var cells)) Images.Add(scope, cells = []);
                    cells.Add(new ConditionalCell(name, null, [condition], element));
                }
            }
            foreach (var frame in frames.Length == 0 ? [] : doc.Descendants(doc.Root!.Name.Namespace + "Rectangle").ToArray())
            {
                string? name = PrintObjectLooks.FrameName(frame);
                if (frames.FirstOrDefault(f => f.Name == name) is not { Name: not null } subreport) continue;
                Looks.FrameSubreport(subreport.Look, frame);
                if ((string?)frame.Attribute("Name") == name) AddConditions(name, subreport.Target.Conditions.Where(c => PrintObjectLooks.FramesSubreport(c.Property)), "Rectangle");
            }
            foreach (var image in doc.Descendants(doc.Root!.Name.Namespace + "Image").ToArray())
            {
                string name = (string?)image.Attribute("Name") ?? "";
                if (pictures[name].FirstOrDefault() is { } picture)
                {
                    if (imageLinks.TryGetValue(picture, out var address)) SetHyperlink(image, address);
                    if (imageConditions.TryGetValue(picture, out var conditions)) AddConditions(name, conditions, "Image");
                    Looks.FramePicture(picture, image);
                }
                // The converter's copy for an empty result prints when no record has given a formula a column.
                else if (name.EndsWith("_NoRows", StringComparison.Ordinal) && pictures[name[..^7]].FirstOrDefault() is { } copied)
                    Looks.FramePicture(copied, image, withoutRecords: true);
            }
            return doc.ToString(SaveOptions.DisableFormatting);
        }

        // Two names can give one RDL name: "Logo A" and "Logo_A". Those pictures have another name during the conversion.
        internal Dictionary<ReportObject, string> PictureNames { get; } = [];
        internal string PictureName(ReportObject picture) => PictureNames.GetValueOrDefault(picture) ??
            Majorsilence.Crystal.Converter.RdlConverter.SubreportRdlName("", picture.Name);

        private static void SetHyperlink(XElement item, string address)
        {
            var ns = item.Name.Namespace;
            var action = item.Element(ns + "Action");
            if (action == null) item.Add(new XElement(ns + "Action", new XElement(ns + "Hyperlink", address)));
            else action.SetElementValue(ns + "Hyperlink", address);
        }

        private string RewriteOne(string scope, string rdl)
        {
            var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
            XNamespace ns = doc.Root!.Name.Namespace;
            bool changed = false;
            foreach (var color in doc.Descendants(ns + "Color").ToArray())
            {
                if (color.Parent is not { Name.LocalName: "Style" } style) continue;
                if (!color.Value.Contains(SentinelPrefix, StringComparison.Ordinal)) continue;
                foreach (var (token, target) in StyleTokens)
                {
                    if (!color.Value.Contains(token, StringComparison.Ordinal)) continue;
                    bool hideEmptyCounter = false;
                    if (target.RecordNumber && style.Parent is { Name.LocalName: "Textbox" } number &&
                        number.Element(ns + "Value") is { Value.Length: 0 } counter)
                    {
                        if (number.Ancestors(ns + "Details").Any())
                            counter.Value = "=RowNumber(Nothing)";
                        // The converter copies these bands into the table footer for an empty result.
                        // Crystal prints 1 in that copy even though there is no data row to count.
                        else if (scope == "Report" && number.Ancestors(ns + "Footer").Any() &&
                                 ((string?)number.Attribute("Name"))?.EndsWith("_NoRows", StringComparison.Ordinal) == true)
                        {
                            hideEmptyCounter = target.SuppressEmptyCounter;
                            if (!hideEmptyCounter) counter.Value = "=1";
                        }
                    }
                    if (target.LiteralText is string text && style.Ancestors(ns + "Textbox").FirstOrDefault()?.Element(ns + "Value") is { } literal)
                        literal.Value = "=\"" + text.Replace("\"", "\"\"") + "\"";
                    // The frame of a caption on demand has the rules for its lines, fill and shadow.
                    bool framed = target.Frame != null && PrintObjectLooks.IsFramed(style.Parent);
                    var conditions = framed ? target.Conditions.Where(c => !PrintObjectLooks.FramesSubreport(c.Property)).ToList() : target.Conditions;
                    if ((conditions.Count > 0 || target.FormulaField != null) && style.Ancestors(ns + "Textbox").FirstOrDefault() is { } box &&
                        (string?)box.Attribute("Name") is { } name && !name.EndsWith("_NoRows", StringComparison.Ordinal))
                    {
                        if (!Cells.TryGetValue(scope, out var sites)) Cells.Add(scope, sites = []);
                        sites.Add(new(name, box.Element(ns + "Value")?.Value, conditions)
                        {
                            FormulaField = target.FormulaField,
                            RecordNumber = scope == "Report" && target.RecordNumber,
                            Suppressed = target.Suppressed,
                            SuppressedExpression = SuppressRule(token, scope, box)
                        });
                        foreach (var rule in target.Conditions.Where(c => c.Property is "CanGrow" or "KeepTogether"))
                            ApplyRecordFormat(box, rule, (rule.Property == "CanGrow" ? rule.GrowDefault : rule.KeepTogether) ? "True" : "False");
                    }
                    if (target.NeighborKeep is bool neighborKeep && style.Parent is { Name.LocalName: "Textbox" } neighbor)
                        neighbor.SetAttributeValue(PrintObjectFlow.NeighborKeep, neighborKeep ? "True" : "False");
                    if (color.Value == token && target.Foreground == null) color.Remove();
                    else color.Value = color.Value.Replace(token, target.Foreground ?? "#000000", StringComparison.Ordinal);
                    if (target.Look is int look && style.Parent is { Name.LocalName: "Textbox" } looked) Looks.Place(look, looked, style);
                    if (target.Hyperlink is string address && style.Parent is XElement linked && linked.Name.LocalName is "Textbox" or "Rectangle" or "Chart" or "Line")
                        SetHyperlink(linked, address);
                    foreach (var (key, column) in target.Columns)
                    {
                        if (framed && PrintObjectLooks.FramesSubreport(key)) continue;
                        string expr = $"=Fields!{column}.Value";
                        if (key == "Suppress")
                        {
                            if (style.Ancestors(ns + "Textbox").FirstOrDefault() is { } item)
                                SuppressTextbox(item, expr[1..]);
                        }
                        else if (key is "CanGrow" or "KeepTogether" && style.Parent is { Name.LocalName: "Textbox" } flow)
                        {
                            if (key == "CanGrow")
                            {
                                flow.SetAttributeValue(PrintObjectFlow.GrowWhen, expr[1..]);
                                if (flow.Attribute(PrintObjectFlow.KeepWhen) == null)
                                    flow.SetAttributeValue(PrintObjectFlow.KeepWhen, target.KeepTogether ? "True" : "False");
                            }
                            else flow.SetAttributeValue(PrintObjectFlow.KeepWhen, expr[1..]);
                        }
                        else if (key == "DisplayString")
                        {
                            var value = style.Ancestors(ns + "Textbox").FirstOrDefault()?.Element(ns + "Value");
                            if (value != null)
                            {
                                string fallback = ValueExpression(value);
                                value.Value = $"=IIF(Not IsNothing(Fields!{column}.Value), Fields!{column}.Value, {fallback})";
                            }
                        }
                        else if (key == "FontSize" && target.GrowingFont != null) continue;
                        else if (key is "DeltaX" or "DeltaWidth" or "DropShadow" or "BackColor") continue;
                        else if (key == "BorderColor") SetChild("BorderColor", "Default", expr);
                        else if (key.EndsWith("Line", StringComparison.Ordinal)) SetChild("BorderStyle", key[..^4], expr);
                        else SetStyleElement(style, ns, key, expr);
                    }
                    if (target.GrowingFont is { } growing && !target.Conditions.Any(c => c.Property == "FontSize" && c.Check.RecordLayout?.Numbers != null))
                    {
                        string points = target.Columns.TryGetValue("FontSize", out var size)
                            ? $"Fields!{size}.Value" : (growing.Format.FontSize ?? 10).ToString("R", CultureInfo.InvariantCulture);
                        PrintFontSize.Apply(style, growing, points);
                    }
                    if ((target.Columns.ContainsKey("DeltaX") || target.Columns.ContainsKey("DeltaWidth") || !framed && target.Columns.ContainsKey("DropShadow") || target.StaticDropShadow) &&
                        style.Parent is { Name.LocalName: "Textbox" or "Rectangle" or "Image" or "Line" } geomItem)
                    {
                        geometryPrefix ??= "RptStudioGeom" + Guid.NewGuid().ToString("N") + ":";
                        string dxExpr = target.Columns.TryGetValue("DeltaX", out var dxCol) ? $"CStr(Fields!{dxCol}.Value)" : "\"0\"";
                        string dwExpr = target.Columns.TryGetValue("DeltaWidth", out var dwCol) ? $"CStr(Fields!{dwCol}.Value)" : "\"0\"";
                        string shExpr = !framed && target.Columns.TryGetValue("DropShadow", out var shCol)
                            ? $"IIf(Fields!{shCol}.Value, \"1\", \"0\")"
                            : target.StaticDropShadow ? "\"1\"" : "\"0\"";
                        var bm = geomItem.Element(ns + "Bookmark");
                        string origBm = bm == null ? "\"\"" : ValueExpression(bm);
                        geomItem.SetElementValue(ns + "Bookmark", $"=\"{geometryPrefix}\" & {dxExpr} & \",\" & {dwExpr} & \",\" & {shExpr} & \"|\" & {origBm}");
                    }
                    if (target.MaxLines > 0 && !(target.Look is int broken && Looks.LimitsLines(broken)) && style.Parent is { Name.LocalName: "Textbox" } textbox && (string?)textbox.Attribute("Name") is { } limitedName)
                    {
                        if (!lineLimits.TryGetValue(scope, out var limits)) lineLimits.Add(scope, limits = new(StringComparer.Ordinal));
                        limits[limitedName] = target.MaxLines;
                    }
                    // Crystal calculates a hidden field too, so read its place and its value before the style and the value go.
                    var held = style.Parent?.Elements(ns + PrintDivisions.Held).ToArray() ?? [];
                    var site = target.RecordErrorExpression == null && held.Length == 0 ? null : style.Parent is { Name.LocalName: "Textbox" } failing ? failing : null;
                    string? siteValue = target.RecordErrorValue && site?.Element(ns + "Value") is { } own ? ValueExpression(own) : null;
                    if ((hideEmptyCounter || target.Suppressed || target.FormulaField is { Suppressed: true }) &&
                        style.Parent is { Name.LocalName: "Textbox" } hidden)
                    {
                        // Keep an evaluation position even when the report has no rows or a script fails.
                        // The placeholder must contribute no text, decoration or link to the output.
                        hidden.SetElementValue(ns + "Value", " ");
                        if (hideEmptyCounter) SuppressTextbox(hidden, "True");
                        hidden.Element(ns + "Action")?.Remove();
                        style.Remove();
                    }
                    else if (SuppressRule(token, scope, style.Ancestors(ns + "Textbox").FirstOrDefault()) is string hideWhen && style.Ancestors(ns + "Textbox").FirstOrDefault()?.Element(ns + "Value") is { } hiddenValue)
                        hiddenValue.Value = $"=IIF({hideWhen}, Nothing, {ValueExpression(hiddenValue)})";
                    if (site != null)
                    {
                        var values = held.Elements(ns + "Textbox").Elements(ns + "Value").Select(ValueExpression);
                        if (siteValue != null) values = values.Prepend(siteValue);
                        var inputs = values.Select(value => $"IIf(InStr({value}, \"{PrintDivisions.Message}\") > 0, {value}, Nothing)");
                        if (target.RecordErrorExpression is string expression && siteValue == null) inputs = inputs.Prepend(expression);
                        string[] all = [.. inputs];
                        string input = all[0];
                        if (all.Length > 1)
                        {
                            // Each input stands in it a fixed number of times. A tab ends the first message.
                            input = string.Join(" & ", all.Select(i => $"IIf(IsNothing({i}), \"\", {i} & \"\t\")"));
                            input = $"IIf(Len({input}) = 0, Nothing, {input})";
                        }
                        held.Remove();
                        var bookmark = site.Element(ns + "Bookmark");
                        string original = bookmark == null ? "Nothing" : ValueExpression(bookmark);
                        site.SetElementValue(ns + "Bookmark", $"=IIf(IsNothing({input}), {original}, \"{recordErrorPrefix}\" & {input})");
                        // Crystal calculates a placed field before applying its object's Suppress.
                        // Keep faulting rows in the pagination pass so its real bookmark is checked.
                        if (target.RecordErrorSuppressed && !target.Suppressed && target.FormulaField is not { Suppressed: true })
                            SuppressTextbox(site, $"IsNothing({input})");
                        if (site.Element(ns + "Visibility")?.Element(ns + "Hidden") is { } visibility)
                            visibility.Value = $"=IsNothing({input}) And ({visibility.Value.TrimStart('=')})";
                    }
                    changed = true;
                    break;
                }
                void SetChild(string parent, string name, string expression)
                {
                    var group = style.Element(ns + parent);
                    if (group == null) { group = new XElement(ns + parent); style.Add(group); }
                    SetStyleElement(group, ns, name, expression);
                }
            }
            return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
        }

        internal static void ApplyRecordFormat(XElement box, PrintCondition rule, string condition)
        {
            if (rule.Property == "Suppress") { SuppressTextbox(box, condition); return; }
            if (rule.Property is "KeepTogether" or "CanGrow")
            {
                if (rule.Property == "KeepTogether") box.SetAttributeValue(PrintObjectFlow.KeepWhen, condition);
                else
                {
                    box.SetAttributeValue(PrintObjectFlow.GrowWhen, condition);
                    if (box.Attribute(PrintObjectFlow.KeepWhen) == null)
                        box.SetAttributeValue(PrintObjectFlow.KeepWhen, rule.KeepTogether ? "True" : "False");
                }
                return;
            }
            var points = rule.Check.RecordLayout!.Numbers!;
            var size = FormattableString.Invariant($"IIf({condition}, {points[0]:R}, {points[1]:R})");
            if (rule.TextElement is { } element)
            {
                PrintFontSize.ApplyElementSize(box, element, size);
                return;
            }
            XNamespace ns = box.Name.Namespace;
            var style = box.Element(ns + "Style");
            if (style == null) { style = new XElement(ns + "Style"); box.Add(style); }
            PrintFontSize.Apply(style, rule.Object, size);
        }

        private static void SuppressTextbox(XElement box, string condition)
        {
            XNamespace ns = box.Name.Namespace;
            var visibility = box.Element(ns + "Visibility");
            if (visibility == null) { visibility = new XElement(ns + "Visibility"); box.Add(visibility); }
            var old = visibility.Element(ns + "Hidden")?.Value;
            SetStyleElement(visibility, ns, "Hidden", old is null or "false" ? "=" + condition :
                "=(" + old.TrimStart('=') + ") Or (" + condition + ")");
            // The table-cell PDF path may still measure and draw the value of a hidden textbox.
            if (box.Element(ns + "Value") is { } value)
                value.Value = $"=IIF({condition}, Nothing, {ValueExpression(value)})";
        }

        private static string ValueExpression(XElement value) => value.Value.StartsWith('=') ? value.Value[1..] : "\"" + value.Value.Replace("\"", "\"\"") + "\"";

        private static void SetStyleElement(XElement style, XNamespace ns, string name, string value)
        {
            var existing = style.Element(ns + name);
            if (existing != null) existing.Value = value;
            else style.Add(new XElement(ns + name, value));
        }
    }

    private static bool HasObjectFormatting(LayoutObject obj) => PrintTextElements.NeedsFormatting(obj) || obj.AppliedFormatRules.Any() ||
        obj.StoredSuppression != null || obj.LinkFormat?.External == true || obj.SuppressIfDuplicated ||
        PrintDisplayFormats.NeedsFormatting(obj);

    private static IEnumerable<string> EmbeddedFormulas(LayoutObject obj) =>
        obj.TextElements?.Select(PrintTextElements.NamedField).OfType<string>() ?? [];

    private static bool PossibleEmbeddedValue(ReportFormula source) =>
        FormulaDependencies.MayUsePrintState(source.Text) || source.Text.Contains("{@", StringComparison.Ordinal);

    internal static bool HasRules(ReportLayout layout, ReportDefinition? report = null) =>
        layout.Sections.Any(s => s.StoredFormatRules is { Count: > 0 } || s.Objects.Any(o => HasObjectFormatting(o) ||
            (o.CaptionLines != null || o.TextElements is { Count: > 1 }) && PrintObjectLooks.KeepsOneBox(o) ||
            EmbeddedFormulas(o).Any(name => layout.Formulas.TryGetValue(name, out var source) && PossibleEmbeddedValue(source)))) ||
        layout.Subreports.Any(sub => HasRules(sub.Layout)) ||
        report != null && (HasStaticDetailsDropShadow(report) || HasLostRuns(report, PrintTextLines.For(report)));

    private static bool HasLostRuns(ReportDefinition report, PrintTextLines lines) =>
        report.Sections.SelectMany(s => s.Objects).Any(o => o is TextObject text && lines.LosesRuns(text) ||
            o is SubreportObject { Report: { } child } && HasLostRuns(child, lines));

    private static bool HasStaticDetailsDropShadow(ReportDefinition report) =>
        report.Sections.Any(s => s.Type == SectionType.Details && s.Objects.Any(o => o is FieldObject && o.Format.DropShadow)) ||
        report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Any(sub => sub.Report != null && HasStaticDetailsDropShadow(sub.Report));

    internal static Plan? Apply(ReportDefinition report, ReportLayout layout, RuntimeOverrides data,
        IReadOnlyDictionary<DataRow, JsonElement>? originals, PrintClock printClock, IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading = null,
        Dictionary<ReportDefinition, PrintRecordFormulas.Opening>? openings = null)
    {
        if (!HasRules(layout, report)) return null;
        var plan = new Plan();
        long remaining = PrintData.AvailableCells(data);
        var lines = PrintTextLines.For(report);
        foreach (var (definition, scope) in PrintData.Scopes(report, layout, data))
        {
            string prefix = SubreportMessages.Prefix(report, definition);
            var pass = reading?.GetValueOrDefault(scope.Layout);
            // A subreport has values of its own for its parameters. Those that differ from one opening to the next come when it opens.
            var answers = definition == report ? data.Parameters : SubreportAnswers.Known(report, definition, pass?.Source ?? scope.Layout, data.Parameters);
            int warned = plan.Warnings.Count;
            SubreportMessages.Run(prefix, () => Bind(definition, scope.Layout, lines, scope.Tables, answers, originals, printClock, plan, Reserve, prefix, pass,
                openings != null && ReadTimeFormulas.ReadsPerChildInvocation(report, definition) ? open => PrintRecordFormulas.AddOpening(openings, definition, open) : null));
            SubreportMessages.Name(plan.Warnings, warned, prefix);
        }
        plan.MarkPrintConditions();
        return plan.StyleTokens.Count > 0 || plan.HasImageConditions || plan.HasImageLinks || plan.GroupSections.Count > 0 || plan.TextElements.HasObjects || plan.Looks.HasFormulas || plan.Constants.Count > 0 || plan.Warnings.Count > 0 ? plan : null;

        void Reserve(long cells)
        {
            remaining -= cells;
            if (remaining < 0) throw new ArgumentException("Choose fewer rows or conditional rules. Print preview can contain up to two million cells.");
        }
    }

    // One value of these holds for the whole print.
    private static bool IsUniform(FormatRule rule) => rule.Property is "KeepSectionTogether" or "SuppressBlankSection" or "ResetPageNumberAfter" or "PrintAtBottom" or "Underlay";

    // Whether a rule needs only the values of its own record. The others wait for the printed order, a total or a page.
    internal static bool HasRecordInputs(FormulaEngine.Check check) => check.Error == null && !FormulaDependencies.UsesRecord(check) && !FormulaDependencies.UsesPage(check) &&
        !check.References.Any(r => r.After || r.Summary != null || r.Name.StartsWith('#'));

    private static void Bind(ReportDefinition report, ReportLayout layout, PrintTextLines lines, HashSet<DataTable> tables,
        IReadOnlyDictionary<string, object?> parameters, IReadOnlyDictionary<DataRow, JsonElement>? originals,
        PrintClock printClock, Plan plan, Action<long> reserve, string subreport, ReadTimeFormulas? reading, Action<PrintRecordFormulas.Opening>? opening)
    {
        bool mainReport = subreport.Length == 0;
        var childReading = mainReport ? null : reading;
        var asked = reading?.Source ?? layout;
        // The formula engine gets the values of a subreport in the form that its own prompts give them.
        JsonElement? boundAnswers = mainReport ? default(JsonElement) : null;
        JsonElement OwnAnswers() => boundAnswers ??= SubreportAnswers.Bind(report, asked, parameters);
        PrintFormulaCalls? formulaCalls = null;
        PrintFormulaCalls Calls() => formulaCalls ??= new(layout, PrintFormulaCalls.PlacedSources(report), reading?.Columns);
        FormulaEngine.Check IncludingCalls(FormulaEngine.Check check) => Calls().ForFormatting(check);

        var rules = new List<FormulaEngine.Rule>();
        var placedRules = new List<(ReportObject Obj, FormatRule Rule, string Key)>();
        var formatInputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var elementTargets = new List<PrintTextElements.ElementStyle>();
        var elementRules = new Dictionary<string, PrintTextElements.ElementStyle>();
        var displayFields = new Dictionary<ReportObject, PrintDisplayTarget>();
        var keepTogether = new Dictionary<ReportObject, bool>();
        var vertical = new Dictionary<ReportObject, string?>();
        var groupInputs = new Dictionary<string, PrintGroupSelection.PrintedInputs>();
        var sectionTargets = new List<(int FileIndex, Section Section, FormatRule Rule, string Key)>();
        var ruleSites = new Dictionary<string, (Section Section, string Name, FormatRule Rule)>();
        var rendererSuppression = new HashSet<string>();
        var staticDetailsShadows = new List<ReportObject>();
        var staticRules = new HashSet<string>();
        var waiting = new HashSet<string>();
        var counterSuppressions = new HashSet<string>();

        // An embedded named formula is a print placement in its own right, even with no font rules.
        // Read-time formulas retain the converter's normal typed dataset column.
        var namedFields = layout.Sections.SelectMany(s => s.Objects).SelectMany(EmbeddedFormulas).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(name => reading?.Columns.ContainsKey("@" + name) != true && layout.Formulas.TryGetValue(name, out var source) &&
                PossibleEmbeddedValue(source) && PrintFormulaCalls.MayUsePrintState(report, layout, source.Text)).ToArray();
        var namedChecks = FormulaEngine.CheckFormulas(namedFields.Select(name => layout.Formulas[name]).ToArray(), functions: layout.Functions);
        var printedValues = new Dictionary<string, FormulaEngine.Check>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < namedFields.Length; i++)
        {
            var check = Calls().ForValue(namedChecks[i]);
            if (check.Error != null || check.Identifiers.Any(id => id is "whilereadingrecords" or "beforereadingrecords") ||
                check.References.Any(r => r.Summary != null) || !mainReport && FormulaDependencies.UsesPage(check)) continue;
            if (check.Variables.Count > 0 || check.Identifiers.Contains("whileprintingrecords") || FormulaDependencies.UsesRecord(check) || FormulaDependencies.UsesPage(check))
                printedValues.Add(namedFields[i], namedChecks[i]);
        }
        plan.TextElements.KeepWhole(report, layout, lines, printedValues.ContainsKey);

        foreach (var layoutSection in layout.Sections)
        {
            int fileIndex = layoutSection.FileIndex;
            if (fileIndex < 0 || fileIndex >= report.Sections.Count) continue;
            var sectionRules = layoutSection.StoredFormatRules?.Where(r => r.Property is
                "SectionBackColor" or "SectionSuppress" or "NewPageBefore" or "NewPageAfter" or
                "KeepSectionTogether" or "SuppressBlankSection" or "ResetPageNumberAfter" or "PrintAtBottom" or "Underlay").ToArray() ?? [];
            var constants = FoldSectionClocks(report, fileIndex, sectionRules, layout, printClock);
            var section = report.Sections[fileIndex];
            foreach (var rule in sectionRules)
            {
                if (constants?.Contains(rule.Property) == true) continue;
                string key = "sec_" + rules.Count.ToString(CultureInfo.InvariantCulture);
                var source = rule.Expression;
                if (rule.Property is "SectionBackColor" or "SectionSuppress" or "NewPageBefore" or "NewPageAfter" &&
                    section.Type is SectionType.Details or SectionType.GroupHeader or SectionType.GroupFooter &&
                    PrintGroupSelection.GroupInputs(source, layout.Formulas, layout.Functions) is { } neighbors)
                    groupInputs.Add(key, neighbors);
                rules.Add(new(key, source));
                ruleSites.Add(key, (section, layoutSection.Name, rule));
                // The converter already prints ordinary Crystal suppression. Evaluate it for
                // native diagnostics without replacing a summary or page-dependent expression.
                // It gets such an expression of a Basic condition in Crystal syntax (PrintScripts).
                if (rule.Property == "SectionSuppress" && !source.DefaultValuesForNulls &&
                    (!source.Basic || !layout.BasicConditions.Contains(section.SuppressFormula ?? "") && (!mainReport && ReadsParameter(source) ||
                        PrintGroupSelection.Dependencies(source, layout.Formulas, layout.Functions).Any(PrintScripts.NeedsOtherRecords))) &&
                    !groupInputs.ContainsKey(key) && !PrintScripts.UsesReportClock(source, layout))
                    rendererSuppression.Add(key);
                sectionTargets.Add((fileIndex, section, rule, key));
            }
            bool hasFlow = layoutSection.Objects.Any(o => o.StoredFormatRules?.Any(r => r.Property is "CanGrow" or "KeepTogether") == true);
            bool hasStaticShadow = section.Type == SectionType.Details && section.Objects.Any(o => o is FieldObject && o.Format.DropShadow);
            var lostRuns = section.Objects.OfType<TextObject>().Where(lines.LosesRuns).ToHashSet();
            foreach (var layoutObj in layoutSection.Objects.Where(o => hasFlow || hasStaticShadow || lostRuns.Count > 0 || HasObjectFormatting(o) || EmbeddedFormulas(o).Any(printedValues.ContainsKey)))
            {
                var matches = section.Objects.Where(o => o.Name == layoutObj.Name && o.Bounds == layoutObj.Bounds).Take(2).ToArray();
                if (matches.Length != 1) continue;
                var modelObj = matches[0];
                if (section.Type == SectionType.Details && modelObj is FieldObject && modelObj.Format.DropShadow)
                    staticDetailsShadows.Add(modelObj);
                vertical[modelObj] = layoutObj.Look?.VerticalAlignment;
                if (PrintDisplayFormats.TargetFor(layoutObj) is { } displayTarget)
                    displayFields.Add(modelObj, displayTarget);
                if (modelObj is TextObject source && (lostRuns.Contains(source) ? layoutObj.LostElements : layoutObj.PrintedElements) is { } elements &&
                    (PrintTextElements.NeedsFormatting(layoutObj) || lostRuns.Contains(source) || EmbeddedFormulas(layoutObj).Any(printedValues.ContainsKey)))
                {
                    foreach (var style in plan.TextElements.Add(layout, layoutObj, elements, lines, source))
                    {
                        if (PrintTextElements.NamedField(style.Element) is { } name && printedValues.TryGetValue(name, out var check))
                        {
                            style.AtPrint = true;
                            style.PrintedName = name;
                            plan.AddPrintCondition(modelObj, new(PrintTextElements.PrintedValue, layout.Formulas[name], check, "@" + name, fileIndex, modelObj) { TextElement = style });
                        }
                        // The value itself needs the qualified column even when
                        // the run's style is static or reads only the page number.
                        if (style.Element.IsField && style.Element.Text.Length > 2)
                            formatInputs.Add(style.Element.Text[1..^1]);
                        if (style.Element.FontRules.Count == 0) continue;
                        elementTargets.Add(style);
                        foreach (var rule in style.Element.FontRules)
                        {
                            string key = "run_" + rules.Count.ToString(CultureInfo.InvariantCulture);
                            rules.Add(new(key, rule.Expression, style.Element.Text[1..^1]));
                            ruleSites.Add(key, (section, modelObj.Name + " " + style.Element.Text, rule));
                            style.Keys.Add(key, rule.Property);
                            placedRules.Add((modelObj, rule, key));
                            elementRules.Add(key, style);
                        }
                    }
                }
                if (layoutObj.StoredFormatRules?.Any(rule => rule.Property is "CanGrow" or "KeepTogether") == true)
                    keepTogether[modelObj] = layoutObj.KeepObjectTogether;
                else if (hasFlow && modelObj.Format.CanGrow && modelObj is FieldObject or TextObject)
                    plan.NeighborKeeps[modelObj] = layoutObj.KeepObjectTogether;
                if (layoutObj.LinkFormat is { External: true } link) plan.Links[modelObj] = new(link);
                IEnumerable<FormatRule> objectRules = layoutObj.AppliedFormatRules;
                if (layoutObj.StoredSuppression is { } suppression)
                    objectRules = objectRules.Append(new FormatRule("", "Suppress", "Suppress", suppression.Text, suppression.Basic ? "Basic" : "Crystal")
                        { DefaultValuesForNulls = suppression.DefaultValuesForNulls });
                bool duplicateField = section.Type == SectionType.Details && modelObj is FieldObject { SummaryFunction: null } &&
                    layoutObj.Binding is { Length: > 0 } field && (layout.DatabaseFields.Contains(field, StringComparer.OrdinalIgnoreCase) ||
                    field.StartsWith('@') && layout.Formulas.ContainsKey(field[1..]) ||
                    field.StartsWith('?') && report.Fields.OfType<ParameterField>().Any(p => !p.AllowMultipleValues &&
                        p.Name.TrimStart('?').Equals(field[1..], StringComparison.OrdinalIgnoreCase)));
                bool staticDuplicate = duplicateField && layoutObj.SuppressIfDuplicated && !objectRules.Any(rule => rule.Property == "SuppressDuplicate");
                if (staticDuplicate)
                    objectRules = objectRules.Append(new FormatRule("", "SuppressDuplicate", "Suppress if duplicated", "DefaultAttribute", "Crystal"));
                var objectRuleList = objectRules.ToList();
                var presentProps = objectRuleList.Select(r => r.Property).ToHashSet(StringComparer.Ordinal);
                foreach (var rule in objectRuleList)
                {
                    if (rule.Property == "ToolTip" || rule.Property == "Hyperlink" && !plan.Links.ContainsKey(modelObj)) continue;
                    if (rule.Property == "SuppressDuplicate" && !duplicateField ||
                        !PrintDisplayFormats.SupportsProperty(layoutObj, rule.Property)) continue;
                    string key = "obj_" + rules.Count.ToString(CultureInfo.InvariantCulture);
                    if (mainReport && layoutObj.RecordNumberIndex != null && rule.Property == "Suppress")
                        counterSuppressions.Add(key);
                    if (staticDuplicate && rule.Property == "SuppressDuplicate") staticRules.Add(key);
                    rules.Add(new(key, rule.Expression, layoutObj.Binding));
                    placedRules.Add((modelObj, rule, key));
                    ruleSites.Add(key, (section, modelObj.Name, rule));
                }
                foreach (var extra in PrintDisplayFormats.ExtraRules(layoutObj))
                {
                    if (!presentProps.Add(extra.Property)) continue;
                    var extraRule = new FormatRule("", extra.Property, extra.Label, extra.Formula.Text, extra.Formula.Basic ? "Basic" : "Crystal")
                        { DefaultValuesForNulls = extra.Formula.DefaultValuesForNulls };
                    string extraKey = "obj_" + rules.Count.ToString(CultureInfo.InvariantCulture);
                    if (extra.Static) staticRules.Add(extraKey);
                    rules.Add(new(extraKey, extra.Formula, layoutObj.Binding));
                    placedRules.Add((modelObj, extraRule, extraKey));
                    ruleSites.Add(extraKey, (section, modelObj.Name, extraRule));
                }
            }
        }
        // The formula engine decides a suppression that the report engine compares, divides or cuts text for differently.
        // One that it cannot evaluate on some row, such as one that reads a summary, stays with the report engine.
        var suppressions = rules.Where(r => rendererSuppression.Contains(r.Id) && PrintScripts.MayNeedOperations(r.Formula)).ToArray();
        var writtenSuppression = suppressions.Zip(FormulaEngine.CheckFormulas(suppressions.Select(r => r.Formula).ToArray(), layout.Inputs?.Types, layout.Functions))
            .Where(p => PrintScripts.NeedsTextRule(p.Second) || ReportEngineFormulas.Lacks(p.First.Formula) ||
                ReportEngineFormulas.CalculatesWithDates(p.First.Formula, layout.Inputs)).Select(p => p.First.Id).ToHashSet();
        bool ReadsParameter(ReportFormula formula) => childReading?.WaitsForOpening(formula, layout) == true ||
            PrintGroupSelection.Dependencies(formula, layout.Formulas, layout.Functions).Any(check => check.References.Any(input => input.Name.StartsWith('?')));
        var comparedSuppression = suppressions.Where(r => writtenSuppression.Contains(r.Id) && (mainReport || !ReadsParameter(r.Formula)))
            .Select(r => r.Id).ToHashSet();
        // A printed field's condition sees the report or shared variables at that placement.
        // A database-row pass cannot see the child instances or the preceding printed fields.
        var byKey = rules.ToDictionary(r => r.Id);
        var fieldRules = placedRules.Where(t => t.Obj is FieldObject && byKey[t.Key].Current is { Length: > 1 } field && field[0] == '@' &&
            (t.Rule.Property is "DisplayString" or "Suppress" || PrintDisplayFormats.IsFormatProperty(t.Rule.Property) || t.Rule.Formula.Contains("currentfieldvalue", StringComparison.OrdinalIgnoreCase)) &&
            layout.Formulas.TryGetValue(field[1..], out var source) && PrintFormulaCalls.MayUsePrintState(report, layout, source.Text))
            .ToLookup(t => byKey[t.Key].Current![1..], StringComparer.OrdinalIgnoreCase);
        var calculated = fieldRules.Select(group => group.Key).ToArray();
        // A field that only names an unplaced writer, as bare {@HiddenUpdate} does, writes through that call. SP40
        // runs it also when the field is hidden, so its Suppress rule waits for the print event too.
        var fieldChecks = FormulaEngine.CheckFormulas(calculated.Select(name => layout.Formulas[name]).ToArray(), functions: layout.Functions)
            .Select(IncludingCalls).ToArray();
        var printedFieldRules = calculated.Where((_, i) => !fieldChecks[i].Identifiers.Contains("whilereadingrecords") &&
            (fieldChecks[i].Variables.Count > 0 || fieldChecks[i].Identifiers.Contains("whileprintingrecords") ||
             fieldChecks[i].Identifiers.Contains("beforereadingrecords") || FormulaDependencies.UsesRecord(fieldChecks[i]) || mainReport && FormulaDependencies.UsesPage(fieldChecks[i])))
            .SelectMany(name => fieldRules[name].Select(t => t.Key)).ToHashSet();
        printedFieldRules.UnionWith(elementRules.Where(pair => pair.Value.PrintedName != null &&
            byKey[pair.Key].Formula.Text.Contains("currentfieldvalue", StringComparison.OrdinalIgnoreCase)).Select(pair => pair.Key));
        PrintDisplayTarget? MatchDisplayFormat(ReportObject obj, FormatRule rule) =>
            PrintDisplayFormats.MatchRule(displayFields.GetValueOrDefault(obj), rule.Property);
        var displayFormatFields = placedRules.Where(t =>
            PrintDisplayFormats.IsFormatProperty(t.Rule.Property) && MatchDisplayFormat(t.Obj, t.Rule) != null)
            .Select(t => t.Obj).ToHashSet();
        var possible = placedRules.Where(t => (t.Obj is FieldObject or TextObject || t.Obj is SubreportObject && PrintObjectLooks.FramesSubreport(t.Rule.Property) ||
            t.Obj is ImageObject && (t.Rule.Property is "Suppress" or "Hyperlink" || PrintObjectLooks.FramesPicture(t.Rule.Property))) && (t.Rule.Property == "SuppressDuplicate" || MatchDisplayFormat(t.Obj, t.Rule) != null ||
            printedFieldRules.Contains(t.Key) || childReading != null || (t.Rule.Property == "Suppress" ? PrintFormulaCalls.MayUsePrintState(report, layout, t.Rule.Formula) : FormulaDependencies.MayUsePrintState(t.Rule.Formula)))).ToArray();
        var checks = FormulaEngine.CheckFormulas(possible.Select(t => byKey[t.Key].Formula).ToArray(), functions: layout.Functions);
        var initialDropShadow = possible.Select(t => t.Obj).Distinct().ToDictionary(o => o, o => o.Format.DropShadow);
        var deferred = new HashSet<string>();
        for (int i = 0; i < possible.Length; i++)
        {
            var check = possible[i].Rule.Property == "Suppress" && checks[i].References.Any(r => r.Name.StartsWith('@'))
                ? IncludingCalls(checks[i]) : checks[i];
            var displayFormat = MatchDisplayFormat(possible[i].Obj, possible[i].Rule);
            if (possible[i].Rule.Property != "SuppressDuplicate" && displayFormat == null && !printedFieldRules.Contains(possible[i].Key) && check.Variables.Count == 0 &&
                !check.References.Any(r => r.After) && !FormulaDependencies.UsesRecord(check) && !(mainReport && FormulaDependencies.UsesPage(check)) &&
                childReading?.ReadsStoredValue(check, byKey[possible[i].Key].Current) != true) continue;
            var (obj, rule, key) = possible[i];
            var script = byKey[key];
            var element = elementRules.GetValueOrDefault(key);
            if (element != null) element.AtPrint = true;
            plan.AddPrintCondition(obj, new(rule.Property, script.Formula, checks[i], script.Current, report.Sections.FindIndex(section => section.Objects.Contains(obj)), obj, plan.Links.GetValueOrDefault(obj)?.Format)
                { TextElement = element, DisplayFormat = displayFormat, GrowDefault = obj.Format.CanGrow, DuplicateDefault = obj.Format.SuppressIfDuplicated, DropShadowDefault = initialDropShadow[obj], UsesPrintedField = printedFieldRules.Contains(key), KeepTogether = keepTogether.GetValueOrDefault(obj), Static = staticRules.Contains(key) });
            if (rule.Property == "SuppressDuplicate") obj.Format = obj.Format with { SuppressIfDuplicated = false };
            deferred.Add(key);
            if (check.Error != null) continue;
            formatInputs.UnionWith(check.References.Select(reference => reference.Name));
            if (script.Current != null && (rule.Property == "SuppressDuplicate" || check.Identifiers.Contains("currentfieldvalue")))
                formatInputs.Add(script.Current);
        }
        PlacedFieldBindings.RegisterFormatInputs(report, formatInputs, tables, reserve);

        void MarkStaticDetailsShadows()
        {
            foreach (var obj in staticDetailsShadows)
            {
                if (!obj.Format.DropShadow) continue;
                obj.Format = obj.Format with { DropShadow = false };
                plan.Target(obj).StaticDropShadow = true;
            }
        }
        rules.RemoveAll(r => deferred.Contains(r.Id));
        var objectTargets = placedRules.Where(t => !deferred.Contains(t.Key) && !elementRules.ContainsKey(t.Key)).ToList();
        elementTargets.RemoveAll(e => e.Keys.Keys.All(deferred.Contains));
        if (rules.Count == 0) { MarkStaticDetailsShadows(); return; }
        Dictionary<string, FormulaEngine.Answer> WithoutRecord(List<FormulaEngine.Rule> conditions)
        {
            var raw = mainReport ? JsonSerializer.SerializeToElement(parameters.ToDictionary(p => "?" + p.Key, p => p.Value)) : OwnAnswers();
            var values = mainReport ? layout.Inputs?.Bind(raw) ?? raw : raw;
            return FormulaEngine.EvaluateRows([values], layout.Formulas, conditions, printClock, false,
                layout.Parameters.Select(p => p.Name).ToArray(), layout.Functions, selections: layout.Selections, inputs: layout.Inputs)[0];
        }
        bool IsBoolean(string name) => report.Fields.Any(f =>
            f is DatabaseField { DataType: "Boolean" } column && name.Equals(column.TableName.Length == 0 ? column.ColumnName : column.TableName + "." + column.ColumnName, StringComparison.OrdinalIgnoreCase) ||
            f is FormulaField { ResultType: "Boolean" } && name.Equals("@" + f.Name.TrimStart('@'), StringComparison.OrdinalIgnoreCase));
        if (!tables.Any(t => t.Rows.Count > 0))
        {
            // Report and page headers may still print on an empty dataset. Apply expressions
            // that resolve without a record, keeping native defaults for unresolved fields.
            var answers = WithoutRecord(rules);
            foreach (var element in elementTargets) element.EmptySpan = element.OpenSpan(answers);
            foreach (var (obj, rule, key) in objectTargets)
            {
                if (!answers.TryGetValue(key, out var answer) || answer.Default || answer.Error != null) continue;
                if (rule.Property == "FontStyle")
                {
                    if (FormulaEngine.TryDecodeFontStyle(answer, out var bold, out var italic, out _))
                        obj.Format = obj.Format with { Bold = bold ?? obj.Format.Bold, Italic = italic ?? obj.Format.Italic };
                    continue;
                }
                string? value;
                try { value = FormatResult.Value(rule.Property, answer); }
                catch (ArgumentException) { continue; }
                if (value == null) continue;
                switch (rule.Property)
                {
                    case "Hyperlink":
                        var link = plan.Links[obj];
                        plan.Links[obj] = link with { Format = link.Format with { Target = value } };
                        break;
                    case "CanGrow": obj.Format = obj.Format with { CanGrow = value == "true" }; break;
                    case "Suppress": obj.SuppressOverride = value == "true"; break;
                    case "FontSize": obj.Format = obj.Format with { FontSize = double.Parse(value, CultureInfo.InvariantCulture) }; break;
                    case "FontName": obj.Format = obj.Format with { FontName = value }; break;
                    case "Underline": obj.Format = obj.Format with { Underline = value == "true" }; break;
                    case "FontColor": obj.Format = obj.Format with { ForeColor = value }; break;
                    case "BackColor": obj.Format = obj.Format with { BackColor = value }; break;
                    case "BorderColor": obj.Format = obj.Format with { BorderColor = value }; break;
                    case "VerticalAlignment": plan.Looks.SetVertical(obj, value); break;
                    case "LeftLine": obj.Format = obj.Format with { BorderLeft = PrintObjectLooks.Code(value) }; break;
                    case "RightLine": obj.Format = obj.Format with { BorderRight = PrintObjectLooks.Code(value) }; break;
                    case "TopLine": obj.Format = obj.Format with { BorderTop = PrintObjectLooks.Code(value) }; break;
                    case "BottomLine": obj.Format = obj.Format with { BorderBottom = PrintObjectLooks.Code(value) }; break;
                    case "DropShadow": obj.Format = obj.Format with { DropShadow = value == "true" }; break;
                }
            }
            // The report engine writes Nothing for a field without a record, and cannot take that for a Boolean: a subreport would stop the
            // print. A comparison with Nothing it can take.
            if (!mainReport)
                foreach (var (fileIndex, _, rule, _) in sectionTargets.Where(t => t.Rule.Property == "SectionBackColor" && !t.Rule.Expression.Basic))
                    if (report.Sections[fileIndex] is { BackColorFormula: { } color } band)
                        ReplaceSection(report, fileIndex, band.Suppress, band.SuppressFormula, FormulaCalls.Replace(color, false, _ => null, field => IsBoolean(field[1..^1]) ? $"({field} = True)" : null));
            foreach (var (fileIndex, section, rule, key) in sectionTargets)
            {
                if (rule.Property != "SectionSuppress" ||
                    section.Type is not (SectionType.PageHeader or SectionType.PageFooter) ||
                    section.HeightTwips <= 0 || rendererSuppression.Contains(key))
                    continue;
                if (string.IsNullOrWhiteSpace(rule.Formula) ||
                    NativeFormula.IsCommentsOnly(rule.Formula.ReplaceLineEndings("\n"), basic: rule.Expression.Basic))
                    continue;
                if (!PrintGroupSelection.Dependencies(rule.Expression, layout.Formulas, layout.Functions).Any(FormulaDependencies.UsesPage))
                    continue;
                if (answers.TryGetValue(key, out var answer) && answer.NativeError)
                    continue;
                string warning = $"{ruleSites[key].Name} suppress condition was skipped. Print preview could not evaluate the formula.";
                if (!plan.Warnings.Contains(warning)) plan.Warnings.Add(warning);
                ReplaceSection(report, fileIndex, section.Suppress, null, section.BackColorFormula);
            }
            MarkStaticDetailsShadows();
            return;
        }

        var sourceColumns = tables.ToDictionary(t => t, t => t.Columns.Cast<DataColumn>()
            .Where(c => c.DataType != typeof(byte[])).Select(c => c.ColumnName).ToArray());
        var pictureFields = layout.Sections.SelectMany(s => s.Objects)
            .Where(o => o.Kind == "BLOB field" && o.Binding != null)
            .SelectMany(o => new[] { o.Binding!, o.Binding![(o.Binding!.LastIndexOf('.') + 1)..] })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var declaredParameters = layout.Parameters.Select(p => p.Name).ToArray();
        var used = report.Fields.Select(f => f.Name.TrimStart('@', '?', '#')).Concat(sourceColumns.Values.SelectMany(names => names))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        long rowCount = tables.Sum(t => (long)t.Rows.Count);
        int next = 0;

        string AddColumn(string type, object defaultValue)
        {
            reserve(rowCount);
            string name;
            do { name = "RptStudioFormatValue" + (++next).ToString(CultureInfo.InvariantCulture); } while (!used.Add(name));
            Type dataType = type switch { "Boolean" => typeof(bool), "Double" => typeof(double), _ => typeof(string) };
            foreach (var table in tables)
                table.Columns.Add(new DataColumn(name, dataType) { DefaultValue = defaultValue });
            report.Fields.Add(new DatabaseField { Name = name, ColumnName = name, DataType = type });
            return name;
        }

        // A record of the data can leave out a column that has no value there.
        HashSet<string>? present = null;
        bool HasColumns(FormulaEngine.Check[] reached)
        {
            if (present == null)
            {
                foreach (var table in tables)
                foreach (var names in originals == null ? [sourceColumns[table]] : table.Rows.Cast<DataRow>().Select(row => Supplied(table, row)))
                    if (present == null) present = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    else present.IntersectWith(names);
                present ??= [];
                if (reading != null) present.UnionWith(reading.Columns.Values);
            }
            return reached.SelectMany(c => c.References).All(r => r.Name[0] is '?' or '@' || present.Contains(r.Name) || present.Contains(r.Name[(r.Name.LastIndexOf('.') + 1)..]));

            IEnumerable<string> Supplied(DataTable table, DataRow row) => originals!.TryGetValue(row, out var sparse) ? sparse.EnumerateObject().Select(f => f.Name) : sourceColumns[table];
        }

        // A rule of a subreport can read a parameter, or a value that is calculated while the records are read. Both are known when the
        // subreport opens, and can differ from one opening to the next. Its columns get their values then.
        var late = new List<FormulaEngine.Rule>();
        var failing = new HashSet<string>();
        if (opening != null)
        {
            var candidates = rules.Where(rule => !groupInputs.ContainsKey(rule.Id)).Select(rule => (Rule: rule, Reached: Reached(rule)))
                .Where(c => c.Reached.Any(check => check.References.Any(r => r.Name.StartsWith('?') || reading?.IsColumn(r.Name) == true))).ToArray();
            foreach (var (rule, reached) in candidates.Where(c => c.Reached.All(HasRecordInputs)))
            {
                bool fails = CanFail(reached);
                // The report engine has the parameter's value for these. It has no error for them, and it compares text in its own way.
                if (rendererSuppression.Contains(rule.Id) && !fails && !writtenSuppression.Contains(rule.Id)) continue;
                // One value of a uniform rule holds for the whole print, so it must be known before. Without a column that the rule reads, the
                // formula engine has no value for it, and the report engine keeps its own rule for a new page.
                if (ruleSites[rule.Id].Rule is var site && (IsUniform(site) || site.Property is "NewPageBefore" or "NewPageAfter" && !HasColumns(reached)))
                {
                    if (reached.All(check => check.References.All(r => r.Name.StartsWith('?') ? parameters.ContainsKey(r.Name[1..]) : reading?.IsColumn(r.Name) != true))) continue;
                    waiting.Add(rule.Id);
                    continue;
                }
                late.Add(rule);
                if (fails) failing.Add(rule.Id);
            }
            // All rules of a part of a text are in one column.
            var ids = late.Select(r => r.Id).ToHashSet();
            var shared = elementTargets.Where(e => e.Keys.Keys.Any(ids.Contains)).SelectMany(e => e.Keys.Keys).ToHashSet();
            foreach (var rule in rules.Where(r => shared.Contains(r.Id) && !ids.Contains(r.Id)))
            {
                late.Add(rule);
                if (CanFail(Reached(rule))) failing.Add(rule.Id);
            }
            ids.UnionWith(shared);
            rules.RemoveAll(r => ids.Contains(r.Id) || waiting.Contains(r.Id));
        }

        static bool CanFail(FormulaEngine.Check[] reached) => reached.Any(c => c.ZeroDivisor || c.ComputedPosition || c.ArrayOperation || c.Calls.Count > 0);

        // The formulas that a rule needs, also through the value of its own field.
        FormulaEngine.Check[] Reached(FormulaEngine.Rule rule)
        {
            var own = PrintGroupSelection.Dependencies(rule.Formula, layout.Formulas, layout.Functions).ToArray();
            return rule.Current is { Length: > 1 } field && own.Any(c => c.Identifiers.Contains("currentfieldvalue"))
                ? [.. own, .. PrintGroupSelection.Dependencies(new("{" + field + "}"), layout.Formulas, layout.Functions)] : own;
        }

        // The renderer measures a numeric point size for any placement that can grow on any row.
        var conditionalGrowth = objectTargets.Where(t => t.Rule.Property == "CanGrow").Select(t => t.Obj).ToHashSet();
        bool MeasuresFont(ReportObject obj) => obj.Format.CanGrow || conditionalGrowth.Contains(obj);

        // Allocate synthetic columns up front.
        foreach (var element in elementTargets) element.Column = AddColumn("String", element.OpenSpan());
        var objectColumns = new List<(ReportObject Obj, FormatRule Rule, string Key, string Primary, string? Secondary)>();
        foreach (var (obj, rule, key) in objectTargets)
        {
            if (rule.Property == "FontColor")
                objectColumns.Add((obj, rule, key, AddColumn("String", obj.Format.ForeColor ?? "#000000"), null));
            else if (rule.Property == "BackColor")
                objectColumns.Add((obj, rule, key, AddColumn("String", obj.Format.BackColor ?? "Transparent"), null));
            else if (rule.Property == "FontSize" && MeasuresFont(obj))
                objectColumns.Add((obj, rule, key, AddColumn("Double", obj.Format.FontSize ?? 10), null));
            else if (rule.Property == "FontStyle")
                objectColumns.Add((obj, rule, key,
                    AddColumn("String", obj.Format.Bold ? "Bold" : "Normal"),
                    AddColumn("String", obj.Format.Italic ? "Italic" : "Normal")));
            else if (rule.Property is "CanGrow" or "KeepTogether")
                objectColumns.Add((obj, rule, key, AddColumn("Boolean", rule.Property == "CanGrow" ? obj.Format.CanGrow : keepTogether[obj]), null));
            // A print-time DeltaX or DeltaWidth may have cleared the static shadow. DefaultAttribute rows still use it.
            else if (rule.Property is "DropShadow" or "TightHorizontal" or "CloseAtPageBreak")
                objectColumns.Add((obj, rule, key, AddColumn("Boolean", rule.Property == "DropShadow" && initialDropShadow.GetValueOrDefault(obj, obj.Format.DropShadow)), null));
            else if (rule.Property is "DeltaX" or "DeltaWidth")
                objectColumns.Add((obj, rule, key, AddColumn("Int32", 0), null));
            else if (rule.Property == "Suppress")
                objectColumns.Add((obj, rule, key, AddColumn("Boolean", obj.SuppressOverride == true), null));
            else
            {
                object fallback = rule.Property switch
                {
                    "FontSize" => FontPoints(obj.Format, obj.Format.FontSize ?? 10),
                    "FontName" => obj.Format.FontName ?? "Arial",
                    "Underline" => obj.Format.Underline ? "Underline" : "None",
                    "Strikeout" => "None",
                    "Alignment" => obj.Format.HAlign == HorizontalAlignment.Default ? "General" : obj.Format.HAlign.ToString(),
                    "VerticalAlignment" => vertical.GetValueOrDefault(obj) ?? "Top",
                    "Hyperlink" => (object?)plan.Links[obj].Format.Address(plan.Links[obj].Format.Target) ?? DBNull.Value,
                    "BorderColor" => obj.Format.BorderColor ?? "#000000",
                    "LeftLine" => Line(obj.Format.BorderLeft),
                    "RightLine" => Line(obj.Format.BorderRight),
                    "TopLine" => Line(obj.Format.BorderTop),
                    "BottomLine" => Line(obj.Format.BorderBottom),
                    _ => DBNull.Value
                };
                objectColumns.Add((obj, rule, key, AddColumn("String", fallback), null));
            }
        }

        var sectionColumns = new List<(int FileIndex, Section Section, FormatRule Rule, string Key, string Column)>();
        foreach (var (fileIndex, section, rule, key) in sectionTargets)
        {
            string col = rule.Property switch
            {
                "SectionBackColor" => AddColumn("String", section.BackColor ?? "Transparent"),
                "NewPageBefore" => AddColumn("Boolean", section.NewPageBefore),
                "NewPageAfter" => AddColumn("Boolean", section.NewPageAfter),
                "KeepSectionTogether" => AddColumn("Boolean", section.KeepTogether),
                "SuppressBlankSection" => AddColumn("Boolean", section.SuppressBlank),
                "ResetPageNumberAfter" => AddColumn("Boolean", section.ResetPageNumber),
                "PrintAtBottom" => AddColumn("Boolean", section.PrintAtBottomOfPage),
                "Underlay" => AddColumn("Boolean", section.Underlay),
                _ => AddColumn("Boolean", section.Suppress)
            };
            sectionColumns.Add((fileIndex, section, rule, key, col));
            if (groupInputs.TryGetValue(key, out var neighbors))
            {
                if (!plan.GroupSections.TryGetValue(layout, out var formats)) plan.GroupSections.Add(layout, formats = new(layout));
                int level = section.Type == SectionType.Details ? report.Groups.Count - 1 : section.GroupLevel;
                formats.Add(level, rule.Property, new(col, byKey[key].Formula), neighbors);
            }
        }
        rules.RemoveAll(rule => groupInputs.ContainsKey(rule.Id));

        // The report engine keeps the value of a suppression that the formula engine cannot give.
        var given = late.Where(r => rendererSuppression.Contains(r.Id)).ToDictionary(r => r.Id, _ => AddColumn("Boolean", false));
        // The two engines compare with a parameter without an answer in different ways. The report engine decides, as in a report on its own.
        // A parameter that the rule asks HasValue about has its value here.
        var comparedParameters = late.Where(r => given.ContainsKey(r.Id)).ToDictionary(r => r.Id, r =>
        {
            if (writtenSuppression.Contains(r.Id)) return [];
            string[] reached = [.. Reached(r).SelectMany(c => c.References).Select(input => input.Name).Distinct(StringComparer.OrdinalIgnoreCase)];
            var asks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var formula in reached.Where(name => name.StartsWith('@')).Select(name => layout.Formulas.GetValueOrDefault(name[1..])).OfType<ReportFormula>().Append(r.Formula))
                FormulaCalls.Replace(formula.Text, formula.Basic, call =>
                {
                    if (call.Name.Equals("HasValue", StringComparison.OrdinalIgnoreCase) && call.Arguments is [var argument] && FormulaCalls.Field(argument) is ['?', .. var name]) asks.Add(name);
                    return null;
                });
            return reached.Where(name => name.StartsWith('?') && !asks.Contains(name[1..])).ToArray();
        });
        // An error counts where the band of the rule prints. An object that prints there carries it, so the layout stays as it is.
        var lateErrors = new Dictionary<Section, string>();
        foreach (var section in failing.Select(key => ruleSites[key].Section).Distinct())
        {
            var carrier = plan.ErrorCarrier(section);
            // A band without objects prints only its color, and an object of ours would change that.
            if (section.Objects.Count == 0) continue;
            string column = AddColumn("String", DBNull.Value);
            lateErrors.Add(section, column);
            if (carrier != null) plan.CarryError(carrier, column);
            else
            {
                // The fields of a band set the columns of the page. One of the whole width leaves them as they are.
                int width = Math.Max(1, report.Page.WidthTwips - report.Page.LeftMarginTwips - report.Page.RightMarginTwips);
                var marker = new FieldObject { Name = column, FieldName = column, Bounds = new(0, 0, width, 1), SuppressOverride = true };
                section.Objects.Add(marker);
                plan.MarkRecordError(marker, column);
            }
        }

        var errorColumns = new Dictionary<Section, string>();
        void NoteError(DataRow row, int number, string key, FormulaEngine.Answer answer)
        {
            if (!answer.NativeError || answer.Error == null) return;
            var (section, name, rule) = ruleSites[key];
            if (rule.Property == "SectionSuppress") rendererSuppression.Remove(key);
            if (!errorColumns.TryGetValue(section, out var column))
            {
                column = AddColumn("String", DBNull.Value);
                errorColumns.Add(section, column);
                // The rule runs if its band prints, including a hidden object's formatting.
                // The marker follows the band's row, parent link, group and page selection.
                var marker = new FieldObject { Name = column, FieldName = column, Bounds = new(0, 0, 1, 1), SuppressOverride = true };
                section.Objects.Add(marker);
                plan.MarkRecordError(marker, column);
            }
            if (row.IsNull(column))
                row[column] = $"{subreport}{name} {rule.Label} on row {number} ({rule.Formula}): {answer.Error}";
        }
        var decorated = new List<Action<DataRow>>();
        var openedBefore = new SubreportAnswers.Openings<(int Row, Dictionary<string, FormulaEngine.Answer> Results)>();
        var resolved = new HashSet<string>(StringComparer.Ordinal);
        var unboundPageRules = new HashSet<string>(StringComparer.Ordinal);
        var unresolvedSectionHooks = new HashSet<string>(StringComparer.Ordinal);
        // Writes what the rules of one record gave into the columns of its row.
        void Write(DataRow row, Dictionary<string, FormulaEngine.Answer> answers)
        {
            foreach (var element in elementTargets.Where(e => e.Keys.Keys.Any(answers.ContainsKey))) row[element.Column!] = element.OpenSpan(answers);
            foreach (var (obj, rule, key, primary, secondary) in objectColumns)
            {
                if (!answers.TryGetValue(key, out var answer)) continue;
                if (rule.Property is "FontColor" or "BackColor")
                {
                    if (FormulaEngine.TryDecodeColor(answer, out var color, out _) && color != null)
                    {
                        row[primary] = color == "transparent" ? "Transparent" : color;
                        resolved.Add(key);
                    }
                }
                else if (rule.Property == "FontStyle")
                {
                    if (FormulaEngine.TryDecodeFontStyle(answer, out var bold, out var italic, out _))
                    {
                        if (bold.HasValue || italic.HasValue) resolved.Add(key);
                        if (bold.HasValue) row[primary] = bold.Value ? "Bold" : "Normal";
                        if (italic.HasValue && secondary != null) row[secondary] = italic.Value ? "Italic" : "Normal";
                    }
                }
                else
                {
                    string? value;
                    try { value = FormatResult.Value(rule.Property, answer); } catch (ArgumentException) { continue; }
                    if (value == null) continue;
                    resolved.Add(key);
                    row[primary] = rule.Property switch
                    {
                        "FontSize" when MeasuresFont(obj) => double.Parse(value, CultureInfo.InvariantCulture),
                        "FontSize" => FontPoints(obj.Format, double.Parse(value, CultureInfo.InvariantCulture)),
                        "Underline" => value == "true" ? "Underline" : "None",
                        "Strikeout" => value == "true" ? "LineThrough" : "None",
                        "Suppress" or "CanGrow" or "KeepTogether" or "DropShadow" or "TightHorizontal" or "CloseAtPageBreak" => value == "true",
                        "DeltaX" or "DeltaWidth" => int.Parse(value, CultureInfo.InvariantCulture),
                        "Hyperlink" => (object?)plan.Links[obj].Format.Address(value) ?? DBNull.Value,
                        _ => value
                    };
                }
            }
            foreach (var (_, section, rule, key, col) in sectionColumns)
            {
                if (!answers.TryGetValue(key, out var answer)) continue;
                if (answer.Error != null)
                {
                    if (rule.Property is "NewPageBefore" or "NewPageAfter") unboundPageRules.Add(key);
                    else if (rule.Property is "KeepSectionTogether" or "SuppressBlankSection" or "ResetPageNumberAfter" or "PrintAtBottom" or "Underlay" &&
                        !answer.NativeError)
                        unresolvedSectionHooks.Add(key);
                    else if (rule.Property == "SectionSuppress" &&
                        section.Type is SectionType.PageHeader or SectionType.PageFooter &&
                        !rendererSuppression.Contains(key) && !answer.NativeError)
                        unresolvedSectionHooks.Add(key);
                    continue;
                }
                if (rule.Property != "SectionBackColor")
                {
                    if (answer.Error == null && answer.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        row[col] = answer.Value.GetBoolean();
                        resolved.Add(key);
                    }
                }
                else if (FormulaEngine.TryDecodeColor(answer, out var color, out _) && color != null)
                {
                    row[col] = color == "transparent" ? "Transparent" : color;
                }
            }
        }

        // Evaluate all rules per row in bounded batches using the same WASM engine and typed bindings as design preview.
        foreach (var (table, names) in sourceColumns)
        {
            var rows = table.Rows.Cast<DataRow>().ToArray();
            if (rows.Length == 0 || rules.Count == 0) continue;
            int offset = 0;
            foreach (var batch in rows.Chunk(64))
            {
                var evaluated = Evaluate(rules, batch.Select(row => Inputs(row, row, names, OwnAnswers())).ToArray());
                for (int r = 0; r < batch.Length; r++)
                {
                    var row = batch[r];
                    var answers = evaluated[r];
                    foreach (var (key, answer) in answers) NoteError(row, offset + r + 1, key, answer);
                    comparedSuppression.RemoveWhere(key => answers.GetValueOrDefault(key) is null or { Error: not null, NativeError: false });
                    Write(row, answers);
                }
                offset += batch.Length;
            }
        }
        resolved.UnionWith(late.Select(r => r.Id));
        unresolvedSectionHooks.UnionWith(waiting);
        if (late.Count > 0) opening!(Open);

        Dictionary<string, FormulaEngine.Answer>[] Evaluate(List<FormulaEngine.Rule> conditions, JsonElement[] inputs) => FormulaEngine.EvaluateRows(inputs,
            layout.Formulas, conditions, printClock, false, declaredParameters, layout.Functions, selections: layout.Selections, inputs: layout.Inputs);

        // The values of a row, with the names that the data gave. The answers of a subreport come in the form for the formula engine.
        JsonElement Inputs(DataRow row, DataRow origin, IEnumerable<string> names, JsonElement answers)
        {
            var supplied = originals != null && originals.TryGetValue(origin, out var sparse) ? sparse.EnumerateObject().Select(f => f.Name) : names;
            var fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in mainReport || reading == null ? supplied : supplied.Union(reading.Columns.Values, StringComparer.OrdinalIgnoreCase))
            {
                if (!row.Table.Columns.Contains(name)) continue;
                var column = row.Table.Columns[name]!;
                if (column.DataType == typeof(byte[]) || pictureFields.Contains(name)) continue;
                object? cell = row.IsNull(column) ? null : row[column];
                if (cell is byte[]) continue;
                // A record without an answer of its own has the one of this opening.
                if (!mainReport && cell == null && name[0] == '?') continue;
                fields[name] = cell;
            }
            if (mainReport)
                foreach (var (paramName, paramValue) in parameters)
                    if (paramValue != null) fields["?" + paramName] = paramValue;
            var raw = JsonSerializer.SerializeToElement(fields);
            return layout.Inputs?.Bind(raw, answers) ?? raw;
        }

        // Fills the columns of the rules that waited, for one opening of the subreport. The print opens it again for each pass.
        DataTable Open(DataTable source, DataTable opened, IReadOnlyDictionary<string, object?> answers)
        {
            var table = ReferenceEquals(source, opened) ? source.Copy() : opened;
            // The records can be a copy with more column names.
            var origin = tables.Contains(source) || tables.Count > 1 ? source : tables.Single();
            var names = sourceColumns.GetValueOrDefault(origin) ?? source.Columns.Cast<DataColumn>().Where(c => c.DataType != typeof(byte[])).Select(c => c.ColumnName).ToArray();
            var own = SubreportAnswers.Bind(report, asked, answers);
            string opening = SubreportAnswers.Key(report, own, answers);
            if (!openedBefore.TryGet(origin, opening, out var values))
            {
                var linked = SubreportAnswers.MayBeLinked(report, layout, table, answers);
                values = [];
                foreach (var batch in SubreportAnswers.Batches(Enumerable.Range(0, table.Rows.Count).Where(i => linked(table.Rows[i])), i => Inputs(table.Rows[i], origin.Rows[i], names, own)))
                    values.AddRange(batch.Select(r => r.Row).Zip(Evaluate(late, [.. batch.Select(r => r.Values)])));
                openedBefore.Add(origin, opening, values);
            }
            foreach (var (index, results) in values)
            {
                var row = table.Rows[index];
                foreach (var (key, answer) in results.Where(r => r.Value.NativeError))
                {
                    var (section, name, rule) = ruleSites[key];
                    string message = $"{name} {rule.Label} on row {index + 1} ({rule.Formula}): {answer.Error}";
                    if (!lateErrors.TryGetValue(section, out var column))
                    {
                        // An empty band. Its color can be of a record that it does not print, or of a group that is left out.
                        if (!row.HasErrors && (!section.Suppress || section.SuppressFormula != null))
                            row.RowError = PrintGroupSelection.WarningMark + $"{name} {rule.Label} keeps its stored value for some records ({rule.Formula}): {answer.Error}";
                    }
                    else if (row.IsNull(column)) row[column] = subreport + message;
                }
                Write(row, results);
                foreach (var (key, column) in given)
                    if (results.GetValueOrDefault(key) is { NativeError: true } ||
                        results.GetValueOrDefault(key) is { Error: null } && comparedParameters[key].All(name => answers.GetValueOrDefault(name[1..]) != null || row.Table.Columns.Contains(name) && !row.IsNull(name))) row[column] = true;
                foreach (var decoration in decorated) decoration(row);
            }
            return table;
        }

        bool Constant(string key) => ruleSites[key].Section.Type is SectionType.PageHeader or SectionType.PageFooter &&
            PrintGroupSelection.Dependencies(byKey[key].Formula, layout.Formulas, layout.Functions)
                .All(c => c.Error == null && !FormulaDependencies.UsesRecord(c) && c.References.All(r => r.Name is ['?' or '@', ..]));
        if (mainReport)
        {
            plan.Constants.UnionWith(objectColumns.Where(c => Constant(c.Key)).SelectMany(c => new[] { c.Primary, c.Secondary }).OfType<string>());
            plan.Constants.UnionWith(sectionColumns.Where(c => Constant(c.Key)).Select(c => c.Column));
            plan.Constants.UnionWith(elementTargets.Where(e => e.Keys.Keys.All(k => !byKey.ContainsKey(k) || Constant(k))).Select(e => e.Column!));
        }
        rendererSuppression.ExceptWith(comparedSuppression);
        // Preserve the converter's own print-time handling if no row supplied a usable result.
        objectColumns.RemoveAll(column => !resolved.Contains(column.Key));
        // Selection can discard every input row, and the frame of a subreport in a report header still prints.
        var frameColumns = objectColumns.Where(c => c.Obj is SubreportObject && PrintObjectLooks.FramesSubreport(c.Rule.Property)).ToArray();
        if (frameColumns.Length > 0)
        {
            var answers = WithoutRecord(frameColumns.Select(c => byKey[c.Key]).Distinct().ToList());
            foreach (var (obj, rule, key, _, _) in frameColumns) plan.Looks.SetWithoutRecord(obj, rule.Property, answers.GetValueOrDefault(key));
        }
        // Bind synthetic columns onto model objects (apply colors first, then style tokens).
        foreach (var (obj, rule, _, primary, _) in objectColumns)
        {
            if (rule.Property == "FontColor")
                obj.Format = obj.Format with { ForeColor = $"=Fields!{primary}.Value" };
            else if (rule.Property == "BackColor" && !PrintObjectLooks.PrintsInPlace(obj))
                obj.Format = obj.Format with { BackColor = $"=Fields!{primary}.Value" };
        }
        foreach (var group in objectColumns.GroupBy(c => c.Obj))
        {
            var columns = new Dictionary<string, string>();
            var obj = group.Key;
            foreach (var (_, rule, _, primary, secondary) in group)
            {
                switch (rule.Property)
                {
                    case "CanGrow": obj.Format = obj.Format with { CanGrow = true }; columns["CanGrow"] = primary; break;
                    case "KeepTogether": columns["KeepTogether"] = primary; break;
                    case "Suppress":
                        if (displayFormatFields.Contains(obj))
                        {
                            // Crystal evaluates numeric formatting hooks before applying the object's Suppress.
                            obj.SuppressOverride = null; obj.SuppressFormula = null;
                            plan.AddSuppressedColumn(obj, primary);
                            break;
                        }
                        obj.SuppressOverride = null; obj.SuppressFormula = "{" + primary + "}";
                        if (obj is FieldObject or TextObject) columns["Suppress"] = primary;
                        break;
                    case "BackColor" when obj is ImageObject or SubreportObject: columns["BackColor"] = primary; break;
                    case "FontColor": case "BackColor": break;
                    case "Hyperlink": plan.Links[obj].Column = primary; break;
                    case "FontStyle": columns["FontWeight"] = primary; columns["FontStyle"] = secondary!; break;
                    case "FontName": columns["FontFamily"] = primary; break;
                    case "Alignment": columns["TextAlign"] = primary; break;
                    case "VerticalAlignment": columns["VerticalAlign"] = primary; break;
                    case "Underline": case "Strikeout": case "TightHorizontal": case "CloseAtPageBreak": break;
                    case "DropShadow":
                        if (!PrintObjectLooks.PrintsInPlace(obj)) obj.Format = obj.Format with { DropShadow = false };
                        columns["DropShadow"] = primary;
                        break;
                    case "DeltaX": columns["DeltaX"] = primary; break;
                    case "DeltaWidth": columns["DeltaWidth"] = primary; break;
                    default: columns[rule.Property] = primary; break;
                }
            }
            var decorations = group.Where(c => c.Rule.Property is "Underline" or "Strikeout").ToArray();
            if (decorations.Length == 1 && (decorations[0].Rule.Property == "Underline" || !obj.Format.Underline))
                columns["TextDecoration"] = decorations[0].Primary;
            else if (decorations.Length > 0)
            {
                string? underline = decorations.FirstOrDefault(c => c.Rule.Property == "Underline").Primary;
                string? strike = decorations.FirstOrDefault(c => c.Rule.Property == "Strikeout").Primary;
                string combined = AddColumn("String", obj.Format.Underline ? "Underline" : "None");
                if (decorations.All(c => plan.Constants.Contains(c.Primary))) plan.Constants.Add(combined);
                bool always = obj.Format.Underline;
                void Decorate(DataRow row)
                {
                    bool underlined = underline == null ? always : Equals(row[underline], "Underline");
                    row[combined] = strike != null && Equals(row[strike], "LineThrough") ? "LineThrough" : underlined ? "Underline" : "None";
                }
                foreach (var table in tables)
                    foreach (DataRow row in table.Rows) Decorate(row);
                decorated.Add(Decorate);
                columns["TextDecoration"] = combined;
            }
            if (obj is ImageObject)
            {
                // The columns that frame it. The converter and the links apply its other rules.
                if (columns.Count > 0) plan.Looks.AddPictureColumns(obj, columns);
                continue;
            }
            if (PrintObjectLooks.PrintsInPlace(obj))
                foreach (string property in columns.Keys.Where(p => !PrintObjectLooks.FramesSubreport(p)).ToArray()) columns.Remove(property);
            if (columns.Count == 0) continue;
            bool staticDropShadow = (columns.ContainsKey("DeltaX") || columns.ContainsKey("DeltaWidth")) &&
                !columns.ContainsKey("DropShadow") && obj.Format.DropShadow;
            if (staticDropShadow) obj.Format = obj.Format with { DropShadow = false };
            string token = plan.NextToken();
            plan.StyleTokens[token] = new(obj.Format.ForeColor, columns)
                { GrowingFont = MeasuresFont(obj) && columns.Keys.Any(key => key is "FontSize" or "FontFamily" or "FontStyle") ? obj : null, KeepTogether = keepTogether.GetValueOrDefault(obj), StaticDropShadow = staticDropShadow };
            obj.Format = obj.Format with { ForeColor = token };
        }
        MarkStaticDetailsShadows();

        // Selection can discard every input row. In the empty copy the calculated
        // suppression column has no value, but a constant or parameter still applies.
        counterSuppressions.ExceptWith(deferred);
        if (counterSuppressions.Count > 0)
        {
            var answers = WithoutRecord(counterSuppressions.Select(key => byKey[key]).ToList());
            foreach (var (obj, _, key) in objectTargets)
                if (answers.GetValueOrDefault(key) is { Error: null, Default: false, Value.ValueKind: JsonValueKind.True })
                    plan.Target(obj).SuppressEmptyCounter = true;
        }

        static string Line(byte code) => code switch { 1 => "Solid", 2 => "Double", 3 => "Dashed", 4 => "Dotted", _ => "None" };

        // Bind synthetic section rules onto cloned Section instances, preserving ShapeObject.EndSection links.
        bool? ReadUniformSectionBool(string column, string sectionName, FormatRule rule)
        {
            var rows = tables.SelectMany(t => t.Rows.Cast<DataRow>())
                .Where(r => r.Table.Columns.Contains(column) && !r.IsNull(column)).ToArray();
            if (rows.Length == 0) return null;
            bool first = Convert.ToBoolean(rows[0][column], CultureInfo.InvariantCulture);
            for (int i = 1; i < rows.Length; i++)
            {
                if (Convert.ToBoolean(rows[i][column], CultureInfo.InvariantCulture) != first)
                {
                    plan.Warnings.Add($"{sectionName} {rule.Label} varies by record; print preview applies only constant or report-wide conditional values for this section option.");
                    return null;
                }
            }
            return first;
        }
        foreach (var group in sectionColumns.Where(item => !rendererSuppression.Contains(item.Key) || writtenSuppression.Contains(item.Key) || given.ContainsKey(item.Key)).GroupBy(x => x.FileIndex))
        {
            int idx = group.Key;
            var oldSection = report.Sections[idx];
            string? backFormula = oldSection.BackColorFormula;
            string? suppressFormula = oldSection.SuppressFormula;
            string? before = null, after = null, pageColor = null;
            bool? keepSec = null, suppressBlank = null, resetPage = null, printAtBottom = null, underlay = null;
            foreach (var item in group)
            {
                string field = "{" + item.Column + "}";
                if (rendererSuppression.Contains(item.Key))
                {
                    suppressFormula = suppressFormula == null ? null : ReportEngineFormulas.Write(suppressFormula, layout.Inputs);
                    if (suppressFormula != null && given.TryGetValue(item.Key, out var known)) suppressFormula = $"If {{{known}}} Then {field} Else\n{suppressFormula}";
                }
                else if (item.Rule.Property == "SectionBackColor")
                {
                    backFormula = field;
                    // The converter reads the formula only where it writes the section in the table.
                    if (oldSection.Type == SectionType.PageFooter) pageColor = $"=Fields!{item.Column}.Value";
                }
                else if (item.Rule.Property == "SectionSuppress")
                {
                    if (unresolvedSectionHooks.Contains(item.Key))
                    {
                        string warning = $"{ruleSites[item.Key].Name} suppress condition was skipped. Print preview could not evaluate the formula.";
                        if (!plan.Warnings.Contains(warning)) plan.Warnings.Add(warning);
                    }
                    suppressFormula = field;
                }
                else if (item.Rule.Property is "KeepSectionTogether" or "SuppressBlankSection" or "ResetPageNumberAfter" or "PrintAtBottom" or "Underlay")
                {
                    if (!resolved.Contains(item.Key))
                    {
                        if (unresolvedSectionHooks.Contains(item.Key))
                            plan.Warnings.Add($"{ruleSites[item.Key].Name} {item.Rule.Label} depends on print or group state; print preview applies only constant or report-wide conditional values for this section option.");
                        continue;
                    }
                    string sectionName = ruleSites[item.Key].Name;
                    bool? flag = ReadUniformSectionBool(item.Column, sectionName, item.Rule);
                    if (item.Rule.Property == "KeepSectionTogether") keepSec = flag;
                    else if (item.Rule.Property == "SuppressBlankSection") suppressBlank = flag;
                    else if (item.Rule.Property == "ResetPageNumberAfter") resetPage = flag;
                    else if (item.Rule.Property == "PrintAtBottom") printAtBottom = flag;
                    else underlay = flag;
                }
                // Record-position formulas need the sorted, selected records in the renderer.
                else if (groupInputs.ContainsKey(item.Key) || resolved.Contains(item.Key) && !unboundPageRules.Contains(item.Key))
                {
                    if (item.Rule.Property == "NewPageBefore") before = field;
                    if (item.Rule.Property == "NewPageAfter") after = field;
                }
            }
            ReplaceSection(report, idx, oldSection.Suppress, suppressFormula, backFormula, before, after, pageColor,
                keepTogether: keepSec, suppressBlank: suppressBlank, resetPageNumber: resetPage, printAtBottom: printAtBottom, underlay: underlay);
        }
    }

    // A header or footer can print when every record has been filtered out. Store its record-independent
    // clock result on the section itself, since a calculated row column has no value in that case.
    private static HashSet<string>? FoldSectionClocks(ReportDefinition report, int index, FormatRule[] rules, ReportLayout layout, PrintClock clock)
    {
        var clocks = rules.Where(r => PrintScripts.UsesReportClock(r.Expression, layout, independentOnly: true))
            .Select(r => new FormulaEngine.Rule(r.Property, r.Expression)).ToList();
        if (clocks.Count == 0) return null;
        var row = JsonSerializer.SerializeToElement(new Dictionary<string, object?>());
        var answers = FormulaEngine.EvaluateRows([row], layout.Formulas, clocks, clock, false,
            functions: layout.Functions, selections: layout.Selections, inputs: layout.Inputs)[0];
        var section = report.Sections[index];
        bool? suppress = null, before = null, after = null;
        bool? keepSec = null, suppressBlank = null, resetPage = null, printAtBottom = null, underlay = null;
        string? color = null;
        var resolved = new HashSet<string>();
        foreach (var (property, answer) in answers)
        {
            if (answer.Error != null || answer.Default) continue;
            if (property == "SectionBackColor")
            {
                if (!FormulaEngine.TryDecodeColor(answer, out var rgb, out _) || rgb == null) continue;
                color = rgb == "transparent" ? "Transparent" : rgb;
            }
            else
            {
                if (answer.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) continue;
                bool value = answer.Value.GetBoolean();
                if (property == "SectionSuppress") suppress = value;
                else if (property == "NewPageBefore") before = value;
                else if (property == "NewPageAfter") after = value;
                else if (property == "KeepSectionTogether") keepSec = value;
                else if (property == "SuppressBlankSection") suppressBlank = value;
                else if (property == "ResetPageNumberAfter") resetPage = value;
                else if (property == "PrintAtBottom") printAtBottom = value;
                else if (property == "Underlay") underlay = value;
            }
            resolved.Add(property);
        }
        if (resolved.Count > 0)
            ReplaceSection(report, index, suppress ?? section.Suppress, suppress.HasValue ? null : section.SuppressFormula,
                color == null ? section.BackColorFormula : null, backColor: color, newPageBefore: before, newPageAfter: after,
                keepTogether: keepSec, suppressBlank: suppressBlank, resetPageNumber: resetPage, printAtBottom: printAtBottom, underlay: underlay);
        return resolved;
    }

    internal static void ReplaceSection(ReportDefinition report, int idx, bool suppress, string? suppressFormula, string? backFormula,
        string? newPageBeforeFormula = null, string? newPageAfterFormula = null, string? backColor = null,
        bool? newPageBefore = null, bool? newPageAfter = null,
        bool? keepTogether = null, bool? suppressBlank = null, bool? resetPageNumber = null, bool? printAtBottom = null, bool? underlay = null,
        string? newPageAfterRecordsFormula = null)
    {
        var oldSection = report.Sections[idx];
        var replacement = new Section
        {
            Type = oldSection.Type,
            GroupLevel = oldSection.GroupLevel,
            HeightTwips = oldSection.HeightTwips,
            Suppress = suppress,
            SuppressFormula = suppressFormula,
            SuppressBlank = suppressBlank ?? oldSection.SuppressBlank,
            NewPageBefore = newPageBefore ?? oldSection.NewPageBefore,
            NewPageBeforeFormula = newPageBefore.HasValue ? null : newPageBeforeFormula ?? oldSection.NewPageBeforeFormula,
            NewPageAfter = newPageAfter ?? oldSection.NewPageAfter,
            NewPageAfterFormula = newPageAfter.HasValue ? null : newPageAfterFormula ?? oldSection.NewPageAfterFormula,
            NewPageAfterRecords = oldSection.NewPageAfterRecords,
            NewPageAfterRecordsFormula = newPageAfterRecordsFormula ?? oldSection.NewPageAfterRecordsFormula,
            ResetPageNumber = resetPageNumber ?? oldSection.ResetPageNumber,
            PrintAtBottomOfPage = printAtBottom ?? oldSection.PrintAtBottomOfPage,
            Underlay = underlay ?? oldSection.Underlay,
            KeepTogether = keepTogether ?? oldSection.KeepTogether,
            RepeatGroupHeader = oldSection.RepeatGroupHeader,
            BackColor = backColor ?? oldSection.BackColor,
            BackColorFormula = backFormula
        };
        foreach (var obj in oldSection.Objects) replacement.Objects.Add(obj);
        report.Sections[idx] = replacement;
        foreach (var shape in report.Sections.SelectMany(s => s.Objects).OfType<ShapeObject>())
            if (ReferenceEquals(shape.EndSection, oldSection)) shape.EndSection = replacement;
    }
}
