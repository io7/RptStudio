using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// The renderer loses small differences in a group of large amounts, and the upstream
// converter does not recognize Crystal's population variance or deviation summaries,
// median, percentile, mode or ranked values. Keep its record selection and grouping,
// and use the same calculation as a cross-tab.
internal static class PrintGroupStatistics
{
    private const string RdlType = "RptStudio.Printing.PrintGroupStatistics";
    private static readonly Regex Statistic = new(@"\A=(StDev|Var)\((Fields![A-Za-z0-9_]+\.Value)\)\z", RegexOptions.CultureInvariant);

    static PrintGroupStatistics() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintGroupStatistics));

    // The median, percentile, mode and ranked summaries of one print, by the style token that marks each placement.
    private static readonly ConditionalWeakTable<PrintConditionalFormats.Plan, Dictionary<string, (byte Operation, int Parameter)>> Ranked = new();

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
                if (obj.SummaryOperation is not byte operation || obj.PlacedSummary is not (string source, _)) continue;
                int dot = source.IndexOf('.');
                if (dot <= 0 || dot >= source.Length - 1) continue;
                string table = source[..dot], column = source[(dot + 1)..];
                // The stored caption without its field: "PopVar of ", "Nth largest (N = 2) of ".
                string prefix = CrossTabCalculation.Find(operation)!.Caption("", obj.SummaryParameter).TrimEnd() + " ";
                foreach (var db in report.Fields.OfType<DatabaseField>())
                    if (string.Equals(db.ColumnName.TrimEnd(), column, StringComparison.OrdinalIgnoreCase) &&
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
                    if (obj.SummaryOperation is not byte op ||
                        obj.PlacedSummary is not (_, int modelIndex) ||
                        modelIndex < 0 || modelIndex >= section.Objects.Count ||
                        section.Objects[modelIndex] is not FieldObject { SummaryFunction: null } original) continue;
                    var target = (formats ??= new()).Target(original);
                    if (op is 7 or 8) target.PopulationStatistic = true;
                    else Ranked.GetOrCreateValue(formats)[original.Format.ForeColor!] = (op, obj.SummaryParameter);
                    section.Objects[modelIndex] = new FieldObject
                    {
                        Name = original.Name,
                        // The stored Nth largest caption ends with a space.
                        FieldName = original.FieldName.TrimEnd(),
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
        var ranked = formats != null && Ranked.TryGetValue(formats, out var found) ? found : null;
        bool changed = false;
        foreach (var value in doc.Descendants(ns + "Textbox").Elements(ns + "Value"))
        {
            if (Statistic.Match(value.Value) is not { Success: true } match ||
                value.Ancestors(ns + "Matrix").Any()) continue;
            string flag = match.Groups[1].Value == "StDev" ? "True" : "False";
            var style = value.Parent?.Element(ns + "Style");
            string? color = style?.Element(ns + "Color")?.Value;
            bool population = formats?.IsPopulationStatistic(color) == true;
            string method = population ? nameof(CalculatePopulation) : nameof(Calculate);
            var statistic = color == null ? null : ranked?.Where(p => color.Contains(p.Key, StringComparison.Ordinal))
                .Select(p => ((byte Operation, int Parameter)?)p.Value).FirstOrDefault();
            string oldExpr = match.Value[1..];
            string call = statistic is var (operation, parameter)
                ? FormattableString.Invariant($"{nameof(CalculateRanked)}({operation}, {parameter}, ")
                : $"{method}({flag}, ";
            string newExpr = $"{RdlType}.{call}Aggregate({match.Groups[2].Value}))";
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

    /// <summary>A median, percentile, mode or ranked value by its stored operation and N or P.</summary>
    public static object? CalculateRanked(int operation, int parameter, object? values)
    {
        if (values is not IList cells) throw new InvalidDataException("Cannot read the summary rows.");
        var calculation = CrossTabCalculation.Find((byte)operation)!;
        var statistics = new CrossTabStatistics(new("", calculation.Function)
        {
            Parameter = calculation.UsesRank || calculation.UsesPercentile ? parameter : null
        });
        foreach (object? cell in cells)
        {
            if (cell is null or DBNull or double.NaN or float.NaN) continue;
            statistics.Add(Convert.ToDecimal(cell, CultureInfo.InvariantCulture));
        }
        return statistics.Result();
    }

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
