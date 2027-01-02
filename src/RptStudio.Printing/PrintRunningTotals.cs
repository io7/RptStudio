using System.Collections;
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;
using ValueComparer = RptStudio.Printing.RunningTotalAccumulator.ValueComparer;

namespace RptStudio.Printing;

/// <summary>
/// Running totals as Crystal prints them. Crystal computes a running total while it prints,
/// over the records in print order that record and group selection keep. Before a record it
/// starts over when the reset field or group changes or the reset formula is true; then it
/// adds the record when the record is evaluated: always, when the evaluate field or group
/// changes (the first record counts as a change), or when the evaluate formula is true. Each
/// total's value after each record goes into a column of its own, so a placement prints the
/// value at the record its section shows: a group header its group's first record, a group
/// footer its last, a page header the page's first and a page footer the page's last printed
/// record (on the last page every record, when a group or report footer prints after them).
/// The pass runs for the report it prints: a main report, or an on-demand subreport opened from
/// the preview. An embedded subreport's totals keep the converter's expressions. So does a total
/// over a field whose type the pass cannot tell, on a group the report does not have, or that meets
/// a value it cannot read or a formula that fails, with a warning when the report prints or reads
/// it. A change of a number field told from text that is not a number is computed, with a warning.
/// </summary>
internal sealed partial class PrintRunningTotals
{
    private enum ValueKind { Int, Number, Currency, Boolean, Date, Time, DateTime, String }

    // Crystal counts the records of a String or DateTime database field for an operation that
    // needs numbers (Operation becomes Count), and adds a Date field's values and a formula's
    // other values as 0 (Zero). Boolean and Time database fields are counted too (not measured).
    // The second field of a correlation, covariance or weighted average adds 0 for each record
    // when its type is not a number (SecondZero).
    private sealed record Total(NativeRunningTotal Native, string Field, ValueKind Input, ValueKind Result, int Operation, bool Zero,
        bool SecondZero = false)
    {
        // The type of the field a change-of-field reset or evaluate condition reads, when known.
        internal ValueKind? ResetKind { get; init; }
        internal ValueKind? EvaluateKind { get; init; }
        internal string Column { get; set; } = "";
        // The value after each printed record, in print order.
        internal object?[] Values { get; set; } = [];
    }

    private readonly ReportDefinition report;
    private readonly ReportLayout layout;
    private readonly List<Total> totals;
    // The totals the plan cannot compute, with their dataset field and what stops them. They
    // keep the converter's expression; ApplyAsync warns for those the report prints or reads.
    private readonly List<(string Name, string Field, string Problem)> skipped;
    private readonly ValueComparer comparer;
    private readonly List<Total> computed = [];
    // Each printed row's position in print order, from 1, for the page footer pass.
    private string? recordColumn;
    private sealed record FooterTotal(Total Total, string[]? Tooltips);
    private sealed record FooterExpression(string[]? Values, string[]? Tooltips);
    private sealed record PendingProbe(string Expression, XElement? Format, XElement? Language, bool IsVarTooltip);
    private readonly List<FooterTotal> pageFooterTotals = [];
    // From the latest built pages: the highest record each page prints, and each page footer
    // total's text with its total.
    private readonly List<FooterExpression> pageFooterExpressions = [];
    private int[] lastRecords = [];
    private readonly List<(int Page, PageText Text, FooterTotal Total)> pageFooterTexts = [];
    private readonly List<(int Page, PageText Text, FooterExpression Expression)> pageFooterExpressionTexts = [];
    private DataTable? resultRows;
    private int[] printOrder = [];
    private IDictionary? boundParameters;
    private readonly string prefix = "RptStudioRunningTotal" + Guid.NewGuid().ToString("N") + "|";

    private PrintRunningTotals(ReportDefinition report, ReportLayout layout, List<Total> totals, List<(string, string, string)> skipped, bool ignoreCase) =>
        (this.report, this.layout, this.totals, this.skipped, comparer) = (report, layout, totals, skipped, new ValueComparer(ignoreCase));

    /// <summary>Whether a page footer prints a running total that the page pass sets.</summary>
    internal bool HasPageFooters => pageFooterTotals.Count > 0 || pageFooterExpressions.Count > 0;

    /// <summary>The running totals of the report's stored definitions, with each placement's format
    /// set for the type its operation prints, and the totals this pass cannot compute, for their
    /// warnings. Null when the report has neither.</summary>
    internal static PrintRunningTotals? Plan(ReportDefinition report, ReportLayout? layout, IReadOnlyDictionary<string, string>? aliases = null)
    {
        if (layout is not { RunningTotalDefinitions.Count: > 0 }) return null;
        var (totals, skipped) = Resolve(report, layout, aliases);
        if (totals.Count == 0 && skipped.Count == 0) return null;
        var plan = new PrintRunningTotals(report, layout, totals, skipped, report.CaseInsensitiveStrings);
        plan.SetFormats(report);
        return plan;
    }

    /// <summary>The type of each running total's value, numbered as the formula engine numbers its results. A total
    /// that this pass cannot compute has none.</summary>
    internal static Dictionary<string, int> ResultKinds(ReportDefinition report, ReportLayout layout) =>
        Resolve(report, layout, null).Totals.ToDictionary(t => t.Native.Name, t => t.Result switch
        {
            ValueKind.Int or ValueKind.Number => 1, ValueKind.Currency => 2, ValueKind.Boolean => 3, ValueKind.Date => 4,
            ValueKind.Time => 5, ValueKind.DateTime => 6, _ => 7
        }, StringComparer.OrdinalIgnoreCase);

