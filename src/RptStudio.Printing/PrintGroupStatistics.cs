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
// median, percentile, mode or ranked values, or a summary of two fields. It also reads a
// percentage from its caption: it takes every one as a share of a sum. Keep its record selection
// and grouping, and use the same calculation as a cross-tab or a running total.
internal static class PrintGroupStatistics
{
    private const string RdlType = "RptStudio.Printing.PrintGroupStatistics";
    private static readonly Regex Statistic = new(@"\A=(StDev|Var)\((Fields![A-Za-z0-9_]+\.Value)\)\z", RegexOptions.CultureInvariant);
    // The converter's percentage: a sum in the group that prints it over the sum in the group it is a share of.
    private static readonly Regex Percentage = new(@"\A=Sum\((Fields![A-Za-z0-9_]+\.Value)\) / Sum\(\1, ""([^""]+)""\) \* 100\z", RegexOptions.CultureInvariant);

    static PrintGroupStatistics() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintGroupStatistics));

    // The summaries of one print that are calculated here, by the style token that marks each placement.
    private static readonly ConditionalWeakTable<PrintConditionalFormats.Plan, Dictionary<string, PrintedSummary>> Marked = new();

    // The upstream parser splits a caption at its first period. For a summary it does not know, the words before
    // the table stay attached to DatabaseField.TableName. Restore the real table name.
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
                if (obj.PrintedSummary is not var (summary, _) || obj.PlacedSummary is not (string source, int modelIndex)) continue;
                int dot = source.IndexOf('.');
                if (dot <= 0 || dot >= source.Length - 1) continue;
                string table = source[..dot], column = source[(dot + 1)..];
                // No stored example shows the caption of a two-field summary. Take the first field from the
                // definition, in case the caption goes on to name the second one.
                if (summary.TwoFields && modelIndex >= 0 && modelIndex < objects.Count && objects[modelIndex] is FieldObject named &&
                    !named.FieldName.TrimEnd().Equals(column, StringComparison.OrdinalIgnoreCase))
                    objects[modelIndex] = new FieldObject
                    {
                        Name = named.Name, FieldName = column, Bounds = named.Bounds, Format = named.Format,
                        SuppressFormula = named.SuppressFormula, SuppressOverride = named.SuppressOverride
                    };
                foreach (var db in report.Fields.OfType<DatabaseField>())
                    if (string.Equals(db.ColumnName.TrimEnd(), column, StringComparison.OrdinalIgnoreCase) &&
                        db.TableName.EndsWith(" " + table, StringComparison.OrdinalIgnoreCase) &&
                        !layout.DatabaseFields.Contains(db.TableName + "." + column, StringComparer.OrdinalIgnoreCase))
                        db.TableName = table;
            }
        }
    }

    internal sealed class Scope : IDisposable
    {
        private readonly List<(Section Band, int Index, FieldObject Original)> replacements = [];

        internal void Mark(ReportDefinition report, ReportLayout layout, ref PrintConditionalFormats.Plan? formats, List<string> warnings)
        {
            foreach (var band in layout.Sections)
            {
                if (band.FileIndex < 0 || band.FileIndex >= report.Sections.Count) continue;
                var section = report.Sections[band.FileIndex];
                if (!SupportsPopulationSection(section.Type))
                    continue;
                foreach (var obj in band.Objects)
                {
                    if (obj.PrintedSummary is not var (summary, modelIndex) ||
                        modelIndex < 0 || modelIndex >= section.Objects.Count ||
                        section.Objects[modelIndex] is not FieldObject original) continue;
                    if (summary.ShareOf is int share && share >= 1 + (section.Type is SectionType.GroupHeader or SectionType.GroupFooter ? section.GroupLevel : 0))
                        summary = summary with { Problem = "It divides by the total of a group that does not enclose it." };
                    if (summary.Second is { } second && !report.Fields.OfType<DatabaseField>().Any(f =>
                        string.Equals(f.TableName + "." + f.ColumnName, second, StringComparison.OrdinalIgnoreCase)))
                        summary = summary with { Problem = $"The print has no column for its second field {second}." };
                    if (summary.Problem != null)
                        warnings.Add($"Not printed: {obj.Detail} in {band.Name}. {summary.Problem}");
                    var target = (formats ??= new()).Target(original);
                    if (summary is { Operation: 7 or 8, ShareOf: null }) target.PopulationStatistic = true;
                    else Marked.GetOrCreateValue(formats)[original.Format.ForeColor!] = summary;
                    bool percentage = summary is { ShareOf: not null, Problem: null };
                    section.Objects[modelIndex] = new FieldObject
                    {
                        Name = original.Name,
                        // The stored Nth largest caption ends with a space.
                        FieldName = original.FieldName.TrimEnd(),
                        SummaryFunction = percentage ? AggregateFunction.Percentage :
                            summary.Operation == 8 ? AggregateFunction.StandardDeviation : AggregateFunction.Variance,
                        PercentageOfGroupLevel = percentage && summary.ShareOf > 0 ? summary.ShareOf - 1 : null,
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
        var marked = formats != null && Marked.TryGetValue(formats, out var found) ? found : null;
        if (!rdl.Contains("=StDev(Fields!", StringComparison.Ordinal) && !rdl.Contains("=Var(Fields!", StringComparison.Ordinal) &&
            (marked == null || !rdl.Contains(" * 100", StringComparison.Ordinal)))
            return rdl;

        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        bool changed = false;
        foreach (var value in doc.Descendants(ns + "Textbox").Elements(ns + "Value"))
        {
            var match = Statistic.Match(value.Value);
            var percentage = match.Success ? Match.Empty : Percentage.Match(value.Value);
            if (!match.Success && !percentage.Success || value.Ancestors(ns + "Matrix").Any()) continue;
            var style = value.Parent?.Element(ns + "Style");
            string? color = style?.Element(ns + "Color")?.Value;
            var summary = color == null ? null : marked?.Where(p => color.Contains(p.Key, StringComparison.Ordinal))
                .Select(p => p.Value).FirstOrDefault();
            string newExpr;
            if (percentage.Success)
            {
                if (summary is not { ShareOf: not null }) continue;
                string field = percentage.Groups[1].Value, scope = percentage.Groups[2].Value;
                newExpr = $"{RdlType}.{nameof(CalculateShare)}({Calculation(summary, field, null)}, {Calculation(summary, field, scope)})";
            }
            else if (summary is { Problem: not null }) newExpr = "Nothing";
            else if (summary is { TwoFields: true })
                newExpr = FormattableString.Invariant($"{RdlType}.{nameof(CalculatePair)}({summary.Operation}, Aggregate({match.Groups[2].Value}), Aggregate({SecondField(value, summary.Second!)}))");
            else
            {
                bool deviation = match.Groups[1].Value == "StDev", population = formats?.IsPopulationStatistic(color) == true;
                newExpr = Calculation(summary ?? new((byte)(population ? deviation ? 8 : 7 : deviation ? 3 : 2)), match.Groups[2].Value, null);
            }
            string oldExpr = value.Value[1..];
            value.Value = "=" + newExpr;
            if (style != null)
            {
                string pattern = @"\b" + Regex.Escape(oldExpr);
                foreach (var element in style.Descendants())
                    if (!element.HasElements && element.Value.StartsWith('=') &&
                        element.Value.Contains(oldExpr, StringComparison.Ordinal))
                        element.Value = Regex.Replace(element.Value, pattern, newExpr.Replace("$", "$$", StringComparison.Ordinal), RegexOptions.CultureInvariant);
            }
            changed = true;
        }
        return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
    }

    // One calculation in the group that prints it, or in the outer scope a percentage divides by. The functions
    // that the converter writes for an ordinary summary stay the same here, so a share matches the two printed values.
    private static string Calculation(PrintedSummary summary, string field, string? scope)
    {
        string arguments = scope == null ? field : $"{field}, \"{scope}\"";
        string? function = summary.Operation switch { 0 => "Sum", 1 => "Avg", 4 => "Max", 5 => "Min", 6 => "Count", 9 => "CountDistinct", _ => null };
        if (function != null) return $"{function}({arguments})";
        return $"{RdlType}." + summary.Operation switch
        {
            2 or 3 => $"{nameof(Calculate)}({(summary.Operation == 3 ? "True" : "False")}, Aggregate({arguments}))",
            7 or 8 => $"{nameof(CalculatePopulation)}({(summary.Operation == 8 ? "True" : "False")}, Aggregate({arguments}))",
            _ => FormattableString.Invariant($"{nameof(CalculateRanked)}({summary.Operation}, {summary.Parameter}, Aggregate({arguments}))")
        };
    }

    // The dataset column of a two-field summary's second input. When the report converts database nulls, the
    // visible column wraps the stored one, as for the first input.
    private static string SecondField(XElement value, string source)
    {
        XNamespace ns = value.Name.Namespace;
        string? name = value.Ancestors().Select(a => a.Element(ns + "DataSetName")?.Value).FirstOrDefault(n => n != null);
        var sets = value.Document!.Root!.Element(ns + "DataSets")?.Elements(ns + "DataSet").ToArray() ?? [];
        var set = sets.FirstOrDefault(d => (string?)d.Attribute("Name") == name) ?? sets.FirstOrDefault();
        var fields = set?.Element(ns + "Fields")?.Elements(ns + "Field").ToArray() ?? [];
        var stored = fields.FirstOrDefault(f => string.Equals((string?)f.Element(ns + "DataField"), source, StringComparison.OrdinalIgnoreCase));
        if (stored?.Attribute("Name")?.Value is not { } column)
            throw new InvalidDataException($"Cannot match the second field of a summary to '{source}'.");
        var visible = fields.FirstOrDefault(f => f.Element(ns + "Value")?.Value.StartsWith($"=IIf(Fields!{column}.Value", StringComparison.Ordinal) == true ||
            f.Element(ns + "Value")?.Value.StartsWith($"=IIf(IsNothing(Fields!{column}.Value)", StringComparison.Ordinal) == true);
        return $"Fields!{visible?.Attribute("Name")?.Value ?? column}.Value";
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

    /// <summary>A percentage: the value of a group as a share of the value of an outer group or the report. It prints
    /// nothing without a value, or when the total it divides by is zero. A value of zero is 0 percent.</summary>
    public static object? CalculateShare(object? value, object? total) =>
        Number(value) is { } part && Number(total) is { } whole && whole != 0 ? part / whole * 100 : null;

    private static double? Number(object? value) => value switch
    {
        null or DBNull => null,
        IConvertible number and not string and not DateTime when Convert.ToDouble(number, CultureInfo.InvariantCulture) is var n && double.IsFinite(n) => n,
        _ => null
    };

    /// <summary>A correlation, covariance or weighted average. A record without one of the two values does not count.</summary>
    public static object? CalculatePair(int operation, object? values, object? others)
    {
        if (values is not IList first || others is not IList second || first.Count != second.Count)
            throw new InvalidDataException("Cannot read the summary rows.");
        var total = new RunningTotalAccumulator(operation, 0, RunningTotalAccumulator.Output.Value, new(ignoreCase: false));
        for (int i = 0; i < first.Count; i++) total.Add(Number(first[i]), Number(second[i]));
        return total.Result();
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
