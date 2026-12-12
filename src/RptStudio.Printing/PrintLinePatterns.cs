using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// SP40 prints a dashed line as a PDF hairline (width 0) with dash [11 5] and a dotted one with dash
// [1 3], phase 0 and butt caps, whatever width the line stores, upright and diagonal alike (R-042 probe:
// sap/S8d, S8e, V8d, V8e, V8rd, V8ro and check/sap/X-dash60, X-dot60, each sap-input.pdf, eng-saved.pdf
// and ras-saved.pdf). Main printed them solid at their stored width, for two reasons:
// - SP40 keeps the style of an upright or diagonal line in its left edge. The converter writes a line's
//   RDL style from its top edge, so such a line got BorderStyle None, which the engine strokes solid.
// - Where Dashed or Dotted did reach the engine, it stroked [6 3] or [1 3] at the RDL width. It skips
//   a width of 0 and has no other dash.
// So a dashed or dotted line gets its style on its top edge before conversion, and the RDL width of one
// engine unit (0.01 mm), which no other drawing can have: the converter gives a box at least 0.25 pt and
// a frame at least one twip. In the finished PDF that marked stroke state becomes SP40's. Boxes and field
// borders have no SP40 print with a dash on disk and print as before.
//
// SP40 prints nothing for a line with no pattern (style 0), upright, level or diagonal (review of PR #141 at
// 4b0d128, verify-print-vs-main-and-sap-1/style0-readbacks.txt and sp40-ras-edits-all-strokes.txt). Main
// printed such a line solid black at 1 pt: the parser drops a border record whose edges are all 0, and the
// converter strokes a line without one so. NativeShapeModel marks these lines from their records. Each keeps
// its place, so the layout does not change, and gets the RDL width 0, which the engine does not stroke.
// The converter writes the line's border colour as it is, so a marker there finds its RDL line; no other
// colour has that form. Boxes and field borders with no pattern print as before: no SP40 print on disk has a
// box with no pattern and no fill.
internal sealed class PrintLinePatterns
{
    private const string Dashed = "Dashed", Dotted = "Dotted";
    private const string MarkerWidth = "0.01mm";
    private const string NoPatternColor = "__RPTSTUDIO_NO_PATTERN__";
    private sealed record Diagonal(ObjectBounds Bounds, int SectionHeight, bool Extend, string? Color, int Thickness);
    private readonly Dictionary<string, Diagonal> diagonals = new(StringComparer.Ordinal);
    // The engine writes the marker width as 0.028 (RSize: 1/2540 in), then the dash of the style.
    private static readonly (string Engine, string Sp40)[] Strokes =
    [
        ("\n0.028 w\n[6 3] 0 d\n", "\n0 w\n[11 5] 0 d\n"),
        ("\n0.028 w\n[1 3] 0 d\n", "\n0 w\n[1 3] 0 d\n"),
        ("\n0.028 w\n[] 0 d\n", "\n0 w\n[] 0 d\n"),
    ];
    private static readonly Encoding Latin1 = Encoding.Latin1;

    internal bool NeedsRewrite => Active || unstroked || diagonals.Count > 0;

    // A dash, dot or hairline needs a PDF stroke the engine cannot emit directly.
    internal bool Active { get; private set; }
    // A line with no pattern is marked: the RDL is rewritten.
    private bool unstroked;

