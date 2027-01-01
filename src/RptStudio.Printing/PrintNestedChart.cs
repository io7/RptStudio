using System.Collections;
using System.Data;
using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// A report-header chart can name a summary at the second group level. The
// converter only sees the outer group, and cannot distinguish these series.
internal static class PrintNestedChart
{
    internal static async Task<string> ApplyAsync(ReportDefinition report, ReportLayout? layout, string mainRdl,
        string rdl, DataTable rows, IDictionary? parameters, ISet<LayoutObject> drawn)
    {
        if (layout == null || rows.Rows.Count == 0 || CultureInfo.CurrentCulture.Calendar is not GregorianCalendar ||
            !string.IsNullOrWhiteSpace(report.GroupSelectionFormula) ||
            report.Groups.FirstOrDefault()?.TopN is not { DiscardOthers: true, Bottom: false })
            return rdl;
        var sites = layout.Sections.SelectMany(s => s.Objects).Where(o => o.Chart is
            { NestedSumField: not null, Subtitle: "", Footnote: "", Appearance.AutomaticColumns: true }).ToArray();
        if (sites.Length == 0) return rdl;

        var charts = report.Sections.SelectMany(s => s.Objects.OfType<ChartObject>().Select(chart => (s.Type, Chart: chart)))
            .ToLookup(c => RdlConverter.SubreportRdlName("", c.Chart.Name), StringComparer.OrdinalIgnoreCase);
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        var plots = document.Descendants(ns + "Chart").ToLookup(p => (string?)p.Attribute("Name"), StringComparer.OrdinalIgnoreCase);
        int[]? order = null;
        foreach (var site in sites)
        {
            string name = RdlConverter.SubreportRdlName("", site.Name);
            if (site.Name.Length == 0 || sites.Count(s => s.Name == site.Name) != 1 ||
                charts[name].ToArray() is not [(SectionType.ReportHeader, var chart)] ||
                chart.Name != site.Name || chart.Bounds != site.Bounds || plots[name].ToArray() is not [var plot] ||
                !PrintChartPalette.WholeReport(plot) || plot.Parent == null) continue;

            // The rank orders categories, but cannot say which date printed first
            // within a month. Read the report's actual order including detail sorts.
            if (order == null)
            {
                var positions = await SelectionProbe.GroupRowsAsync(report, mainRdl, rows, parameters, [], includeSortsWithoutDetails: true);
                order = Enumerable.Range(0, positions.Length).Where(i => positions[i] != null)
                    .OrderBy(i => positions[i]!.RecordNumber).ToArray();
            }
            var categories = PrintNestedSeries.Read(report, rows, site.Chart!.NestedSumField!, order);
            if (categories != null && Replace(plot, chart, categories)) drawn.Add(site);
        }
        return drawn.Count == 0 ? rdl : document.ToString(SaveOptions.DisableFormatting);
    }

