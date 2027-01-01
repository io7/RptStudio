using System.Data;
using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;

namespace RptStudio.Printing;

// The renderer takes legend brushes from the first category. A dynamic series
// has no point there for the other months. Give each month a static series
// with its own brush and keep the sum in the engine's category scope.
internal static class PrintChartPalette
{
    // The user-defined style draws one column per category. Only count rows
    // that passed the record selection.
    internal static bool NeedsSelection(ReportDefinition report, ReportLayout? layout) =>
        !string.IsNullOrWhiteSpace(report.RecordSelectionFormula) && ColumnCharts(layout).Any();

    private static IEnumerable<LayoutObject> ColumnCharts(ReportLayout? layout) =>
        layout?.Sections.SelectMany(section => section.Objects)
            .Where(o => o.Chart?.UserDefined == true) ?? [];

    // selected holds the row numbers the record selection keeps, when they are known.
    internal static string Apply(ReportDefinition report, string rdl, DataTable rows, ReportLayout? layout = null,
        ISet<int>? selected = null)
    {
        if (rows.Rows.Count == 0 || CultureInfo.CurrentCulture.Calendar is not GregorianCalendar) return rdl;
        var charts = report.Sections.SelectMany(section => section.Objects.OfType<ChartObject>()
            .Select(chart => (section.Type, Chart: chart))).ToArray();
        if (!charts.Any(c => c.Chart.ColorByCategory && c.Chart.Palette.Count > 0)) return rdl;

        var columnCharts = ColumnCharts(layout).ToArray();
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        var plots = document.Descendants(ns + "Chart").ToLookup(plot => (string?)plot.Attribute("Name"));
        bool changed = false;
        foreach (var group in charts.GroupBy(c => RdlConverter.SubreportRdlName("", c.Chart.Name)))
        {
            if (group.ToArray() is not [(var section, var chart)] ||
                chart.Name.Length == 0 || !chart.ColorByCategory || chart.Kind != ChartKind.Column ||
                chart.SeriesFunction != AggregateFunction.Sum || chart.CategoryFields is not [var field] ||
                chart.Palette.Count == 0 || plots[group.Key].ToArray() is not [var plot]) continue;

            if (section is (SectionType.ReportHeader or SectionType.ReportFooter) &&
                columnCharts.Any(o => o.Name == chart.Name && o.Bounds == chart.Bounds) &&
                ApplyUserDefined(report, plot, rows, selected, chart,
                    Name(field), Name(chart.SeriesField)))
            {
                changed = true;
                continue;
            }
            if (section != SectionType.ReportHeader || chart.CategoryConditions is not [GroupCondition.Monthly] ||
                !string.IsNullOrWhiteSpace(report.RecordSelectionFormula)) continue;

            changed |= ApplyMonthly(plot, PrintAllRecords.Records(plot, rows), chart, Name(field),
                Name(chart.SeriesField));
        }
        return changed ? document.ToString(SaveOptions.DisableFormatting) : rdl;

        string Name(string field) => PrintFieldNames.OfChart(report, field);
    }

    // A field beside the plot gives a report header a table of its own.
    // Its non-repeating header still sees the entire unfiltered dataset.
    // The report footer is the footer of the detail table, over every record.
    internal static bool WholeReport(XElement plot)
    {
        XNamespace ns = plot.Name.Namespace;
        var scopes = plot.Ancestors().Where(a => a.Element(ns + "DataSetName") != null).ToArray();
        if (scopes.Length == 0) return true;
        if (scopes is not [var table] || table.Name != ns + "Table" ||
            table.Parent?.Parent?.Name != ns + "Body" ||
            !PrintAllRecords.ReadsAll(plot) && (string?)table.Element(ns + "DataSetName") != (string?)plot.Element(ns + "DataSetName") ||
            table.Element(ns + "Filters") != null) return false;
        if (plot.Ancestors(ns + "Footer").FirstOrDefault() is { } footer && footer.Parent == table)
            return (string?)table.Attribute("Name") == "Table1" &&
                (string?)footer.Element(ns + "RepeatOnNewPage") != "true";
        return table.Element(ns + "TableGroups") == null &&
            table.Element(ns + "Details")?.Element(ns + "Grouping") == null &&
            plot.Ancestors(ns + "Header").FirstOrDefault() is { } header && header.Parent == table &&
            (string?)header.Element(ns + "RepeatOnNewPage") == "false";
    }