    // The left edge holds an upright or diagonal line's style, the top edge any other line's
    // (NativeDrawingStyle reads them in that order).
    internal void Mark(ReportDefinition report)
    {
        foreach (var section in report.Sections)
        foreach (var obj in section.Objects)
        {
            if (obj is SubreportObject { Report: { } child }) Mark(child);
            if (obj is not LineObject line) continue;
            if (NativeShapeModel.HasNoStrokeInSap(line))
            {
                line.Format = line.Format with { BorderColor = NoPatternColor };
                unstroked = true;
                continue;
            }
            byte style = NativeDrawingStyle.LinePattern(line.Format.BorderLeft, line.Format.BorderTop);
            if (NativeShapeModel.IsDiagonalInSap(line) && line.EndSection == null)
            {
                // A marker follows the line through generated bands and copied child reports.
                // The converter flattens both shallow and steep lines. Only undo this for a
                // known diagonal, without changing its place in the layout.
                if (line.Format.BorderColor is { } marked && diagonals.ContainsKey(marked)) continue;
                var key = FormattableString.Invariant($"__RPTSTUDIO_DIAGONAL_{diagonals.Count}__");
                int thickness = style == 0 ? 20 : line.Format.BorderWidthTwips;
                diagonals.Add(key, new(line.Bounds, section.HeightTwips, line.ExtendToBottomOfSection, line.Format.BorderColor, thickness));
                line.Format = line.Format with { BorderColor = key, BorderTop = style is 3 or 4 ? style : (byte)1, BorderWidthTwips = thickness };
                if (thickness == 0 || style is 3 or 4) Active = true;
                continue;
            }
            if (style is not (3 or 4)) continue;
            if (line.Format.BorderTop != style) line.Format = line.Format with { BorderTop = style };
            Active = true;
        }
    }

    private static void RestoreDiagonal(XElement line, XElement marker, Diagonal diagonal)
    {
        XNamespace ns = line.Name.Namespace;
        var bounds = diagonal.Bounds;
        if (diagonal.Color is { } original) marker.Value = original;
        else marker.Parent!.Remove();
        if (bounds.Width >= bounds.Height && line.Element(ns + "Top") is { } top && top.Value.EndsWith("pt", StringComparison.Ordinal)
            && decimal.TryParse(top.Value.AsSpan(0, top.Value.Length - 2), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal y))
        {
            // Keep the band offset. Level lines were displaced by half their thickness
            // and, for Extend to Bottom, moved to the bottom of the band.
            y -= Math.Max(5, diagonal.Thickness) / 40m;
            if (diagonal.Extend) y -= (diagonal.SectionHeight - bounds.Top) / 20m;
            top.Value = FormattableString.Invariant($"{y:0.###}pt");
        }
        int height = diagonal.Extend ? Math.Max(0, diagonal.SectionHeight - bounds.Top) : bounds.Height;
        line.SetElementValue(ns + "Width", FormattableString.Invariant($"{bounds.Width / 20m}pt"));
        line.SetElementValue(ns + "Height", FormattableString.Invariant($"{height / 20m}pt"));
    }

    internal string Rewrite(string rdl)
    {
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        bool changed = false;
        foreach (var style in doc.Descendants(ns + "Line").Select(l => l.Element(ns + "Style")).OfType<XElement>())
        {
            string width;
            var color = style.Element(ns + "BorderColor");
            if (color?.Element(ns + "Default") is { } marker && diagonals.TryGetValue(marker.Value, out var diagonal))
            {
                RestoreDiagonal(style.Parent!, marker, diagonal);
                width = diagonal.Thickness == 0 || style.Element(ns + "BorderStyle")?.Element(ns + "Default")?.Value is Dashed or Dotted
                    ? MarkerWidth : FormattableString.Invariant($"{diagonal.Thickness / 20m}pt");
            }
            else if (color?.Element(ns + "Default")?.Value == NoPatternColor)
            {
                color.Remove();
                width = "0pt";
            }
            else if (style.Element(ns + "BorderStyle")?.Element(ns + "Default")?.Value is Dashed or Dotted)
                width = MarkerWidth;
            else
                continue;
            var border = style.Element(ns + "BorderWidth");
            if (border == null) style.Add(border = new XElement(ns + "BorderWidth"));
            border.SetElementValue(ns + "Default", width);
            changed = true;
        }
        return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
    }

