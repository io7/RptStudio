using System.Collections;
using System.Data;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

/// <summary>
/// What a report counts when a group selection or a top N leaves groups out. A total of the report, or of a group around those that
/// are left out, counts their records too: "the records for those groups are still included with the report data" (SAP Knowledge Base
/// 1212705). So does a cross-tab or a chart on the fields of the records, which Crystal makes in its first pass over the data, before
/// it leaves groups out in the second. A chart on the groups of the report shows those that print.
///
/// The print engine only has the records that print. So each such total is calculated before the groups leave, with the converted
/// report's own expression, and its value goes along with the records that stay. A cross-tab or a chart reads a dataset with all,
/// unless it has a value that Crystal calculates while it prints. Only the records that print have that.
/// </summary>
internal sealed partial class PrintAllRecords
{
    private const string RdlType = "RptStudio.Printing.PrintAllRecords", DataSet = "DataSet1", Everything = "RptStudioAllRecords", Record = "\u0001RptStudioRecord";

    static PrintAllRecords() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintAllRecords));

    /// <param name="Level">0 for the outermost group, -1 for the report.</param>
    /// <param name="Once">Only one record of the group has the value, and the others zero, for a variable that adds the total of each group.</param>
    private sealed record Total(string Column, string Expression, int Level, bool Once);

    // The records of one print or one subreport instance: the number of each record's group at each level, or null for a record that
    // the record selection leaves out, and the value of each total for each of those groups.
    internal sealed record Counted(PrintAllRecords Plan, DataTable Records, SelectionProbe.GroupRow?[] Groups, Dictionary<(int Total, int Group), object?> Values)
    {
        // Every record with the ranks of its groups.
        internal DataTable? Ranked { get; set; }

        internal int Group(DataRow row, int level) => level < 0 ? 0 : Groups.ElementAtOrDefault((int)row[Record])?.Levels[level] ?? 0;

        // The rows still have the groups after a top N, which the table leaves out.
        internal bool Prints(DataRow row) => (Groups.Length == 0 || Groups[(int)row[Record]] != null) && Plan.report.Groups.All(g => g.TopN is not { DiscardOthers: true } top ||
            row.Table.Columns[RdlConverter.TopNRankField(g.Level)] is not { } rank || row.IsNull(rank) || (int)row[rank] <= top.Count);
    }

    private static readonly AsyncLocal<Dictionary<(int Total, int Group), object?>?> Counting = new();
    private static readonly object Key = new();

    private static readonly Assembly Engine = typeof(ReportLink).Assembly;
    private static readonly PropertyInfo Regions = typeof(ReportDefn).GetProperty("LUAggrScope", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly Type Region = Engine.GetType("Majorsilence.Reporting.Rdl.DataRegion")!;
    private static readonly FieldInfo Around = Region.GetField("_ParentDataRegion", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo Data = Region.GetField("_DataSetDefn", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly ReportDefinition report;
    private readonly ReportLayout? layout;
    private readonly string source;
    private readonly List<Total> totals = [];
    // The cross-tabs and charts in a row of the table. The engine gives these the records of that row.
    private readonly List<string> nested = [];
    // A warning for each cross-tab and chart in a row of the table that reads a value from the print. It has the records of the row,
    // without those that a top N leaves out.
    private readonly List<string> printed = [];
    // Whether something needs the number of each record's group.
    private bool grouped;
    // Whether a group selection can leave out records of a group that a summary ranks.
    private bool ranks;

    /// <summary>Whether a cross-tab or a chart reads the dataset with every record.</summary>
    internal bool HasRegions { get; private set; }

    private PrintAllRecords(ReportDefinition report, ReportLayout? layout, string source) => (this.report, this.layout, this.source) = (report, layout, source);

    private static string Printed(int level) => FormattableString.Invariant($"RptStudioPrintedGroup{level + 1}");
    private static string Number(int level) => FormattableString.Invariant($"RptStudioGroupNumber{level + 1}");

    /// <summary>Finds what counts more records than those that print, and binds it to the values that <see cref="BindAsync"/> gives. Null when nothing does.</summary>
    /// <param name="rdl">The converted report.</param>
    /// <param name="source">The converted report that the records are prepared with. A fixed subreport prints only a part of it.</param>
    /// <param name="scope">The name of the report in this print.</param>
    /// <param name="printedFooters">Textboxes that show the final value of a converted running balance.</param>
    internal static async Task<(string Rdl, PrintAllRecords? Plan)> PlanAsync(ReportDefinition report, ReportLayout? layout, string rdl, string source, string scope,
        IReadOnlySet<(string Stem, string Name)> printedFooters)
    {
        int last = report.Groups.Count - 1, ranked = last;
        bool selection = last >= 0 && !string.IsNullOrWhiteSpace(report.GroupSelectionFormula);
        while (ranked >= 0 && report.Groups[ranked].TopN is not { DiscardOthers: true }) ranked--;
        if (!selection && ranked < 0 && !PrintTopN.DiscardsByOrder(report)) return (rdl, null);
        // Whether the print can leave out records of a group at this level. The innermost group is left out as a whole, unless it has
        // the records of several groups that a top N around it gathers.
        bool Partial(int level) => level < (selection ? last : ranked) || selection && report.Groups.Take(level).Any(PrintTopN.Gathers);

        var plan = new PrintAllRecords(report, layout, source) { ranks = selection && report.Groups.Where((g, level) => g.TopN != null && Partial(level)).Any() };
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        if (document.Descendants(ns + "DataSet").FirstOrDefault(d => (string?)d.Attribute("Name") == DataSet)?.Element(ns + "Fields") is not { } fields) return (rdl, null);

        // A top N alone leaves its records in the dataset, so a total of the report has them already.
        var texts = PrintTopN.Expressions(document.Root).Where(t => t.Ancestors().Any(e => e.Name.LocalName is "Body" or "PageHeader" or "PageFooter") || fields.Descendants().Contains(t.Parent))
            // The last record that prints, for a new page before the report footer.
            .Where(t => !t.Value.StartsWith(PrintReportFooterBreaks.IsLastRecord, StringComparison.Ordinal))
            // A converted running balance reads the records of its printed table or group.
            // Ordinary summaries in the same band still count discarded groups.
            .Where(t => t.Parent?.Name != ns + "Value" || t.Parent.Parent?.Name != ns + "Textbox" || t.Parent.Parent.Attribute("Name") is not { } name ||
                !printedFooters.Contains((scope, name.Value)))
            .Select(t => (Text: t, Calls: Calls(t).Where(c => Partial(c.Level) && (selection || c.Level >= 0)).ToArray())).Where(t => t.Calls.Length > 0).ToArray();
        var carried = Carried(report, fields).Where(c => Partial(c.Level)).ToArray();
        var expressions = texts.SelectMany(t => t.Calls.Select(c => (c.Expression, c.Level, Once: false))).Concat(carried.Select(c => (c.Expression, c.Level, Once: true))).Distinct().ToArray();
        var types = await SelectionProbe.TypesAsync(source, expressions.Select(e => e.Expression).ToArray()).ConfigureAwait(false);
        var columns = new Dictionary<(string, int, bool), string>();
        for (int i = 0; i < expressions.Length; i++)
            // The print engine cannot compile the expression, and the print says so.
            if (types[i] is { } type)
            {
                string column = Name("RptStudioTotal" + (i + 1).ToString(CultureInfo.InvariantCulture));
                columns.Add(expressions[i], column);
                plan.totals.Add(new(column, expressions[i].Expression, expressions[i].Level, expressions[i].Once));
                Add(column, type);
            }
        // One expression can have both kinds.
        var edits = new List<(XText Text, int Start, int End, string Now)>();
        foreach (var (text, calls) in texts)
            foreach (var call in calls)
                if (columns.TryGetValue((call.Expression, call.Level, false), out var column))
                {
                    string first = $"First(Fields!{column}.Value, \"{(call.Level < 0 ? DataSet : FormattableString.Invariant($"Group{call.Level + 1}"))}\")";
                    // No record can bring the total of the report when none prints. The engine calculates it when there was none before either.
                    if (call.Level < 0)
                    {
                        string total = FormattableString.Invariant($"\"{scope}\", {plan.totals.FindIndex(t => t.Column == column)}");
                        first = $"Choose(IIf(IsNothing({first}), {RdlType}.{nameof(Source)}({total}), 1), {first}, {RdlType}.{nameof(Whole)}({total}), {text.Value[call.Start..call.End]})";
                    }
                    edits.Add((text, call.Start, call.End, first));
                }
        foreach (var (text, start, end, expression, level) in carried)
            if (columns.TryGetValue((expression, level, true), out var column)) edits.Add((text, start, end, $"Fields!{column}.Value"));
        foreach (var (text, start, end, now) in edits.OrderByDescending(e => e.Start)) text.Value = text.Value[..start] + now + text.Value[end..];

        int inner = 0;
        foreach (var region in document.Descendants().Where(e => e.Name.LocalName is "Matrix" or "Chart" && e.Attribute("Name") != null &&
            !e.Ancestors().Any(a => a.Name.LocalName is "Matrix" or "Chart" or "List")).ToArray())
        {
            var table = region.Ancestors(ns + "Table").FirstOrDefault();
            bool row = (string?)table?.Attribute("Name") == "Table1";
            int band = row && region.Ancestors(ns + "TableGroup").FirstOrDefault() is { } around ? around.ElementsBeforeSelf(ns + "TableGroup").Count() : -1;
            int? shown = GroupOf(report, region);
            bool complete = shown is int level
                // Outside the table, the chart has the filter of its own group only.
                ? !Partial(level) && (row || !report.Groups.Take(level).Any(g => g.TopN is { DiscardOthers: true }))
                : row ? !Partial(band) : !selection;
            string name = region.Attribute("Name")!.Value;
            // A specified order can filter the table even without a Top N or group selection.
            // A percentage grid still needs the complete columns, even with its row totals hidden.
            var percentage = row && region.Name.LocalName == "Matrix" && table?.Element(ns + "Filters")?.Element(ns + "Filter") != null
                ? PrintCrossTabFormats.PercentageGrid(layout, name) : null;
            if (complete && percentage == null) continue;
            if (region.Element(ns + "DataSetName") is not { } data || (shown != null || band >= 0) && !Numbered()) continue;
            if (FollowsPrint(report, layout, fields, region))
            {
                // The table omits the discarded groups but the dataset that supplies the grand-total
                // denominator still contains them. The two cannot form a percentage of the same records.
                if (percentage?.Options.RowGrandTotals == true)
                    throw new InvalidDataException("Cannot calculate a cross-tab percentage total when Top N or a specified order discards groups and the grid reads a value calculated while printing.");
                if (row && band < ranked)
                    plan.printed.Add($"The {(region.Name.LocalName == "Chart" ? "chart" : "cross-tab")} {(band < 0 ? "beside a field in the report header or footer" : $"in Group {band + 1}")} counts only the groups that print: it reads a value that a report calculates while it prints.");
                continue;
            }
            plan.HasRegions = true;
            plan.grouped |= shown != null || band >= 0;
            foreach (var text in region.DescendantNodes().OfType<XText>().Where(t => t.Value.TrimStart().StartsWith('=')))
                text.Value = text.Value.Replace($"\"{DataSet}\"", $"\"{Everything}\"", StringComparison.Ordinal);
            data.Value = Everything;
            if (table != null) plan.nested.Add(name);
            if (shown is int own) Filter(data, $"=Fields!{Printed(own)}.Value", "=1");
            if (band < 0) continue;
            Filter(data, $"={RdlType}.{nameof(InBand)}(\"{name}\", Fields!{Number(band)}.Value)", "=1");
            // The engine asks whether to hide the box around the region before it reads the records. The region itself cannot read a field there.
            var box = region.Parent!.Parent!;
            if (box.Name != ns + "Rectangle")
            {
                region.ReplaceWith(box = new XElement(ns + "Rectangle", new XAttribute("Name", Name("RptStudioBand" + plan.nested.Count.ToString(CultureInfo.InvariantCulture))),
                    region.Elements().Where(e => e.Name.LocalName is "Top" or "Left" or "Width" or "Height"), new XElement(ns + "ReportItems", region)));
                foreach (var place in box.Descendants(region.Name).Single().Elements().Where(e => e.Name.LocalName is "Top" or "Left")) place.Value = "0pt";
            }
            string enter = $"={RdlType}.{nameof(Enter)}(\"{name}\", Fields!{Number(band)}.Value)";
            var visibility = box.Element(ns + "Visibility");
            if (visibility == null) box.Element(ns + "ReportItems")!.AddBeforeSelf(visibility = new XElement(ns + "Visibility"));
            string hidden = visibility.Element(ns + "Hidden")?.Value.Trim() ?? "";
            visibility.SetElementValue(ns + "Hidden", hidden.Length == 0 ? enter : $"{enter} OrElse ({(hidden[0] == '=' ? hidden[1..] : hidden)})");
        }
        if (plan.totals.Count == 0 && !plan.HasRegions && plan.printed.Count == 0 && !plan.ranks) return (rdl, null);
        if (plan.HasRegions)
        {
            for (int level = 0; plan.grouped && level <= last; level++)
            {
                Add(Printed(level), "Int32");
                Add(Number(level), "Int32");
            }
            // With two datasets, a total outside the table has to name its own.
            foreach (var text in PrintTopN.Expressions(document.Root.Element(ns + "Body")!).Concat(PrintTopN.Expressions(fields)).Where(t => !t.Ancestors(ns + "Table").Any()).ToArray())
                text.Value = PrintTopN.OverAllRecords(text.Value, DataSet);
            var all = new XElement(fields.Parent!);
            all.SetAttributeValue("Name", Everything);
            fields.Parent!.AddAfterSelf(all);
        }
        return (document.ToString(SaveOptions.DisableFormatting), plan);

        bool Numbered() => (inner = inner != 0 ? inner : XDocument.Parse(source).Descendants(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1")?
            .Element(ns + "TableGroups")?.Elements(ns + "TableGroup").Count() ?? -1) == report.Groups.Count;

        void Filter(XElement data, string expression, string value)
        {
            var filters = data.Parent!.Element(ns + "Filters");
            if (filters == null) data.AddAfterSelf(filters = new XElement(ns + "Filters"));
            filters.Add(new XElement(ns + "Filter", new XElement(ns + "FilterExpression", expression), new XElement(ns + "Operator", "Equal"),
                new XElement(ns + "FilterValues", new XElement(ns + "FilterValue", value))));
        }

        string Name(string name)
        {
            while (fields.Elements().Any(f => name.Equals((string?)f.Attribute("Name"), StringComparison.OrdinalIgnoreCase))) name += "_";
            return name;
        }

        void Add(string name, string type) => fields.Add(new XElement(ns + "Field", new XAttribute("Name", name), new XElement(ns + "DataField", name), new XElement(ns + "TypeName", type)));

        // The summaries in an expression, without those inside one of them, and the group that each is for.
        IEnumerable<(int Start, int End, string Expression, int Level)> Calls(XText text)
        {
            var table = text.Ancestors(ns + "Table").FirstOrDefault();
            string? own = text.Ancestors(ns + "TableGroup").FirstOrDefault()?.Element(ns + "Grouping")?.Attribute("Name")?.Value;
            int end = 0;
            foreach (var (from, to, _, scope) in PrintTopN.Calls(text.Value).OrderBy(c => c.Start))
            {
                if (from < end) continue;
                bool main = (string?)table?.Attribute("Name") == "Table1";
                if (scope == null && own == null && main && text.Ancestors(ns + "Details").Any()) continue;
                string name = scope ?? own ?? (main ? "Table1" : DataSet);
                int? level = Group().Match(name) is { Success: true } group ? int.Parse(group.Groups[1].ValueSpan, CultureInfo.InvariantCulture) - 1 :
                    name == DataSet || name == (string?)table?.Attribute("Name") ? -1 : null;
                if (level is not int at || at > last) continue;
                end = to;
                // The table can leave out the records that a specified order discards.
                if (name == "Table1") name = SelectionProbe.Table;
                string call = text.Value[from..to];
                yield return (from, to, scope == null ? $"{call[..^1]}, \"{name}\")" : $"{call[..call.LastIndexOf(',')]}, \"{name}\")", at);
            }
        }
    }

    // A formula in the footer of a group that adds the total of the group to a variable. The converter adds the records instead, as
    // RunningValue({field}, Sum, scope), and this is where the field stands.
    private static IEnumerable<(XText Text, int Start, int End, string Expression, int Level)> Carried(ReportDefinition report, XElement fields)
    {
        XNamespace ns = fields.Name.Namespace;
        foreach (var formula in report.Fields.OfType<FormulaField>().Where(f => !f.FormulaText.Contains("{#", StringComparison.Ordinal)))
        {
            var sites = report.Sections.Where(s => s.Objects.OfType<FieldObject>().Any(o => o.FieldName.TrimStart('@').Equals(formula.Name.TrimStart('@'), StringComparison.OrdinalIgnoreCase)))
                .Select(s => (s.Type, s.GroupLevel)).Distinct().ToArray();
            if (sites is not [(SectionType.GroupFooter, int level)] || level >= report.Groups.Count) continue;
            var group = report.Groups[level];
            string name = PrintFieldNames.Own(report, "@" + formula.Name) ?? RdlConverter.SubreportRdlName("", formula.Name);
            if (fields.Elements(ns + "Field").FirstOrDefault(f => name.Equals((string?)f.Attribute("Name"), StringComparison.OrdinalIgnoreCase))?.Element(ns + "Value")?.FirstNode is not XText value ||
                PrintTopN.Calls(value.Value, Running).ToArray() is not { Length: > 0 } calls || calls.Any(call => call.Second < 0 || !value.Value[call.Second..call.End].StartsWith(" Sum,", StringComparison.Ordinal)) ||
                !PrintGroupOrders.TotalledGroups(new(formula.FormulaText, formula.Syntax == FormulaSyntax.Basic))
                    .Any(field => field.Equals(PrintGroupOrders.Qualified(group), StringComparison.OrdinalIgnoreCase) || field.Equals(PrintGroupOrders.For(group)?.Field, StringComparison.OrdinalIgnoreCase))) continue;
            // The formula can read the variable more than once.
            foreach (var call in calls)
            {
                int start = call.Start + "RunningValue(".Length, end = call.Second - 1;
                yield return (value, start, end, FormattableString.Invariant($"Sum({value.Value[start..end]}, \"Group{level + 1}\")"), level);
            }
        }
    }

    private static readonly HashSet<string> Running = new(StringComparer.OrdinalIgnoreCase) { "RunningValue", "RowNumber" };

    // The innermost of the report's groups that a chart shows, or null for a chart on other fields. The converter gives a chart on
    // the field of a group the order of that group.
    private static int? GroupOf(ReportDefinition report, XElement region)
    {
        if (region.Name.LocalName != "Chart" || report.Sections.SelectMany(s => s.Objects).OfType<ChartObject>()
            .FirstOrDefault(c => RdlConverter.SubreportRdlName("", c.Name) == (string?)region.Attribute("Name")) is not { } chart) return null;
        int? shown = null;
        foreach (string category in chart.CategoryFields.Select(f => PrintFieldNames.OfChart(report, f)))
        {
            int level = report.Groups.FindIndex(g => PrintFieldNames.OfChart(report, g.FieldName).Equals(category, StringComparison.OrdinalIgnoreCase));
            if (level < 0) break;
            shown = Math.Max(level, shown ?? 0);
        }
        return shown;
    }

    // Whether a cross-tab or a chart reads a running total, or a formula that has its value only while the report prints.
    private static bool FollowsPrint(ReportDefinition report, ReportLayout? layout, XElement fields, XElement region)
    {
        var read = region.DescendantNodes().OfType<XText>().SelectMany(t => FieldReference().Matches(t.Value)).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A cross-tab reads a column with the values of a formula, and no longer names the formula itself.
        var named = PrintCrossTabFormats.Fields(layout, (string)region.Attribute("Name")!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Reads(string field) => named.Contains(field) || read.Contains(PrintFieldNames.Own(report, field) ?? RdlConverter.SubreportRdlName("", field[1..]));
        return fields.Elements().Any(f => read.Contains((string?)f.Attribute("Name") ?? "") && PrintTopN.Calls((string?)f.Element(fields.Name.Namespace + "Value") ?? "", Running).Any()) ||
            report.Fields.OfType<RunningTotalField>().Any(f => Reads("#" + f.Name.TrimStart('#'))) ||
            layout?.Formulas.Any(f => Reads("@" + f.Key) && GroupSelection.Dependencies(f.Value, layout.Formulas, layout.Functions).Any(check =>
                FormulaDependencies.UsesRecord(check) || check.Identifiers.Any(id => id == "evaluateafter" || FormulaDependencies.RequiresPrintPass(id)) ||
                check.Variables.Any(v => v.Scope == 0) || check.References.Any(r => r.After || r.Summary != null || r.Name.StartsWith('#')))) == true;
    }

    [GeneratedRegex(@"\bFields!(\w+)\.Value\b", RegexOptions.CultureInvariant)]
    private static partial Regex FieldReference();

    [GeneratedRegex(@"\AGroup(\d{1,4})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Group();

    /// <summary>Calculates the totals over the records, before a group selection or a top N leaves some out.</summary>
    internal async Task<DataTable> CountAsync(DataTable data, IDictionary? parameters)
    {
        if (data.Rows.Count == 0) return data;
        var records = data.Copy();
        var id = records.Columns.Add(Record, typeof(int));
        for (int i = 0; i < records.Rows.Count; i++) records.Rows[i][id] = i;
        if (totals.Count == 0 && !grouped)
        {
            records.ExtendedProperties[Key] = new Counted(this, records, [], []);
            return records;
        }
        // The number of a group in original order comes from its place among the records.
        var numbered = report.Groups.Any(g => g.TopN != null) ? data : await SelectionProbe.RankAsync(report, source, data, parameters).ConfigureAwait(false);
        records.ExtendedProperties[Key] = await NumberAsync(records, numbered, parameters).ConfigureAwait(false);
        return records;
    }

    private async Task<Counted> NumberAsync(DataTable records, DataTable numbered, IDictionary? parameters)
    {
        var values = new Dictionary<(int, int), object?>();
        Counting.Value = values;
        try
        {
            var numbers = await SelectionProbe.GroupRowsAsync(report, PrintTopN.WithoutFilters(report, source), numbered, parameters, [],
                totals: totals.Select((t, i) => (t.Level, (Func<string, string>)(group => FormattableString.Invariant($"{RdlType}.{nameof(Count)}({i}, {group}, {t.Expression})")))).ToArray()).ConfigureAwait(false);
            return new(this, records, numbers, values);
        }
        finally { Counting.Value = null; }
    }

    /// <summary>The records from before a group selection, for some of them.</summary>
    internal static DataTable Everyone(DataTable rows) => rows.ExtendedProperties[Key] is Counted counted ? counted.Records : rows;

    /// <summary>The place of a record among all.</summary>
    internal static int Index(DataRow row) => (int)row[Record];

    internal static void SetRanks(DataTable rows, DataTable ranked)
    {
        if (rows.ExtendedProperties[Key] is Counted counted) counted.Ranked = ranked;
    }

    /// <summary>Gives the records that are left the totals around them, and warns for what counts too little when a top N leaves
    /// records out.</summary>
    internal async Task<DataTable> BindAsync(DataTable rows, IDictionary? parameters, List<string>? warnings)
    {
        if (rows.ExtendedProperties[Key] is not Counted counted) return rows;
        // The groups past a top N are one group, with the records of all of them.
        if (counted is { Groups.Length: > 0, Ranked: { } ranked } && report.Groups.Any(PrintTopN.Gathers))
            rows.ExtendedProperties[Key] = counted = await NumberAsync(counted.Records, ranked, parameters).ConfigureAwait(false);
        if (printed.Count > 0 && rows.Rows.Cast<DataRow>().Any(row => !counted.Prints(row))) warnings?.AddRange(printed.Except(warnings));
        if (totals.Count == 0) return rows;
        var bound = rows.Copy();
        foreach (var total in totals) bound.Columns.Add(total.Column, typeof(object));
        var once = new HashSet<(int, int)>();
        foreach (DataRow row in bound.Rows)
            for (int i = 0; i < totals.Count; i++)
            {
                int group = counted.Group(row, totals[i].Level);
                row[totals[i].Column] = totals[i].Once && !(counted.Prints(row) && once.Add((i, group))) ? 0m : counted.Values.GetValueOrDefault((i, group)) ?? DBNull.Value;
            }
        return bound;
    }

    /// <summary>The print engine calls this for each group, with the value of a total there.</summary>
    public static string Count(int total, object? group, object? value)
    {
        if (Counting.Value is { } values) values[(total, Convert.ToInt32(group, CultureInfo.InvariantCulture))] = value;
        return "";
    }

    /// <summary>The groups that the cross-tabs and charts of one print are in, and the totals of each report whose records all left.</summary>
    internal sealed class Bands : IDisposable
    {
        internal static readonly AsyncLocal<Dictionary<string, int>?> Current = new();
        internal static readonly AsyncLocal<Dictionary<string, Counted>?> Emptied = new();
        private readonly Dictionary<string, int>? previous = Current.Value;
        private readonly Dictionary<string, Counted>? emptied = Emptied.Value;
        internal Bands() => (Current.Value, Emptied.Value) = (new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        public void Dispose() => (Current.Value, Emptied.Value) = (previous, emptied);
    }

    /// <summary>Where a total of the report comes from when no record prints: 2 for the records before the group selection, and 3 for the print engine.</summary>
    public static int Source(string scope, int total) => Bands.Emptied.Value?.GetValueOrDefault(scope)?.Values.ContainsKey((total, 0)) == true ? 2 : 3;

    /// <summary>A total of the report over the records before the group selection.</summary>
    public static object? Whole(string scope, int total) => Bands.Emptied.Value?.GetValueOrDefault(scope)?.Values.GetValueOrDefault((total, 0));

    /// <summary>The print engine calls this with the record that a cross-tab or a chart stands at. It never hides one.</summary>
    public static bool Enter(string region, object? group)
    {
        if (Bands.Current.Value is { } bands) bands[region] = Convert.ToInt32(group ?? 0, CultureInfo.InvariantCulture);
        return false;
    }

    /// <summary>1 for a record of the group that a cross-tab or a chart stands in.</summary>
    public static int InBand(string region, object? group) =>
        Bands.Current.Value?.TryGetValue(region, out int entered) == true && entered == Convert.ToInt32(group ?? 0, CultureInfo.InvariantCulture) ? 1 : 0;

    /// <summary>Gives the dataset with every record the fields that the report has got since.</summary>
    internal static string Finish(string rdl)
    {
        if (!rdl.Contains(Everything, StringComparison.Ordinal)) return rdl;
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        XElement? Fields(string name) => document.Descendants(ns + "DataSet").FirstOrDefault(d => (string?)d.Attribute("Name") == name)?.Element(ns + "Fields");
        if (Fields(Everything) is not { } all) return rdl;
        all.ReplaceWith(new XElement(Fields(DataSet)!));
        return document.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Whether a chart reads every record.</summary>
    internal static bool ReadsAll(XElement chart) => (string?)chart.Element(chart.Name.Namespace + "DataSetName") == Everything;

    /// <summary>The records that a chart reads: every one, or those that print.</summary>
    internal static DataTable Records(XElement chart, DataTable rows) => ReadsAll(chart) && rows.ExtendedProperties[Key] is Counted counted ? counted.Records : rows;

    // Expand each visible group once, in print order. The original group numbers
    // distinguish equal keys under different parents. A record rejected by the
    // record selection has no group number and must never enter a subtotal.
    internal static (DataTable Records, (int Index, int Visible)[] Members)? GroupRecords(DataTable rows, int[] order, int level)
    {
        if (rows.ExtendedProperties[Key] is not Counted { Groups.Length: > 0 } counted) return null;
        // A hidden record contributes to the subtotal. Its visible sibling supplies the
        // printed group number and rank, which are absent from the original records.
        var visible = order.Select(i => (Group: counted.Group(rows.Rows[i], level), Index: i)).DistinctBy(g => g.Group).ToArray();
        if (visible.Any(g => g.Group == 0)) return null;
        var members = Enumerable.Range(0, counted.Groups.Length).Where(i => counted.Groups[i] != null)
            .ToLookup(i => counted.Groups[i]!.Levels[level]);
        return (counted.Records, visible.SelectMany(g => members[g.Group].Select(i => (i, g.Index))).ToArray());
    }

    /// <summary>Gives the report the records that print, and its other dataset every record.</summary>
    internal static async Task SetDataAsync(Report report, DataTable rows, string scope)
    {
        // The next instance of a subreport can have other records.
        Bands.Emptied.Value?.Remove(scope);
        if (rows.Rows.Count == 0 && rows.ExtendedProperties[Key] is Counted emptied) Bands.Emptied.Value?.Add(scope, emptied);
        if (rows.ExtendedProperties[Key] is not Counted { Plan: { HasRegions: true } plan } counted)
        {
            await report.DataSets[DataSet].SetData(rows).ConfigureAwait(false);
            return;
        }
        var printed = plan.grouped ? rows.Copy() : rows;
        await report.DataSets[Everything].SetData(plan.WithGroups(counted, printed)).ConfigureAwait(false);
        await report.DataSets[DataSet].SetData(printed).ConfigureAwait(false);
        // The engine gives a region in a row of a table the records of that row, whatever dataset it names.
        foreach (string name in plan.nested)
            if (((IDictionary)Regions.GetValue(report.ReportDefinition)!)[name] is { } region && Region.IsInstanceOfType(region))
            {
                Around.SetValue(region, null);
                Data.SetValue(region, SelectionProbe.DataSet(report.ReportDefinition, Everything));
            }
    }

    // Every record with the numbers of its groups, whether each prints, and what the print knows of a whole group: its rank, and the
    // record that a format of a cross-tab reads.
    private DataTable WithGroups(Counted counted, DataTable printed)
    {
        var records = counted.Records.Copy();
        var shared = PrintCrossTabFormats.BoundaryColumns(layout).ToList();
        if (grouped)
        {
            shared.AddRange(report.Groups.Select((g, level) => (RdlConverter.TopNRankField(g.Level), level)).Where(c => printed.Columns.Contains(c.Item1)));
            foreach (var (column, _) in shared.Where(c => !records.Columns.Contains(c.Column))) records.Columns.Add(column, printed.Columns[column]!.DataType);
            foreach (var table in new[] { printed, records })
                for (int level = 0; level < report.Groups.Count; level++)
                {
                    table.Columns.Add(Printed(level), typeof(int));
                    table.Columns.Add(Number(level), typeof(int));
                }
        }
        var shown = printed.Rows.Cast<DataRow>().Where(counted.Prints).ToArray();
        foreach (var (column, level) in shared)
        {
            var values = printed.Rows.Cast<DataRow>().Where(r => !r.IsNull(column)).GroupBy(r => counted.Group(r, level)).ToDictionary(g => g.Key, g => g.First()[column]);
            foreach (DataRow row in records.Rows) row[column] = values.GetValueOrDefault(counted.Group(row, level)) ?? DBNull.Value;
        }
        for (int level = 0; grouped && level < report.Groups.Count; level++)
        {
            var groups = shown.Select(r => counted.Group(r, level)).ToHashSet();
            foreach (var table in new[] { printed, records })
                foreach (DataRow row in table.Rows)
                {
                    row[Number(level)] = counted.Group(row, level);
                    row[Printed(level)] = groups.Contains(counted.Group(row, level)) ? 1 : 0;
                }
        }
        return records;
    }
}
