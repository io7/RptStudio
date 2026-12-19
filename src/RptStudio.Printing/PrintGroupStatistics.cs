using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// The renderer loses small differences in a group of large amounts. Keep its
// record selection and grouping, and use the same calculation as a cross-tab.
internal static class PrintGroupStatistics
{
    private const string RdlType = "RptStudio.Printing.PrintGroupStatistics";
    private static readonly Regex Statistic = new(@"\A=(StDev|Var)\((Fields![A-Za-z0-9_]+\.Value)\)\z", RegexOptions.CultureInvariant);

    static PrintGroupStatistics() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintGroupStatistics));

    internal static string Rewrite(string rdl)
    {
        if (!rdl.Contains("=StDev(Fields!", StringComparison.Ordinal) && !rdl.Contains("=Var(Fields!", StringComparison.Ordinal))
            return rdl;

        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        bool changed = false;
        foreach (var value in doc.Descendants(ns + "Textbox").Elements(ns + "Value"))
        {
            if (Statistic.Match(value.Value) is not { Success: true } match ||
                value.Ancestors(ns + "Matrix").Any()) continue;
            string flag = match.Groups[1].Value == "StDev" ? "True" : "False";
            value.Value = $"={RdlType}.Calculate({flag}, Aggregate({match.Groups[2].Value}))";
            changed = true;
        }
        return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
    }

    public static object? Calculate(bool deviation, object? values)
    {
        if (values is not IList cells) throw new InvalidDataException("Cannot read the summary rows.");
        var variance = new CenteredVariance();
        foreach (object? cell in cells)
        {
            if (cell is null or DBNull or double.NaN or float.NaN) continue;
            variance.Add(Convert.ToDecimal(cell, CultureInfo.InvariantCulture));
        }
        // A sample statistic in an ordinary footer stays blank for fewer than two observations.
        if (variance.Count < 2) return null;
        return deviation ? Math.Sqrt(variance.Sample) : variance.Sample;
    }
}