    // The dataset column behind a field of the converted report.
    private static DataColumn? Source(XElement set, DataTable rows, string name)
    {
        XNamespace ns = set.Name.Namespace;
        return set.Element(ns + "Fields")?.Elements(ns + "Field").Where(f => (string?)f.Attribute("Name") == name)
            .ToArray() is [var field] && field.Element(ns + "DataField")?.Value is { } source &&
            rows.Columns.Cast<DataColumn>().Where(c => c.ColumnName == source).ToArray() is [var found] ? found : null;
    }

    private static XElement? DataSet(XElement plot)
    {
        XNamespace ns = plot.Name.Namespace;
        var sets = plot.Document!.Root!.Element(ns + "DataSets")?.Elements(ns + "DataSet")
            .Where(d => (string?)d.Attribute("Name") == (string?)plot.Element(ns + "DataSetName"));
        return sets?.ToArray() is [var set] ? set : null;
    }

    // With database nulls converted, a field is an expression over its column,
    // which the dataset reads under another name.
    private static string Stored(XElement set, string name)
    {
        XNamespace ns = set.Name.Namespace;
        var values = set.Element(ns + "Fields")?.Elements(ns + "Field").Where(f => (string?)f.Attribute("Name") == name)
            .Select(f => (string?)f.Element(ns + "Value")).ToArray();
        string prefix = $"=IIf(Fields!{name}_Stored";
        if (values is not [{ } value] || !value.StartsWith(prefix, StringComparison.Ordinal)) return name;
        int end = value.IndexOf(".Value <> Nothing, ", StringComparison.Ordinal);
        return end < 0 ? name : value["=IIf(Fields!".Length..end];
    }

    // One column for each value of a text field, or for each day or month of a date,
    // in the group's order. Anything else keeps the engine's chart.
    private static bool ApplyUserDefined(ReportDefinition report, XElement plot, DataTable rows, ISet<int>? selected,
        ChartObject chart, string category, string amount)
    {
        XNamespace ns = plot.Name.Namespace;
        if (!string.IsNullOrWhiteSpace(report.GroupSelectionFormula) || report.Groups.Any(PrintTopN.Chooses) ||
            plot.Descendants(ns + "Filters").Any() || !WholeReport(plot) || DataSet(plot) is not { } set ||
            // The dataset's only filter is the record selection.
            set.Element(ns + "Filters") != null && selected == null ||
            Source(set, rows, Stored(set, category)) is not { } key ||
            Source(set, rows, Stored(set, amount)) is not { } value) return false;

        var group = report.Groups.FirstOrDefault(g => PrintFieldNames.OfChart(report, g.FieldName) == category);
        var condition = chart.CategoryConditions is [var own] && own != GroupCondition.EachValue
            ? own : group?.Condition ?? GroupCondition.EachValue;
        // Named groups have an order of their own, both in a chart on the group and in one on the group's field.
        string PrintName(string field) => PrintFieldNames.Own(report, field) ?? RdlConverter.SubreportRdlName("", field.StartsWith('@') ? field[1..] : field[(field.IndexOf('.') + 1)..]);
        if (report.Groups.Any(g => PrintGroupOrders.For(g) is { } named && (g == group || PrintName(named.Field) == category))) return false;
        if (group != null && (group.SortOrderFormula != null || group.TopN != null ||
            group.SortOrder is not (GroupSortOrder.Ascending or GroupSortOrder.Descending))) return false;

        if (key.DataType == typeof(DateTime) ? condition is not (GroupCondition.Daily or GroupCondition.Monthly)
            : key.DataType != typeof(string) || condition != GroupCondition.EachValue) return false;
        if (!new[] { typeof(decimal), typeof(double), typeof(float), typeof(int), typeof(long), typeof(short), typeof(byte) }
            .Contains(value.DataType)) return false;

        var totals = new SortedDictionary<object, (string Label, decimal Total)>(Comparer<object>.Create((a, b) =>
            a is string text ? StringComparer.CurrentCultureIgnoreCase.Compare(text, (string)b) : ((DateTime)a).CompareTo((DateTime)b)));
        for (int i = 0; i < rows.Rows.Count; i++)
        {
            if (selected != null && !selected.Contains(i)) continue;
            var row = rows.Rows[i];
            object id;
            string label;
            if (row[key] is DateTime day)
            {
                var start = condition == GroupCondition.Monthly ? new DateTime(day.Year, day.Month, 1) : day.Date;
                (id, label) = (start, condition == GroupCondition.Monthly
                    ? start.ToString(PrintGroupNames.MonthlyPattern, CultureInfo.InvariantCulture)
                    : MachineFormats.Current.ShortDate(start));
            }
            else if (row[key] is string text) (id, label) = (text, text);
            else return false;
            // A sum passes over a null, and its group still has a column.
            var cell = row[value] == DBNull.Value ? 0 : row[value];
            double number = Convert.ToDouble(cell, CultureInfo.InvariantCulture);
            if (!(number >= 0 && number <= 1e15)) return false;
            if (totals.TryGetValue(id, out var sum))
            {
                // Which spelling names a group that differs only in case is not known.
                if (sum.Label != label) return false;
            }
            else if (totals.Count == Math.Min(chart.Palette.Count, 32)) return false;
            totals[id] = (label, sum.Total + Convert.ToDecimal(cell, CultureInfo.InvariantCulture));
        }
        var columns = totals.Values.ToList();
        if (group?.SortOrder == GroupSortOrder.Descending) columns.Reverse();
        return PrintUserColumnChart.Replace(plot, chart, columns);
    }

