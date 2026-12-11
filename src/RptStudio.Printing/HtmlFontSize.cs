using System.Globalization;
using System.Text.RegularExpressions;

namespace RptStudio.Printing;

/// <summary>
/// The engine reads every length in a text object's HTML in the invariant culture, except a font
/// size: that one it reads with Convert.ToDouble, in the current culture. "14.3pt" is then 143
/// points under de-DE, and nb-NO cannot read it at all. A whole number with an exponent, such as
/// "143E-1pt", reads as the same size in every culture whose minus sign is "-" or "−".
/// </summary>
internal static partial class HtmlFontSize
{
    /// <summary>A font size the engine reads the same in any culture, without its "pt".</summary>
    internal static string Points(double points)
    {
        decimal size = Math.Round((decimal)points, 3, MidpointRounding.AwayFromZero);
        int scale = 0;
        while (size != decimal.Truncate(size))
        {
            size *= 10;
            scale++;
        }
        string whole = decimal.Truncate(size).ToString(CultureInfo.InvariantCulture);
        return scale == 0 ? whole : whole + "E-" + scale.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Writes every font size inside an HTML style attribute of the RDL in that form.</summary>
    internal static string Rewrite(string rdl) => !rdl.Contains("font-size:", StringComparison.Ordinal) ? rdl :
        StyleAttribute().Replace(rdl, style => DecimalSize().Replace(style.Value, size =>
            "font-size:" + Points(double.Parse(size.Groups[1].ValueSpan, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture)) + "pt"));

    // The CSS of one style attribute, quoted as in HTML or as in an RDL string literal.
    [GeneratedRegex("""style=""?[^"]*""")]
    private static partial Regex StyleAttribute();

    [GeneratedRegex(@"font-size:\s*(\d+\.\d+)pt")]
    private static partial Regex DecimalSize();
}
