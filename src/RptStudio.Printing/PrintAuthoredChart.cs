using System.Collections;
using System.Data;
using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;

namespace RptStudio.Printing;

// A chart that RptStudio can edit: one category field and one or two summarised number
// fields over the report's records. The engine's chart takes one series and draws a
// summary over no values as zero, so RptStudio draws these charts itself, as report
// items: bars, lines and areas on a value axis, or one pie or doughnut per value.
// A category or value without data is left out and named under the chart, and a chart
// that cannot be drawn prints a notice in its place. The layout is RptStudio's own;
// no Crystal print of these chart types is on record to measure it against.
internal static class PrintAuthoredChart
{
    private const double Strip = 0.5; // the width of the strips that fill an area, a pie or a doughnut
    private const int MostCategories = 60;
    private static readonly Type[] Numbers =
        [typeof(decimal), typeof(double), typeof(float), typeof(int), typeof(long), typeof(short), typeof(byte)];

    internal static bool NeedsSelection(ReportDefinition report, ReportLayout? layout) =>
        !string.IsNullOrWhiteSpace(report.RecordSelectionFormula) && Authored(layout).Any();

    private static IEnumerable<LayoutObject> Authored(ReportLayout? layout) =>
        layout?.Sections.SelectMany(section => section.Objects)
            .Where(o => o.Chart is { Type: not null, Data.Editable: true }) ?? [];

    private static bool SelectedGroups(ReportDefinition report) =>
        !string.IsNullOrWhiteSpace(report.GroupSelectionFormula) || report.Groups.Any(PrintTopN.Chooses) || PrintTopN.DiscardsByOrder(report);

    // The authored category retains the table name even when the converted chart
    // has only the column name. Two tables can have a column with the same name.
    private static int GroupLevel(ReportDefinition report, ChartDefinition chart)
    {
        string category = chart.Data!.Categories[0].Name;
        string? physical = PlacedFieldBindings.PhysicalField(report, category) is { } field ? field.TableName + "." + field.ColumnName : null;
        return report.Groups.FindIndex(group =>
        {
            string name = PrintGroupOrders.For(group)?.Field ?? PrintGroupOrders.Qualified(group);
            return name.Equals(category, StringComparison.OrdinalIgnoreCase) || name.Equals(physical, StringComparison.OrdinalIgnoreCase) ||
                !name.Contains('.') && name.Equals(NativeChart.Column(category), StringComparison.OrdinalIgnoreCase);
        });
    }

    internal sealed record GroupOrder(DataTable Rows, int[] Indices, SelectionProbe.GroupRow?[] Positions);

    // Group selection has already removed rows. Top N still leaves rows in the dataset
    // for report totals, so follow the detail table's filters and order, once for all charts.
    internal static async Task<GroupOrder?> GroupOrderAsync(ReportDefinition report, string rdl, DataTable rows,
        ReportLayout? layout, IDictionary? parameters)
    {
        if (report.Groups.Count == 0 || !Authored(layout).Any(site => GroupLevel(report, site.Chart!) >= 0)) return null;
        if (rows.Rows.Count == 0) return new(rows, [], []);
        // An unresolved ranking prints all the groups with a warning. Do not chart them as the chosen N.
        if (report.Groups.Any(g => g.TopN != null && !rows.Columns.Contains(RdlConverter.TopNRankField(g.Level)))) return null;
        try
        {
            var positions = await SelectionProbe.GroupRowsAsync(report, rdl, rows, parameters, [], includeSortsWithoutDetails: true);
            return new(rows, Enumerable.Range(0, positions.Length).Where(i => positions[i] != null)
                .OrderBy(i => positions[i]!.RecordNumber).ToArray(), positions);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidDataException)
        {
            return null;
        }
    }

    // The value of one summary for each category; null where no record has a value.
    internal sealed record Series(string Label, decimal?[] Values, int[] Missing);

    internal sealed record Data(IReadOnlyList<string> Categories, IReadOnlyList<Series> Series, int Uncategorised)
    {
        internal static readonly Data Empty = new([], [], 0);
    }

