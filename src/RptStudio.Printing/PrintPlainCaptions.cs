using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class PrintPlainCaptions
{
    // The parser omits runs when one font covers a label. For paragraphs rendered as HTML,
    // the converter draws that implicit style but only measures explicit runs for clipping.
    internal static void MeasureUniformParagraphRuns(ReportDefinition report, ReportLayout layout)
    {
        var captions = CaptionNames(layout);
        foreach (var section in report.Sections)
        for (int i = 0; i < section.Objects.Count; i++)
        {
            if (section.Objects[i] is not TextObject { Runs.Count: 0, Paragraphs.Count: > 0,
                Format: { CanGrow: false } font } text || !(font.Bold || font.Italic) || !captions.Contains(text.Name)) continue;
            section.Objects[i] = new TextObject
            {
                Name = text.Name, Bounds = text.Bounds, Format = font, Text = text.Text,
                Paragraphs = text.Paragraphs, FieldFormats = text.FieldFormats, FieldNumberFormats = text.FieldNumberFormats,
                SuppressOverride = text.SuppressOverride, SuppressFormula = text.SuppressFormula,
                Runs = [new(text.Text, font.FontName, font.FontSize, font.Bold, font.Italic, font.Underline)]
            };
        }
    }

    // The converter writes a fixed box one line tall as a plain, clipped textbox.
    // Its first paragraph still positions the line inside the object's original borders.
    internal static string ApplySingleLineIndents(ReportDefinition report, ReportLayout? layout, string rdl)
    {
        if (layout == null) return rdl;
        var captions = CaptionNames(layout);
        var indented = report.Sections.SelectMany(section => section.Objects).OfType<TextObject>()
            .Where(text => captions.Contains(text.Name) && text.Runs.Count <= 1 && !text.Format.CanGrow
                && text.Paragraphs is [{ Start: 0, Indented: true }, ..])
            .ToLookup(text => PrintBandPlaces.PrintName(report, text.Name, text.Bounds), StringComparer.Ordinal);
        if (indented.Count == 0) return rdl;

        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        bool changed = false;
        foreach (var box in doc.Descendants(ns + "Textbox"))
        {
            if ((string?)box.Element(ns + "Custom")?.Element(ns + "NoWrap") != "true"
                || box.Attribute("Name") is not { } name
                || box.Element(ns + "Style") is not { } style) continue;
            // The copy in the table footer for a print without records uses the same paragraph.
            string source = PrintTextElements.IsForEmptyResult(box) ? name.Value[..^PrintTextElements.NoRows.Length] : name.Value;
            if (indented[source].ToArray() is not [var text]) continue;
            var first = text.Paragraphs[0];
            AddMargin("PaddingLeft", Math.Max(0, first.LeftIndentTwips + first.FirstLineIndentTwips));
            AddMargin("PaddingRight", first.RightIndentTwips);
            void AddMargin(string key, int twips)
            {
                if (twips == 0) return;
                double points = 0;
                if (style.Element(ns + key) is { } existing && !(existing.Value.EndsWith("pt", StringComparison.Ordinal)
                    && double.TryParse(existing.Value.AsSpan(0, existing.Value.Length - 2), NumberStyles.Float, CultureInfo.InvariantCulture, out points))) return;
                style.SetElementValue(ns + key, FormattableString.Invariant($"{points + twips / 20.0:0.###}pt"));
                changed = true;
            }
        }
        return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
    }

    private static HashSet<string> CaptionNames(ReportLayout layout) => layout.Sections.SelectMany(section => section.Objects)
        .Where(obj => obj.CanEditParagraphs && obj.Name.Length > 0).Select(obj => obj.Name).ToHashSet(StringComparer.Ordinal);
}
