using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// The renderer loses small differences in a group of large amounts, and the upstream
// converter does not recognize Crystal's population variance or deviation summaries.
// Keep its record selection and grouping, and use the same calculation as a cross-tab.
internal static class PrintGroupStatistics
{
    private const string RdlType = "RptStudio.Printing.PrintGroupStatistics";
    private static readonly Regex Statistic = new(@"\A=(StDev|Var)\((Fields![A-Za-z0-9_]+\.Value)\)\z", RegexOptions.CultureInvariant);

    static PrintGroupStatistics() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintGroupStatistics));

    // When a column appears only as a population summary, the upstream parser leaves
    // the summary prefix attached to DatabaseField.TableName. Restore the real table name.
    internal static void NormalizeSources(ReportDefinition report, ReportLayout layout)
    {
        foreach (var band in layout.Sections)
        {
            if (band.FileIndex < 0 || band.FileIndex >= report.Sections.Count) continue;
            var section = report.Sections[band.FileIndex];
            var objects = section.Objects;
            for (int i = 0; i < objects.Count; i++)
            {
                if (objects[i] is SubreportObject { Report: { } child } sub)
                {
                    var placement = band.Objects.FirstOrDefault(o => o.Name == sub.Name && o.Bounds == sub.Bounds && o.SubreportId != null);
                    var nested = layout.Subreports.FirstOrDefault(s => s.Id == placement?.SubreportId);
                    if (nested != null) NormalizeSources(child, nested.Layout);
                }
            }
            if (!SupportsPopulationSection(section.Type)) continue;
            foreach (var obj in band.Objects)
            {
                if (obj.SummaryOperation is not (7 or 8) || obj.PlacedSummary is not (string source, _)) continue;
                int dot = source.IndexOf('.');
                if (dot <= 0 || dot >= source.Length - 1) continue;
                string table = source[..dot], column = source[(dot + 1)..];
                string prefix = obj.SummaryOperation == 8 ? "PopStdDev of " : "PopVar of ";
                foreach (var db in report.Fields.OfType<DatabaseField>())
                    if (string.Equals(db.ColumnName, column, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(db.TableName, prefix + table, StringComparison.OrdinalIgnoreCase))
                        db.TableName = table;
            }
        }
    }

    internal sealed class Scope : IDisposable
    {
        private readonly List<(Section Band, int Index, FieldObject Original)> replacements = [];

        internal void Mark(ReportDefinition report, ReportLayout layout, ref PrintConditionalFormats.Plan? formats)
        {
            foreach (var band in layout.Sections)
            {
                if (band.FileIndex < 0 || band.FileIndex >= report.Sections.Count) continue;
                var section = report.Sections[band.FileIndex];
                if (!SupportsPopulationSection(section.Type))
                    continue;
                foreach (var obj in band.Objects)
                {
                    if (obj.SummaryOperation is not (byte op and (7 or 8)) ||
                        obj.PlacedSummary is not (_, int modelIndex) ||
                        modelIndex < 0 || modelIndex >= section.Objects.Count ||
                        section.Objects[modelIndex] is not FieldObject { SummaryFunction: null } original) continue;
                    (formats ??= new()).Target(original).PopulationStatistic = true;
                    section.Objects[modelIndex] = new FieldObject
                    {
                        Name = original.Name,
                        FieldName = original.FieldName,
                        SummaryFunction = op == 8 ? AggregateFunction.StandardDeviation : AggregateFunction.Variance,
                        PercentageOfGroupLevel = original.PercentageOfGroupLevel,
                        Bounds = original.Bounds,
                        Format = original.Format,
                        SuppressFormula = original.SuppressFormula,
                        SuppressOverride = original.SuppressOverride
                    };
                    replacements.Add((section, modelIndex, original));
                }
            }
        }

        public void Dispose()
        {
            for (int i = replacements.Count - 1; i >= 0; i--)
            {
                var (band, index, original) = replacements[i];
                band.Objects[index] = original;
            }
            replacements.Clear();
        }
    }

    internal static string Rewrite(string rdl, PrintConditionalFormats.Plan? formats = null)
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
            var style = value.Parent?.Element(ns + "Style");
            bool population = formats?.IsPopulationStatistic(style?.Element(ns + "Color")?.Value) == true;
            string method = population ? nameof(CalculatePopulation) : nameof(Calculate);
            string oldExpr = match.Value[1..];
            string newExpr = $"{RdlType}.{method}({flag}, Aggregate({match.Groups[2].Value}))";
            value.Value = "=" + newExpr;
            if (style != null)
            {
                string pattern = @"\b" + Regex.Escape(oldExpr);
                foreach (var element in style.Descendants())
                    if (!element.HasElements && element.Value.StartsWith('=') &&
                        element.Value.Contains(oldExpr, StringComparison.Ordinal))
                        element.Value = Regex.Replace(element.Value, pattern, newExpr, RegexOptions.CultureInvariant);
            }
            changed = true;
        }
        return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
    }

    private static bool SupportsPopulationSection(SectionType type) =>
        type is SectionType.GroupFooter or SectionType.GroupHeader or SectionType.ReportFooter or SectionType.ReportHeader;

    public static object? Calculate(bool deviation, object? values) => Evaluate(deviation, population: false, values);

    public static object? CalculatePopulation(bool deviation, object? values) => Evaluate(deviation, population: true, values);

    private static object? Evaluate(bool deviation, bool population, object? values)
    {
        if (values is not IList cells) throw new InvalidDataException("Cannot read the summary rows.");
        var variance = new CenteredVariance();
        foreach (object? cell in cells)
        {
            if (cell is null or DBNull or double.NaN or float.NaN) continue;
            variance.Add(Convert.ToDecimal(cell, CultureInfo.InvariantCulture));
        }
        if (population)
        {
            if (variance.Count == 0) return null;
            return deviation ? Math.Sqrt(variance.Population) : variance.Population;
        }
        // A sample statistic in an ordinary footer stays blank for fewer than two observations.
        if (variance.Count < 2) return null;
        return deviation ? Math.Sqrt(variance.Sample) : variance.Sample;
    }
}