    // rows is null when the print has no records; selected holds the rows the record selection keeps.
    // In a subreport a chart of two values says that it is not printed, rather than print one of them.
    internal static string Apply(ReportDefinition report, string rdl, DataTable? rows, ReportLayout? layout, ISet<int>? selected,
        bool subreport = false, GroupOrder? groupOrder = null)
    {
        var authored = Authored(layout).ToArray();
        if (authored.Length == 0) return rdl;
        bool selectedGroups = SelectedGroups(report);
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        var plots = document.Descendants(ns + "Chart").ToLookup(plot => (string?)plot.Attribute("Name"));
        bool changed = false;
        foreach (var site in authored)
        {
            var section = layout!.Sections.First(s => s.Objects.Contains(site));
            if ((uint)section.FileIndex >= report.Sections.Count || site.Name.Length == 0) continue;
            var file = report.Sections[section.FileIndex];
            if (file.Objects.OfType<ChartObject>().Where(c => c.Name == site.Name && c.Bounds == site.Bounds).ToArray() is not [var chart] ||
                plots[RdlConverter.SubreportRdlName("", site.Name)].ToArray() is not [var plot]) continue;
            string? problem = null;
            var data = Data.Empty;
            if (subreport)
                problem = "RptStudio prints this chart in the main report only.";
            else if (file.Type is not (SectionType.ReportHeader or SectionType.ReportFooter))
                problem = "RptStudio prints this chart in the report header or report footer only.";
            else if (report.Groups.Count == 0 && selectedGroups)
                problem = "RptStudio does not print this chart in a report with a group selection.";
            // There a chart of one value keeps the report engine's print. The engine would print
            // only one of two values, so such a chart says that it is not printed.
            if (problem != null && site.Chart!.Data!.Values.Count == 1) continue;
            if (problem == null)
            {
                // With no records there is nothing to select from.
                int level = GroupLevel(report, site.Chart!);
                bool records = rows is { Rows.Count: > 0 };
                if (records && !string.IsNullOrWhiteSpace(report.RecordSelectionFormula) && selected == null)
                    problem = "RptStudio cannot apply the record selection to this chart.";
                else if (records && level >= 0 && groupOrder == null)
                    problem = "RptStudio cannot determine which groups print and in what order for this chart.";
                else if (!WholeReport(plot, selectedGroups) || DataSet(plot, filtered: !records || selected != null) is not { } set)
                    problem = "RptStudio cannot read this chart's records.";
                else if (level >= 0 && groupOrder != null)
                {
                    // The probe has applied both selections. An outer group's subtotal
                    // also includes records in its hidden inner groups.
                    if (level < report.Groups.Count - 1 && PrintAllRecords.ReadsAll(plot) && groupOrder.Indices.Length > 0)
                    {
                        if (PrintAllRecords.GroupRecords(groupOrder.Rows, groupOrder.Indices, level) is { } members)
                            (data, problem) = Read(report, set, members.Records, null, groupOrder, site.Chart!, members.Members);
                        else problem = "RptStudio cannot read this chart's records.";
                    }
                    else (data, problem) = Read(report, set, groupOrder.Rows, null, groupOrder, site.Chart!);
                }
                else if (rows != null)
                    (data, problem) = Read(report, set, rows, selected, null, site.Chart!);
            }
            Draw(plot, chart, site.Chart!, data, problem);
            changed = true;
        }
        return changed ? document.ToString(SaveOptions.DisableFormatting) : rdl;
    }

    internal static string SeriesLabel(ChartValue value) =>
        ChartTypes.SummaryName(value.Operation) + " of " + NativeChart.Column(value.Field.Name);

