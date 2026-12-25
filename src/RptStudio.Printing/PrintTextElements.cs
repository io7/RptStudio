using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// The converter's public TextRun has no color, strikeout or per-occurrence formula.
// Keep its native field/parameter formatting and write the selected run's style around
// that value. The same database field can appear more than once with different styles.
internal sealed class PrintTextElements
{
    internal const string PrintedValue = "TextElementValue";

    internal sealed class ElementStyle(LayoutTextElement element)
    {
        private sealed record FontState(ReportFont Font, string Color);
        private Dictionary<FontState, int>? indices;
        private List<FontState>? states;
        internal LayoutTextElement Element { get; } = element;
        internal Dictionary<string, string> Keys { get; } = [];
        internal string? Column { get; set; }
        internal string? EmptySpan { get; set; }
        internal bool AtPrint { get; set; }
        internal string? PrintedName { get; set; }
        internal string? ValueFormat { get; set; }
        /// <summary>The height of a line in this font, in points, where it is not that of the text box.</summary>
        internal Func<ReportFont, double?>? LineHeight { get; init; }
        // The pinned HTML renderer recognizes one attribute on a span. An unused
        // style declaration keeps its real font visible to the row-height calculation.
        private string SpanPrefix => FormattableString.Invariant($"<span style=\"rpt-field-{Element.Index}:");
        internal bool MarksEmptyCopy(XElement cell) => cell.Element(cell.Name.Namespace + "Value")?.Value
            .Contains(SpanPrefix.Replace("\"", "\"\""), StringComparison.Ordinal) == true;

        internal string OpenSpan(IReadOnlyDictionary<string, FormulaEngine.Answer>? answers = null)
        {
            var state = new FontState(Element.Font, Element.Color ?? "#000000");
            if (answers != null)
                foreach (var (id, property) in Keys)
                    if (answers.TryGetValue(id, out var answer)) state = Apply(state, property, answer);
            if (!AtPrint) return "<span style=\"" + Css(state) + "\">";
            // Pagination can change one attribute after all record-dependent values were
            // measured. Retain the actual native point size alongside the rendered em size.
            indices ??= [];
            states ??= [];
            if (!indices.TryGetValue(state, out int index))
            {
                indices.Add(state, index = states.Count);
                states.Add(state);
            }
            return SpanPrefix + index.ToString(CultureInfo.InvariantCulture) + ";" + Css(state) + "\">";
        }

        internal string ApplyPrinted(string html, IReadOnlyDictionary<string, FormulaEngine.Answer>? answers = null, double? measuredPoints = null, string? text = null)
        {
            string prefix = SpanPrefix;
            int start = html.IndexOf(prefix, StringComparison.Ordinal);
            if (start < 0 || states == null) return html;
            int indexStart = start + prefix.Length, indexEnd = html.IndexOf(';', indexStart);
            int end = html.IndexOf("\">", indexEnd, StringComparison.Ordinal);
            var state = states[int.Parse(html.AsSpan(indexStart, indexEnd - indexStart), CultureInfo.InvariantCulture)];
            if (measuredPoints is double points)
            {
                // Retain the occurrence marker: other properties can still depend on
                // the physical page or variables evaluated after the row was laid out.
                state = state with { Font = state.Font with { Size = points } };
                return string.Concat(html.AsSpan(0, indexEnd + 1), Css(state), html.AsSpan(end));
            }
            if (answers != null)
                foreach (var (property, answer) in answers) state = Apply(state, property, answer);
            if (text != null)
            {
                // Only this field's escaped value lies between the marked span and its closing tag.
                int close = html.IndexOf("</span>", end + 2, StringComparison.Ordinal);
                // Match the converter's HtmlValue for ordinary embedded fields, including
                // a multiline string or consecutive spaces returned by the named formula.
                string value = text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
                    .ReplaceLineEndings("<br>").Replace("  ", " &nbsp;");
                if (close >= 0) html = string.Concat(html.AsSpan(0, end + 2), value, html.AsSpan(close));
            }
            return string.Concat(html.AsSpan(0, start), "<span style=\"", Css(state), html.AsSpan(end));
        }