    // The engine's PDF (Majorsilence.Pdf) numbers its objects from 1 in file order, gives each page one
    // compressed content stream and ends with a classic cross-reference table. Each page stream with a
    // marked stroke is rewritten and the table follows the new offsets; every other byte is kept. A PDF
    // laid out otherwise is returned as it is.
    internal static byte[] Stroke(byte[] pdf)
    {
        string text = Latin1.GetString(pdf);
        var end = Regex.Match(text, @"startxref\n(\d+)\n%%EOF\s*\z");
        if (!end.Success || !int.TryParse(end.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int xref) || xref >= end.Index)
            return pdf;
        var table = Regex.Match(text[xref..end.Index], @"\Axref\n0 (\d+)\n0000000000 65535 f \n((?:\d{10} 00000 n \n)+)(trailer\n<<[^\n]*>>\n)\z");
        if (!table.Success || table.Groups[3].Value.Contains("/Encrypt", StringComparison.Ordinal)) return pdf;
        int[] offsets = table.Groups[2].Value.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(e => int.Parse(e.AsSpan(0, 10), CultureInfo.InvariantCulture)).ToArray();
        if (offsets.Length + 1 != int.Parse(table.Groups[1].Value, CultureInfo.InvariantCulture)
            || offsets.Append(xref).Zip(offsets.Skip(1).Append(xref + 1)).Any(p => p.First >= p.Second))
            return pdf;

        var objects = offsets.Select((start, i) => pdf[start..(i + 1 < offsets.Length ? offsets[i + 1] : xref)]).ToArray();
        var contents = new HashSet<int>();
        for (int i = 0; i < objects.Length; i++)
        {
            string head = Latin1.GetString(objects[i], 0, Math.Min(objects[i].Length, 256));
            if (head.StartsWith(FormattableString.Invariant($"{i + 1} 0 obj\n<< /Type /Page "), StringComparison.Ordinal)
                && Regex.Match(head, @"/Contents (\d+) 0 R") is { Success: true } reference)
                contents.Add(int.Parse(reference.Groups[1].Value, CultureInfo.InvariantCulture));
        }
        bool changed = false;
        foreach (int number in contents.Where(n => n >= 1 && n <= objects.Length))
            if (Restroke(number, objects[number - 1]) is { } stroked)
            {
                objects[number - 1] = stroked;
                changed = true;
            }
        if (!changed) return pdf;

        using var output = new MemoryStream(pdf.Length);
        output.Write(pdf, 0, offsets[0]);
        var entries = new StringBuilder();
        foreach (var obj in objects)
        {
            entries.Append(output.Position.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
            output.Write(obj);
        }
        long position = output.Position;
        output.Write(Latin1.GetBytes(FormattableString.Invariant(
            $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n{entries}{table.Groups[3].Value}startxref\n{position}\n%%EOF")));
        return output.ToArray();
    }

    // One page's content object: "N 0 obj\n<< /Filter /FlateDecode /Length L >>\nstream\n", L bytes,
    // "\nendstream\nendobj\n". Null when it has no marked stroke or another form.
    private static byte[]? Restroke(int number, byte[] obj)
    {
        const string tail = "\nendstream\nendobj\n";
        var head = Regex.Match(Latin1.GetString(obj, 0, Math.Min(obj.Length, 96)),
            FormattableString.Invariant($@"\A{number} 0 obj\n<< /Filter /FlateDecode /Length (\d+) >>\nstream\n"));
        if (!head.Success || !int.TryParse(head.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int length)
            || head.Length + length + tail.Length != obj.Length || Latin1.GetString(obj, head.Length + length, tail.Length) != tail)
            return null;

        string content;
        using (var input = new ZLibStream(new MemoryStream(obj, head.Length, length), CompressionMode.Decompress))
        using (var reader = new StreamReader(input, Latin1))
            content = reader.ReadToEnd();
        string stroked = content;
        foreach (var (engine, sp40) in Strokes) stroked = stroked.Replace(engine, sp40, StringComparison.Ordinal);
        if (stroked == content) return null;

        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(Latin1.GetBytes(stroked));
        using var result = new MemoryStream();
        result.Write(Latin1.GetBytes(FormattableString.Invariant($"{number} 0 obj\n<< /Filter /FlateDecode /Length {packed.Length} >>\nstream\n")));
        packed.Position = 0;
        packed.CopyTo(result);
        result.Write(Latin1.GetBytes(tail));
        return result.ToArray();
    }
}