    private static (Data, string?) Read(ReportDefinition report, XElement set, DataTable rows, ISet<int>? selected,
        GroupOrder? groupOrder, ChartDefinition definition, (int Index, int Visible)[]? members = null)
    {
        var spec = definition.Data!;
        // Without records the dataset has no columns to look in.
        if (rows.Rows.Count == 0 || groupOrder is { Indices.Length: 0 } || selected is { Count: 0 }) return (Data.Empty, null);
        DataColumn? Column(string field) => FieldColumn(report, set, rows, field);
        var columns = spec.Values.Select(v => Column(v.Field.Name)).ToArray();
        // Count counts the records with a value of any type. A column with no value at all is read
        // as text, and is a column of missing numbers.
        bool Usable(DataColumn? column, ChartValue value) => column != null && (Numbers.Contains(column.DataType) ||
            value.Operation == 6 || rows.Rows.Cast<DataRow>().All(row => row[column] == DBNull.Value));
        if (Column(spec.Categories[0].Name) is not { } key || columns.Where((column, s) => !Usable(column, spec.Values[s])).Any())
            return (Data.Empty, "RptStudio cannot find this chart's fields in the printed records.");

        int level = groupOrder == null ? -1 : GroupLevel(report, definition);
        var gathered = level >= 0 && PrintTopN.Gathers(report.Groups[level]) ? report.Groups[level] : null;
        var rank = gathered == null ? null : groupOrder!.Rows.Columns[RdlConverter.TopNRankField(gathered.Level)];
        // The combined category can have the same caption as a real group.
        var others = new object();

        // One entry per category value, with the values of each series that are present.
        var groups = new SortedDictionary<object, (string Label, List<decimal>[] Values, int[] Missing, int Instance)>(Comparer<object>.Create(Compare));
        var records = members ?? (groupOrder?.Indices ?? Enumerable.Range(0, rows.Rows.Count)).Select(i => (Index: i, Visible: i));
        int uncategorised = 0;
        foreach (var (i, visible) in records)
        {
            if (selected != null && !selected.Contains(i)) continue;
            var row = rows.Rows[i];
            (object Id, string Label)? category;
            bool combine = false;
            if (gathered?.TopN is { } ranking)
            {
                if (rank == null || groupOrder!.Rows.Rows[visible][rank] is not int position)
                    return (Data.Empty, "RptStudio cannot determine the group ranking for this chart.");
                combine = position > ranking.Count;
            }
            try { category = combine ? (others, gathered!.TopN!.OthersName) : Category(row[key]); }
            catch (OverflowException) { return (Data.Empty, "A category is too large for RptStudio to chart."); }
            if (category is not var (id, label))
            {
                uncategorised++;
                continue;
            }
            if (!groups.TryGetValue(id, out var group))
            {
                if (groups.Count == MostCategories)
                    return (Data.Empty, $"RptStudio prints a chart with up to {MostCategories} categories.");
                int instance = groupOrder?.Positions[visible]!.Levels[level] ?? 0;
                group = (label, columns.Select(_ => new List<decimal>()).ToArray(), new int[columns.Length], instance);
                groups.Add(id, group);
            }
            for (int s = 0; s < columns.Length; s++)
            {
                var cell = row[columns[s]!];
                if (cell == DBNull.Value || cell is double d && !double.IsFinite(d) || cell is float f && !float.IsFinite(f))
                {
                    group.Missing[s]++;
                    continue;
                }
                if (spec.Values[s].Operation == 6) group.Values[s].Add(0);
                else try { group.Values[s].Add(Convert.ToDecimal(cell, CultureInfo.InvariantCulture)); }
                catch (OverflowException) { return (Data.Empty, "A value is too large for RptStudio to chart."); }
            }
        }
        // An interval or a named group can hold several categories. Keep their key order
        // within the first printed instance, independent of the order of its details.
        var list = groups.Values.OrderBy(g => g.Instance).ToArray();
        Series[] series;
        try
        {
            series = spec.Values.Select((value, s) => new Series(SeriesLabel(value),
                list.Select(g => Summarise(value.Operation, g.Values[s])).ToArray(), list.Select(g => g.Missing[s]).ToArray())).ToArray();
        }
        catch (OverflowException) { return (Data.Empty, "A value is too large for RptStudio to chart."); }
        if (series.SelectMany(s => s.Values).Any(v => Math.Abs(v ?? 0) > MostValue))
            return (Data.Empty, "A value is too large for RptStudio to chart.");
        return (new(list.Select(g => g.Label).ToArray(), series, uncategorised), null);
    }

