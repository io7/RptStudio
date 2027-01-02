using System.Collections;
using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// The RDL Matrix reuses one textbox per measure for detail, row totals, column totals
// and their intersection. Crystal stores a separate field and format at each intersection.
internal sealed partial class PrintCrossTabFormats : IDisposable
{
    private const string RdlType = "RptStudio.Printing.PrintCrossTabFormats";
    private static readonly AsyncLocal<PrintCrossTabFormats?> Active = new();
    private readonly PrintCrossTabFormats? previous = Active.Value;
    private readonly PrintClock clock;
    private readonly IReadOnlyDictionary<string, object?> parameters;
    // The parameter values of the subreport that is printing, and the start of its messages.
    private readonly Dictionary<ReportLayout, (JsonElement Answers, string Subreport)> opened = [];
    private readonly List<DataRow> rows = [];
    private readonly Dictionary<ReportLayout, string> rowFields = [];
    private readonly HashSet<ReportLayout> asking = [];
    private readonly Dictionary<ReportLayout, Dictionary<(int Level, bool Last), string>> boundaryFields = [];
    private readonly List<Conditional> conditions = [];
    private readonly Dictionary<(ReportLayout Layout, string Id), string> names = [];
    private readonly HashSet<(ReportLayout Layout, string Id)> unprinted = [];
    private long remaining;
    private string? fatalError;
    internal HashSet<string> Warnings { get; } = [];

    internal void ThrowIfError() { if (fatalError != null) throw new ArgumentException(fatalError); }

    private sealed record DecimalFormat(NumberDisplay Number, string? Pattern, string? Language, int? RoundPlaces, CurrencyDisplay? Currency);
    private sealed record TemporalFormat(TemporalDisplay Temporal, string? Language);
    private sealed record Conditional(ReportLayout Layout, CellFont Literal, List<FormulaEngine.Rule> Rules, DecimalFormat? Decimal, TemporalFormat? Temporal = null)
    {
        internal Dictionary<(object? Value, int Row), (CellFont Font, object? Display)> Evaluated { get; } = [];
        // Set for a heading, whose value is a group's field: how the formula engine takes a date of that field.
        internal string? HeadingDateFormat { get; init; }
    }

    private sealed record CellFont(string Family, double Points, bool Bold, bool Italic, bool Underline, bool Strikeout, string Color, string Vertical = "Top", string Horizontal = "General")
    {
        internal string Get(string key) => key switch
        {
            "FontFamily" => Family,
            "FontSize" => PrintConditionalFormats.FontEmPoints(Family, Points, Bold, Italic).ToString("0.###", CultureInfo.InvariantCulture) + "pt",
            "FontWeight" => Bold ? "Bold" : "Normal",
            "FontStyle" => Italic ? "Italic" : "Normal",
            "VerticalAlign" => Vertical,
            "TextAlign" => Horizontal,
            "TextDecoration" => Strikeout ? "LineThrough" : Underline ? "Underline" : "None",
            _ => Color,
        };
    }

    private static bool FontRule(FormatRule rule) => rule.Property is "FontName" or "FontSize" or "FontStyle" or "Underline" or "Strikeout" or "FontColor" or "VerticalAlignment" or "Alignment";
    private static bool CellRule(FormatRule rule) => FontRule(rule) || FormatProperties.IsNumericFormatProperty(rule.Property) || FormatProperties.IsTemporalFormatProperty(rule.Property);