    private static bool Replace(XElement plot, ChartObject chart, IReadOnlyList<PrintNestedSeries.Category> categories)
    {
        XNamespace ns = plot.Name.Namespace;
        double width = chart.Bounds.Width / 20d, height = chart.Bounds.Height / 20d;
        if (chart.Kind != ChartKind.Column || chart.Stacking != ChartStacking.None || chart.Palette.Count == 0 ||
            !chart.ShowLegend || chart.LegendPosition != ChartLegendPosition.Right || chart.CategoryAxisGridLines ||
            !chart.ValueAxisGridLines || plot.Element(ns + "Action") != null ||
            (string?)plot.Element(ns + "Height") != PrintChartShapes.Points(height) ||
            (string?)plot.Element(ns + "Width") != PrintChartShapes.Points(width) ||
            new[] { chart.Title, chart.ValueAxisTitle, chart.CategoryAxisTitle }.Any(t => t.Length > 1024 || t.Any(char.IsControl)))
            return false;

        // Each month contributes one column per category. Equal first dates
        // share a legend entry. Different dates can have identical month text.
        var points = categories.SelectMany(c => c.Points).ToArray();
        var dates = points.Select(p => p.FirstDate).Distinct().ToArray();
        var labels = dates.Select(d => d.ToString(PrintGroupNames.MonthlyPattern, CultureInfo.InvariantCulture)).ToArray();
        var slots = dates.Select((date, index) => (date, index)).ToDictionary(p => p.date, p => p.index);
        string Color(int index) => chart.Palette[index % chart.Palette.Count];

        // RptStudio fits a logarithmic axis to the positive sums. A column
        // exactly on a power of ten must still stand above the baseline.
        double minimum = (double)points.Min(p => p.Value), maximum = (double)points.Max(p => p.Value);
        if (minimum < 0.01 || maximum > 1e12) return false;
        int low = (int)Math.Ceiling(Math.Log10(minimum)) - 1, high = (int)Math.Ceiling(Math.Log10(maximum));
        string Tick(int i) => Math.Pow(10, i).ToString("0.###", CultureInfo.InvariantCulture);

        static double Size(ChartFont font) => font is { Name: "Arial", SizePt: > 0, Italic: false } ? font.SizePt.Value : 0;
        double label = Size(chart.CategoryLabelFont), title = Size(chart.TitleFont), axis = Size(chart.ValueAxisTitleFont);
        if (label < 4 || title < 4 || axis < 4 || Size(chart.LegendFont) < 4 || Size(chart.ValueLabelFont) < 4 ||
            chart.CategoryAxisTitle.Length > 0 && Size(chart.CategoryAxisTitleFont) != axis) return false;
        // The measured plot reserves a fifth of the frame above the grid and
        // space for up to three lines below. Each cluster uses 86% of its slot.
        double margin = width * 0.012, gap = width * 0.009;
        double key = Math.Min(Size(chart.LegendFont), Math.Max(4, Math.Floor(height / (1.5 * Math.Ceiling(labels.Length / 2d) + 4))));
        if (NestedChartLabels.Legend(labels, height - 4 * key, width / 3, key) is not { } legend) return false;
        double legendLeft = width - margin - legend.Width;
        double ticksLeft = margin + axis;
        double left = ticksLeft + Enumerable.Range(low, high - low + 1)
            .Max(i => PrintUserColumnChart.Width(Tick(i), label)) + gap;
        double right = legendLeft - gap * 1.65;
        double top = height * 0.20, bottom = height * 0.806;
        double slot = (right - left) / categories.Count;
        double bar = slot * 0.86 / dates.Length;
        if (margin < axis * 0.4 || bar < 0.25 || (bottom - top) / (high - low) < label * 1.4 ||
            PrintUserColumnChart.Width(chart.ValueAxisTitle, axis) * 1.15 > bottom - top ||
            PrintUserColumnChart.Width(chart.CategoryAxisTitle, axis) * 1.15 > right - left) return false;
        double titleRoom = legendLeft - 2 * margin;
        title = Math.Min(title, titleRoom / Math.Max(1, PrintUserColumnChart.Width(chart.Title, 1) * 1.13));
        if (title < 4 || title * 1.4 > top) return false;

        var shapes = new PrintChartShapes(plot);
        // The palette can include white. Outline both the column and its key.
        XElement Brush(int index)
        {
            var style = shapes.Stroke(0.12);
            style.Add(new XElement(ns + "BackgroundColor", Color(index)));
            return style;
        }
        if (chart.Title.Length > 0)
            shapes.Text(chart.Title, chart.TitleFont, title, margin, 0, titleRoom, top * 0.7);
        if (chart.ValueAxisTitle.Length > 0)
            shapes.Text(chart.ValueAxisTitle, chart.ValueAxisTitleFont, axis, margin - axis * 0.4, top, axis * 1.4, bottom - top, turned: true);
        double room = height - bottom - gap;
        if (chart.CategoryAxisTitle.Length > 0)
        {
            room -= axis * 1.5;
            shapes.Text(chart.CategoryAxisTitle, chart.CategoryAxisTitleFont, axis, left, height - axis * 1.5, right - left, axis * 1.5);
        }

        double Y(double exponent) => bottom - (exponent - low) / (high - low) * (bottom - top);
        for (int i = low; i <= high; i++)
        {
            double y = Y(i);
            if (i > low && i < high) shapes.Draw("Line", left, y, right - left, 0, shapes.Stroke(0.36));
            shapes.Text(Tick(i), chart.ValueLabelFont, label, ticksLeft, y - label * 0.7,
                left - gap - ticksLeft, label * 1.4, "Right");
        }
        shapes.Draw("Rectangle", left, top, right - left, bottom - top, shapes.Stroke(0.36));
        for (int i = 0; i < categories.Count; i++)
        {
            double x = left + i * slot;
            var lines = NestedChartLabels.Wrap(categories[i].Label, slot * 0.91, label, 3);
            if (lines == null || lines.Length * label * 1.25 > room) return false;
            for (int n = 0; n < lines.Length; n++)
                shapes.Text(lines[n], chart.CategoryLabelFont, label, x, bottom + gap + n * label * 1.25, slot, label * 1.25);
            foreach (var point in categories[i].Points)
            {
                int index = slots[point.FirstDate];
                double y = Y(Math.Log10((double)point.Value));
                if (bottom - y < 0.01) return false;
                shapes.Draw("Rectangle", x + slot * 0.07 + bar * index, y, bar, bottom - y, Brush(index));
            }
        }

        double cell = legend.Width / legend.Columns, start = (height - legend.Rows * legend.Pitch) / 2;
        shapes.Draw("Rectangle", legendLeft, start - key * 1.35, legend.Width, height - 2 * start + key * 2.7, shapes.Stroke(0.12));
        for (int i = 0; i < labels.Length; i++)
        {
            double x = legendLeft + i % legend.Columns * cell + key;
            double y = start + i / legend.Columns * legend.Pitch;
            shapes.Draw("Rectangle", x, y + key / 4, key, key, Brush(i));
            shapes.Text(labels[i], chart.LegendFont, key, x + key * 1.5, y, cell - key * 2.5, legend.Pitch, "Left");
        }
        plot.ReplaceWith(shapes.Frame);
        return true;
    }
}
