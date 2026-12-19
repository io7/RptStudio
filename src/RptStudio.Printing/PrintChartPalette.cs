using System.Data;
using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace RptStudio.Printing;

// The renderer takes legend brushes from the first category. A dynamic series
// has no point there for the other months. Give each month a static series
// with its own brush and keep the sum in the engine's category scope.
internal static class PrintChartPalette
{
    internal static string Apply(ReportDefinition report, string rdl, DataTable rows)
    {
        if (rows.Rows.Count == 0 || !string.IsNullOrWhiteSpace(report.RecordSelectionFormula) ||
            CultureInfo.CurrentCulture.Calendar is not GregorianCalendar) return rdl;
        var charts = report.Sections.SelectMany(section => section.Objects.OfType<ChartObject>()
            .Select(chart => (section.Type, Chart: chart))).ToArray();
        if (!charts.Any(c => c.Chart.ColorByCategory && c.Chart.Palette.Count > 0)) return rdl;

        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        var plots = document.Descendants(ns + "Chart").ToLookup(plot => (string?)plot.Attribute("Name"));
        bool changed = false;
        foreach (var group in charts.GroupBy(c => RdlConverter.SubreportRdlName("", c.Chart.Name)))
        {
            if (group.ToArray() is not [(SectionType.ReportHeader, var chart)] ||
                chart.Name.Length == 0 || !chart.ColorByCategory || chart.Kind != ChartKind.Column ||
                chart.SeriesFunction != AggregateFunction.Sum || chart.CategoryFields is not [var field] ||
                chart.CategoryConditions is not [GroupCondition.Monthly] || chart.Palette.Count == 0 ||
                plots[group.Key].ToArray() is not [var plot]) continue;

            changed |= ApplyMonthly(plot, rows, chart, RdlConverter.SubreportRdlName("", field),
                RdlConverter.SubreportRdlName("", chart.SeriesField));
        }
        return changed ? document.ToString(SaveOptions.DisableFormatting) : rdl;
    }

    // A field beside the plot gives a report header a table of its own.
    // Its non-repeating header still sees the entire unfiltered dataset.
    private static bool WholeReport(XElement plot)
    {
        XNamespace ns = plot.Name.Namespace;
        var scopes = plot.Ancestors().Where(a => a.Element(ns + "DataSetName") != null).ToArray();
        if (scopes.Length == 0) return true;
        return scopes is [var table] && table.Name == ns + "Table" &&
            table.Parent?.Parent?.Name == ns + "Body" &&
            (string?)table.Element(ns + "DataSetName") == (string?)plot.Element(ns + "DataSetName") &&
            table.Element(ns + "Filters") == null && table.Element(ns + "TableGroups") == null &&
            table.Element(ns + "Details")?.Element(ns + "Grouping") == null &&
            plot.Ancestors(ns + "Header").FirstOrDefault() is { } header && header.Parent == table &&
            (string?)header.Element(ns + "RepeatOnNewPage") == "false";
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

        var sets = plot.Document!.Root!.Element(ns + "DataSets")?.Elements(ns + "DataSet")
            .Where(d => (string?)d.Attribute("Name") == (string?)plot.Element(ns + "DataSetName"));
        if (sets?.ToArray() is not [var set] || set.Element(ns + "Filters") != null) return false;
        DataColumn? Source(string name) =>
            set.Element(ns + "Fields")?.Elements(ns + "Field").Where(f => (string?)f.Attribute("Name") == name)
                .ToArray() is [var field] && field.Element(ns + "DataField")?.Value is { } source &&
            rows.Columns.Cast<DataColumn>().Where(c => c.ColumnName == source).ToArray() is [var found] ? found : null;
        if (Source(date) is not { } column || column.DataType != typeof(DateTime)) return false;
        var value = Source(amount);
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
