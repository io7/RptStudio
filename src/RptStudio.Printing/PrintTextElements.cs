using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// The converter's public TextRun has no color, strikeout or per-occurrence formula.
// Keep its native field/parameter formatting and write the selected run's style around
// that value. The same database field can appear more than once with different styles.
internal sealed class PrintTextElements
{
    internal sealed class ElementStyle(LayoutTextElement element)
    {
        internal LayoutTextElement Element { get; } = element;
        internal Dictionary<string, string> Keys { get; } = [];
        internal string? Column { get; set; }
        internal string? EmptyStyle { get; set; }

        internal string Css(IReadOnlyDictionary<string, FormulaEngine.Answer>? answers = null)
        {
            var font = Element.Font;
            string color = Element.Color ?? "#000000";
            if (answers != null)
                foreach (var (id, property) in Keys)
                {
                    if (!answers.TryGetValue(id, out var answer) || answer.Default || answer.Error != null) continue;
                    if (property == "FontStyle")
                    {
                        if (FormulaEngine.TryDecodeFontStyle(answer, out var bold, out var italic, out _))
                            font = font with { Bold = bold ?? font.Bold, Italic = italic ?? font.Italic };
                        continue;
                    }
                    string? result;
                    try { result = FormatResult.Value(property, answer); }
                    catch (ArgumentException) { continue; }
                    if (result == null) continue;
                    if (property == "FontColor") color = result;
                    else font = ObjectFormatting.ChangeFont(font, property, result);
                }
            // The HTML engine exposes only one decoration on a run. Overline is unused by
            // Crystal. The PDF decoration pass resolves this marker into both native strokes.
            string decoration = font.Underline && font.Strikeout ? "overline" : font.Underline ? "underline" : font.Strikeout ? "line-through" : "none";
            double size = PrintConditionalFormats.FontEmPoints(font.Family, font.Size, font.Bold, font.Italic);
            // The renderer uses single declaration values. Keep any literal family name
            // containing CSS delimiters inside the font rather than accepting another style.
            string family = string.Concat(font.Family.Where(c => c is not (';' or ':' or '"' or '<' or '>') && !char.IsControl(c)));
            return FormattableString.Invariant($"font-family:{WebUtility.HtmlEncode(family)};font-size:{size:0.###}pt;font-weight:{(font.Bold ? "bold" : "normal")};font-style:{(font.Italic ? "italic" : "normal")};text-decoration:{decoration};color:{color}");
        }
    }

    private readonly Dictionary<ReportLayout, Dictionary<string, ElementStyle[]>> scopes = new(ReferenceEqualityComparer.Instance);
    internal bool HasObjects => scopes.Count != 0;
    internal static bool NeedsFormatting(LayoutObject obj) => obj.TextElements?.Any(e => e.Font.Strikeout || e.FontRules.Count != 0 ||
        e.Color is { } color && !color.Equals("#000000", StringComparison.OrdinalIgnoreCase)) == true;

    internal ElementStyle[] Add(ReportLayout layout, LayoutObject obj)
    {
        if (!scopes.TryGetValue(layout, out var names)) scopes.Add(layout, names = new(StringComparer.Ordinal));
        string name = RdlConverter.SubreportRdlName("", obj.Name);
        var styles = obj.TextElements!.Select(e => new ElementStyle(e)).ToArray();
        names[name] = styles;
        return styles;
    }

