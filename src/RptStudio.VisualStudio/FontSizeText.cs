using System.Globalization;

namespace RptStudio.VisualStudio;

/// <summary>The size that a user types in points, with the decimal sign of this Windows or with a comma or a period. No size
/// has a separator for thousands, so 10,5 is ten and a half also where a comma separates them.</summary>
internal static class FontSizeText
{
    private const NumberStyles Style = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;

    internal static bool TryRead(string text, out double size) =>
        double.TryParse(text, Style, CultureInfo.CurrentCulture, out size) ||
        double.TryParse(text.Replace(',', '.'), Style, CultureInfo.InvariantCulture, out size);
}