        private static FontState Apply(FontState state, string property, FormulaEngine.Answer answer)
        {
            if (answer.Default || answer.Error != null) return state;
            if (property == "FontStyle")
                return FormulaEngine.TryDecodeFontStyle(answer, out var bold, out var italic, out _)
                    ? state with { Font = state.Font with { Bold = bold ?? state.Font.Bold, Italic = italic ?? state.Font.Italic } } : state;
            string? value;
            try { value = FormatResult.Value(property, answer); }
            catch (ArgumentException) { return state; }
            return value == null ? state : property == "FontColor" ? state with { Color = value } :
                state with { Font = ObjectFormatting.ChangeFont(state.Font, property, value) };
        }

        private string Css(FontState state)
        {
            var (font, color) = state;
            // The HTML engine exposes only one decoration on a run. Overline is unused by
            // Crystal. The PDF decoration pass resolves this marker into both native strokes.
            string decoration = font.Underline && font.Strikeout ? "overline" : font.Underline ? "underline" : font.Strikeout ? "line-through" : "none";
            double size = PrintConditionalFormats.FontEmPoints(font.Family, font.Size, font.Bold, font.Italic);
            // The renderer uses single declaration values. Keep any literal family name
            // containing CSS delimiters inside the font rather than accepting another style.
            string family = string.Concat(font.Family.Where(c => c is not (';' or ':' or '"' or '<' or '>') && !char.IsControl(c)));
            return FormattableString.Invariant($"font-family:{WebUtility.HtmlEncode(family)};font-size:{HtmlFontSize.Points(size)}pt;font-weight:{(font.Bold ? "bold" : "normal")};font-style:{(font.Italic ? "italic" : "normal")};text-decoration:{decoration};color:{color}") +
                (LineHeight?.Invoke(font) is double height ? FormattableString.Invariant($";line-height:{height:0.###}pt") : "");
        }
    }

    private sealed record Styled(ElementStyle[] Elements, PrintTextLines Lines);
    private readonly Dictionary<ReportLayout, Dictionary<string, Styled>> scopes = new(ReferenceEqualityComparer.Instance);
    // The texts of KeepWhole, each with the one that still has its runs.
    private readonly Dictionary<TextObject, TextObject> whole = new(ReferenceEqualityComparer.Instance);
    internal bool HasObjects => scopes.Count != 0;
    // The converter prints a typed {name} as the value of that field. Beside other runs it is text.
    internal static bool NeedsFormatting(LayoutObject obj) => obj.PrintedElements?.Any(e => e.Font.Strikeout || e.FontRules.Count != 0 || !e.IsField && e.Text.Contains('{') ||
        e.Color is { } color && !color.Equals("#000000", StringComparison.OrdinalIgnoreCase)) == true;

    internal static string? NamedField(LayoutTextElement element) =>
        element.IsField && element.Text.StartsWith("{@", StringComparison.Ordinal) && element.Text.EndsWith('}') ? element.Text[2..^1] : null;

    internal ElementStyle[] Add(ReportLayout layout, LayoutObject obj, IReadOnlyList<LayoutTextElement> elements, PrintTextLines lines, TextObject source)
    {
        if (!scopes.TryGetValue(layout, out var names)) scopes.Add(layout, names = new(StringComparer.Ordinal));
        string name = RdlConverter.SubreportRdlName("", obj.Name);
        var pieces = Divide(lines, source).ToArray();
        var styles = elements.Select(e =>
        {
            var piece = pieces.LastOrDefault(p => p.First <= e.Paragraph);
            return new ElementStyle(e) { LineHeight = font => lines.LineHeight(piece.Text ?? source, e.Paragraph - piece.First, font) };
        }).ToArray();
        names[name] = new(styles, lines);
        return styles;
    }

    // The converter's copy of a text for an empty result has this after its name. An object of the report can end so
    // too, but only the copy lies in the foot of a table, in a row that rows of data hide.
    internal const string NoRows = "_NoRows";
    internal static bool IsForEmptyResult(XElement box) => ((string?)box.Attribute("Name"))?.EndsWith(NoRows, StringComparison.Ordinal) == true &&
        box.Ancestors(box.Name.Namespace + "TableRow").Any(row => row.Parent?.Parent?.Name.LocalName == "Footer" &&
            row.Element(row.Name.Namespace + "Visibility")?.Element(row.Name.Namespace + "Hidden")?.Value is { } hidden &&
            hidden.Contains("CountRows(", StringComparison.Ordinal) && hidden.Contains("> 0", StringComparison.Ordinal));

