using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RptStudio.Printing;

// A record without a value does not count in an average, a deviation or a variance. The report engine leaves out a null
// column, which it reads as NaN, but it takes a formula without a value for 0. Give it NaN for such a formula too. Its
// sum, count, minimum and maximum of a formula are right.
internal static partial class PrintNullAverages
{
    internal static string Rewrite(string rdl)
    {
        if (!Average().Matches(rdl).Any(m => m.Groups[2].Success)) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        // The end of a formula that stops at a null, as the converter writes it.
        var formulas = doc.Descendants(ns + "Field").Where(f => f.Element(ns + "Value")?.Value is { } value && (value.EndsWith(", False, Nothing)", StringComparison.Ordinal) || PrintEngineCalls.Has(value)))
            .Select(f => (string?)f.Attribute("Name") ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (formulas.Count == 0) return rdl;
        bool changed = false;
        foreach (var text in doc.DescendantNodes().OfType<XText>().Where(t => t.Value.StartsWith('=')).ToList())
        {
            string written = Average().Replace(text.Value, m =>
            {
                if (!m.Groups[2].Success || !formulas.Contains(m.Groups[3].Value)) return m.Value;
                changed = true;
                string value = m.Groups[2].Value;
                return $"{m.Groups[1].Value}IIf({value} = Nothing, Math.Log10(-1), CDbl({value}))";
            });
            if (written != text.Value) text.Value = written;
        }
        return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
    }

    // Skip the quoted texts of an expression.
    [GeneratedRegex(""""
        "(?:""|[^"])*"|\b((?:Avg|StDevP?|VarP?)\s*\(\s*)(Fields!(\w+)\.Value)(?=\s*[,)])
        """", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Average();
}