    internal string Rewrite(ReportDefinition report, ReportLayout? layout, string rdl)
    {
        if (layout == null || !scopes.TryGetValue(layout, out var names)) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var textObjects = report.Sections.SelectMany(s => s.Objects).OfType<TextObject>().ToLookup(o => RdlConverter.SubreportRdlName("", o.Name));
        var fields = KnownFields(null, report);
        var parameters = ParameterNames(null, report);
        var groups = report.Groups.Select((g, i) => KeyValuePair.Create($"Group #{i + 1} Name", GroupName(null, g))).ToDictionary(StringComparer.OrdinalIgnoreCase);
        var boxes = doc.Descendants(ns + "Textbox").ToLookup(b => (string?)b.Attribute("Name"));
        foreach (var (name, elements) in names)
        {
            if (boxes[name].ToArray() is not [var box] || textObjects[name].ToArray() is not [var source] ||
                box.Element(ns + "Style") is not { } style || box.Element(ns + "Value") is not { } value) continue;
            var format = EmbeddedFormats(null, source, report);
            var expression = new List<string>();
            var paragraphs = elements.ToLookup(e => e.Element.Paragraph);
            int count = Math.Max(elements.Max(e => e.Element.Paragraph) + 1, source.Text.Count(c => c == '\n') + 1);
            var baseFont = HtmlBaseFormat(null, source) ?? source.Format;
            bool separate = source.Paragraphs.Count == count && AlignsParagraphsApart(null, source);
            for (int p = 0; p < count; p++)
            {
                if (separate) expression.Add(Quote(PrintFontSize.ParagraphTag(source.Paragraphs[p], baseFont)));
                else if (p > 0) expression.Add(Quote("<br>"));
                var runs = paragraphs[p].Where(e => e.Element.Text.Length != 0).ToArray();
                for (int i = 0; i < runs.Length; i++)
                {
                    var element = runs[i];
                    var run = element.Element;
                    string css = element.EmptyStyle ?? element.Css();
                    expression.Add(element.Column == null ? Quote("<span style=\"" + css + "\">") :
                        Quote("<span style=\"") + " & Fields!" + element.Column + ".Value & " + Quote("\">"));
                    if (run.IsField)
                    {
                        // Text beside the reference selects the converter's joined date/number
                        // display and HTML escaping for the actual field or parameter value.
                        string field = FieldValue(null, run.Text + "</span>", fields, groups, report.ReportComments, report.ReportTitle, parameters, format, e => HtmlValue(null, e));
                        expression.Add(field.StartsWith('=') ? "(" + field[1..] + ")" : Quote(WebUtility.HtmlEncode(field)));
                    }
                    else expression.Add(Quote(LiteralHtml(run.Text, i == 0, i + 1 < runs.Length && runs[i + 1].Element.Text[0] == ' ') + "</span>"));
                }
                if (!separate) continue;
                if (runs.Length == 0) expression.Add(Quote("&nbsp;"));
                else if (p + 1 < count && runs.All(r => r.Element.IsField || string.IsNullOrWhiteSpace(r.Element.Text))) expression.Add(Quote("<br>"));
                expression.Add(Quote("</div>"));
            }
            if (expression.Count == 0) continue;
            value.Value = "=" + string.Join(" & ", expression);
            style.SetElementValue(ns + "Format", "html");
        }
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    private static string LiteralHtml(string value, bool startsLine, bool followedBySpace)
    {
        var text = new StringBuilder();
        for (int i = 0; i < value.Length; i++)
            text.Append(value[i] switch {
                '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '\t' => "<tab>",
                '\n' => "<br>", ' ' when i == 0 && startsLine || (i + 1 < value.Length ? value[i + 1] == ' ' : followedBySpace) => "&nbsp;",
                _ => value[i].ToString()
            });
        return text.ToString();
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "AlignsParagraphsApart")]
    private static extern bool AlignsParagraphsApart(RdlConverter? _, TextObject source);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "HtmlBaseFormat")]
    private static extern ObjectFormat? HtmlBaseFormat(RdlConverter? _, TextObject source);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "BuildKnownFieldsMap")]
    private static extern Dictionary<string, string> KnownFields(RdlConverter? _, ReportDefinition report);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "BuildParameterMap")]
    private static extern Dictionary<string, string> ParameterNames(RdlConverter? _, ReportDefinition report);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GroupNameExpression")]
    private static extern string GroupName(RdlConverter? _, GroupDefinition group);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "EmbeddedDateFormats")]
    private static extern Func<string, string?> EmbeddedFormats(RdlConverter? _, TextObject text, ReportDefinition report);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ResolveTextWithFieldRefs")]
    private static extern string FieldValue(RdlConverter? _, string text, Dictionary<string, string> fields, Dictionary<string, string> groups,
        string comments, string title, Dictionary<string, string> parameters, Func<string, string?> format, Func<string, string> html);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "HtmlValue")]
    private static extern string HtmlValue(RdlConverter? _, string expression);
}