    // The texts that the converter writes for one text object, each with its first paragraph.
    private static IEnumerable<(TextObject Text, int First)> Divide(PrintTextLines lines, TextObject source)
    {
        int first = 0;
        foreach (var piece in lines.Pieces(source))
        {
            yield return (piece, first);
            first += piece.Text.Count(c => c == '\n') + 1;
        }
    }

    // A formula on a run, or a value from the time of the print, belongs to one box. Give such a text one font, so
    // that the converter does not divide it. Its runs still print in their own.
    internal void KeepWhole(ReportDefinition report, ReportLayout layout, PrintTextLines lines, Func<string, bool> atPrint)
    {
        var names = layout.Sections.SelectMany(s => s.Objects)
            .Where(o => o.TextElements?.Any(e => e.FontRules.Count > 0 || NamedField(e) is { } name && atPrint(name)) == true)
            .Select(o => o.Name).ToHashSet(StringComparer.Ordinal);
        if (names.Count == 0) return;
        foreach (var section in report.Sections)
            for (int i = 0; i < section.Objects.Count; i++)
                if (section.Objects[i] is TextObject text && names.Contains(text.Name) && lines.Pieces(text) is { Length: > 1 } pieces)
                {
                    var one = new TextObject
                    {
                        Name = text.Name, Bounds = text.Bounds, Text = text.Text, Paragraphs = text.Paragraphs,
                        Format = pieces[0].Format, FieldFormats = text.FieldFormats, FieldNumberFormats = text.FieldNumberFormats,
                        SuppressOverride = text.SuppressOverride, SuppressFormula = text.SuppressFormula
                    };
                    section.Objects[i] = one;
                    whole.Add(one, text);
                }
    }

    // The converter's helpers below write sizes and a formula's decimal numbers in the current
    // culture (RdlCulture), so the whole rewrite runs in the invariant one.
    internal string Rewrite(ReportDefinition report, ReportLayout? layout, DateTime printed, string rdl, List<string>? warnings = null)
    {
        // Convert puts a copy in the place of a text that names a renamed field.
        var stored = report.Sections.SelectMany(s => s.Objects).ToArray();
        return PrintFieldNames.Convert(report, () =>
        {
            var copies = new Dictionary<object, ReportObject>(ReferenceEqualityComparer.Instance);
            foreach (var (now, before) in report.Sections.SelectMany(s => s.Objects).Zip(stored)) copies.TryAdd(now, before);
            return RewriteRdl(report, layout, printed, rdl, copies, warnings);
        });
    }