    private static bool ApplyMonthly(XElement plot, DataTable rows, ChartObject chart, string date, string amount)
    {
        var palette = chart.Palette;
        XNamespace ns = plot.Name.Namespace;
        string start = $"DateSerial(Year(Fields!{date}.Value), Month(Fields!{date}.Value), 1)";
        string label = $"=Format({start}, \"yyyy-MM\")";
        bool Monthly(XElement group) =>
            group.Descendants(ns + "GroupExpression").Select(x => x.Value).ToArray() is [var key] && key == label &&
            group.Descendants(ns + "SortExpression").Select(x => x.Value).ToArray() is [var sort] && sort == "=" + start &&
            !group.Descendants(ns + "Direction").Any() && (string?)group.Element(ns + "Label") == label;

        // Changing the series is safe only for a full-report monthly sum with
        // the same unfiltered, chronological level on both axes.
        if ((string?)plot.Element(ns + "Subtype") != "Stacked" || plot.Descendants(ns + "Filters").Any() ||
            !WholeReport(plot) ||
            plot.Descendants(ns + "DynamicCategories").ToArray() is not [var categories] || !Monthly(categories) ||
            plot.Descendants(ns + "DynamicSeries").ToArray() is not [var dynamicSeries] || !Monthly(dynamicSeries) ||
            plot.Descendants(ns + "ChartSeries").ToArray() is not [var series] ||
            series.Descendants(ns + "DataPoint").ToArray() is not [var point] || point.Element(ns + "Style") != null ||
            point.Descendants(ns + "Value").ToArray() is not [var sum] || sum.Value != $"=Sum(Fields!{amount}.Value)") return false;

        if (DataSet(plot) is not { } set || set.Element(ns + "Filters") != null) return false;
        if (Source(set, rows, date) is not { } column || column.DataType != typeof(DateTime)) return false;
        var value = Source(set, rows, amount);
        bool whole = value?.DataType == typeof(decimal);
        var months = new SortedDictionary<DateTime, decimal>();
        foreach (DataRow row in rows.Rows)
        {
            if (row[column] is not DateTime day) return false;
            var month = new DateTime(day.Year, day.Month, 1);
            months.TryGetValue(month, out decimal total);
            // Other numeric types, missing values and negative or fractional data
            // retain the engine's own aggregation, axis scaling and formatting.
            if (whole && row[value!] is decimal n && n >= 0 && n <= int.MaxValue - total && decimal.Truncate(n) == n)
                total += n;
            else whole = false;
            months[month] = total;
            // Bound the size of the expanded chart, even with a malformed template.
            if (months.Count > palette.Count || months.Count > 32) return false;
        }

        if (whole && PrintMonthlyChart.Replace(plot, chart, months)) return true;
        var members = new XElement(ns + "StaticSeries");
        foreach (var (key, color) in months.Keys.Zip(palette))
        {
            string month = key.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            members.Add(new XElement(ns + "StaticMember", new XElement(ns + "Label", month)));
            var copy = new XElement(series);
            copy.Descendants(ns + "Value").Single().Value =
                $"=Sum(IIf(Format(Fields!{date}.Value, \"yyyy-MM\") = \"{month}\", Fields!{amount}.Value, 0))";
            copy.Descendants(ns + "DataPoint").Single().Add(
                new XElement(ns + "Style", new XElement(ns + "BackgroundColor", color)));
            series.AddBeforeSelf(copy);
        }
        dynamicSeries.ReplaceWith(members);
        series.Remove();
        return true;
    }
}
