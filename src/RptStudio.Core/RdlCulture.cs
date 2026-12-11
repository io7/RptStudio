using System.Globalization;

namespace RptStudio.Core;

/// <summary>
/// The culture a report is converted to RDL in. RDL is culture-invariant, but the converter
/// (Majorsilence.Crystal.Converter) writes its sizes, paddings and HTML font sizes with the current
/// culture: "1,4pt" under de-DE, "−7,2pt" under nb-NO. The engine reads such a size back in the
/// current culture, but RptStudio's own passes over the RDL read sizes as RDL writes them and
/// drop what they cannot read. Every conversion therefore runs in the invariant culture. The
/// converter takes the report's languages from the report, never from the machine, so nothing it
/// writes for printing changes.
/// </summary>
internal static class RdlCulture
{
    internal static T Convert<T>(Func<T> convert)
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try { return convert(); }
        finally { CultureInfo.CurrentCulture = culture; }
    }
}