    // The records' column of a table-qualified field. The report reads a short column name from the
    // first table that has it, so a chart never takes another table's column of the same name. A
    // column may carry the table's own name where the chart names the table's alias.
    internal static DataColumn? FieldColumn(ReportDefinition report, XElement set, DataTable rows, string field)
    {
        var named = rows.Columns.Cast<DataColumn>().Where(c => string.Equals(c.ColumnName, field, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (named is [var exact]) return exact;
        var found = Source(set, rows, Stored(set, PrintFieldNames.Own(report, field) ?? RdlConverter.SubreportRdlName("", NativeChart.Column(field))));
        if (found == null || !found.ColumnName.Contains('.') || string.Equals(found.ColumnName, field, StringComparison.OrdinalIgnoreCase))
            return found;
        return PlacedFieldBindings.PhysicalField(report, field) is { } physical &&
            string.Equals(found.ColumnName, physical.TableName + "." + physical.ColumnName, StringComparison.OrdinalIgnoreCase) ? found : null;
    }

    private static decimal? Summarise(byte operation, List<decimal> values) => operation switch
    {
        6 => values.Count,
        _ when values.Count == 0 => null,
        0 => values.Sum(),
        1 => values.Sum() / values.Count,
        4 => values.Max(),
        5 => values.Min(),
        _ => null
    };

    private static (object Id, string Label)? Category(object cell) => cell switch
    {
        string text => (text, text),
        DateTime day => (day.Date, MachineFormats.Current.ShortDate(day.Date)),
        bool flag => (flag ? 1m : 0m, flag ? "True" : "False"),
        double d when !double.IsFinite(d) => null,
        float f when !float.IsFinite(f) => null,
        decimal or double or float or int or long or short or byte =>
            (Convert.ToDecimal(cell, CultureInfo.InvariantCulture), Convert.ToDecimal(cell, CultureInfo.InvariantCulture)
                .ToString("0.############", CultureInfo.InvariantCulture)),
        _ => null
    };

    private static int Compare(object a, object b) => (a, b) switch
    {
        (string x, string y) => StringComparer.CurrentCultureIgnoreCase.Compare(x, y) is var c and not 0 ? c : string.CompareOrdinal(x, y),
        (DateTime x, DateTime y) => x.CompareTo(y),
        (decimal x, decimal y) => x.CompareTo(y),
        _ => string.CompareOrdinal(a.GetType().Name, b.GetType().Name)
    };

    // A decimal ends at 7.9e28. A stack of two values, its axis and a pie of 60 categories fit under that.
    private const decimal MostValue = 1e27m;

    // The value axis: up to eight equal steps of 1, 2, 4 or 5 times a power of ten that
    // include zero and every value. A decimal has 28 decimal places, so the step stays above that.
    internal static (decimal Low, decimal High, decimal Step) Scale(decimal low, decimal high)
    {
        low = Math.Min(low, 0);
        high = Math.Max(high, 0);
        if (high == low) high = low + 1;
        decimal range = high - low;
        int exponent = Math.Max((int)Math.Floor(Math.Log10((double)range / 8)), -26);
        decimal power = 1;
        for (int i = 0; i < Math.Abs(exponent); i++) power = exponent < 0 ? power / 10 : power * 10;
        foreach (decimal step in new[] { 1, 2, 4, 5, 10, 20, 40, 50, 100 }.Select(n => n * power))
        {
            decimal from = Math.Floor(low / step) * step, to = Math.Ceiling(high / step) * step;
            if ((to - from) / step <= 8) return (from, to, step);
        }
        throw new InvalidOperationException("No axis step fits the values.");
    }

    private static void Draw(XElement plot, ChartObject chart, ChartDefinition definition, Data data, string? problem)
    {
        var type = definition.Type!;
        double width = Length(plot.Element(plot.Name.Namespace + "Width")) ?? chart.Bounds.Width / 20d;
        double height = Length(plot.Element(plot.Name.Namespace + "Height")) ?? chart.Bounds.Height / 20d;
        var shapes = new PrintChartShapes(plot);
        var palette = chart.Palette.Count > 0 ? chart.Palette : ["#3A6598", "#EFA252", "#009470", "#DD581F", "#A22D62", "#FECE60"];
        static ChartFont Plain(double size) => new() { Name = "Arial", SizePt = size };
        var arial = Plain(7);
        ChartFont Font(ChartFont font, double size, bool bold = false) =>
            new() { Name = font.Name ?? "Arial", SizePt = font.SizePt is > 0 ? font.SizePt : size, Bold = font.Name == null ? bold : font.Bold };
        var titleFont = Font(chart.TitleFont, 12, bold: true);
        var labelFont = Font(chart.CategoryLabelFont, 8);
        var valueFont = Font(chart.ValueLabelFont, 8);
        var legendFont = Font(chart.LegendFont, 8);
        var axisFont = Font(chart.CategoryAxisTitleFont, 9, bold: true);
        var dataFont = Font(chart.ValueAxisTitleFont, 9, bold: true);
        double Size(ChartFont font) => font.SizePt!.Value;
        void Text(string text, ChartFont font, double x, double y, double room, string align = "Center", bool turned = false) =>
            shapes.Text(text, font, Size(font), x, y, room, Size(font) * 1.25, align, vertical: "Top", turned: turned);

        var canvas = new Canvas(shapes, width, height);
        double top = 4;
        // With a subtitle the title is already printed above the chart, outside it.
        if (definition.Title.Length > 0 && plot.Element(plot.Name.Namespace + "Title") != null)
        {
            Text(definition.Title, titleFont, 0, top, width);
            top += Size(titleFont) * 1.4;
        }
        if (problem != null)
        {
            Text("Not printed: " + problem, Plain(8), 6, Math.Max(top, height / 2 - 6), width - 12);
            plot.ReplaceWith(canvas.Finish());
            return;
        }

        var notes = Notes(type, data);
        double noteSize = Size(arial);
        double bottom = height - 4 - notes.Count * noteSize * 1.25;
        for (int i = 0; i < notes.Count; i++) Text(notes[i], arial, 6, bottom + i * noteSize * 1.25, width - 12, "Left");
        if (data.Categories.Count == 0)
        {
            Text("No data to chart.", Plain(8), 6, top + 4, width - 12);
            plot.ReplaceWith(canvas.Finish());
            return;
        }

        // The legend names the series, or a pie's slices, at the right.
        var keys = type.Pie ? data.Categories : data.Series.Select(s => s.Label).ToArray();
        double right = width - 6;
        if (definition.Appearance?.ShowLegend ?? chart.ShowLegend)
        {
            double swatch = Size(legendFont) * 0.9, pitch = Size(legendFont) * 1.5;
            double legendWidth = Math.Min(width * 0.35, keys.Max(k => PrintUserColumnChart.Width(k, Size(legendFont))) + swatch + 14);
            double legendTop = Math.Max(top, (top + bottom - keys.Count * pitch) / 2);
            right = width - 6 - legendWidth;
            for (int i = 0; i < keys.Count && legendTop + (i + 1) * pitch <= bottom; i++)
            {
                double y = legendTop + i * pitch;
                shapes.Draw("Rectangle", right + 6, y + (pitch - swatch) / 2, swatch, swatch, shapes.Fill(palette[i % palette.Count]));
                Text(keys[i], legendFont, right + 10 + swatch, y + (pitch - Size(legendFont) * 1.25) / 2, legendWidth - swatch - 6, "Left");
            }
            right -= 6;
        }
        if (type.Pie) Pies(canvas, data, type, palette, labelFont, 6, top + 4, right - 6, bottom - 4);
        else Axes(canvas, data, type, definition, palette, labelFont, valueFont, axisFont, dataFont, 6, top + 4, right, bottom - 2);
        plot.ReplaceWith(canvas.Finish());
    }

    // What the chart leaves out: a value no record has, a value that this type cannot show,
    // and records without a category.
    internal static List<string> Notes(ChartType type, Data data)
    {
        var missing = new List<string>();
        var partial = new List<string>();
        var refused = new List<string>();
        foreach (var series in data.Series)
            for (int c = 0; c < data.Categories.Count; c++)
            {
                string at = series.Label + " for " + data.Categories[c];
                if (series.Values[c] is not { } value) missing.Add(at);
                else if (series.Missing[c] > 0) partial.Add(at + " (" + series.Missing[c].ToString(CultureInfo.InvariantCulture) + " without a value)");
                if (series.Values[c] < 0 && type.Pie) refused.Add(at);
            }
        // A percent bar shows the shares of a category whose values are all there and not below zero.
        if (type.Percent)
            for (int c = 0; c < data.Categories.Count; c++)
            {
                if (data.Series.Any(s => s.Values[c] < 0)) refused.Add(data.Categories[c] + " (a value below zero)");
                else if (data.Series.Any(s => s.Values[c] == null)) refused.Add(data.Categories[c] + " (a value is missing)");
                else if (data.Series.All(s => s.Values[c] == 0)) refused.Add(data.Categories[c] + " (the values add up to zero)");
            }
        // A pie needs a value above zero to draw a slice.
        var empty = type.Pie && data.Categories.Count > 0
            ? data.Series.Where(s => s.Values.All(v => v is not > 0)).Select(s => s.Label).ToList() : [];
        var notes = new List<string>();
        void Note(string heading, List<string> items)
        {
            if (items.Count == 0) return;
            string text = heading + string.Join("; ", items.Take(4));
            if (items.Count > 4) text += "; and " + (items.Count - 4).ToString(CultureInfo.InvariantCulture) + " more";
            notes.Add(text);
        }
        Note("No value: ", missing);
        Note("Some records without a value: ", partial);
        Note(type.Pie ? "Not drawn, below zero: " : "Not drawn as shares: ", refused);
        Note("Not drawn, no value above zero: ", empty);
        if (data.Uncategorised > 0)
            notes.Add("Not charted: " + data.Uncategorised.ToString(CultureInfo.InvariantCulture) + " records without a category.");
        return notes;
    }

    private static void Axes(Canvas canvas, Data data, ChartType type, ChartDefinition definition, IReadOnlyList<string> palette,
        ChartFont labelFont, ChartFont valueFont, ChartFont axisFont, ChartFont dataFont, double left, double top, double right, double bottom)
    {
        var shapes = canvas.Shapes;
        int count = data.Categories.Count;
        // The heights a bar or point takes: the value, or for stacked and percent bars its band.
        var bands = new (decimal From, decimal To)?[data.Series.Count, count];
        for (int c = 0; c < count; c++)
        {
            decimal up = 0, down = 0, total = data.Series.Sum(s => s.Values[c] is { } v && v > 0 ? v : 0);
            // A share needs every value of its category.
            bool refused = type.Percent && data.Series.Any(s => s.Values[c] is not >= 0);
            for (int s = 0; s < data.Series.Count; s++)
            {
                if (data.Series[s].Values[c] is not { } value || refused) continue;
                if (type.Percent)
                {
                    if (total == 0) continue;
                    decimal share = value / total * 100;
                    bands[s, c] = (up, up + share);
                    up += share;
                }
                else if (type.Stacked && value >= 0)
                {
                    bands[s, c] = (up, up + value);
                    up += value;
                }
                else if (type.Stacked)
                {
                    bands[s, c] = (down, down + value);
                    down += value;
                }
                else bands[s, c] = (0, value);
            }
        }
        var ends = bands.Cast<(decimal From, decimal To)?>().Where(b => b != null).SelectMany(b => new[] { b!.Value.From, b.Value.To }).ToArray();
        var (low, high, step) = type.Percent ? (0m, 100m, 20m) : Scale(ends.DefaultIfEmpty(0).Min(), ends.DefaultIfEmpty(0).Max());
        int divisions = (int)((high - low) / step);
        // Twelve decimal places do not tell the ticks of a smaller step apart.
        string format = step < 0.000000000001m ? "0.###E+0" : "0.############";
        string Tick(decimal v) => (v == 0 ? "0" : v.ToString(format, CultureInfo.InvariantCulture)) + (type.Percent ? "%" : "");
        double labelSize = labelFont.SizePt!.Value, valueSize = valueFont.SizePt!.Value;
        if (definition.ValueAxis.Length > 0)
        {
            shapes.Text(definition.ValueAxis, dataFont, dataFont.SizePt!.Value, left, top, dataFont.SizePt.Value * 1.3, bottom - top,
                "Center", "Middle", turned: true);
            left += dataFont.SizePt.Value * 1.5;
        }
        left += Enumerable.Range(0, divisions + 1).Max(i => PrintUserColumnChart.Width(Tick(low + i * step), valueSize)) + 4;
        if (definition.CategoryAxis.Length > 0)
        {
            bottom -= axisFont.SizePt!.Value * 1.3;
            shapes.Text(definition.CategoryAxis, axisFont, axisFont.SizePt.Value, left, bottom, right - left, axisFont.SizePt.Value * 1.25,
                "Center", "Top");
        }
        bottom -= labelSize * 1.5;
        if (right - left < 20 || bottom - top < 20)
        {
            shapes.Text("Not printed: the chart is too small.", valueFont, valueSize, 0, top, right, valueSize * 1.25);
            return;
        }
        double Y(decimal v) => bottom - (double)((v - low) / (high - low)) * (bottom - top);
        double slot = (right - left) / count;
        canvas.Grid(() =>
        {
            for (int i = 0; i <= divisions; i++)
            {
                decimal tick = low + i * step;
                double y = Y(tick);
                shapes.Draw("Line", left, y, right - left, 0, Stroke(shapes, 0.5, "#C8C8C8"));
                shapes.Text(Tick(tick), valueFont, valueSize, 0, y - valueSize * 0.62, left - 4, valueSize * 1.25, "Right", "Top");
            }
        });
        for (int c = 0; c < count; c++)
            shapes.Text(data.Categories[c], labelFont, labelSize, left + slot * c, bottom + labelSize * 0.25, slot, labelSize * 1.25, "Center", "Top");

        int seriesCount = data.Series.Count;
        if (type.Style == 0)
        {
            double group = slot * 0.7, bar = type.Stacked || type.Percent ? group : group / seriesCount;
            for (int s = 0; s < seriesCount; s++)
                for (int c = 0; c < count; c++)
                {
                    if (bands[s, c] is not { } band) continue;
                    var (from, to) = band;
                    double x = left + slot * c + (slot - group) / 2 + (type.Stacked || type.Percent ? 0 : bar * s);
                    double y0 = Y(from), y1 = Y(to);
                    // A zero is a rule of the series' colour, so that it reads apart from a missing value.
                    if (from == to) shapes.Draw("Line", x, y0, bar, 0, Stroke(shapes, 1.5, palette[s % palette.Count]));
                    else canvas.Fill(x, Math.Min(y0, y1), bar, Math.Abs(y1 - y0), palette[s % palette.Count]);
                }
        }
        else
        {
            double X(int c) => left + slot * (c + 0.5);
            // Areas overlap. In each strip a value's area starts where the next smaller value on its
            // side of zero ends, so a larger area never hides a smaller one, whatever the paint order.
            if (type.Style == 2)
                for (int c = 0; c + 1 < count; c++)
                {
                    double x0 = X(c), x1 = X(c + 1);
                    for (double x = x0; x < x1 - 0.001; x += Strip)
                    {
                        double w = Math.Min(Strip, x1 - x), t = (x + w / 2 - x0) / (x1 - x0);
                        var here = new List<(int Series, decimal Value)>();
                        for (int s = 0; s < seriesCount; s++)
                            if (bands[s, c] is { To: var a } && bands[s, c + 1] is { To: var b }) here.Add((s, a + (decimal)t * (b - a)));
                        foreach (var side in new[] { here.Where(v => v.Value > 0).OrderBy(v => v.Value), here.Where(v => v.Value < 0).OrderByDescending(v => v.Value) })
                        {
                            double from = Y(0);
                            foreach (var (series, value) in side)
                            {
                                double to = Y(value);
                                if (Math.Abs(to - from) > 0.01)
                                    canvas.Fill(x, Math.Min(from, to), w + 0.05, Math.Abs(to - from), palette[series % palette.Count]);
                                from = to;
                            }
                        }
                    }
                }
            for (int s = 0; s < seriesCount; s++)
                for (int c = 0; c < count; c++)
                {
                    if (bands[s, c] is not { To: var a }) continue;
                    string color = palette[s % palette.Count];
                    if (c + 1 < count && bands[s, c + 1] is { To: var b })
                        shapes.Draw("Line", X(c), Y(a), X(c + 1) - X(c), Y(b) - Y(a), Stroke(shapes, type.Style == 2 ? 1 : 1.5, color));
                    // A value with no neighbour has no line or area: it gets a marker, as every line value does.
                    bool alone = (c == 0 || bands[s, c - 1] == null) && (c + 1 == count || bands[s, c + 1] == null);
                    if (type.Style == 1 || alone) shapes.Draw("Rectangle", X(c) - 2, Y(a) - 2, 4, 4, shapes.Fill(color));
                }
        }
        shapes.VerticalAxis(left, top, right, bottom, 0.75);
        shapes.Draw("Line", left, Y(0), right - left, 0, Stroke(shapes, 0.75, "Black"));
    }

    // One pie, or doughnut, for each value, its slices clockwise from twelve o'clock in category order.
    private static void Pies(Canvas canvas, Data data, ChartType type, IReadOnlyList<string> palette, ChartFont labelFont,
        double left, double top, double right, double bottom)
    {
        var shapes = canvas.Shapes;
        int count = data.Series.Count;
        double labelSize = labelFont.SizePt!.Value;
        double cell = (right - left) / count;
        for (int s = 0; s < count; s++)
        {
            var series = data.Series[s];
            double radius = Math.Min(cell * 0.9, bottom - top - labelSize * 2) / 2;
            double cx = left + cell * (s + 0.5), cy = top + radius;
            // A pie is a whole: say so under one that leaves out a value.
            bool whole = series.Values.All(v => v >= 0) && series.Missing.All(m => m == 0);
            shapes.Text(series.Label + (whole ? "" : " (incomplete)"), labelFont, labelSize, left + cell * s, cy + radius + labelSize * 0.4,
                cell, labelSize * 1.25, "Center", "Top");
            var slices = Slices(series.Values);
            if (radius < 5 || slices.Count == 0) continue;
            foreach (var (x, y, w, h, c) in Fill(slices, cx, cy, radius, type.Style == 4 ? radius / 2 : 0))
                canvas.Fill(x, y, w, h, palette[c % palette.Count]);
        }
    }

    // Each drawn slice: its category and the angles it spans, in turns from twelve o'clock.
    internal static List<(int Category, double From, double To)> Slices(IReadOnlyList<decimal?> values)
    {
        decimal total = values.Sum(v => v is { } x && x > 0 ? x : 0);
        var slices = new List<(int, double, double)>();
        if (total <= 0) return slices;
        decimal sum = 0;
        for (int c = 0; c < values.Count; c++)
        {
            if (values[c] is not { } value || value <= 0) continue;
            slices.Add((c, (double)(sum / total), (double)((sum + value) / total)));
            sum += value;
        }
        return slices;
    }

    // Horizontal strips that fill the slices of a disc, or a ring when the inner radius is not zero.
    internal static IEnumerable<(double X, double Y, double Width, double Height, int Category)> Fill(
        IReadOnlyList<(int Category, double From, double To)> slices, double cx, double cy, double radius, double inner)
    {
        for (double y = cy - radius; y < cy + radius - 0.001; y += Strip)
        {
            double h = Math.Min(Strip, cy + radius - y), dy = y + h / 2 - cy;
            double half = Math.Sqrt(Math.Max(0, radius * radius - dy * dy));
            var cuts = new List<double> { cx - half, cx + half, cx };
            if (Math.Abs(dy) < inner)
            {
                double hole = Math.Sqrt(inner * inner - dy * dy);
                cuts.Add(cx - hole);
                cuts.Add(cx + hole);
            }
            // Where the strip crosses the edge of a slice.
            foreach (var (_, from, _) in slices)
            {
                double angle = from * 2 * Math.PI, cos = Math.Cos(angle);
                if (Math.Abs(cos) < 1e-9 || -dy / cos < 0) continue;
                cuts.Add(cx + -dy * Math.Tan(angle));
            }
            cuts = cuts.Where(x => x >= cx - half && x <= cx + half).Order().ToList();
            int? open = null;
            double start = 0;
            for (int i = 0; i + 1 < cuts.Count; i++)
            {
                double a = cuts[i], b = cuts[i + 1], mid = (a + b) / 2;
                int? category = null;
                if (b - a > 1e-6 && (mid - cx) * (mid - cx) + dy * dy >= inner * inner)
                {
                    double turn = Math.Atan2(mid - cx, -dy) / (2 * Math.PI);
                    if (turn < 0) turn += 1;
                    foreach (var slice in slices)
                        if (turn >= slice.From && turn < slice.To) category = slice.Category;
                }
                if (category != open)
                {
                    if (open is int done) yield return (start, y, a - start, h + 0.05, done);
                    open = category;
                    start = a;
                }
            }
            if (open is int last) yield return (start, y, cuts[^1] - start, h + 0.05, last);
        }
    }

    // The engine paints the items of a container in the order of their top edges. The grid
    // goes inside the white background and the fills in a layer just below it, so that
    // both stay behind the axes, lines and labels.
    private sealed class Canvas
    {
        private const double Offset = 0.01;
        private readonly XElement top, grid, fills, background, layer;
        internal Canvas(PrintChartShapes shapes, double width, double height)
        {
            Shapes = shapes;
            top = shapes.Items;
            XNamespace ns = top.Name.Namespace;
            grid = new XElement(ns + "ReportItems");
            fills = new XElement(ns + "ReportItems");
            background = shapes.Draw("Rectangle", 0, 0, width, height, shapes.Fill("White"));
            layer = shapes.Draw("Rectangle", 0, Offset, width, height - Offset, new XElement(ns + "Style"));
        }
        // The engine rejects an empty list of report items.
        internal XElement Finish()
        {
            if (grid.HasElements) background.Add(grid);
            if (fills.HasElements) layer.Add(fills);
            else layer.Remove();
            return Shapes.Frame;
        }
        internal PrintChartShapes Shapes { get; }
        internal void Grid(Action draw) => In(grid, 0, draw);
        internal void Fill(double x, double y, double w, double h, string color) =>
            In(fills, Offset, () => Shapes.Draw("Rectangle", x, y - Offset, w, h, Shapes.Fill(color)));
        private void In(XElement items, double offset, Action draw)
        {
            Shapes.Items = items;
            try { draw(); }
            finally { Shapes.Items = top; }
        }
    }

    private static XElement Stroke(PrintChartShapes shapes, double size, string color)
    {
        var style = shapes.Stroke(size);
        style.Element(style.Name.Namespace + "BorderColor")!.Element(style.Name.Namespace + "Default")!.Value = color;
        return style;
    }

    private static double? Length(XElement? element)
    {
        if (element?.Value.Trim() is not { Length: > 2 } text) return null;
        double factor = text[^2..] switch { "pt" => 1, "in" => 72, "cm" => 72 / 2.54, "mm" => 72 / 25.4, _ => 0 };
        return factor > 0 && double.TryParse(text[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out double n) ? n * factor : null;
    }

    // PrintAllRecords can redirect a chart to the dataset used for totals, even
    // when the containing table has been filtered down to the visible groups.
    private static bool WholeReport(XElement plot, bool selectedGroups)
    {
        XNamespace ns = plot.Name.Namespace;
        var scopes = plot.Ancestors().Where(a => a.Element(ns + "DataSetName") != null).ToArray();
        if (scopes.Length == 0) return true;
        if (scopes is not [var table] || table.Name != ns + "Table" ||
            table.Parent?.Parent?.Name != ns + "Body" ||
            !(selectedGroups && PrintAllRecords.ReadsAll(plot)) &&
                (string?)table.Element(ns + "DataSetName") != (string?)plot.Element(ns + "DataSetName")) return false;
        // The probe includes Table1's filters. A separate header table has no such guarantee.
        if (plot.Ancestors(ns + "Footer").FirstOrDefault() is { } footer && footer.Parent == table)
            return (string?)table.Attribute("Name") == "Table1" &&
                (selectedGroups || table.Element(ns + "Filters") == null) &&
                (string?)footer.Element(ns + "RepeatOnNewPage") != "true";
        return table.Element(ns + "Filters") == null && table.Element(ns + "TableGroups") == null &&
            table.Element(ns + "Details")?.Element(ns + "Grouping") == null &&
            plot.Ancestors(ns + "Header").FirstOrDefault() is { } header && header.Parent == table &&
            (string?)header.Element(ns + "RepeatOnNewPage") == "false";
    }

    // A dataset's filters are the record selection: the selection probe's rows apply them.
    private static XElement? DataSet(XElement plot, bool filtered)
    {
        XNamespace ns = plot.Name.Namespace;
        var sets = plot.Document!.Root!.Element(ns + "DataSets")?.Elements(ns + "DataSet")
            .Where(d => (string?)d.Attribute("Name") == (string?)plot.Element(ns + "DataSetName"));
        return sets?.ToArray() is [var set] && (filtered || set.Element(ns + "Filters") == null) ? set : null;
    }

    private static DataColumn? Source(XElement set, DataTable rows, string name)
    {
        XNamespace ns = set.Name.Namespace;
        return set.Element(ns + "Fields")?.Elements(ns + "Field").Where(f => (string?)f.Attribute("Name") == name)
            .ToArray() is [var field] && field.Element(ns + "DataField")?.Value is { } source &&
            rows.Columns.Cast<DataColumn>().Where(c => c.ColumnName == source).ToArray() is [var found] ? found : null;
    }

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
}