    private string RewriteRdl(ReportDefinition report, ReportLayout? layout, DateTime printed, string rdl, Dictionary<object, ReportObject> stored, List<string>? warnings)
    {
        if (layout == null || !scopes.TryGetValue(layout, out var names)) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var textObjects = report.Sections.SelectMany(s => s.Objects).OfType<TextObject>().ToLookup(o => RdlConverter.SubreportRdlName("", o.Name));
        var fields = KnownFields(null, report);
        // Resolve the same qualified names as the converter. The DataField in
        // the XML can point to raw storage before Crystal's null conversion.
        foreach (var (source, column) in GroupedColumns(null, report))
            fields.TryAdd(source, column);
        var shadowed = ShadowedColumns(null, report);
        if (shadowed.Count > 0)
            foreach (var field in report.Fields.OfType<DatabaseField>())
                if (shadowed.TryGetValue(RdlConverter.SubreportRdlName("", field.ColumnName), out var column))
                    fields.TryAdd(field.TableName + "." + field.ColumnName, column);
        var parameters = ParameterNames(null, report);
        var groups = report.Groups.Select((g, i) => KeyValuePair.Create($"Group #{i + 1} Name", PrintGroupOrders.Caption(g))).ToDictionary(StringComparer.OrdinalIgnoreCase);
        var written = doc.Descendants(ns + "Textbox").ToLookup(IsForEmptyResult);
        var boxes = written[false].ToLookup(b => (string?)b.Attribute("Name"));
        var copies = written[true].ToLookup(b => ((string)b.Attribute("Name")!)[..^NoRows.Length]);
        var placed = report.Sections.SelectMany(s => s.Objects).Where(o => o is TextObject or FieldObject)
            .Select(o => RdlConverter.SubreportRdlName("", o.Name)).ToHashSet(StringComparer.Ordinal);
        Dictionary<string, string?>? calculated = null;
        foreach (var (name, styled) in names)
        {
            if (textObjects[name].ToArray() is not [var source]) continue;
            var format = PrintSpecialFields.StoredFormats(source, report);
            var pieces = Divide(styled.Lines, source).ToArray();
            string printName = PrintBandPlaces.PrintName(report, source.Name, source.Bounds);
            for (int i = 0; i < pieces.Length; i++)
            {
                var (piece, first) = pieces[i];
                // The converter leaves out the lines under a box that is full.
                int next = ReferenceEquals(piece, source) ? int.MaxValue : first + piece.Text.Count(c => c == '\n') + 1;
                var own = styled.Elements.Where(e => e.Element.Paragraph >= first && e.Element.Paragraph < next).ToArray();
                string part = printName + RdlConverter.SubreportRdlName("", piece.Name)[name.Length..];
                // Another object can have the name of a later piece.
                if (own.Length > 0 && (i == 0 || !placed.Contains(part))) Write(part, piece, first, own, styled.Lines, format);
            }
        }
        return doc.ToString(SaveOptions.DisableFormatting);

        void Write(string name, TextObject source, int first, ElementStyle[] elements, PrintTextLines lines, Func<string, string?> format)
        {
            if (boxes[name].ToArray() is not [var box] || box.Element(ns + "Value") is not { } value) return;
            var expression = new List<string>();
            var empty = copies[name].ToArray() is [var copy] ? copy : null;
            var emptyValue = empty?.Element(ns + "Value");
            var emptyStyle = empty?.Element(ns + "Style");
            List<string>? emptyExpression = emptyValue == null || emptyStyle == null ? null : [];
            void Add(string normal, string? noRows = null)
            {
                expression.Add(normal);
                emptyExpression?.Add(noRows ?? normal);
            }
            var paragraphs = elements.ToLookup(e => e.Element.Paragraph - first);
            int count = Math.Max(elements.Max(e => e.Element.Paragraph - first) + 1, source.Text.Count(c => c == '\n') + 1);
            var baseFont = HtmlBaseFormat(null, source) ?? source.Format;
            bool separate = source.Paragraphs.Count == count && AlignsParagraphsApart(null, source);
            for (int p = 0; p < count; p++)
            {
                if (separate) Add(Quote(PrintFontSize.ParagraphTag(source.Paragraphs[p], baseFont)));
                else if (p > 0) Add(Quote("<br>"));
                var runs = paragraphs[p].Where(e => e.Element.Text.Length != 0).ToArray();
                for (int i = 0; i < runs.Length; i++)
                {
                    var element = runs[i];
                    var run = element.Element;
                    string span = Quote(element.EmptySpan ?? element.OpenSpan());
                    Add(element.Column == null ? span : "Fields!" + element.Column + ".Value", span);
                    if (run.IsField)
                    {
                        string named = run.Text[1..^1];
                        // A bare name is the special field or the group name, also when a parameter or a column shares it.
                        bool special = PrintSpecialFields.IsName(named) || groups.ContainsKey(named);
                        string reference = special ? named : PrintFieldNames.Reference(report, named);
                        if (element.PrintedName != null) element.ValueFormat = format(reference);
                        if (!fields.ContainsKey(reference) && PlacedFieldBindings.PhysicalField(report, reference) is { } saved &&
                            fields.TryGetValue(saved.TableName + "." + saved.ColumnName, out var column))
                            fields.Add(reference, column);
                        // Text beside the reference selects the converter's joined date/number
                        // display and HTML escaping for the actual field or parameter value.
                        string field = FieldValue(null, "{" + reference + "}</span>", special ? [] : fields, groups, report.ReportComments, report.ReportTitle,
                            special ? [] : parameters, format, e => HtmlValue(null, e));
                        if ((PrintSpecialFields.IsGroupNumber(reference) ? PrintGroupNumbers.At(value) :
                            PrintSpecialFields.Value(reference, layout, printed, format(reference))) is { } known) field = $"={HtmlValue(null, known)} & \"</span>\"";
                        // The converter has already removed row-dependent fields from the no-record copy.
                        // Keep that decision for other embedded fields and supply this named field at print time.
                        string? noRows = null;
                        if (emptyExpression != null && (element.PrintedName != null || FieldReference(null).Match(field) is { Success: true } match &&
                            !emptyValue!.Value.Contains(match.Value, StringComparison.OrdinalIgnoreCase))) noRows = Quote("</span>");
                        Add(field.StartsWith('=') ? "(" + field[1..] + ")" : Quote(WebUtility.HtmlEncode(field)), noRows);
                    }
                    else Add(Quote(LiteralHtml(run.Text, i == 0, i + 1 < runs.Length && runs[i + 1].Element.Text[0] == ' ') + "</span>"));
                }
                // An empty line is as tall as its own font.
                if (runs.Length == 0 && paragraphs[p].FirstOrDefault() is { } blank && lines.LineHeight(source, p, blank.Element.Font) != null)
                {
                    Add(Quote(blank.OpenSpan() + "&nbsp;</span>"));
                    if (separate) Add(Quote("</div>"));
                    continue;
                }
                if (!separate) continue;
                if (runs.Length == 0) Add(Quote("&nbsp;"));
                else if (p + 1 < count && runs.All(r => r.Element.IsField || string.IsNullOrWhiteSpace(r.Element.Text))) Add(Quote("<br>"));
                Add(Quote("</div>"));
            }
            if (expression.Count == 0) return;
            string printedText = "=" + string.Join(" & ", expression);
            // The converter writes a formula out in the page header and the page footer, which have no fields.
            if (box.Ancestors().Any(e => e.Name.LocalName is "PageHeader" or "PageFooter"))
            {
                printedText = PrintPageFooterRecords.WithoutFields(printedText, calculated ??= PrintPageFooterRecords.CalculatedFields(doc.Root)) ?? printedText;
                // The style that a formula sets is in the records.
                foreach (var element in elements.Where(e => e.Column != null))
                {
                    printedText = Regex.Replace(printedText, $@"Fields!{element.Column}(_Stored\w*)?\.Value", "First($0, \"DataSet1\")", RegexOptions.CultureInvariant);
                    if (element.Element.FontRules.SelectMany(r => GroupSelection.Dependencies(r.Expression, layout.Formulas, layout.Functions))
                        .Any(c => FormulaDependencies.UsesRecord(c) || c.References.Any(r => r.Name is not ['?' or '@', ..])))
                        warnings?.Add($"{source.Name} {element.Element.Text}: a page header or footer without a field has no record, so the format is that of the first record.");
                }
            }
            value.Value = printedText;
            // The converter omits Style for a text box with only run-level formatting.
            var style = box.Element(ns + "Style");
            if (style == null) box.Add(style = new XElement(ns + "Style"));
            style.SetElementValue(ns + "Format", "html");
            var runsOf = stored.GetValueOrDefault(source) is TextObject text ? whole.GetValueOrDefault(text, source) : source;
            lines.Fit(box, source, runsOf);
            if (emptyExpression != null)
            {
                emptyValue!.Value = "=" + string.Join(" & ", emptyExpression);
                emptyStyle!.SetElementValue(ns + "Format", "html");
                lines.Fit(empty!, source, runsOf);
            }
        }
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

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "FieldReference")]
    private static extern ref Regex FieldReference(RdlConverter? _);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "AlignsParagraphsApart")]
    private static extern bool AlignsParagraphsApart(RdlConverter? _, TextObject source);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "HtmlBaseFormat")]
    private static extern ObjectFormat? HtmlBaseFormat(RdlConverter? _, TextObject source);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "BuildKnownFieldsMap")]
    private static extern Dictionary<string, string> KnownFields(RdlConverter? _, ReportDefinition report);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GroupedColumns")]
    private static extern Dictionary<string, string> GroupedColumns(RdlConverter? _, ReportDefinition report);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ShadowedColumns")]
    private static extern Dictionary<string, string> ShadowedColumns(RdlConverter? _, ReportDefinition report);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "BuildParameterMap")]
    private static extern Dictionary<string, string> ParameterNames(RdlConverter? _, ReportDefinition report);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ResolveTextWithFieldRefs")]
    private static extern string FieldValue(RdlConverter? _, string text, Dictionary<string, string> fields, Dictionary<string, string> groups,
        string comments, string title, Dictionary<string, string> parameters, Func<string, string?> format, Func<string, string> html);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "HtmlValue")]
    private static extern string HtmlValue(RdlConverter? _, string expression);
}