    static PrintCrossTabFormats() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintCrossTabFormats));

    internal PrintCrossTabFormats(PrintClock clock, RuntimeOverrides data)
    {
        this.clock = clock;
        parameters = data.Parameters;
        remaining = PrintData.AvailableCells(data);
        Active.Value = this;
    }

    public void Dispose() => Active.Value = previous;

    // The parser leaves several matrices unnamed. Associate each with its native placement before
    // the converter assigns counter-based names that depend on all preceding report objects.
    private void NameGrids(ReportDefinition report, ReportLayout layout, bool prints)
    {
        var taken = report.Sections.SelectMany(b => b.Objects).Select(o => RdlConverter.SubreportRdlName("", o.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int next = 0;
        foreach (var section in layout.Sections.Where(s => s.FileIndex >= 0 && s.FileIndex < report.Sections.Count))
        {
            var objects = report.Sections[section.FileIndex].Objects;
            foreach (var placement in section.Objects.Where(o => o.CrossTab != null))
            {
                var matches = objects.OfType<CrossTabObject>().Where(g => g.Bounds == placement.Bounds &&
                    (g.Name.Length == 0 || g.Name == placement.Name)).Take(2).ToArray();
                var band = report.Sections[section.FileIndex];
                // A problem of a cross-tab that this print does not show stops nothing.
                if ((!prints || matches.Length > 0 && matches.All(g => Unprinted(band, g))) &&
                    (placement.CrossTab!.SummaryError != null || placement.CrossTab.CellLayouts.Count == 0 || matches.Length != 1))
                {
                    unprinted.Add((layout, placement.Id));
                    continue;
                }
                if (placement.CrossTab!.SummaryError is { } error) throw new InvalidDataException(error);
                if (placement.CrossTab.CellLayouts.Count == 0)
                {
                    if (placement.CrossTab.HasStoredSummaries) throw new InvalidDataException("Missing cross-tab cell layout.");
                    continue;
                }
                if (matches is not [var grid])
                {
                    if (placement.CrossTab!.HasStoredSummaries) throw new InvalidDataException("Cannot identify the cross-tab for its stored summaries.");
                    continue;
                }
                BindSummaries(grid, placement.CrossTab!);
                if (grid.Name.Length > 0 && report.Sections.SelectMany(s => s.Objects).Count(o => o.Name == grid.Name) == 1)
                {
                    names[(layout, placement.Id)] = RdlConverter.SubreportRdlName("", grid.Name);
                    continue;
                }
                string name;
                do { name = "RptStudioCrossTab" + (++next).ToString(CultureInfo.InvariantCulture); } while (!taken.Add(name));
                names[(layout, placement.Id)] = name;
                objects[objects.IndexOf(grid)] = new CrossTabObject
                {
                    Name = name, Bounds = grid.Bounds, Format = grid.Format, SuppressOverride = grid.SuppressOverride, SuppressFormula = grid.SuppressFormula,
                    RowGroupFields = grid.RowGroupFields, ColumnGroupFields = grid.ColumnGroupFields, Cells = grid.Cells, ShowGrid = grid.ShowGrid,
                    SuppressRowGrandTotals = grid.SuppressRowGrandTotals, SuppressColumnGrandTotals = grid.SuppressColumnGrandTotals,
                    ColumnHeaderHeightTwips = grid.ColumnHeaderHeightTwips, RowHeaderWidthTwips = grid.RowHeaderWidthTwips,
                    CellLayouts = grid.CellLayouts, RowLevels = grid.RowLevels, ColumnLevels = grid.ColumnLevels,
                };
            }
        }
    }

    /// <param name="prints">False for a subreport that this print only names, because it opens on demand.</param>
    internal static void Bind(ReportDefinition report, ReportLayout layout, HashSet<DataTable> tables, bool prints)
    {
        var active = Active.Value;
        if (active == null || !layout.Sections.Any(s => s.Objects.Any(o => o.CrossTab != null))) return;
        active.NameGrids(report, layout, prints);
        if (tables.Count == 0) return;
        static IEnumerable<ReportFormula> SectionRules(LayoutSection s, PrintCrossTabFormats active, ReportLayout layout)
        {
            foreach (var o in s.Objects)
            {
                if (o.Kind == "Field" && o.GridId is { } id && active.names.ContainsKey((layout, id)))
                {
                    foreach (var rule in o.AppliedFormatRules.Where(CellRule))
                        yield return rule.Expression;
                    if (o.NumberDisplay?.Currency is { HasFormulas: true } currency)
                    {
                        if (currency.SymbolFormula != null && !o.AppliedFormatRules.Any(r => r.Property == "CurrencySymbol"))
                            yield return currency.SymbolFormula;
                        if (currency.SymbolTypeFormula != null && !o.AppliedFormatRules.Any(r => r.Property == "CurrencySymbolType"))
                            yield return currency.SymbolTypeFormula;
                        if (currency.SymbolPositionFormula != null && !o.AppliedFormatRules.Any(r => r.Property == "CurrencyPosition"))
                            yield return currency.SymbolPositionFormula;
                    }
                    if (o.NumberDisplay is { HasExtendedFormulas: true } num)
                    {
                        foreach (var ext in num.ExtendedFormulas)
                            if (!o.AppliedFormatRules.Any(r => r.Property == ext.Property))
                                yield return ext.Formula;
                    }
                    if (o.TemporalDisplay is { HasFormulas: true } temporal)
                    {
                        foreach (var ext in temporal.Formulas)
                            if (!o.AppliedFormatRules.Any(r => r.Property == ext.Property))
                                yield return ext.Formula;
                    }
                }
                else if (o.CrossTab is { CellLayouts.Count: > 0 } grid && active.names.ContainsKey((layout, o.Id)))
                {
                    foreach (var fmt in grid.CellLayouts.SelectMany(c => c.SummaryFormats))
                    {
                        if (fmt.CurrencySymbolFormula != null) yield return new ReportFormula(fmt.CurrencySymbolFormula);
                        if (fmt.CurrencySymbolTypeFormula != null) yield return new ReportFormula(fmt.CurrencySymbolTypeFormula);
                    }
                }
            }
        }
        var bands = layout.Sections.Where(s => s.FileIndex >= 0 && s.FileIndex < report.Sections.Count)
            .Select(s => (Band: report.Sections[s.FileIndex], Rules: SectionRules(s, active, layout).Distinct().ToArray()))
            .Where(s => s.Rules.Length > 0).ToArray();
        if (bands.Length == 0) return;
        if (bands.SelectMany(b => b.Rules).Any(rule => PrintGroupSelection.Dependencies(rule, layout.Formulas, layout.Functions).Any(c => c.References.Any(r => r.Name.StartsWith('?')))))
            active.asking.Add(layout);
        // Rules that only inspect CurrentFieldValue or parameters need no sorted record probe.
        var boundaries = bands.Where(s => (report.Groups.Count > 0 || report.SortFields.Count > 0) &&
                FormulaEngine.CheckFormulas(s.Rules, functions: layout.Functions).Any(check =>
                    check.References.Any(r => !r.Name.StartsWith('?')) || check.Calls.Any(layout.Functions.ContainsKey)))
            .Select(s => Boundary(s.Band)).OfType<(int Level, bool Last)>().Distinct().ToArray();
        active.remaining -= tables.Sum(t => (long)t.Rows.Count) * (1 + boundaries.Length);
        if (active.remaining < 0) throw new ArgumentException("Choose fewer preview rows or cross-tab formatting rules.");
        // The places of one stored subreport share its layout, and so the names of these columns.
        string AddField(string stem, string? shared)
        {
            string field = shared ?? stem;
            for (int suffix = 2; shared == null && (report.Fields.Any(f => f.Name.Equals(field, StringComparison.OrdinalIgnoreCase)) || tables.Any(t => t.Columns.Contains(field))); suffix++)
                field = stem + suffix.ToString(CultureInfo.InvariantCulture);
            report.Fields.Add(new DatabaseField { Name = field, ColumnName = field, DataType = "Int32" });
            foreach (var table in tables.Where(t => !t.Columns.Contains(field))) table.Columns.Add(field, typeof(int));
            return field;
        }
        var filled = active.rowFields.TryGetValue(layout, out string? first) ? tables.Where(t => t.Columns.Contains(first)).ToHashSet() : [];
        string name = AddField("RptStudioMatrixRow", first);
        active.rowFields[layout] = name;
        if (boundaries.Length > 0)
        {
            var known = active.boundaryFields.GetValueOrDefault(layout);
            active.boundaryFields[layout] = boundaries.ToDictionary(key => key, key => AddField("RptStudioMatrixBand", known?.GetValueOrDefault(key)));
        }
        foreach (var table in tables.Except(filled))
        {
            foreach (DataRow row in table.Rows)
            {
                active.rows.Add(row);
                row[name] = active.rows.Count;
            }
        }
    }

    private static (int Level, bool Last)? Boundary(Section band) => band.Type switch
    {
        SectionType.ReportHeader => (-1, false), SectionType.ReportFooter => (-1, true),
        SectionType.GroupHeader => (band.GroupLevel, false), SectionType.GroupFooter => (band.GroupLevel, true),
        _ => null
    };

    internal static bool NeedsOrder(ReportLayout? layout) => layout != null && Active.Value?.boundaryFields.ContainsKey(layout) == true;

    private static IEnumerable<CrossTabDefinition> PrintedGrids(ReportLayout? layout, string printed) =>
        Active.Value?.names.Where(n => n.Key.Layout == layout && n.Value == printed)
            .SelectMany(n => layout!.Sections.SelectMany(s => s.Objects).Where(o => o.Id == n.Key.Id))
            .Select(o => o.CrossTab).OfType<CrossTabDefinition>() ?? [];

    /// <summary>The report's own names of the fields in a printed cross-tab.</summary>
    internal static IEnumerable<string> Fields(ReportLayout? layout, string printed) => PrintedGrids(layout, printed)
        .SelectMany(grid => grid.Rows.Concat(grid.Columns).Select(axis => axis.Field).Concat(grid.Measures.Select(m => m.Field)));

    internal static CrossTabDefinition? PercentageGrid(ReportLayout? layout, string printed) =>
        PrintedGrids(layout, printed).FirstOrDefault(grid => grid.Measures.Any(m => m.ColumnPercentage));

    /// <summary>The columns with the first or last record of a group, and the level of the group.</summary>
    internal static IEnumerable<(string Column, int Level)> BoundaryColumns(ReportLayout? layout) =>
        layout != null && Active.Value?.boundaryFields.TryGetValue(layout, out var fields) == true ? fields.Select(f => (f.Value, f.Key.Level)) : [];

    /// <summary>Whether a format of a cell reads a parameter. A subreport has a value of its own for it.</summary>
    internal static bool ReadsParameter(ReportLayout? layout) => layout != null && Active.Value?.asking.Contains(layout) == true;

    /// <summary>The cells of a subreport print before it opens again, so they take these values. The read pass calculates its formulas in a
    /// copy of the records.</summary>
    internal static void Open(ReportDefinition report, ReportLayout? layout, ReportLayout? asked, IReadOnlyDictionary<string, object?> answers, string subreport, DataTable? read = null)
    {
        if (layout == null || Active.Value is not { } active || !active.rowFields.ContainsKey(layout) && !active.conditions.Any(c => ReferenceEquals(c.Layout, layout))) return;
        var values = SubreportAnswers.Bind(report, asked ?? layout, answers);
        if (read != null && active.rowFields.TryGetValue(layout, out string? field) && read.Columns.Contains(field))
            foreach (DataRow row in read.Rows) active.rows[(int)row[field] - 1] = row;
        else if (active.opened.TryGetValue(layout, out var last) && last.Answers.GetRawText() == values.GetRawText()) return;
        active.opened[layout] = (values, subreport);
        foreach (var condition in active.conditions.Where(c => ReferenceEquals(c.Layout, layout))) condition.Evaluated.Clear();
    }

    // The probe uses the converted report's record selection, group sorting and detail sorting.
    // A linked child can see a different first or last record for each parent invocation.
    internal static async Task<DataTable> PrepareRowsAsync(ReportDefinition report, ReportLayout? layout, string rdl, DataTable data, IDictionary? parameters)
    {
        if (layout == null || data.Rows.Count == 0 || Active.Value is not { } active ||
            !active.boundaryFields.TryGetValue(layout, out var boundaries)) return data;
        var positions = await SelectionProbe.GroupRowsAsync(report, rdl, data, parameters, [], includeSortsWithoutDetails: true);
        var order = Enumerable.Range(0, positions.Length).Where(i => positions[i] != null).OrderBy(i => positions[i]!.RecordNumber).ToArray();
        var result = data.Copy();
        foreach (var ((level, last), column) in boundaries)
        foreach (var group in order.GroupBy(i => level < 0 ? 0 : positions[i]!.Levels[level]))
        {
            object record = data.Rows[last ? group.Last() : group.First()][active.rowFields[layout]];
            foreach (int index in group) result.Rows[index][column] = record;
        }
        return result;
    }

    internal static string Rewrite(ReportDefinition definition, ReportLayout? layout, string rdl, PrintObjectLooks? looks = null)
    {
        if (layout == null || !rdl.Contains("<Matrix ", StringComparison.Ordinal) &&
            !layout.Sections.Any(s => s.Objects.Any(o => o.CrossTab is { HasStoredSummaries: true }))) return rdl;
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        var matrices = document.Descendants(ns + "Matrix").ToLookup(m => (string?)m.Attribute("Name"), StringComparer.Ordinal);
        var dateExpressions = document.Descendants(ns + "Field")
            .Where(f => (string?)f.Element(ns + "TypeName") == "DateTime")
            .Select(f => "=Fields!" + (string?)f.Attribute("Name") + ".Value")
            .ToHashSet(StringComparer.Ordinal);
        bool changed = false;
        foreach (var section in layout.Sections)
        foreach (var obj in section.Objects)
        {
            if (obj.CrossTab is not { CellLayouts.Count: > 0 } grid) continue;
            if (Active.Value is not { } active || !active.names.TryGetValue((layout, obj.Id), out string? name))
            {
                if (Active.Value?.unprinted.Contains((layout, obj.Id)) == true) continue;
                if (grid.HasStoredSummaries) throw new InvalidDataException("Cannot bind the printed cross-tab.");
                continue;
            }
            var matches = matrices[name].Take(2).ToArray();
            if (matches.Length != 1)
            {
                // The converter leaves out what never prints.
                if (matches.Length == 0 && Unprinted(definition.Sections[section.FileIndex], name)) continue;
                if (grid.HasStoredSummaries) throw new InvalidDataException("Cannot identify the cross-tab in the printed report.");
                continue;
            }
            var fields = section.Objects.Where(o => o.GridId == obj.Id && o.FormatIndex != null).ToDictionary(o => o.FormatIndex!.Value);
            changed |= DateAxes(matches[0], grid, dateExpressions);
            var model = definition.Sections[section.FileIndex].Objects.OfType<CrossTabObject>()
                .Where(g => RdlConverter.SubreportRdlName("", g.Name) == name).Take(2).ToArray();
            changed |= PrintCrossTabSubtotals.Apply(matches[0], grid, model is [var one] ? one : null);
            changed |= active.RewriteGrid(matches[0], grid, fields, layout, definition.Sections[section.FileIndex], looks);
            changed |= active.AlignHeadings(matches[0], grid, fields, layout, definition.Sections[section.FileIndex]);
            if (looks != null) changed |= PlaceHeadings(matches[0], grid, fields, model is [var headed] ? headed : null, looks);
        }
        return changed ? document.ToString(SaveOptions.DisableFormatting) : rdl;
    }

    private static bool Unprinted(Section section, string name) => section.Objects.OfType<CrossTabObject>()
        .FirstOrDefault(g => RdlConverter.SubreportRdlName("", g.Name) == name) is { } grid && Unprinted(section, grid);

    private static bool Unprinted(Section section, CrossTabObject grid) =>
        (grid.SuppressOverride == true || grid.SuppressOverride == null && PrintMissingColumns.Hidden(section));

    // A matrix normally orders the formatted group labels. An explicit
    // typed sort keeps March 3 before March 17 without changing the grouping.
    private static bool DateAxes(XElement matrix, CrossTabDefinition grid, HashSet<string> dates)
    {
        if (dates.Count == 0) return false;
        XNamespace ns = matrix.Name.Namespace;
        bool changed = false;
        Apply("Row", grid.Rows);
        Apply("Column", grid.Columns);
        return changed;

        void Apply(string kind, IReadOnlyList<CrossTabAxis> fields)
        {
            var axes = matrix.Element(ns + (kind + "Groupings"))?.Elements(ns + (kind + "Grouping"))
                .Select(g => g.Element(ns + ("Dynamic" + kind + "s"))).OfType<XElement>().ToArray();
            if (axes == null || axes.Length != fields.Count) return;
            for (int i = 0; i < axes.Length; i++)
            {
                var axis = axes[i];
                if (axis.Element(ns + "Grouping")?.Element(ns + "GroupExpressions")?
                    .Elements(ns + "GroupExpression").ToArray() is not [var expression] || !dates.Contains(expression.Value)) continue;
                var label = axis.Element(ns + "ReportItems")?.Element(ns + "Textbox");
                if (fields[i].Period is "Annually" or "Quarterly" && label?.Element(ns + "Value") is { } value &&
                    value.Value == expression.Value)
                {
                    // Keep the year first in the key so that Q4 sorts before Q1 of the next year.
                    string field = expression.Value[1..];
                    string year = $"Format({field}, \"yyyy\")";
                    string quarter = $"IIf(Month({field}) <= 3, \"1\", IIf(Month({field}) <= 6, \"2\", IIf(Month({field}) <= 9, \"3\", \"4\")))";
                    string Display(string body) => $"=IIf(IsNothing({field}), \"\", {body})";
                    bool quarterly = fields[i].Period == "Quarterly";
                    expression.Value = Display(quarterly ? $"{year} & {quarter}" : year);
                    value.Value = Display(quarterly ? $"{quarter} & \"/\" & {year}" : year);
                    changed = true;
                    continue;
                }
                if (!fields[i].IsDate) continue;
                if (axis.Element(ns + "Sorting") == null)
                {
                    axis.Add(new XElement(ns + "Sorting", new XElement(ns + "SortBy",
                        new XElement(ns + "SortExpression", expression.Value), new XElement(ns + "Direction", "Ascending"))));
                    changed = true;
                }
                if (label?.Element(ns + "Value")?.Value != expression.Value ||
                    label.Element(ns + "Style") is not { } style || style.Element(ns + "Format") != null) continue;
                style.Add(new XElement(ns + "Format", MachineFormats.Current.ShortDatePattern));
                changed = true;
            }
        }
    }

    private bool RewriteGrid(XElement matrix, CrossTabDefinition grid, Dictionary<int, LayoutObject> fields, ReportLayout layout, Section section, PrintObjectLooks? looks)
    {
        XNamespace ns = matrix.Name.Namespace;
        string[] Groups(string axis) => matrix.Element(ns + axis + "Groupings")?.Elements(ns + axis + "Grouping")
            .Select(g => (string?)g.Element(ns + "Dynamic" + axis + "s")?.Element(ns + "Grouping")?.Attribute("Name"))
            .OfType<string>().ToArray() ?? [];
        var rowGroups = Groups("Row");
        var columnGroups = Groups("Column");
        var boxes = matrix.Element(ns + "MatrixRows")?.Descendants(ns + "MatrixCell")
            .Select(c => c.Element(ns + "ReportItems")?.Element(ns + "Textbox")).ToArray() ?? [];
        if (boxes.Length != grid.Measures.Count)
        {
            if (grid.HasStoredSummaries) throw new InvalidDataException("The printed cross-tab has a different number of summaries.");
            return false;
        }
        string input = RecordInput(matrix, section, layout, rowGroups.FirstOrDefault() ?? columnGroups.FirstOrDefault());
        bool changed = PositionStackedSummaries(matrix, grid, fields, boxes);
        if (looks != null) changed |= PlaceValues(matrix, grid, fields, boxes, rowGroups, columnGroups, looks);
        for (int i = 0; i < boxes.Length; i++)
        {
            var box = boxes[i];
            if (box?.Element(ns + "Style") is not { } style || box.Element(ns + "Value")?.Value is not { } aggregate)
            {
                if (grid.HasStoredSummaries) throw new InvalidDataException("Cannot locate the printed cross-tab value.");
                continue;
            }
            if (grid.HasStoredSummaries) VerifySummarySource(matrix, grid.Measures[i], aggregate);
            if (grid.HasStoredSummaries && NeedsCalculation(grid.Measures[i]))
            {
                aggregate = SummaryExpression(grid.Measures[i], aggregate, matrix, columnGroups);
                box.SetElementValue(ns + "Value", aggregate);
                changed = true;
            }
            var roles = new Dictionary<(int Row, int Column), Dictionary<string, string>>();
            bool hasDecimalRule = false;
            foreach (var intersection in grid.CellLayouts)
            {
                var (format, formatIndex, roundPlaces) = grid.SummaryCell(intersection, i);
                if (format == null) continue;
                // BindSummaries gives the converted detail the same default.
                if (grid.HasStoredSummaries && format.HAlign == HorizontalAlignment.Default) format = format with { HAlign = HorizontalAlignment.Right };
                fields.TryGetValue(formatIndex ?? -1, out var placement);
                var number = placement?.NumberDisplay ?? grid.SummaryNumber(intersection, i);
                var expressions = Expressions(format, placement, aggregate, input, layout, roundPlaces, number, grid.NumberLanguage, out bool hasDecimals);
                hasDecimalRule |= hasDecimals;
                roles[(intersection.RowLevel, intersection.ColumnLevel)] = expressions;
            }
            if (!roles.TryGetValue((rowGroups.Length, columnGroups.Length), out var detail)) continue;
            if (hasDecimalRule)
            {
                // Keep every branch of a mixed Value IIf typed as Object so RDL does not coerce
                // a formatted decimal string back to the detail branch's numeric type.
                foreach (var role in roles.Values)
                    if (!role["Value"].StartsWith(RdlType, StringComparison.Ordinal))
                        role["Value"] = $"{RdlType}.PlainValue({role["Value"]})";
            }
            foreach (var (key, normal) in detail)
            {
                string Cell(int row, int col) => roles.GetValueOrDefault((row, col))?.GetValueOrDefault(key) ?? normal;
                string expression = Scope(rowGroups, row => Scope(columnGroups, col => Cell(row, col)));
                // An old document may leave the same dormant custom precision on all four cells.
                // The converter would then write it to the shared textbox as a literal.
                string storedFormat = style.Element(ns + "Format")?.Value ?? "";
                bool existingFormatDiffers = key == "Format" && normal != (storedFormat.StartsWith('=') ? storedFormat[1..] : Literal(storedFormat));
                // The converter writes neither of these.
                bool missing = key == "TextDecoration" && normal == Literal("LineThrough") || key == "VerticalAlign" && normal != Literal("Top");
                if (expression == normal && !normal.StartsWith(RdlType, StringComparison.Ordinal) && !existingFormatDiffers && !missing) continue;
                (key == "Value" ? box : style).SetElementValue(ns + key, "=" + expression);
                changed = true;
            }
        }
        return changed;
    }

    // The heading of each level has a box of its own, which already has the stored alignment. Its formula reads the
    // group's value as CurrentFieldValue, and a field from the same record as the formulas of the values.
    private bool AlignHeadings(XElement matrix, CrossTabDefinition grid, Dictionary<int, LayoutObject> fields, ReportLayout layout, Section section)
    {
        XNamespace ns = matrix.Name.Namespace;
        bool changed = false;
        foreach (string kind in new[] { "Column", "Row" })
        {
            var axes = kind == "Column" ? grid.Columns : grid.Rows;
            var groups = matrix.Element(ns + kind + "Groupings")?.Elements(ns + kind + "Grouping")
                .Select(g => g.Element(ns + "Dynamic" + kind + "s")).OfType<XElement>().ToArray() ?? [];
            for (int level = 0; level < groups.Length && level < axes.Count; level++)
            {
                if (!grid.Labels.TryGetValue((kind == "Column", level + 1, false), out int index) ||
                    fields.GetValueOrDefault(index) is not { Kind: "Field" } heading ||
                    heading.AppliedFormatRules.FirstOrDefault(r => r.Property == "Alignment") is not { } rule ||
                    groups[level].Element(ns + "ReportItems")?.Element(ns + "Textbox") is not { } box ||
                    box.Element(ns + "Value")?.Value is not ['=', .. var value]) continue;
                var style = box.Element(ns + "Style");
                if (style == null) box.Add(style = new XElement(ns + "Style"));
                var stored = new CellFont("Arial", 10, false, false, false, false, "#000000", Horizontal: style.Element(ns + "TextAlign")?.Value ?? "General");
                int condition = conditions.Count;
                conditions.Add(new(layout, stored, [new(rule.Property, rule.Expression, "RptStudioMatrixValue")], null)
                {
                    HeadingDateFormat = layout.Inputs?.DateFormat(axes[level].Field) ?? (axes[level].IsDate ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss")
                });
                // A heading is outside the groups of the other axis, and every row of a group band has the band's record.
                string input = RecordInput(matrix, section, layout, null);
                style.SetElementValue(ns + "TextAlign", $"={RdlType}.Value({condition}, {value}, {input}, {Literal("TextAlign")})");
                changed = true;
            }
        }
        return changed;
    }

    // A stacked cell has one pair of margins. The converter divides the full cell
    // into equal MatrixRows and insets each one. Keep that grid pitch, but put the
    // later values at their saved offsets from the first field. A shared textbox
    // can use the offsets only if detail and totals agree.
    private static bool PositionStackedSummaries(XElement matrix, CrossTabDefinition grid,
        Dictionary<int, LayoutObject> fields, XElement?[] boxes)
    {
        if (boxes.Length < 2 || !grid.HasStoredSummaries) return false;
        XNamespace ns = matrix.Name.Namespace;
        var rows = matrix.Element(ns + "MatrixRows")!.Elements(ns + "MatrixRow").ToArray();
        if (rows.Length != boxes.Length) return false;
        int[]? offsets = null;
        foreach (var cell in grid.CellLayouts)
        {
            var local = new int[boxes.Length];
            int end = 0;
            for (int i = 0; i < boxes.Length; i++)
            {
                var (_, index, _) = grid.SummaryCell(cell, i);
                if (index == null || !fields.TryGetValue(index.Value, out var field)) return false;
                var bounds = field.Bounds;
                int top = bounds.Top - cell.Box.Top;
                if (top < end || bounds.Height <= 0 || bounds.Height > cell.Box.Height - top) return false;
                if (i == 0 && top != cell.MarginTopTwips) return false;
                local[i] = top - cell.MarginTopTwips;
                end = top + bounds.Height;
            }
            if (offsets != null && !offsets.SequenceEqual(local)) return false;
            offsets = local;
        }
        if (offsets == null) return false;

        bool changed = false;
        double rowTop = 0;
        for (int i = 1; i < rows.Length; i++)
        {
            if (!PrintFontSize.Points(rows[i - 1].Element(ns + "Height")?.Value, out double height) || height <= 0) break;
            rowTop += height;
            double delta = offsets[i] / 20d - rowTop;
            if (Math.Abs(delta) < 0.001 || boxes[i]?.Element(ns + "Style") is not { } style) continue;
            if (!PrintFontSize.Points(style.Element(ns + "PaddingTop")?.Value ?? "0pt", out double top) ||
                !PrintFontSize.Points(style.Element(ns + "PaddingBottom")?.Value ?? "0pt", out double bottom)) continue;
            // Move the baseline correction with the value, keeping the same room for text.
            style.SetElementValue(ns + "PaddingTop", FormattableString.Invariant($"{top + delta:0.##}pt"));
            style.SetElementValue(ns + "PaddingBottom", FormattableString.Invariant($"{bottom - delta:0.##}pt"));
            changed = true;
        }
        return changed;
    }

    private static string Scope(string[] groups, Func<int, string> value)
    {
        string expression = value(groups.Length);
        for (int level = groups.Length - 1; level >= 0; level--)
        {
            string other = value(level);
            if (other != expression) expression = $"IIf(InScope({Literal(groups[level])}), {expression}, {other})";
        }
        return expression;
    }

    // A field in a cell's condition reads the current record of the band that owns the grid,
    // even in empty intersections. CurrentFieldValue still uses that intersection's aggregate.
    private string RecordInput(XElement matrix, Section section, ReportLayout layout, string? axis)
    {
        if (!rowFields.TryGetValue(layout, out string? row)) return "0";
        XNamespace ns = matrix.Name.Namespace;
        if (Boundary(section) is not { } boundary) return $"First(Fields!{row}.Value)";
        // Every row of a group matrix carries its band's boundary. The outer axis still
        // has a row when this particular row/column intersection is empty.
        string? scope = boundary.Level < 0 ? matrix.Element(ns + "DataSetName")?.Value : axis;
        string function = boundary.Last ? "Last" : "First";
        if (boundaryFields.TryGetValue(layout, out var fields) && fields.TryGetValue(boundary, out var prepared))
        {
            row = prepared;
            function = "First";
        }
        return $"{function}(Fields!{row}.Value{(scope == null ? "" : ", " + Literal(scope))})";
    }

    internal Dictionary<string, string> Expressions(ObjectFormat format, LayoutObject? placement, string aggregate, string input,
        ReportLayout layout, int? roundPlaces, NumberDisplay? number, string? language, out bool hasDecimalRule)
    {
        var literal = new CellFont(format.FontName ?? "Arial", format.FontSize ?? 10, format.Bold, format.Italic,
            format.Underline, placement?.Font?.Strikeout == true, format.ForeColor ?? "#000000",
            placement?.Look?.VerticalAlignment ?? "Top",
            format.HAlign switch { HorizontalAlignment.Default => "General", HorizontalAlignment.Justify => "Justified", var align => align.ToString() });
        string[] keys = ["FontFamily", "FontSize", "FontWeight", "FontStyle", "TextDecoration", "Color", "VerticalAlign", "TextAlign"];
        var values = keys.ToDictionary(key => key, key => Literal(literal.Get(key)));
        values["Format"] = RdlCulture.Convert(() => DateFormat(null, format) ?? CurrencyFormat(null, format)) is { Length: > 1 } expression && expression[0] == '='
            ? expression[1..] : Literal(format.FormatString ?? "");
        string summary = aggregate.TrimStart('=');
        // Rounding to tens or hundreds has negative places: RDL takes "-1" whatever the machine's minus sign.
        values["Value"] = roundPlaces.HasValue ? FormattableString.Invariant($"{RdlType}.Rounded({summary}, {roundPlaces.Value})") : summary;
        var rules = placement?.AppliedFormatRules.Where(FontRule)
            .Select(r => new FormulaEngine.Rule(r.Property, r.Expression, "RptStudioMatrixValue")).ToList() ?? [];
        var numericRules = number == null ? [] : placement?.AppliedFormatRules.Where(r => FormatProperties.IsNumericFormatProperty(r.Property)).ToList() ?? [];
        var currency = number?.ResolveCurrency(format);
        hasDecimalRule = numericRules.Count > 0 || currency is { HasFormulas: true } || number is { HasExtendedFormulas: true } || number is { NeedsStaticOverride: true };
        DecimalFormat? decimalFormat = null;
        if (hasDecimalRule)
        {
            var addedNumeric = new HashSet<string>(StringComparer.Ordinal);
            foreach (var nr in numericRules)
                if (addedNumeric.Add(nr.Property))
                    rules.Add(new(nr.Property, nr.Expression, "RptStudioMatrixValue"));
            if (currency?.SymbolFormula is { } symbolFormula && addedNumeric.Add("CurrencySymbol"))
                rules.Add(new("CurrencySymbol", symbolFormula, "RptStudioMatrixValue"));
            if (currency?.SymbolTypeFormula is { } typeFormula && addedNumeric.Add("CurrencySymbolType"))
                rules.Add(new("CurrencySymbolType", typeFormula, "RptStudioMatrixValue"));
            if (currency?.SymbolPositionFormula is { } posFormula && addedNumeric.Add("CurrencyPosition"))
                rules.Add(new("CurrencyPosition", posFormula, "RptStudioMatrixValue"));
            if (number != null)
            {
                foreach (var ext in number.ExtendedFormulas)
                    if (addedNumeric.Add(ext.Property))
                        rules.Add(new(ext.Property, ext.Formula, "RptStudioMatrixValue"));
            }
            decimalFormat = new(number!, placement?.NumberPattern ?? format.FormatString,
                placement?.NumberLanguage ?? language, roundPlaces, currency);
        }
        var temporal = placement?.TemporalDisplay;
        var temporalRules = temporal == null ? [] : placement?.AppliedFormatRules.Where(r => FormatProperties.IsTemporalFormatProperty(r.Property)).ToList() ?? [];
        bool hasTemporalRule = temporal != null && (temporalRules.Count > 0 || temporal.NeedsFormatting);
        TemporalFormat? temporalFormat = null;
        if (hasTemporalRule)
        {
            var addedTemporal = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tr in temporalRules)
                if (addedTemporal.Add(tr.Property))
                    rules.Add(new(tr.Property, tr.Expression, "RptStudioMatrixValue"));
            foreach (var ext in temporal!.Formulas)
                if (addedTemporal.Add(ext.Property))
                    rules.Add(new(ext.Property, ext.Formula, "RptStudioMatrixValue"));
            temporalFormat = new(temporal, placement?.NumberLanguage ?? language);
        }
        hasDecimalRule = hasDecimalRule || hasTemporalRule;
        if (rules.Count == 0 && !hasDecimalRule) return values;
        int index = conditions.Count;
        conditions.Add(new(layout, literal, rules, decimalFormat, temporalFormat));
        if (hasDecimalRule) values["Value"] = $"{RdlType}.DecimalValue({index}, {summary}, {input})";
        foreach (string key in keys)
        {
            bool variable = rules.Any(r => r.Id switch
            {
                "FontName" => key is "FontFamily" or "FontSize", "FontStyle" => key is "FontWeight" or "FontStyle" or "FontSize",
                "FontSize" => key == "FontSize", "FontColor" => key == "Color",
                "Underline" or "Strikeout" => key == "TextDecoration", "VerticalAlignment" => key == "VerticalAlign",
                "Alignment" => key == "TextAlign",
                _ => false
            });
            if (variable) values[key] = $"{RdlType}.Value({index}, {summary}, {input}, {Literal(key)})";
        }
        return values;
    }

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "DateOrderFormat")]
    private static extern string? DateFormat(RdlConverter? converter, ObjectFormat format);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "CurrencySymbolFormat")]
    private static extern string? CurrencyFormat(RdlConverter? converter, ObjectFormat format);

    private static string Literal(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    private static bool TryGetDecimal(object? value, out decimal amount)
    {
        if (value is decimal d) { amount = d; return true; }
        if (value is null or DBNull) { amount = 0; return false; }
        return decimal.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
            NumberStyles.Float, CultureInfo.InvariantCulture, out amount);
    }

    public static object? PlainValue(object? value) => value;

    // Crystal rounds after aggregation, independently of how many decimal positions it prints.
    public static object? Rounded(object? value, int places) =>
        TryGetDecimal(value, out decimal amount) ? CrossTabDefinition.RoundSummary(amount, places) : value;

    public static object? DecimalValue(int index, object? summary, int row)
    {
        var active = Active.Value ?? throw new InvalidOperationException("Missing cross-tab formatting context.");
        return Evaluate(active, active.conditions[index], summary, row).Display;
    }

    // RDL supplies the intersection's aggregate and the original record for the enclosing band.
    public static string Value(int index, object? summary, int row, string property)
    {
        var active = Active.Value ?? throw new InvalidOperationException("Missing cross-tab formatting context.");
        return Evaluate(active, active.conditions[index], summary, row).Font.Get(property);
    }

    private static (CellFont Font, object? Display) Evaluate(PrintCrossTabFormats active, Conditional condition, object? summary, int row)
    {
        if (condition.Evaluated.TryGetValue((summary, row), out var cached)) return cached;
        var input = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (row > 0 && row <= active.rows.Count)
        {
            var record = active.rows[row - 1];
            foreach (DataColumn col in record.Table.Columns)
                // Without an answer of its own to a parameter, a record has the answer of the report.
                if (col.DataType != typeof(byte[]) && !(col.ColumnName.StartsWith('?') && record.IsNull(col))) input[col.ColumnName] = record.IsNull(col) ? null : record[col];
        }
        var layout = condition.Layout;
        bool inSubreport = active.opened.TryGetValue(layout, out var own);
        if (!inSubreport)
            foreach (var (name, value) in active.parameters) input["?" + name] = value;
        input["RptStudioMatrixValue"] = summary switch
        {
            // The matrix engine represents a database null in a numeric field as NaN.
            DBNull or double.NaN or float.NaN => null,
            DateTime date when condition.HeadingDateFormat is { } format => new { date = date.ToString(format, CultureInfo.InvariantCulture) },
            _ => summary
        };
        var data = JsonSerializer.SerializeToElement(input);
        var results = condition.Rules.Count == 0
            ? new Dictionary<string, FormulaEngine.Answer>()
            : FormulaEngine.EvaluateRows([layout.Inputs?.Bind(data, own.Answers) ?? data], layout.Formulas, condition.Rules,
                active.clock, false, layout.Parameters.Select(p => p.Name).ToArray(), layout.Functions, selections: layout.Selections, inputs: layout.Inputs)[0];
        var font = condition.Literal;
        object? display = condition.Decimal is { RoundPlaces: int places } && TryGetDecimal(summary, out decimal rounded)
            ? CrossTabDefinition.RoundSummary(rounded, places) : summary;
        var overrides = new NumberFormatOverrides();
        var temporalOverrides = new TemporalFormatOverrides();
        bool invalidNumber = false;
        foreach (var (key, result) in results)
        {
            // The report engine works out the total's formats for a cell too, so the failure can be of a cell that does not print.
            if (inSubreport && result.NativeError)
                active.Warnings.Add($"{own.Subreport}a cross-tab cell keeps its stored {key}, because the formula \"{condition.Rules.First(r => r.Id == key).Formula.Text}\" fails: {result.Error}");
            if (FormatProperties.IsTemporalFormatProperty(key))
            {
                if (result.Error != null) { active.fatalError ??= own.Subreport + result.Error; continue; }
                if (result.Default) continue;
                try
                {
                    if (FormatResult.Value(key, result) is { } decoded)
                        temporalOverrides.ApplyDecoded(key, decoded);
                }
                catch (ArgumentException ex) { active.fatalError ??= own.Subreport + ex.Message; }
                continue;
            }
            if (FormatProperties.IsNumericFormatProperty(key))
            {
                if (result.Error != null) { invalidNumber = true; continue; }
                if (result.Default) continue;
                try
                {
                    switch (key)
                    {
                        case "DecimalPlaces":
                            if (FormatResult.DecimalPlaces(result.Value) is { } d) overrides.Decimals = d;
                            else invalidNumber = true;
                            break;
                        case "Rounding":
                            if (FormatResult.RoundingPlaces(result.Value) is { } r) overrides.RoundPlaces = r;
                            else invalidNumber = true;
                            break;
                        case "Zero":
                            overrides.SuppressZero = FormatResult.BooleanOrNull(result.Value, "Suppress if zero");
                            break;
                        case "Negative":
                            if (result.Value.ValueKind == JsonValueKind.Null) break;
                            if (FormatResult.NegativeFormat(result.Value) is { } n) overrides.Negative = n;
                            else invalidNumber = true;
                            break;
                        case "Thousands":
                            overrides.Thousands = FormatResult.BooleanOrNull(result.Value, "Thousands separator");
                            break;
                        case "LeadingZero":
                            overrides.LeadingZero = FormatResult.BooleanOrNull(result.Value, "Leading zero");
                            break;
                        case "ThousandsSymbol":
                            overrides.ThousandsSymbol = FormatResult.StringOrNull(result.Value, "Thousands symbol");
                            break;
                        case "DecimalSymbol":
                            overrides.DecimalSymbol = FormatResult.StringOrNull(result.Value, "Decimal symbol");
                            break;
                        case "CurrencySymbol":
                            overrides.CurrencySymbol = FormatResult.CurrencySymbol(result.Value);
                            break;
                        case "CurrencySymbolType":
                            if (result.Value.ValueKind == JsonValueKind.Null) break;
                            if (FormatResult.CurrencySymbolType(result.Value) is { } t) overrides.CurrencySymbolType = t;
                            else invalidNumber = true;
                            break;
                        case "CurrencyPosition":
                            if (result.Value.ValueKind == JsonValueKind.Null) break;
                            if (FormatResult.CurrencyPosition(result.Value) is { } p) overrides.CurrencyPosition = p;
                            else invalidNumber = true;
                            break;
                        case "DisplayReverseSign":
                            overrides.ReverseSign = FormatResult.BooleanOrNull(result.Value, "Reverse sign for display");
                            break;
                        case "OneCurrencySymbolPerPage":
                            _ = FormatResult.BooleanOrNull(result.Value, "One symbol per page");
                            break;
                    }
                }
                catch (ArgumentException) { invalidNumber = true; }
                continue;
            }
            if (result.Default || result.Error != null) continue;
            if (key == "FontStyle")
            {
                if (FormulaEngine.TryDecodeFontStyle(result, out var bold, out var italic, out _))
                    font = font with { Bold = bold ?? font.Bold, Italic = italic ?? font.Italic };
            }
            else
            {
                string? text;
                try { text = FormatResult.Value(key, result); }
                catch (ArgumentException) { continue; }
                if (text == null) continue;
                font = key switch
                {
                    "FontName" => font with { Family = text }, "FontSize" => font with { Points = double.Parse(text, CultureInfo.InvariantCulture) },
                    "Underline" => font with { Underline = text == "true" }, "Strikeout" => font with { Strikeout = text == "true" },
                    "FontColor" => font with { Color = text }, "VerticalAlignment" => font with { Vertical = text },
                    // A summary with the default alignment prints at the right of its cell. A heading keeps the default of its type.
                    "Alignment" => font with { Horizontal = text switch { "General" when condition.HeadingDateFormat == null => "Right", "Justify" => "Justified", _ => text } }, _ => font,
                };
            }
        }
        if (condition.Decimal is { } numberFormat)
        {
            if (invalidNumber) display = "";
            else if ((overrides.HasAnyValue || numberFormat.Currency is { HasFormulas: true } || numberFormat.Number.HasExtendedFormulas || numberFormat.Number.NeedsStaticOverride) && TryGetDecimal(summary, out decimal raw))
                display = numberFormat.Number.Format(raw, overrides, numberFormat.Pattern, numberFormat.Language, numberFormat.Currency);
        }
        else if (condition.Temporal is { } tempFormat && active.fatalError == null)
        {
            DateTime? temporalValue = summary switch
            {
                DateTime dt => dt,
                string s when TemporalDisplay.TryParseTemporal(s, out var parsed) => parsed,
                _ => null
            };
            if (temporalValue is { } dtVal)
                display = tempFormat.Temporal.Format(dtVal, temporalOverrides, tempFormat.Language);
        }
        var evaluated = (font, display);
        condition.Evaluated.Add((summary, row), evaluated);
        return evaluated;
    }
}