    private static (List<Total> Totals, List<(string, string, string)> Skipped) Resolve(ReportDefinition report, ReportLayout layout,
        IReadOnlyDictionary<string, string>? aliases)
    {
        var declared = report.Fields.OfType<RunningTotalField>().Select(f => f.Name.TrimStart('#')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var totals = new List<Total>();
        var skipped = new List<(string, string, string)>();
        foreach (var native in layout.RunningTotalDefinitions.Where(n => declared.Contains(n.Name)).DistinctBy(n => n.Name, StringComparer.OrdinalIgnoreCase))
        {
            string field = aliases?.GetValueOrDefault(native.Name) ?? RdlConverter.SubreportRdlName("", native.Name);
            if (InputKind(report, layout, native) is not { } input)
            {
                skipped.Add((native.Name, field, Untyped(native.Summarized)));
                continue;
            }
            if (new[] { native.Reset, native.Evaluate }.FirstOrDefault(t => t.Kind == 2 && t.Group > report.Groups.Count) is { } missing)
            {
                skipped.Add((native.Name, field, $"group {missing.Group.ToString(CultureInfo.InvariantCulture)}, which the report does not have"));
                continue;
            }
            bool formula = native.Summarized.StartsWith('@');
            bool numeric = input is ValueKind.Int or ValueKind.Number or ValueKind.Currency;
            bool numericOperation = native.Operation is 0 or 1 or 2 or 3 or 7 or 8 or 10 or 11 or 12 or 13 or 14;
            bool zero = numericOperation && !numeric && (formula || input == ValueKind.Date);
            int operation = numericOperation && !numeric && !zero ? 6 : native.Operation;
            bool secondZero = false;
            if (operation is 10 or 11 or 12)
            {
                int? stored = native.Secondary.Equals(native.Summarized, StringComparison.OrdinalIgnoreCase) ? native.SummarizedType : null;
                if (FieldKind(report, layout, native.Secondary, stored) is not { } second)
                {
                    skipped.Add((native.Name, field, Untyped(native.Secondary)));
                    continue;
                }
                secondZero = second is not (ValueKind.Int or ValueKind.Number or ValueKind.Currency);
            }
            // A count is a whole number. The largest, smallest, Nth and most frequent values keep
            // the field's type. Over a currency field the operations in the field's own unit print
            // as currency; the variances, correlation and covariance, like every other, as numbers.
            var result = operation switch
            {
                6 or 9 => ValueKind.Int,
                4 or 5 or 15 or 16 or 17 or 18 => input,
                0 or 1 or 3 or 8 or 12 or 13 or 14 when input == ValueKind.Currency => ValueKind.Currency,
                _ => ValueKind.Number
            };
            totals.Add(new(native, field, input, result, operation, zero, secondZero)
            {
                ResetKind = native.Reset.Kind == 1 ? FieldKind(report, layout, native.Reset.Field!, null) : null,
                EvaluateKind = native.Evaluate.Kind == 1 ? FieldKind(report, layout, native.Evaluate.Field!, null) : null
            });
        }
        return (totals, skipped);

        static string Untyped(string name) => "{" + name + "}, whose type it cannot tell";
    }

    // Each placement prints in the type the operation gives, with the object's own format for it.
    private void SetFormats(ReportDefinition report)
    {
        var byName = totals.ToDictionary(t => t.Native.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var band in layout.Sections)
        {
            if ((uint)band.FileIndex >= (uint)report.Sections.Count) continue;
            var placed = band.Objects.Where(o => o.RunningTotalFormats != null).ToLookup(o => (o.Name, o.Bounds));
            var objects = report.Sections[band.FileIndex].Objects;
            for (int i = 0; i < objects.Count; i++)
            {
                if (objects[i] is not FieldObject site) continue;
                var matches = placed[(site.Name, site.Bounds)];
                if (matches.FirstOrDefault() is not { RunningTotalFormats: { } formats } placement) continue;
                if (placement.RecoveredRunningTotal is { } recovered && recovered.ModelIndex == i &&
                    !matches.Skip(1).Any() && site.SummaryFunction == null && site.PercentageOfGroupLevel == null)
                {
                    site = new FieldObject { Name = site.Name, FieldName = recovered.Source, Bounds = site.Bounds, Format = site.Format,
                        SuppressFormula = site.SuppressFormula, SuppressOverride = site.SuppressOverride };
                    objects[i] = site;
                }
                if (!site.FieldName.StartsWith('#') || !byName.TryGetValue(site.FieldName[1..], out var total)) continue;
                // A Boolean or String total takes no number format; another keeps the converter's
                // format where the object stores none for its type.
                if (total.Result is ValueKind.Boolean or ValueKind.String) site.Format = site.Format with { FormatString = null };
                else if (formats.GetValueOrDefault(NativeType(total.Result)) is { } format) site.Format = site.Format with { FormatString = format };
            }
        }
    }

    private static byte NativeType(ValueKind kind) => kind switch
    {
        ValueKind.Int => 4, ValueKind.Number => 6, ValueKind.Currency => 7, ValueKind.Boolean => 8,
        ValueKind.Date => 9, ValueKind.Time => 10, ValueKind.DateTime => 15, _ => 11
    };

    private static ValueKind? InputKind(ReportDefinition report, ReportLayout layout, NativeRunningTotal native) =>
        FieldKind(report, layout, native.Summarized, native.SummarizedType);

    private static ValueKind? FieldKind(ReportDefinition report, ReportLayout layout, string name, int? stored)
    {
        // The field's own declaration, numbered as the runtime numbers types: 0 to 5 the
        // integers (8, 16 and 32 bits), 6 Number, 7 Currency, 8 Boolean, 9 Date, 10 Time, 11 to
        // 13 strings and 15 DateTime. Crystal summarizes a whole-number field as a Number.
        if (stored is { } declared)
            return declared switch
            {
                <= 6 => ValueKind.Number,
                7 => ValueKind.Currency,
                8 => ValueKind.Boolean,
                9 => ValueKind.Date,
                10 => ValueKind.Time,
                11 or 12 or 13 => ValueKind.String,
                15 => ValueKind.DateTime,
                _ => null
            };
        if (name.StartsWith('@'))
        {
            if (!layout.Formulas.TryGetValue(name[1..], out var formula)) return null;
            var check = FormulaEngine.CheckFormulas([formula], layout.Inputs?.Types, layout.Functions)[0];
            return check.Error != null ? null : check.ResultKind switch
            {
                1 => ValueKind.Number, 2 => ValueKind.Currency, 3 => ValueKind.Boolean, 4 => ValueKind.Date,
                5 => ValueKind.Time, 6 => ValueKind.DateTime, 7 => ValueKind.String, _ => null
            };
        }
        var fields = report.Fields.OfType<DatabaseField>().Where(f => name.Equals(
            f.TableName.Length == 0 ? f.ColumnName : f.TableName + "." + f.ColumnName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (fields.Length == 0 || fields.DistinctBy(f => (f.DataType, f.DateOnly, f.TimeOnly, f.Currency)).Count() != 1) return null;
        var field = fields[0];
        if (field.Currency) return ValueKind.Currency;
        // The field dictionary's type 6, which the parser names Currency, is Number; a currency
        // field has the Currency flag. Crystal summarizes a whole-number field as a Number.
        return field.DataType switch
        {
            "Byte" or "Int16" or "Int32" or "Int64" or "Float32" or "Float64" or "Single" or "Double" or "Decimal" or "Currency"
                => ValueKind.Number,
            "Boolean" => ValueKind.Boolean,
            "DateTime" or "Date" or "Time" => field.DateOnly ? ValueKind.Date : field.TimeOnly ? ValueKind.Time : ValueKind.DateTime,
            "String" => ValueKind.String,
            _ => null
        };
    }

    // The formulas the totals read, with the neighboring records and group names they need. They
    // depend on the design only, so an embedded subreport finds them once for all its instances.
    private sealed record Reading(List<Total> Usable, List<FormulaEngine.Rule> Rules,
        List<Neighbor> Neighbors, HashSet<FormulaEngine.GroupField> Names);
    // A field read on the record before or after. A formula field has its formula and the kind of its result.
    private sealed record Neighbor(FormulaEngine.AdjacentField Field, ReportFormula? Formula, int Kind);
    private Reading? instances;

    private Reading Read(XDocument source, List<string> warnings)
    {
        var shown = Shown(source);
        foreach (var (name, field, problem) in skipped.Where(s => shown.Contains(s.Field)))
            warnings.Add($"#{name}: print preview cannot compute this running total from {problem}.");

        // Every formula a total reads, with the neighboring records and group names it needs.
        var rules = new Dictionary<string, FormulaEngine.Rule>(StringComparer.Ordinal);
        var neighbors = new HashSet<FormulaEngine.AdjacentField>();
        var names = new HashSet<FormulaEngine.GroupField>();
        var usable = new List<Total>();
        // A total that nothing prints or reads needs no values.
        foreach (var total in totals.Where(t => shown.Contains(t.Field)))
        {
            var reads = Reads(total).ToArray();
            string? problem = null;
            var ownNeighbors = new List<FormulaEngine.AdjacentField>();
            var ownNames = new List<FormulaEngine.GroupField>();
            foreach (var formula in reads)
            {
                foreach (var check in PrintGroupSelection.Dependencies(formula, layout.Formulas, layout.Functions))
                {
                    if (check.Error != null) problem = check.Error;
                    else if (check.Variables.Count > 0 || check.Identifiers.Any(FormulaDependencies.RequiresPrintPass))
                        problem = "a value that is set while the report prints";
                    else if (check.References.Any(r => r.Name.StartsWith('#') || r.Summary != null))
                        problem = "another running total or a summary";
                    // The order of the printed records is read once for all totals: a group name
                    // that names no group of the report would stop it for every total.
                    if (check.Groups.FirstOrDefault(name => PrintGroupNames.Matching(name, report).Length != 1) is { } unknown)
                        problem = $"GroupName({{{unknown.Name}}}), which names no single group of the report";
                    ownNeighbors.AddRange(check.Adjacent);
                    ownNames.AddRange(check.Groups);
                }
            }
            if (problem != null)
            {
                warnings.Add($"#{total.Native.Name}: print preview cannot compute this running total from {problem}.");
                continue;
            }
            // Crystal adds 0 for a formula that gives another type, which prints as a total of nothing.
            foreach (string name in new[] { (total.Zero, total.Native.Summarized), (total.SecondZero, total.Native.Secondary) }
                .Where(f => f.Item1 && f.Item2.StartsWith('@')).Select(f => f.Item2).Distinct(StringComparer.OrdinalIgnoreCase))
                warnings.Add($"#{total.Native.Name}: {{{name}}} gives another type than a number. This running total reads each value that is not a number as 0.");
            // A total that is not computed asks nothing of the records the others read.
            neighbors.UnionWith(ownNeighbors);
            names.UnionWith(ownNames);
            foreach (var formula in reads) rules.TryAdd(Key(formula), new(Key(formula), formula));
            usable.Add(total);
        }
        return new(usable, rules.Values.ToList(), Ordered(neighbors), names);
    }

    // A formula field can read a neighbor itself. The neighbors it reads come before it.
    private List<Neighbor> Ordered(IEnumerable<FormulaEngine.AdjacentField> neighbors)
    {
        var ordered = new List<Neighbor>();
        var visited = new HashSet<FormulaEngine.AdjacentField>();
        foreach (var neighbor in neighbors) Visit(neighbor);
        return ordered;

        void Visit(FormulaEngine.AdjacentField neighbor)
        {
            if (!visited.Add(neighbor)) return;
            if (!neighbor.Name.StartsWith('@') || !layout.Formulas.TryGetValue(neighbor.Name[1..], out var formula))
            {
                ordered.Add(new(neighbor, null, 0));
                return;
            }
            foreach (var inner in PrintGroupSelection.Dependencies(formula, layout.Formulas, layout.Functions).SelectMany(c => c.Adjacent)) Visit(inner);
            int kind = formula.ResultKind != 0 ? formula.ResultKind : FormulaEngine.CheckFormulas([formula], layout.Inputs?.Types, layout.Functions)[0].ResultKind;
            ordered.Add(new(neighbor, formula, kind));
        }
    }

    // Each usable total's value after each printed record, in print order, or null for a total that
    // met a value it cannot read. Null when the rows' print order cannot be followed.
    private async Task<(int[] Order, object?[]?[] Values)?> ComputeAsync(Reading reading, ReportDefinition report, string rdl,
        DataTable data, IDictionary? bound, IReadOnlyDictionary<string, object?> parameters, PrintClock clock, List<string> warnings)
    {
        SelectionProbe.GroupRow?[] groups;
        try { groups = await SelectionProbe.GroupRowsAsync(report, rdl, data, bound, reading.Names.ToArray()); }
        catch (Exception e) when (e is NotSupportedException or InvalidDataException)
        {
            warnings.Add("Running totals: print preview could not follow the report's printed record order.");
            return null;
        }
        var order = Enumerable.Range(0, groups.Length).Where(i => groups[i] != null).OrderBy(i => groups[i]!.RecordNumber).ToArray();
        if (order.Length == 0) return (order, new object?[]?[reading.Usable.Count]);
        var inputs = order.Select(index => ReadRow(data.Rows[index], data, parameters)).ToArray();
        for (int i = 0; i < order.Length; ++i)
        {
            var row = groups[order[i]]!;
            foreach (var (name, value) in row.Names) inputs[i][name] = value;
            inputs[i][PrintGroupNumbers.Input] = row.Levels.Length == 0 ? 0 : row.Levels[^1];
        }
        BindNeighbors(reading.Neighbors, inputs, clock);

        var answers = Evaluate(reading.Rules, inputs, clock);
        var values = new object?[]?[reading.Usable.Count];
        for (int t = 0; t < reading.Usable.Count; ++t)
        {
            var total = reading.Usable[t];
            var computedValues = Run(total, answers, order.Length, groups, order, comparer, out bool unread, out string? compared);
            // A value the total cannot read would make every later value wrong.
            if (unread)
            {
                warnings.Add($"#{total.Native.Name}: print preview cannot compute this running total from a value it cannot read or a formula that fails.");
                continue;
            }
            // The total is computed, but a change of its number field was told from text.
            if (compared != null)
                warnings.Add($"#{total.Native.Name}: print preview tells when {{{compared}}} changes by comparing text that does not read as a number.");
            values[t] = computedValues;
        }
        return (order, values);
    }

    /// <summary>
    /// The rows with a column for each running total, holding its value after each printed
    /// record. Totals whose inputs cannot be evaluated here keep the converter's expression.
    /// </summary>
    internal async Task<DataTable> ApplyAsync(ReportDefinition report, string rdl, DataTable data, IDictionary? bound,
        IReadOnlyDictionary<string, object?> parameters, PrintClock clock, List<string> warnings)
    {
        computed.Clear();
        resultRows = null;
        printOrder = [];
        boundParameters = null;
        if (data.Rows.Count == 0) return data;
        var source = XDocument.Parse(rdl);
        var reading = Read(source, warnings);
        if (reading.Usable.Count == 0) return data;
        if (await ComputeAsync(reading, report, rdl, data, bound, parameters, clock, warnings) is not var (order, values) || order.Length == 0)
            return data;

        var result = data.Copy();
        var used = result.Columns.Cast<DataColumn>().Select(c => c.ColumnName)
            .Concat(source.Descendants(source.Root!.Name.Namespace + "Field").Select(f => (string?)f.Attribute("Name") ?? ""))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        int next = 0;
        string NewColumn(Type type)
        {
            string column;
            do column = "RptStudioRunningTotal" + (++next).ToString(CultureInfo.InvariantCulture); while (!used.Add(column));
            result.Columns.Add(column, type);
            return column;
        }
        for (int t = 0; t < reading.Usable.Count; ++t)
        {
            // A total that met a value it cannot read keeps the converter's expression.
            if (values[t] is not { } totalValues) continue;
            var total = reading.Usable[t];
            total.Column = NewColumn(ColumnType(total.Result));
            total.Values = totalValues;
            for (int i = 0; i < order.Length; ++i)
                result.Rows[order[i]][total.Column] = total.Values[i] ?? DBNull.Value;
            computed.Add(total);
        }
        recordColumn = NewColumn(typeof(int));
        for (int i = 0; i < order.Length; ++i) result.Rows[order[i]][recordColumn] = i + 1;
        resultRows = result;
        printOrder = order;
        boundParameters = bound;
        return result;
    }

    /// <summary>
    /// An embedded subreport prints once for each placement and parent record, each time from the
    /// rows its own selection keeps, and each time its running totals start from nothing. Before it
    /// prints, each total it can compute gets a column of its own; <see cref="FillAsync"/> fills the
    /// columns for each instance, and <see cref="Rewrite"/> points the subreport's totals at them.
    /// False when the subreport prints no total this pass can compute.
    /// </summary>
    internal bool PrepareInstances(string rdl, List<string> warnings)
    {
        var source = XDocument.Parse(rdl);
        instances = Read(source, warnings);
        computed.Clear();
        recordColumn = null;
        if (instances.Usable.Count == 0) return false;
        // The printed order of each instance's records is read from the subreport's table and its
        // groups. Without them the totals keep the converter's expression, as before.
        XNamespace ns = source.Root!.Name.Namespace;
        var table = source.Descendants(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1");
        int levels = table?.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").Count() ?? 0;
        if (table == null || levels != report.Groups.Count) return false;
        var used = source.Descendants(source.Root!.Name.Namespace + "Field").Select(f => (string?)f.Attribute("Name") ?? "")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        int next = 0;
        foreach (var total in instances.Usable)
        {
            string column;
            do column = "RptStudioRunningTotal" + (++next).ToString(CultureInfo.InvariantCulture); while (!used.Add(column));
            total.Column = column;
            computed.Add(total);
        }
        return true;
    }

    /// <summary>One instance's rows with the column of each total <see cref="PrepareInstances"/> chose.
    /// A total that meets a value it cannot read warns. It keeps the converter's expression when the
    /// subreport's rows are filled before its definition is written; an instance that a link fills
    /// while the report prints shows it blank.</summary>
    internal async Task<DataTable> FillAsync(ReportDefinition report, string rdl, DataTable data, IDictionary? bound,
        IReadOnlyDictionary<string, object?> parameters, PrintClock clock, List<string> warnings)
    {
        if (instances is not { Usable.Count: > 0 } reading) return data;
        var result = data.Copy();
        foreach (var total in reading.Usable)
            if (!result.Columns.Contains(total.Column)) result.Columns.Add(total.Column, ColumnType(total.Result));
        if (data.Rows.Count == 0) return result;
        // Each instance meets the same problems: warn once.
        var found = new List<string>();
        var computedValues = await ComputeAsync(reading, report, rdl, data, bound, parameters, clock, found);
        lock (warnings)
            foreach (var warning in found)
                if (!warnings.Contains(warning)) warnings.Add(warning);
        // A total that fails keeps the converter's expression where the subreport's definition is
        // still to be written: rows that a placement selects alone come before it.
        if (computedValues is not var (order, values))
        {
            lock (computed) computed.RemoveAll(reading.Usable.Contains);
            return result;
        }
        // An instance whose records the subreport's selection all leaves out prints no total.
        if (order.Length == 0) return result;
        for (int t = 0; t < reading.Usable.Count; ++t)
        {
            if (values[t] is not { } totalValues)
            {
                lock (computed) computed.Remove(reading.Usable[t]);
                continue;
            }
            for (int i = 0; i < order.Length; ++i)
                result.Rows[order[i]][reading.Usable[t].Column] = totalValues[i] ?? DBNull.Value;
        }
        return result;
    }

    // The dataset fields that an expression of the report reads, other than in its own definition.
    private static HashSet<string> Shown(XDocument rdl)
    {
        XNamespace ns = rdl.Root!.Name.Namespace;
        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in rdl.Descendants().Where(e => !e.HasElements && e.Value.Contains("Fields!", StringComparison.Ordinal)))
        {
            string? own = text.Parent?.Name == ns + "Field" && text.Name == ns + "Value" ? (string?)text.Parent.Attribute("Name") : null;
            foreach (Match match in FieldReference().Matches(text.Value))
                if (!string.Equals(match.Groups[1].Value, own, StringComparison.OrdinalIgnoreCase)) shown.Add(match.Groups[1].Value);
        }
        return shown;
    }

    [GeneratedRegex(@"Fields!([A-Za-z_][A-Za-z0-9_]*)\.Value")]
    private static partial Regex FieldReference();

    private IEnumerable<ReportFormula> Reads(Total total)
    {
        yield return Reference(total.Native.Summarized);
        if (total.Operation is 10 or 11 or 12) yield return Reference(total.Native.Secondary);
        foreach (var trigger in new[] { total.Native.Reset, total.Native.Evaluate })
        {
            if (trigger.Kind == 1) yield return Reference(trigger.Field!);
            else if (trigger.Kind == 3) yield return trigger.Formula!;
        }
    }

    private static ReportFormula Reference(string name) => new("{" + name + "}");

    private static string Key(ReportFormula formula) => (formula.Basic ? "B:" : "C:") + formula.Text;

    // A record's fields as the formulas read them. A number that the preview rows hold as text,
    // in a column the report declares as a number or currency, reaches them as that number.
    private Dictionary<string, object?> ReadRow(DataRow row, DataTable data, IReadOnlyDictionary<string, object?> parameters)
    {
        var types = layout.Inputs?.Types;
        var fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (DataColumn column in data.Columns)
        {
            if (column.ColumnName.StartsWith('\u0001')) continue;
            var value = row[column];
            if (value is string text && types?.GetValueOrDefault(column.ColumnName) is 1 or 2 && ReadNumber(text) is { } number)
                value = number;
            fields[column.ColumnName] = value is DBNull ? null : value is byte[] ? true : value;
        }
        foreach (var (name, value) in parameters) fields["?" + name] = value;
        var raw = JsonSerializer.SerializeToElement(fields);
        return (layout.Inputs?.Bind(raw) ?? raw).EnumerateObject()
            .ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.OrdinalIgnoreCase);
    }

    // Previous and Next read the neighboring printed records, formulas included. A formula's value keeps its type, as in
    // the formats (PrintOrderedFormats): a date as a text compares with no date. Where the formula fails on the neighbor or
    // takes too much work, the input stays away, so only a condition that reads it there fails too and the total warns.
    private void BindNeighbors(List<Neighbor> neighbors, Dictionary<string, object?>[] inputs, PrintClock clock)
    {
        var computedFormulas = new Dictionary<string, FormulaEngine.Answer[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (field, formula, kind) in neighbors)
        {
            string name = field.Name, input = "\u0001" + field.Operation + ":" + name;
            FormulaEngine.Answer[]? answers = null;
            if (formula != null && !computedFormulas.TryGetValue(name, out answers))
                computedFormulas[name] = answers = Evaluate([new(name, formula)], inputs, clock).Select(row => row[name]).ToArray();
            int step = field.Operation.StartsWith("Previous", StringComparison.Ordinal) ? -1 : 1;
            bool nullCheck = field.Operation.EndsWith("IsNull", StringComparison.Ordinal);
            object? converted = ConvertedNull(name);
            for (int i = 0; i < inputs.Length; ++i)
            {
                int other = i + step;
                // No record stands before the first one or after the last one. That null has no default value.
                object? value = null;
                if (other >= 0 && other < inputs.Length)
                {
                    if (answers?[other].Error != null) continue;
                    value = answers != null ? PrintOrderedFormats.Typed(answers[other], kind)
                        : inputs[other].GetValueOrDefault(name) is var own && IsNull(own) ? converted : own;
                }
                inputs[i][input] = nullCheck ? IsNull(value) : value;
            }
        }

        // The formula engine gives a null its default value where a formula names the field, but not where it reads a
        // neighbor. Ask it for that value, so that a field has the same one on its own record and beside another.
        object? ConvertedNull(string name)
        {
            if (!report.ConvertDatabaseNulls || name[0] is '@' or '#' or '?' ||
                Array.Find(inputs, input => IsNull(input.GetValueOrDefault(name))) is not { } row) return null;
            var reference = Reference(name);
            return Evaluate([new(name, reference)], [row], clock)[0][name] is { Error: null } answer
                ? PrintOrderedFormats.Typed(answer, FormulaEngine.CheckFormulas([reference], layout.Inputs?.Types, layout.Functions)[0].ResultKind) : null;
        }

        static bool IsNull(object? value) => value is null or JsonElement { ValueKind: JsonValueKind.Null };
    }

    private Dictionary<string, FormulaEngine.Answer>[] Evaluate(List<FormulaEngine.Rule> rules, Dictionary<string, object?>[] inputs, PrintClock clock)
    {
        var declared = layout.Parameters.Select(p => p.Name).ToArray();
        var result = new Dictionary<string, FormulaEngine.Answer>[inputs.Length];
        var serialized = inputs.Select(input => JsonSerializer.SerializeToElement(input)).ToArray();
        // At most 64 records and about 1 MiB of record text in each request, well under the engine's 4 MiB.
        const int MaxRows = 64, MaxBytes = 1024 * 1024;
        var batches = new List<int[]>();
        var current = new List<int>();
        long size = 0;
        for (int pos = 0; pos < inputs.Length; ++pos)
        {
            long rowSize = serialized[pos].GetRawText().Length;
            if (current.Count > 0 && (current.Count == MaxRows || size + rowSize > MaxBytes))
            {
                batches.Add([.. current]);
                current.Clear();
                size = 0;
            }
            current.Add(pos);
            size += rowSize;
        }
        if (current.Count > 0) batches.Add([.. current]);
        foreach (var batch in batches)
        {
            var answers = Submit(rules, batch);
            for (int i = 0; i < batch.Length; ++i) result[batch[i]] = answers[i];
        }
        return result;

        // The formula engine takes a limited amount of work at a time. Records that reach the limit together are evaluated
        // in smaller parts. On one record the formulas are evaluated one by one, and only one that reaches it alone fails.
        Dictionary<string, FormulaEngine.Answer>[] Submit(List<FormulaEngine.Rule> asked, int[] batch)
        {
            try
            {
                var rows = batch.Select(pos => serialized[pos]).ToArray();
                var positions = batch.Select(pos => new FormulaEngine.PrintPosition(pos + 1, inputs.Length)).ToArray();
                return FormulaEngine.EvaluateRows(rows, layout.Formulas, asked, clock, false, declared, layout.Functions,
                    groupSelection: true, recordPositions: positions, selections: layout.Selections, inputs: layout.Inputs);
            }
            catch (Exception error) when (FormulaEngine.ReachedLimit(error))
            {
                if (batch.Length > 1)
                {
                    int half = batch.Length / 2;
                    return [.. Submit(asked, batch[..half]), .. Submit(asked, batch[half..])];
                }
                return [asked.Count > 1 ? asked.ToDictionary(rule => rule.Id, rule => Submit([rule], batch)[0][rule.Id])
                    : asked.ToDictionary(rule => rule.Id, _ => new FormulaEngine.Answer(default, error.Message))];
            }
        }
    }

    // The total's value after each printed record. Unread when a record that the total adds has
    // a value that is not of the summarized field's type, or when a field or condition the total
    // reads fails to evaluate: the values after that record could not be trusted. Compared names
    // a number field of a change-of-field condition that held text no rule reads as a number:
    // the condition compared that text as it is, so the values are a guess.
    private static object?[] Run(Total total, Dictionary<string, FormulaEngine.Answer>[] answers, int count,
        SelectionProbe.GroupRow?[] groups, int[] order, ValueComparer comparer, out bool unread, out string? compared)
    {
        var native = total.Native;
        string summarized = Key(Reference(native.Summarized)), secondary = Key(Reference(native.Secondary));
        var state = Accumulator(total, comparer);
        var values = new object?[count];
        bool failed = false;
        string? text = null;
        for (int i = 0; i < count; ++i)
        {
            if (i > 0 && Triggered(native.Reset, total.ResetKind, i)) state.Clear();
            if (native.Evaluate.Kind == 0 || i == 0 && native.Evaluate.Kind is 1 or 2 || Triggered(native.Evaluate, total.EvaluateKind, i))
            {
                object? x = Read(answers[i][summarized], total.Input, total.Zero);
                // The second field of a correlation, covariance or weighted average is a number.
                object? y = total.Operation is 10 or 11 or 12 ? Read(answers[i][secondary], ValueKind.Number, total.SecondZero) : null;
                state.Add(x, y);
            }
            values[i] = state.Result();
        }
        unread = failed;
        compared = text;
        return values;

        // A null value is skipped, as Crystal skips it.
        object? Read(FormulaEngine.Answer answer, ValueKind kind, bool zero)
        {
            var value = Value(answer, kind, zero);
            if (value == null && (answer.Error != null || Raw(answer) != null)) failed = true;
            return value;
        }

        // A value that no rule reads as a number, such as the text "1.200,00" or blank text.
        static bool NotANumber(FormulaEngine.Answer answer) => Raw(answer) != null && Value(answer, ValueKind.Number, false) == null;

        bool Triggered(RunningTotalTrigger trigger, ValueKind? kind, int i)
        {
            switch (trigger.Kind)
            {
                case 1:
                    if (i == 0) return false;
                    var (now, before) = (answers[i][Key(Reference(trigger.Field!))], answers[i - 1][Key(Reference(trigger.Field!))]);
                    if (now.Error != null || before.Error != null) failed = true;
                    if (kind is ValueKind.Int or ValueKind.Number or ValueKind.Currency && (NotANumber(now) || NotANumber(before)))
                        text ??= trigger.Field;
                    return !comparer.Same(Raw(now), Raw(before));
                case 2:
                    return i > 0 && groups[order[i]]!.Levels[trigger.Group - 1] != groups[order[i - 1]]!.Levels[trigger.Group - 1];
                case 3:
                    var condition = answers[i][Key(trigger.Formula!)];
                    if (condition.Error != null) failed = true;
                    return condition is { Error: null, Value.ValueKind: JsonValueKind.True };
                default:
                    return false;
            }
        }
    }

    // A field's value as Crystal compares and summarizes it, or null for a failed or null value
    // or a value of another type. A number that the preview rows hold as text is read by
    // ReadNumber's rule.
    private static object? Value(FormulaEngine.Answer answer, ValueKind kind, bool zero)
    {
        var raw = Raw(answer);
        if (raw == null) return null;
        if (zero) return raw is double number ? number : 0d;
        return kind switch
        {
            ValueKind.Int or ValueKind.Number or ValueKind.Currency => raw switch
            {
                double number => number,
                string text when ReadNumber(text) is { } parsed => (double)parsed,
                _ => null
            },
            ValueKind.Boolean => raw as bool?,
            ValueKind.Date or ValueKind.Time or ValueKind.DateTime => raw as DateTime?,
            _ => raw as string ?? Convert.ToString(raw, CultureInfo.InvariantCulture)
        };
    }

    private static object? Raw(FormulaEngine.Answer answer)
    {
        if (answer.Error != null || answer.Default) return null;
        if (answer.Iso is { } iso && DateTime.TryParseExact(iso, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp))
            return stamp;
        var value = answer.Value;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => value.GetString(),
            _ => null
        };
    }

    /// <summary>The number that text holds, read by one rule whatever the machine's culture: an
    /// optional sign, then digits with an optional decimal point and fraction, where commas may
    /// separate the digits before the point in groups of three, with spaces around it ignored.
    /// "1,200.00", "1200" and "-0.5" are read; "500,00", "1.200,00", "1,20" and "1e3" are not.</summary>
    internal static decimal? ReadNumber(string text)
    {
        text = text.Trim();
        return NumericText().IsMatch(text) && decimal.TryParse(text.Replace(",", "", StringComparison.Ordinal),
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal number) ? number : null;
    }

    [GeneratedRegex(@"^[-+]?(?:(?:[0-9]{1,3}(?:,[0-9]{3})+|[0-9]+)(?:\.[0-9]*)?|\.[0-9]+)$")]
    private static partial Regex NumericText();

    // A total's accumulator before any record, printing the type its operation gives.
    private static RunningTotalAccumulator Accumulator(Total total, ValueComparer comparer) =>
        new(total.Operation, total.Native.Parameter, total.Result switch
        {
            ValueKind.Int => RunningTotalAccumulator.Output.Whole,
            ValueKind.Number or ValueKind.Currency => RunningTotalAccumulator.Output.Decimal,
            _ => RunningTotalAccumulator.Output.Value
        }, comparer);

    private static Type ColumnType(ValueKind kind) => kind switch
    {
        ValueKind.Int => typeof(int),
        ValueKind.Number or ValueKind.Currency => typeof(decimal),
        ValueKind.Boolean => typeof(bool),
        ValueKind.Date or ValueKind.Time or ValueKind.DateTime => typeof(DateTime),
        _ => typeof(string)
    };

    private static string TypeName(ValueKind kind) => kind switch
    {
        ValueKind.Int => "Int32",
        ValueKind.Number or ValueKind.Currency => "Decimal",
        ValueKind.Boolean => "Boolean",
        ValueKind.Date or ValueKind.Time or ValueKind.DateTime => "DateTime",
        _ => "String"
    };

    /// <summary>Points each computed total's dataset field at its column, and marks a page
    /// footer's totals for <see cref="ApplyPages"/>.</summary>
    internal string Rewrite(string rdl)
    {
        pageFooterTotals.Clear();
        pageFooterExpressions.Clear();
        if (computed.Count == 0) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var fields = doc.Root.Element(ns + "DataSets")?.Elements(ns + "DataSet")
            .FirstOrDefault(d => (string?)d.Attribute("Name") == "DataSet1")?.Element(ns + "Fields");
        if (fields == null) return rdl;
        RewriteFields(doc, ns, fields);
        var totalTargets = new List<(Total Total, int TooltipIndex)>();
        MarkPageFooters(doc, ns, fields, null, totalTargets, null, null);
        foreach (var (total, _) in totalTargets) pageFooterTotals.Add(new(total, null));
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Points each computed total's dataset field at its column, marks page footer
    /// totals, and pre-evaluates page footer expressions (text objects, formulas, dynamic
    /// formats and print-time variable tooltips) that read a computed total at each printed record.</summary>
    internal async Task<string> RewriteAsync(string rdl, List<string>? warnings = null)
    {
        pageFooterTotals.Clear();
        pageFooterExpressions.Clear();
        if (computed.Count == 0) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var fields = doc.Root.Element(ns + "DataSets")?.Elements(ns + "DataSet")
            .FirstOrDefault(d => (string?)d.Attribute("Name") == "DataSet1")?.Element(ns + "Fields");
        if (fields == null) return rdl;
        RewriteFields(doc, ns, fields);
        var pending = new List<PendingProbe>();
        var totalTargets = new List<(Total Total, int TooltipIndex)>();
        var exprTargets = new List<(int ValueIndex, int TooltipIndex)>();
        MarkPageFooters(doc, ns, fields, pending, totalTargets, exprTargets, warnings);
        string[][]? evaluated = pending.Count > 0 ? await EvaluatePageFooterExpressionsAsync(doc, ns, pending) : null;
        foreach (var (total, tooltipIndex) in totalTargets)
            pageFooterTotals.Add(new(total, tooltipIndex >= 0 && evaluated != null ? evaluated[tooltipIndex] : null));
        foreach (var (valueIndex, tooltipIndex) in exprTargets)
            pageFooterExpressions.Add(new(
                valueIndex >= 0 ? evaluated?[valueIndex] ?? [""] : null,
                tooltipIndex >= 0 && evaluated != null ? evaluated[tooltipIndex] : null));
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>The definition with each computed total's dataset field on its column, for a pass over the rows.</summary>
    internal string WithColumns(string rdl)
    {
        if (computed.Count == 0) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        if (doc.Root.Element(ns + "DataSets")?.Elements(ns + "DataSet").FirstOrDefault(d => (string?)d.Attribute("Name") == "DataSet1")?.Element(ns + "Fields") is not { } fields) return rdl;
        RewriteFields(doc, ns, fields);
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    private void RewriteFields(XDocument doc, XNamespace ns, XElement fields)
    {
        foreach (var total in computed)
        {
            var field = fields.Elements(ns + "Field").FirstOrDefault(f => (string?)f.Attribute("Name") == total.Field);
            if (field == null) continue;
            field.RemoveNodes();
            field.Add(new XElement(ns + "Value", "=Fields!" + total.Column + ".Value"));
            fields.Add(new XElement(ns + "Field", new XAttribute("Name", total.Column),
                new XElement(ns + "DataField", total.Column), new XElement(ns + "TypeName", TypeName(total.Result))));
        }
    }

    // Crystal prints a page footer after the page's last record, and a running total there
    // shows its value at that record. The engine evaluates the page footer rows at the end of
    // the table (its footer rows at the foot of the page) with the record that opens the next
    // page. Each page footer total is marked with its total, and each item of the details,
    // group and report footer rows with the record it shows (a group header its group's first
    // record, a group footer its last), so the page pass can read each page's last record.
    // The marks ride at the end of the item's tooltip, after any text another pass set there,
    // and ReadMarks removes them before any other pass reads a built page's tooltips.
    private void MarkPageFooters(XDocument doc, XNamespace ns, XElement fields,
        List<PendingProbe>? pending,
        List<(Total Total, int TooltipIndex)> totalTargets,
        List<(int ValueIndex, int TooltipIndex)>? exprTargets,
        List<string>? warnings)
    {
        var table = doc.Descendants(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1");
        if (recordColumn == null || table == null ||
            !int.TryParse((string?)table.Element(ns + "Custom")?.Element(ns + "FooterRowsAtBottomOfPage"), NumberStyles.None, CultureInfo.InvariantCulture, out int count))
            return;
        var footerRows = table.Element(ns + "Footer")?.Element(ns + "TableRows")?.Elements(ns + "TableRow").ToArray() ?? [];
        if (count <= 0 || count > footerRows.Length) return;
        var byValue = computed.ToDictionary(t => "=Fields!" + t.Field + ".Value", StringComparer.Ordinal);
        Dictionary<string, HashSet<string>>? dependent = null;
        Dictionary<string, string>? unsupported = null;
        if (pending != null)
        {
            var calcExpressions = fields.Elements(ns + "Field")
                .Where(f => f.Element(ns + "Value") != null && f.Attribute("Name") != null)
                .ToDictionary(f => f.Attribute("Name")!.Value, f => ProbeCode(f.Element(ns + "Value")!.Value), StringComparer.OrdinalIgnoreCase);
            dependent = computed.ToDictionary(
                t => t.Field,
                t => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { t.Native.Name },
                StringComparer.OrdinalIgnoreCase);
            unsupported = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, expr) in calcExpressions)
                if (UnsupportedProbeReason(expr) is { } reason) unsupported[name] = reason;
            bool grew;
            do
            {
                grew = false;
                foreach (var (name, expr) in calcExpressions)
                {
                    var refs = FieldReference().Matches(expr).Select(m => m.Groups[1].Value).ToArray();
                    if (!unsupported.ContainsKey(name))
                    {
                        foreach (var r in refs)
                            if (unsupported.TryGetValue(r, out var reason)) { unsupported[name] = reason; grew = true; break; }
                    }
                    foreach (var r in refs)
                    {
                        if (!dependent.TryGetValue(r, out var names)) continue;
                        if (!dependent.TryGetValue(name, out var target)) dependent[name] = target = new(StringComparer.OrdinalIgnoreCase);
                        foreach (var totalName in names)
                            if (target.Add(totalName)) grew = true;
                    }
                }
            } while (grew);
        }

        void WarnSkippedPageFooter(IEnumerable<string> refs, string reason)
        {
            if (warnings == null || dependent == null) return;
            foreach (string totalName in refs.SelectMany(r => dependent.TryGetValue(r, out var set) ? set : Enumerable.Empty<string>())
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string message = $"#{totalName}: print preview cannot evaluate a page-footer expression at page end because it also uses {reason}.";
                if (!warnings.Contains(message)) warnings.Add(message);
            }
        }

        void MarkTotal(XElement box, Total target, int tooltipIndex)
        {
            PrintItemMarks.Append(box, $"\"{prefix}p|{totalTargets.Count.ToString(CultureInfo.InvariantCulture)}\"");
            totalTargets.Add((target, tooltipIndex));
        }

        foreach (var box in footerRows[^count..].SelectMany(row => row.Descendants(ns + "Textbox")))
        {
            string value = ((string?)box.Element(ns + "Value"))?.Trim() ?? "";
            var style = box.Element(ns + "Style");
            var formatEl = style?.Element(ns + "Format");
            string format = formatEl?.Value.Trim() ?? "";
            string? existingTooltip = box.Element(ns + "ToolTip")?.Value;
            int tooltipIndex = -1;
            bool unsupportedVariable = false;
            if (pending != null && dependent != null && unsupported != null &&
                existingTooltip != null && existingTooltip.StartsWith('=') &&
                FieldReference().Matches(ProbeCode(existingTooltip)).Select(m => m.Groups[1].Value).ToArray() is { Length: > 0 } tooltipRefs &&
                tooltipRefs.Any(dependent.ContainsKey))
            {
                bool isVarTooltip = PrintVariables.IsMarked(existingTooltip);
                string checkTooltip = isVarTooltip
                    ? existingTooltip.Replace("RowNumber(Nothing)", "0", StringComparison.Ordinal)
                    : existingTooltip;
                string? tipReason = UnsupportedProbeReason(ProbeCode(checkTooltip)) ??
                    tooltipRefs.Select(r => unsupported.GetValueOrDefault(r)).FirstOrDefault(r => r != null);
                if (tipReason != null)
                {
                    WarnSkippedPageFooter(tooltipRefs, tipReason);
                    unsupportedVariable = isVarTooltip;
                }
                else
                {
                    tooltipIndex = pending.Count;
                    pending.Add(new(existingTooltip, null, style?.Element(ns + "Language"), isVarTooltip));
                }
            }

            if (byValue.TryGetValue(value, out var total) && (pending == null || unsupportedVariable ||
                !format.StartsWith('=') && !string.Equals(format, "html", StringComparison.OrdinalIgnoreCase)))
            {
                MarkTotal(box, total, tooltipIndex);
                continue;
            }
            if (pending == null || dependent == null || unsupported == null || exprTargets == null) continue;
            string valueCode = value.StartsWith('=') ? ProbeCode(value) : "";
            string formatCode = format.StartsWith('=') ? ProbeCode(format) : "";
            var valueRefs = FieldReference().Matches(valueCode).Select(m => m.Groups[1].Value).ToArray();
            var formatRefs = FieldReference().Matches(formatCode).Select(m => m.Groups[1].Value).ToArray();
            bool valueOrFormatDepends = valueRefs.Any(dependent.ContainsKey) || formatRefs.Any(dependent.ContainsKey);
            if (!valueOrFormatDepends && tooltipIndex < 0) continue;
            int valueIndex = -1;
            if (valueOrFormatDepends)
            {
                string? exprReason = UnsupportedProbeReason(valueCode) ?? UnsupportedProbeReason(formatCode) ??
                    valueRefs.Concat(formatRefs).Select(r => unsupported.GetValueOrDefault(r)).FirstOrDefault(r => r != null);
                if (exprReason != null)
                {
                    WarnSkippedPageFooter(valueRefs.Concat(formatRefs), exprReason);
                    // The renderer still has a format for this page. Supply the correct amount.
                    if (total != null)
                    {
                        MarkTotal(box, total, tooltipIndex);
                        continue;
                    }
                    if (tooltipIndex < 0) continue;
                }
                else
                {
                    valueIndex = pending.Count;
                    pending.Add(new(value, formatEl, style?.Element(ns + "Language"), false));
                }
            }
            PrintItemMarks.Append(box, $"\"{prefix}e|{exprTargets.Count.ToString(CultureInfo.InvariantCulture)}\"");
            exprTargets.Add((valueIndex, tooltipIndex));
        }
        if (totalTargets.Count == 0 && (exprTargets == null || exprTargets.Count == 0)) return;
        fields.Add(new XElement(ns + "Field", new XAttribute("Name", recordColumn),
            new XElement(ns + "DataField", recordColumn), new XElement(ns + "TypeName", "Int32")));
        string tag = $"\"{prefix}r|\" & CStr(Fields!{recordColumn}.Value)";
        var groupRows = table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup")
            .SelectMany(group => new[] { group.Element(ns + "Header"), group.Element(ns + "Footer") }) ?? [];
        var bands = groupRows.Append(table.Element(ns + "Details"))
            .SelectMany(band => band?.Element(ns + "TableRows")?.Elements(ns + "TableRow") ?? [])
            .Concat(footerRows[..^count]);
        // Every item that can print, so a page that shows only a band rectangle or a line of a
        // section still counts its record. A row that only breaks the page shows none.
        foreach (var item in bands.Where(row => !PrintBreakExpressions.IsBreakRow(row, ns)).SelectMany(row => row.Descendants()).Where(e =>
                     (e.Name == ns + "Textbox" || e.Name == ns + "Rectangle" || e.Name == ns + "Line" || e.Name == ns + "Image") &&
                     ((string?)e.Attribute("Name"))?.EndsWith("_NoRows", StringComparison.Ordinal) != true).ToArray())
            PrintItemMarks.Append(item, tag);
    }

    // Ignore caption text when looking for references and calls. RDL escapes a
    // quote by doubling it, which matches as two adjacent quoted spans here.
    private static string ProbeCode(string expression) =>
        expression.Contains('"') ? QuotedText().Replace(expression, " ") : expression;

    [GeneratedRegex("\"[^\"]*\"")]
    private static partial Regex QuotedText();

    private static string? UnsupportedProbeReason(string expression)
    {
        if (expression.Contains("Globals!", StringComparison.OrdinalIgnoreCase))
            return "a page-level value such as PageNumber";
        var match = ProbeAggregateCall().Match(expression);
        if (!match.Success) return null;
        return match.Groups[1].Value.Equals("RunningValue", StringComparison.OrdinalIgnoreCase)
            ? "an uncomputed running total or summary aggregate"
            : "an aggregate or row-order expression";
    }

    [GeneratedRegex(@"(?<![.\w])(RunningValue|Sum|Count|CountDistinct|Avg|Min|Max|StDev|StDevP|Var|VarP|First|Last|Previous|Next|RowNumber|Aggregate)\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex ProbeAggregateCall();

    private static bool HasDynamicFieldLookup(string expression) =>
        expression.Contains("Fields(", StringComparison.OrdinalIgnoreCase) ||
        expression.Contains("Fields.Item", StringComparison.OrdinalIgnoreCase);

    // Evaluates page-footer textboxes and variable tooltips whose expression depends on a computed
    // running total for the initial (before-any-record) state and after every printed record,
    // using the report's own dataset definitions, parameters and culture.
    private async Task<string[][]?> EvaluatePageFooterExpressionsAsync(XDocument doc, XNamespace ns,
        List<PendingProbe> pending)
    {
        if (resultRows == null || printOrder.Length == 0) return null;
        var dataSet = doc.Root!.Element(ns + "DataSets")?.Elements(ns + "DataSet")
            .FirstOrDefault(d => (string?)d.Attribute("Name") == "DataSet1");
        if (dataSet == null) return null;
        var probeSet = new XElement(dataSet);
        probeSet.Element(ns + "Filters")?.Remove();
        var probeFields = probeSet.Element(ns + "Fields");
        string rowIdField = "RptStudioFooterRow";
        var fieldNames = probeSet.Descendants(ns + "Field").Attributes("Name").Select(a => a.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        while (fieldNames.Contains(rowIdField) || resultRows.Columns.Contains(rowIdField)) rowIdField += "_";

        // Prune dataset fields and data columns down to those actually read by the probed
        // page-footer expressions (transitively through calculated fields) and computed totals.
        bool canPrune = probeFields != null &&
            !pending.Any(p => HasDynamicFieldLookup(p.Expression) || p.Format != null && HasDynamicFieldLookup(p.Format.Value));
        var neededCols = new List<int>();
        if (canPrune)
        {
            var fieldByName = probeFields!.Elements(ns + "Field")
                .Where(f => f.Attribute("Name") != null)
                .ToDictionary(f => f.Attribute("Name")!.Value, StringComparer.OrdinalIgnoreCase);
            var neededFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>();
            void Require(string name)
            {
                if (neededFields.Add(name)) queue.Enqueue(name);
            }
            foreach (var item in pending)
            {
                foreach (Match m in FieldReference().Matches(item.Expression)) Require(m.Groups[1].Value);
                if (item.Format != null)
                    foreach (Match m in FieldReference().Matches(item.Format.Value)) Require(m.Groups[1].Value);
            }
            foreach (var total in computed) { Require(total.Field); Require(total.Column); }
            while (queue.Count > 0)
            {
                string name = queue.Dequeue();
                if (!fieldByName.TryGetValue(name, out var fEl) || fEl.Element(ns + "Value")?.Value is not { } expr) continue;
                if (HasDynamicFieldLookup(expr)) { canPrune = false; break; }
                foreach (Match m in FieldReference().Matches(expr)) Require(m.Groups[1].Value);
            }
            if (canPrune)
            {
                var neededDataCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var total in computed) neededDataCols.Add(total.Column);
                foreach (var fEl in probeFields.Elements(ns + "Field").ToArray())
                {
                    string? fName = (string?)fEl.Attribute("Name");
                    if (fName == null || !neededFields.Contains(fName)) fEl.Remove();
                    else if (fEl.Element(ns + "DataField")?.Value is { } df) neededDataCols.Add(df);
                }
                for (int c = 0; c < resultRows.Columns.Count; c++)
                    if (neededDataCols.Contains(resultRows.Columns[c].ColumnName)) neededCols.Add(c);
            }
        }
        probeFields?.Add(new XElement(ns + "Field", new XAttribute("Name", rowIdField),
            new XElement(ns + "DataField", rowIdField), new XElement(ns + "TypeName", "Int32")));

        DataTable probeData;
        int[] srcColIndices;
        if (canPrune)
        {
            probeData = new DataTable(resultRows.TableName);
            srcColIndices = neededCols.ToArray();
            foreach (int c in srcColIndices)
            {
                var col = resultRows.Columns[c];
                probeData.Columns.Add(col.ColumnName, col.DataType);
            }
        }
        else
        {
            probeData = resultRows.Clone();
            srcColIndices = Enumerable.Range(0, resultRows.Columns.Count).ToArray();
        }
        var idCol = probeData.Columns.Add(rowIdField, typeof(int));
        // Row 0 represents the state before any record prints: keep the first printed record's
        // non-total columns (matching the table footer's pre-record row) and reset each computed
        // running total to its before-first-record initial value.
        var initial = probeData.NewRow();
        var firstPrinted = resultRows.Rows[printOrder[0]];
        for (int k = 0; k < srcColIndices.Length; k++) initial[k] = firstPrinted[srcColIndices[k]];
        initial[idCol] = 0;
        if (recordColumn != null && probeData.Columns.Contains(recordColumn)) initial[recordColumn] = 0;
        foreach (var total in computed)
            initial[total.Column] = Accumulator(total, comparer).Result() ?? DBNull.Value;
        probeData.Rows.Add(initial);
        for (int i = 0; i < printOrder.Length; i++)
        {
            var copy = probeData.NewRow();
            var src = resultRows.Rows[printOrder[i]];
            for (int k = 0; k < srcColIndices.Length; k++) copy[k] = src[srcColIndices[k]];
            copy[idCol] = i + 1;
            probeData.Rows.Add(copy);
        }

        var cells = pending.Select((item, idx) =>
        {
            string cellExpr = item.Expression;
            if (item.IsVarTooltip)
            {
                // Record identifiers start at 1, as in PrintVariables.BuildEvents. The initial
                // probe still has no detail events and uses the totals before the first record.
                cellExpr = cellExpr
                    .Replace("RowNumber(Nothing)", $"IIf(Fields!{rowIdField}.Value = 0, 1, Fields!{rowIdField}.Value)", StringComparison.Ordinal)
                    .Replace("CountRows(\"DataSet1\")", printOrder.Length.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                    // The records that a top or bottom N leaves.
                    .Replace("CountRows(\"Table1\")", printOrder.Length.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            }
            var style = new XElement(ns + "Style");
            if (item.Format != null && !string.Equals(item.Format.Value.Trim(), "html", StringComparison.OrdinalIgnoreCase))
                style.Add(new XElement(item.Format));
            if (item.Language != null) style.Add(new XElement(item.Language));
            return new XElement(ns + "TableCell",
                new XElement(ns + "ReportItems",
                    new XElement(ns + "Textbox",
                        new XAttribute("Name", $"Expr{idx}"),
                        new XElement(ns + "Value", cellExpr),
                        new XElement(ns + "ToolTip", $"=CStr(Fields!{rowIdField}.Value) & \"|{idx.ToString(CultureInfo.InvariantCulture)}\""),
                        new XElement(ns + "CanGrow", "true"),
                        new XElement(ns + "Custom", new XElement(ns + "NoWrap", "true")),
                        style)));
        });
        int probeWidth = pending.Count * 20;
        var probe = new XDocument(new XElement(ns + "Report",
            new XElement(ns + "PageHeight", "200in"),
            new XElement(ns + "PageWidth", Math.Max(200, probeWidth + 1).ToString(CultureInfo.InvariantCulture) + "in"),
            new XElement(ns + "Width", probeWidth.ToString(CultureInfo.InvariantCulture) + "in"),
            doc.Root.Element(ns + "DataSources"),
            new XElement(ns + "DataSets", probeSet),
            doc.Root.Element(ns + "ReportParameters"),
            new XElement(ns + "Body",
                new XElement(ns + "Height", "1in"),
                new XElement(ns + "ReportItems",
                    new XElement(ns + "Table", new XAttribute("Name", "Probe"),
                        new XElement(ns + "DataSetName", "DataSet1"),
                        new XElement(ns + "TableColumns", pending.Select(_ =>
                            new XElement(ns + "TableColumn", new XElement(ns + "Width", "20in")))),
                        new XElement(ns + "Details", new XElement(ns + "TableRows", new XElement(ns + "TableRow",
                            new XElement(ns + "Height", "0.2in"),
                            new XElement(ns + "TableCells", cells)))))))));

        var evaluated = pending.Select(_ => Enumerable.Repeat("", printOrder.Length + 1).ToArray()).ToArray();
        string probeRdl = PrintTimeFunctions.Rewrite(probe.ToString());
        using var parsed = await SubreportCompilation.Parse(probeRdl);
        bool needsLineLimits = pending.Any(item => item.Expression.Contains("PrintLineLimits.Limit", StringComparison.Ordinal));
        using var lineLimits = needsLineLimits ? new PrintLineLimits(parsed) : null;
        await parsed.DataSets["DataSet1"].SetData(probeData);
        await parsed.RunGetData(boundParameters ?? new Hashtable());
        using var pages = await parsed.BuildPages();
        for (int p = 0; p < pages.Count; p++)
            foreach (PageItem item in pages[p])
            {
                if (item is not PageText pt || pt.Tooltip is not { } tip) continue;
                int bar = tip.IndexOf('|');
                if (bar <= 0 ||
                    !int.TryParse(tip.AsSpan(0, bar), NumberStyles.None, CultureInfo.InvariantCulture, out int rowIdx) ||
                    !int.TryParse(tip.AsSpan(bar + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int exprIdx) ||
                    (uint)exprIdx >= (uint)evaluated.Length || (uint)rowIdx >= (uint)evaluated[exprIdx].Length)
                    continue;
                evaluated[exprIdx][rowIdx] = evaluated[exprIdx][rowIdx].Length == 0
                    ? pt.Text
                    : evaluated[exprIdx][rowIdx] + "\n" + pt.Text;
            }
        return evaluated;
    }

    /// <summary>Reads and removes this pass's marks from the tooltips of built pages: the
    /// highest record each page prints and the page footer totals. Run it before any other pass
    /// reads the pages' tooltips.</summary>
    internal void ReadMarks(Pages pages)
    {
        lastRecords = new int[pages.Count];
        pageFooterTexts.Clear();
        pageFooterExpressionTexts.Clear();
        if (pageFooterTotals.Count == 0 && pageFooterExpressions.Count == 0) return;
        for (int n = 0; n < pages.Count; n++)
            foreach (PageItem item in pages[n])
            {
                if (item.Tooltip is not { } tooltip || tooltip.IndexOf(prefix, StringComparison.Ordinal) is not (>= 0 and var at)) continue;
                var tag = tooltip.AsSpan(at + prefix.Length);
                // Tooltips can hold report data. Leave only what another pass or the report set.
                item.Tooltip = tooltip[..at];
                if (Number(tag, "r|") is int record) lastRecords[n] = Math.Max(lastRecords[n], record);
                else if (item is PageText text && Number(tag, "p|") is int index && index < pageFooterTotals.Count)
                    pageFooterTexts.Add((n, text, pageFooterTotals[index]));
                else if (item is PageText exprText && Number(tag, "e|") is int exprIndex && exprIndex < pageFooterExpressions.Count)
                    pageFooterExpressionTexts.Add((n, exprText, pageFooterExpressions[exprIndex]));
            }

        static int? Number(ReadOnlySpan<char> tag, string kind) =>
            tag.StartsWith(kind, StringComparison.Ordinal) &&
            int.TryParse(tag[kind.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : null;
    }

    /// <summary>Sets each page footer total that <see cref="ReadMarks"/> found to its value at
    /// the last record printed on or before its page (before any record its initial value). SP40
    /// formats a group or report footer that prints after the last record, suppressed records
    /// included, so then the last page shows the total's final value.</summary>
    internal IReadOnlyDictionary<PageItem, decimal?>? ApplyPages(Pages pages)
    {
        if (pageFooterTexts.Count == 0 && pageFooterExpressionTexts.Count == 0) return null;
        Dictionary<PageItem, decimal?>? amounts = null;
        var last = new int[lastRecords.Length];
        for (int n = 0; n < last.Length; n++) last[n] = Math.Max(lastRecords[n], n > 0 ? last[n - 1] : 0);
        bool closing = layout.Sections.Any(s => (s.Name.StartsWith("Group footer", StringComparison.Ordinal) ||
            s.Name.StartsWith("Report footer", StringComparison.Ordinal)) && !s.Suppressed && s.SuppressFormula == null);
        foreach (var (page, text, footer) in pageFooterTexts)
        {
            int index = closing && page == pages.Count - 1 && footer.Total.Values.Length > 0
                ? footer.Total.Values.Length
                : page < last.Length ? Math.Clamp(last[page], 0, footer.Total.Values.Length) : 0;
            object? value = index > 0 ? footer.Total.Values[index - 1] : Accumulator(footer.Total, comparer).Result();
            text.Text = Display(value, text);
            if (footer.Tooltips != null && (uint)index < (uint)footer.Tooltips.Length)
                text.Tooltip = footer.Tooltips[index];
            else if (!string.IsNullOrEmpty(text.Tooltip) && footer.Total.Result is ValueKind.Int or ValueKind.Number or ValueKind.Currency)
            {
                // An unsupported rule can still have a tooltip evaluated on the next row.
                // Pass the actual amount separately so the rule cannot restore that row's total.
                amounts ??= new(ReferenceEqualityComparer.Instance);
                amounts[text] = value == null ? null : System.Convert.ToDecimal(value, CultureInfo.InvariantCulture);
            }
        }
        foreach (var (page, text, expression) in pageFooterExpressionTexts)
        {
            int length = expression.Values?.Length ?? expression.Tooltips?.Length ?? 0;
            if (length == 0) continue;
            int index = closing && page == pages.Count - 1 && length > 1
                ? length - 1
                : page < last.Length ? Math.Clamp(last[page], 0, length - 1) : 0;
            if (expression.Values != null)
            {
                text.Text = expression.Values[index];
                if (text is PageTextHtml html) html.Reset();
            }
            if (expression.Tooltips != null)
                text.Tooltip = expression.Tooltips[index];
        }
        return amounts;
    }

    // The value as the engine prints the textbox: its format in the report's language.
    private static string Display(object? value, PageText text)
    {
        if (value == null) return "";
        var culture = string.IsNullOrWhiteSpace(text.SI.Language) ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo(text.SI.Language);
        string? format = string.IsNullOrEmpty(text.SI._Format) ? null : text.SI._Format;
        return value is IFormattable formattable ? formattable.ToString(format, culture) : System.Convert.ToString(value, culture) ?? "";
    }

    internal static string Apply(ReportDefinition report, string rdl)
    {
        var sums = report.Fields.OfType<RunningTotalField>().Where(f => f.Function == AggregateFunction.Sum
            && f.SummarizedFieldName.StartsWith('@')).ToArray();
        if (sums.Length == 0) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var fields = doc.Descendants(ns + "DataSet").FirstOrDefault(ds => (string?)ds.Attribute("Name") == "DataSet1")?
            .Element(ns + "Fields")?.Elements(ns + "Field").ToLookup(f => (string?)f.Attribute("Name"));
        if (fields == null) return rdl;
        bool changed = false;
        foreach (var sum in sums)
        {
            var value = fields[RdlConverter.SubreportRdlName("", sum.Name.TrimStart('#'))].SingleOrDefault()?.Element(ns + "Value");
            if (value?.Value.StartsWith("=RunningValue(", StringComparison.Ordinal) != true) continue;
            if (sum.EvaluateOn == RunningTotalCondition.OnFormula && string.Equals(sum.EvaluateCondition?.Trim(), "False", StringComparison.OrdinalIgnoreCase))
                value.Value = "=Nothing";
            else
            {
                // SP40 skips failed and null operands, and leaves Sum blank until a number
                // contributes. Reuse the converter's evaluate and reset expressions for the count.
                string expression = value.Value[1..];
                string operand = "Fields!" + (PrintFieldNames.Own(report, sum.SummarizedFieldName) ?? RdlConverter.SubreportRdlName("", sum.SummarizedFieldName[1..])) + ".Value";
                int at = expression.LastIndexOf(operand, StringComparison.Ordinal);
                if (at < 0) continue;
                string count = expression[..at] + $"IIf(IsNothing({operand}), 0, 1)" + expression[(at + operand.Length)..];
                value.Value = $"=IIf({count} = 0, Nothing, {expression})";
            }
            changed = true;
        }
        return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
    }
}
