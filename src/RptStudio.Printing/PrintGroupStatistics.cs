using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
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
    private sealed class Marks(List<string> warnings)
    {
        internal Dictionary<string, (PrintedSummary Summary, string Place)> Placements { get; } = [];

        // Leave the placement blank and name it.
        internal string Blank(string place, string problem)
        {
            string warning = $"Not printed: {place}. {problem}";
            if (!warnings.Contains(warning)) warnings.Add(warning);
            return "Nothing";
        }
    }

    private static readonly ConditionalWeakTable<PrintConditionalFormats.Plan, Marks> Marked = new();

    // The upstream parser splits a caption at its first period. For a summary it does not know, the words before
    // the table stay attached to DatabaseField.TableName. Restore the real table name.
    internal static void NormalizeSources(ReportDefinition report, ReportLayout layout)
    {
        var named = new List<string>();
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
                if (obj.PrintedSummary is not var (summary, modelIndex) || summary.Source is not { } source) continue;
                int dot = source.IndexOf('.');
                bool formula = source.StartsWith('@');
                if (!formula && (dot <= 0 || dot >= source.Length - 1)) continue;
                string column = formula ? source : source[(dot + 1)..];
                // The definition names the field. A caption can still name another one, or, for a calculation that the
                // parser does not know, keep the words before the field.
                if (modelIndex >= 0 && modelIndex < objects.Count && objects[modelIndex] is FieldObject placed)
                {
                    if (!placed.FieldName.TrimEnd().Equals(column, StringComparison.OrdinalIgnoreCase))
                        objects[modelIndex] = placed = Copy(placed, column, placed.SummaryFunction, placed.PercentageOfGroupLevel, placed.SuppressOverride);
                    if (formula && placed.Format.FormatString == null && obj.NumberPattern is { } pattern)
                        placed.Format = placed.Format with { FormatString = pattern };
                }
                if (!formula)
                {
                    string table = source[..dot];
                    foreach (var db in report.Fields.OfType<DatabaseField>())
                        if (string.Equals(db.ColumnName.TrimEnd(), column, StringComparison.OrdinalIgnoreCase) &&
                            db.TableName.EndsWith(" " + table, StringComparison.OrdinalIgnoreCase) &&
                            !layout.DatabaseFields.Contains(db.TableName + "." + column, StringComparer.OrdinalIgnoreCase))
                            db.TableName = table;
                    named.Add(source);
                }
                if (summary.Second is { } second) named.Add(second);
            }
        }
        // Only after every table name is restored, or a field without a table could take the name of one that comes later.
        foreach (string source in named) NameTable(source);

        // When two tables have the column and nothing else reads it, the parsed field has no table.
        void NameTable(string source)
        {
            int dot = source.IndexOf('.');
            var fields = report.Fields.OfType<DatabaseField>().Where(f =>
                f.ColumnName.TrimEnd().Equals(source[(dot + 1)..], StringComparison.OrdinalIgnoreCase)).ToArray();
            if (dot > 0 && fields.All(f => !f.TableName.Equals(source[..dot], StringComparison.OrdinalIgnoreCase)) &&
                fields.FirstOrDefault(f => f.TableName.Length == 0) is { } unnamed) unnamed.TableName = source[..dot];
        }
    }

    private static FieldObject Copy(FieldObject field, string name, AggregateFunction? function, int? shareOfLevel, bool? suppress) => new()
    {
        Name = field.Name, FieldName = name, SummaryFunction = function, PercentageOfGroupLevel = shareOfLevel,
        Bounds = field.Bounds, Format = field.Format, SuppressFormula = field.SuppressFormula, SuppressOverride = suppress
    };

    // What stands in for a summary that is not calculated. It has to be a field, as the converter lays out a report footer
    // without fields in another way, and one that the converter knows, as it prints the sum of a Details column in place of
    // an unknown field. The name of a column would put it in that column's footer cell, which ignores the suppression.
    // Groups are numbered from 1, so nothing else has this name.
    private static FieldObject Hidden(FieldObject field) => new()
        { Name = field.Name, FieldName = "Group #0 Name", Bounds = field.Bounds, SuppressOverride = true };

    // Print names a dataset field by its column or formula, with other characters than letters, digits and "_" made "_".
    private static string? NameProblem(ReportDefinition report, string source)
    {
        if (!PrintedSummary.PrintReads(source)) return $"The print does not read a field name such as {source}.";
        int dot = source.IndexOf('.');
        var fields = dot < 0
            ? report.Fields.OfType<FormulaField>().Select(f => f.Name.TrimStart('@'))
            : report.Fields.OfType<DatabaseField>().Where(f => f.TableName.Equals(source[..dot], StringComparison.OrdinalIgnoreCase)).Select(f => f.ColumnName);
        string name = source[(dot < 0 ? 1 : dot + 1)..], printed = RdlConverter.SubreportRdlName("", name);
        return fields.Any(f => !f.Equals(name, StringComparison.OrdinalIgnoreCase) &&
            RdlConverter.SubreportRdlName("", f).Equals(printed, StringComparison.OrdinalIgnoreCase))
            ? $"Another field of the report prints under the same name as {source}." : null;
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
                    int group = section.Type is SectionType.GroupHeader or SectionType.GroupFooter ? section.GroupLevel + 1 : 0;
                    string? problem = summary.Problem;
                    if (problem == null && (summary.TwoFields || summary.ShareOf != null || summary.Source?.StartsWith('@') == true))
                    {
                        if (summary.Owner is int owner && owner != group) problem = "It is stored as the summary of another group.";
                        else if (summary.ShareOf is int share and > 0 && share >= group) problem = "It divides by the total of a group that does not enclose it.";
                        else problem = new[] { summary.Source, summary.Second }.OfType<string>().Select(f => NameProblem(report, f)).FirstOrDefault(p => p != null);
                    }
                    string place = $"{obj.Detail} in {band.Name}";
                    replacements.Add((section, modelIndex, original));
                    if (problem != null)
                    {
                        warnings.Add($"Not printed: {place}. {problem}");
                        section.Objects[modelIndex] = Hidden(original);
                        continue;
                    }
                    var target = (formats ??= new()).Target(original);
                    if (summary is { Operation: 7 or 8, ShareOf: null }) target.PopulationStatistic = true;
                    else Marked.GetValue(formats, _ => new(warnings)).Placements[original.Format.ForeColor!] = (summary, place);
                    bool percentage = summary.ShareOf != null;
                    // The stored Nth largest caption ends with a space.
                    section.Objects[modelIndex] = Copy(original, original.FieldName.TrimEnd(),
                        percentage ? AggregateFunction.Percentage : summary.Operation == 8 ? AggregateFunction.StandardDeviation : AggregateFunction.Variance,
                        percentage && summary.ShareOf > 0 ? summary.ShareOf - 1 : null, original.SuppressOverride);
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
            var (summary, place) = color == null || marked == null ? default : marked.Placements
                .Where(p => color.Contains(p.Key, StringComparison.Ordinal)).Select(p => p.Value).FirstOrDefault();
            string newExpr;
            if (percentage.Success)
            {
                if (summary?.ShareOf is not int share) continue;
                string field = percentage.Groups[1].Value;
                newExpr = TotalScope(value, share, percentage.Groups[2].Value) is { } scope
                    ? $"{RdlType}.{nameof(CalculateShare)}({Calculation(summary, field, null)}, {Calculation(summary, field, scope)})"
                    : marked!.Blank(place, "The printed page does not keep it inside the group whose total it divides by.");
            }
            else if (summary is { TwoFields: true })
                newExpr = SecondField(value, summary.Second!) is { } second
                    ? FormattableString.Invariant($"{RdlType}.{nameof(CalculatePair)}({summary.Operation}, Aggregate({match.Groups[2].Value}), Aggregate({second}))")
                    : marked!.Blank(place, $"The print has no column for its second field {summary.Second}.");
            else
            {
                bool deviation = match.Groups[1].Value == "StDev", population = formats?.IsPopulationStatistic(color) == true;
                newExpr = Calculation(summary ?? new((byte)(population ? deviation ? 8 : 7 : deviation ? 3 : 2)), match.Groups[2].Value, null);
            }
            string oldExpr = value.Value[1..];
            value.Value = "=" + newExpr;
            // Without its style, no border or display rule of a summary that is not calculated prints.
            if (newExpr == "Nothing") style?.Remove();
            else if (style != null)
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

    internal static string? Formula(string[] args)
    {
        if (args.Length != 5 || !byte.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out byte operation) ||
            operation is not (0 or 2 or 3 or 7 or 8 or 13 or 15 or 16 or 17 or 18) ||
            !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int rank) ||
            !int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out int level) ||
            !int.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out int outer)) return null;
        var summary = new PrintedSummary(operation, rank);
        string value = Calculation(summary, args[2], Scope(level));
        if (operation == 0)
            value = $"{RdlType}.{nameof(CalculateShare)}({value}, {Calculation(summary, args[2], Scope(outer))})";
        return PrintEngineCalls.Typed(value, "1");

        static string Scope(int level) => level == 0 ? "DataSet1" : FormattableString.Invariant($"Group{level}");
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

    // The converter reaches some footer cells without their group and then divides by the report. The stored number
    // decides: 0 is the report, n the n-th group, which must be a group of the table that holds the cell.
    private static string? TotalScope(XElement value, int shareOf, string report)
    {
        if (shareOf == 0) return report.StartsWith("DataSet", StringComparison.Ordinal) ? report : "DataSet1";
        XNamespace ns = value.Name.Namespace;
        string group = FormattableString.Invariant($"Group{shareOf}");
        return value.Ancestors(ns + "Table").Any(t => t.Elements(ns + "TableGroups").Elements(ns + "TableGroup").Elements(ns + "Grouping")
            .Any(g => (string?)g.Attribute("Name") == group)) ? group : null;
    }

    // The dataset column of a two-field summary's second input. When the report converts database nulls, the
    // visible column wraps the stored one, as for the first input.
    private static string? SecondField(XElement value, string source)
    {
        XNamespace ns = value.Name.Namespace;
        string? name = value.Ancestors().Select(a => a.Element(ns + "DataSetName")?.Value).FirstOrDefault(n => n != null);
        var sets = value.Document!.Root!.Element(ns + "DataSets")?.Elements(ns + "DataSet").ToArray() ?? [];
        var set = sets.FirstOrDefault(d => (string?)d.Attribute("Name") == name) ?? sets.FirstOrDefault();
        var fields = set?.Element(ns + "Fields")?.Elements(ns + "Field").ToArray() ?? [];
        var stored = fields.FirstOrDefault(f => string.Equals((string?)f.Element(ns + "DataField"), source, StringComparison.OrdinalIgnoreCase));
        if (stored?.Attribute("Name")?.Value is not { } column) return null;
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
        if (operation == 12) return WeightedAverage(first, second);
        var total = new RunningTotalAccumulator(operation, 0, RunningTotalAccumulator.Output.Value, new(ignoreCase: false));
        for (int i = 0; i < first.Count; i++) total.Add(Number(first[i]), Number(second[i]));
        return total.Result();
    }

    // Weights that add up to zero have no average, but binary fractions such as 0.1 + 0.2 - 0.3 leave a remainder. Add up
    // whole numbers of a power of ten, from the shortest text of each number: they neither round, overflow nor underflow.
    private static object? WeightedAverage(IList values, IList weights)
    {
        BigInteger sum = 0, weight = 0;
        int sumPower = 0, weightPower = 0;
        for (int i = 0; i < values.Count; i++)
        {
            if (Number(values[i]) == null || Number(weights[i]) == null) continue;
            var (x, xPower) = Exact(values[i]!);
            var (w, wPower) = Exact(weights[i]!);
            Add(ref sum, ref sumPower, x * w, xPower + wPower);
            Add(ref weight, ref weightPower, w, wPower);
        }
        if (weight.IsZero) return null;
        if (sum.IsZero) return 0m;
        // Thirty digits are more than a decimal keeps.
        int extra = Math.Max(0, 30 - (int)(BigInteger.Log10(BigInteger.Abs(sum)) - BigInteger.Log10(BigInteger.Abs(weight))));
        string text = FormattableString.Invariant($"{sum * BigInteger.Pow(10, extra) / weight}E{sumPower - weightPower - extra}");
        return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal average) && average != 0
            ? average : double.Parse(text, CultureInfo.InvariantCulture);

        static void Add(ref BigInteger total, ref int totalPower, BigInteger digits, int power)
        {
            if (power < totalPower)
            {
                total *= BigInteger.Pow(10, totalPower - power);
                totalPower = power;
            }
            total += digits * BigInteger.Pow(10, power - totalPower);
        }

        static (BigInteger Digits, int Power) Exact(object number)
        {
            string text = number switch
            {
                double d => d.ToString("R", CultureInfo.InvariantCulture),
                float f => f.ToString("R", CultureInfo.InvariantCulture),
                _ => Convert.ToDecimal(number, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)
            };
            int e = text.IndexOf('E'), power = e < 0 ? 0 : int.Parse(text[(e + 1)..], CultureInfo.InvariantCulture);
            string digits = e < 0 ? text : text[..e];
            int point = digits.IndexOf('.');
            if (point >= 0)
            {
                power -= digits.Length - point - 1;
                digits = digits.Remove(point, 1);
            }
            return (BigInteger.Parse(digits, CultureInfo.InvariantCulture), power);
        }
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
