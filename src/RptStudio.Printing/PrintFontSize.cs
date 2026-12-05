using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model.Objects;

namespace RptStudio.Printing;

// Use the static font layout of the pinned converter for each side of the condition.
// The type size, line pitch and first baseline must change together before measuring a row.
internal static class PrintFontSize
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_printerBound")]
    private static extern ref bool PrinterBound(RdlConverter converter);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LinePitchPoints")]
    private static extern double? LinePitch(RdlConverter converter, ObjectFormat font, double size);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "BaselineDropTwips")]
    private static extern int Baseline(RdlConverter converter, ObjectFormat font);

    internal static void Apply(XElement style, ObjectFormat font, string condition, double[] sizes, bool usesPrinter)
    {
        XNamespace ns = style.Name.Namespace;
        var converter = new RdlConverter();
        PrinterBound(converter) = usesPrinter;
        var yes = font with { FontSize = sizes[0] };
        var no = font with { FontSize = sizes[1] };
        Write("FontSize", Quote(Em(yes)), Quote(Em(no)));
        if (style.Element(ns + "LineHeight") != null &&
            LinePitch(converter, yes, sizes[0]) is double first && LinePitch(converter, no, sizes[1]) is double second)
            Write("LineHeight", Quote(first * font.LineSpacing), Quote(second * font.LineSpacing));
        Padding("PaddingTop", 1);
        Padding("PaddingBottom", -1);

        static double Em(ObjectFormat f) => PrintConditionalFormats.FontEmPoints(f.FontName, f.FontSize!.Value, f.Bold, f.Italic);
        static string Quote(double value) => "\"" + value.ToString("0.###", CultureInfo.InvariantCulture) + "pt\"";
        void Write(string key, string whenTrue, string whenFalse) =>
            style.SetElementValue(ns + key, $"=IIf({condition}, {whenTrue}, {whenFalse})");

        void Padding(string key, int sign)
        {
            string original = style.Element(ns + key)?.Value ?? "0pt";
            if (original.EndsWith("pt", StringComparison.Ordinal) && double.TryParse(original.AsSpan(0, original.Length - 2),
                NumberStyles.Float, CultureInfo.InvariantCulture, out var points))
            {
                Write(key, Quote(points + Offset(yes, false)), Quote(points + Offset(no, false)));
                return;
            }
            // A multiline formula field has separate textbox and field baselines. Preserve
            // the converter's choice, as well as the original object's insets.
            var lengths = Regex.Match(original, """^=IIf\((.+), "(-?[\d.]+)pt", "(-?[\d.]+)pt"\)$""", RegexOptions.Singleline);
            if (!lengths.Success) return;
            string Shift(ObjectFormat target) => $"IIf({lengths.Groups[1].Value}, " +
                Quote(double.Parse(lengths.Groups[2].Value, CultureInfo.InvariantCulture) + Offset(target, true)) + ", " +
                Quote(double.Parse(lengths.Groups[3].Value, CultureInfo.InvariantCulture) + Offset(target, false)) + ")";
            Write(key, Shift(yes), Shift(no));

            double Offset(ObjectFormat target, bool multiline)
            {
                bool text = multiline || font.IsTextObject || font.InterpretsHtml;
                return sign * (Baseline(converter, target with { IsTextObject = text }) -
                    Baseline(converter, font with { IsTextObject = text })) / 20d;
            }
        }
    }
}

