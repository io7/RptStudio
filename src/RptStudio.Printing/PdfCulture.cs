using System.Globalization;

namespace RptStudio.Printing;

/// <summary>
/// The culture the engine's PDF writer runs in. Majorsilence.Pdf writes some numbers of the file
/// with the current culture, among them a font's bounding box and descent, which are negative. A
/// culture whose minus sign is not "-" (nb-NO, sv-SE and fi-FI use U+2212) writes "?" there, and no
/// PDF reader opens the file. The pages are laid out first, in the current culture, so the printed
/// text still follows it; only the writing of the file runs in the invariant culture.
/// </summary>
internal static class PdfCulture
{
    /// <summary>Whether the engine writes a readable PDF in the current culture, so a report can
    /// lay out and write its pages in one call.</summary>
    internal static bool CurrentWritesPdf => CultureInfo.CurrentCulture.NumberFormat.NegativeSign == "-";

    /// <summary>Runs a write of laid-out pages in the invariant culture, then restores the caller's.</summary>
    internal static async Task Write(Func<Task> write)
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try { await write(); }
        finally { CultureInfo.CurrentCulture = culture; }
    }
}
