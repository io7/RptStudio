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

    private readonly ReportLayout layout;
    private readonly List<Total> totals;
    // The totals the plan cannot compute, with their dataset field and what stops them. They
    // keep the converter's expression; ApplyAsync warns for those the report prints or reads.
    private readonly List<(string Name, string Field, string Problem)> skipped;
    private readonly ValueComparer comparer;
    private readonly List<Total> computed = [];
    // Each printed row's position in print order, from 1, for the page footer pass.
    private string? recordColumn;
    private readonly List<Total> pageFooterTotals = [];
    // From the latest built pages: the highest record each page prints, and each page footer
    // total's text with its total.
    private int[] lastRecords = [];
    private readonly List<(int Page, PageText Text, Total Total)> pageFooterTexts = [];
    private readonly string prefix = "RptStudioRunningTotal" + Guid.NewGuid().ToString("N") + "|";

    private PrintRunningTotals(ReportLayout layout, List<Total> totals, List<(string, string, string)> skipped, bool ignoreCase) =>
        (this.layout, this.totals, this.skipped, comparer) = (layout, totals, skipped, new ValueComparer(ignoreCase));

    /// <summary>Whether a page footer prints a running total that the page pass sets.</summary>
    internal bool HasPageFooters => pageFooterTotals.Count > 0;

    /// <summary>The running totals of the report's stored definitions, with each placement's format
    /// set for the type its operation prints, and the totals this pass cannot compute, for their
    /// warnings. Null when the report has neither.</summary>
    internal static PrintRunningTotals? Plan(ReportDefinition report, ReportLayout? layout, IReadOnlyDictionary<string, string>? aliases = null)
    {
        if (layout is not { RunningTotalDefinitions.Count: > 0 }) return null;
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
        if (totals.Count == 0 && skipped.Count == 0) return null;
        var plan = new PrintRunningTotals(layout, totals, skipped, report.CaseInsensitiveStrings);
        plan.SetFormats(report);
        return plan;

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

    /// <summary>
    /// The rows with a column for each running total, holding its value after each printed
    /// record. Totals whose inputs cannot be evaluated here keep the converter's expression.
    /// </summary>
    internal async Task<DataTable> ApplyAsync(ReportDefinition report, string rdl, DataTable data, IDictionary? bound,
        IReadOnlyDictionary<string, object?> parameters, PrintClock clock, List<string> warnings)
    {
        computed.Clear();
        if (data.Rows.Count == 0) return data;
        var source = XDocument.Parse(rdl);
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
            foreach (var formula in reads)
            {
                foreach (var check in PrintGroupSelection.Dependencies(formula, layout.Formulas, layout.Functions))
                {
                    if (check.Error != null) problem = check.Error;
                    else if (check.Variables.Count > 0 || check.Identifiers.Any(id => id is "whileprintingrecords" or "pagenumber" or "totalpagecount" or "pagenofm"))
                        problem = "a value that is set while the report prints";
                    else if (check.References.Any(r => r.Name.StartsWith('#') || r.Summary != null))
                        problem = "another running total or a summary";
                    foreach (var neighbor in check.Adjacent) neighbors.Add(neighbor);
                    foreach (var name in check.Groups) names.Add(name);
                }
            }
            if (problem != null)
            {
                warnings.Add($"#{total.Native.Name}: print preview cannot compute this running total from {problem}.");
                continue;
            }
            foreach (var formula in reads) rules.TryAdd(Key(formula), new(Key(formula), formula));
            usable.Add(total);
        }
        if (usable.Count == 0) return data;

        SelectionProbe.GroupRow?[] groups;
        try { groups = await SelectionProbe.GroupRowsAsync(report, rdl, data, bound, names.ToArray()); }
        catch (Exception e) when (e is NotSupportedException or InvalidDataException)
        {
            warnings.Add("Running totals: print preview could not follow the report's printed record order.");
            return data;
        }
        var order = Enumerable.Range(0, groups.Length).Where(i => groups[i] != null).OrderBy(i => groups[i]!.RecordNumber).ToArray();
        if (order.Length == 0) return data;

        var inputs = order.Select(index => ReadRow(data.Rows[index], data, parameters)).ToArray();
        for (int i = 0; i < order.Length; ++i)
        {
            var row = groups[order[i]]!;
            foreach (var (name, value) in row.Names) inputs[i][name] = value;
            inputs[i][PrintGroupNumbers.Input] = row.Levels.Length == 0 ? 0 : row.Levels[^1];
        }
        BindNeighbors(neighbors, inputs, clock);

        var answers = Evaluate(rules.Values.ToList(), inputs, clock);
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
        foreach (var total in usable)
        {
            var values = Run(total, answers, order.Length, groups, order, comparer, out bool unread, out string? compared);
            // A value the total cannot read would make every later value wrong, so the total
            // keeps the converter's expression.
            if (unread)
            {
                warnings.Add($"#{total.Native.Name}: print preview cannot compute this running total from a value it cannot read or a formula that fails.");
                continue;
            }
            // The total is computed, but a change of its number field was told from text.
            if (compared != null)
                warnings.Add($"#{total.Native.Name}: print preview tells when {{{compared}}} changes by comparing text that does not read as a number.");
            total.Column = NewColumn(ColumnType(total.Result));
            total.Values = values;
            for (int i = 0; i < order.Length; ++i)
                result.Rows[order[i]][total.Column] = total.Values[i] ?? DBNull.Value;
            computed.Add(total);
        }
        recordColumn = NewColumn(typeof(int));
        for (int i = 0; i < order.Length; ++i) result.Rows[order[i]][recordColumn] = i + 1;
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

    // Previous and Next read the neighboring printed records, formulas included.
    private void BindNeighbors(HashSet<FormulaEngine.AdjacentField> neighbors, Dictionary<string, object?>[] inputs, PrintClock clock)
    {
        var computedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var neighbor in neighbors)
        {
            string name = neighbor.Name;
            if (name.StartsWith('@') && computedNames.Add(name) && layout.Formulas.TryGetValue(name[1..], out var formula))
            {
                var answers = Evaluate([new(name, formula)], inputs, clock);
                for (int i = 0; i < inputs.Length; ++i)
                    inputs[i][name] = answers[i][name].Error == null ? answers[i][name].Value : null;
            }
            int step = neighbor.Operation.StartsWith("Previous", StringComparison.Ordinal) ? -1 : 1;
            bool nullCheck = neighbor.Operation.EndsWith("IsNull", StringComparison.Ordinal);
            var values = inputs.Select(input => input.GetValueOrDefault(name)).ToArray();
            for (int i = 0; i < inputs.Length; ++i)
            {
                int other = i + step;
                var value = other >= 0 && other < inputs.Length ? values[other] : null;
                inputs[i]["\u0001" + neighbor.Operation + ":" + name] = nullCheck ? value is null or JsonElement { ValueKind: JsonValueKind.Null } : value;
            }
        }
    }

    private Dictionary<string, FormulaEngine.Answer>[] Evaluate(List<FormulaEngine.Rule> rules, Dictionary<string, object?>[] inputs, PrintClock clock)
    {
        var declared = layout.Parameters.Select(p => p.Name).ToArray();
        var result = new Dictionary<string, FormulaEngine.Answer>[inputs.Length];
        foreach (var batch in Enumerable.Range(0, inputs.Length).Chunk(64))
        {
            var rows = batch.Select(pos => JsonSerializer.SerializeToElement(inputs[pos])).ToArray();
            var positions = batch.Select(pos => new FormulaEngine.PrintPosition(pos + 1, inputs.Length)).ToArray();
            var answers = FormulaEngine.EvaluateRows(rows, layout.Formulas, rules, clock, false, declared, layout.Functions,
                groupSelection: true, recordPositions: positions, selections: layout.Selections, inputs: layout.Inputs);
            for (int i = 0; i < batch.Length; ++i) result[batch[i]] = answers[i];
        }
        return result;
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
        var state = new State(total, comparer);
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

    private static readonly CompareInfo Collation = CultureInfo.GetCultureInfo("en-US").CompareInfo;

    /// <summary>Values as Crystal compares them: strings without case when the report compares
    /// strings without case (its default), as SP40 does.</summary>
    private sealed class ValueComparer(bool ignoreCase) : IComparer<object>, IEqualityComparer<object>
    {
        private readonly CompareOptions options = ignoreCase ? CompareOptions.IgnoreCase : CompareOptions.None;

        public int Compare(object? a, object? b) => (a, b) switch
        {
            (double x, double y) => x.CompareTo(y),
            (bool x, bool y) => x.CompareTo(y),
            (DateTime x, DateTime y) => x.CompareTo(y),
            (string x, string y) => Collation.Compare(x, y, options),
            _ => string.CompareOrdinal(Convert.ToString(a, CultureInfo.InvariantCulture), Convert.ToString(b, CultureInfo.InvariantCulture))
        };

        public new bool Equals(object? x, object? y) => Compare(x, y) == 0;

        public int GetHashCode(object value) => value switch
        {
            string text => Collation.GetHashCode(text, options),
            double number => number.GetHashCode(),
            _ => value.GetHashCode()
        };

        internal bool Same(object? a, object? b) => a == null || b == null ? a == null && b == null : Compare(a, b) == 0;
    }

    /// <summary>SP40's Pth percentile of sorted numbers. The rank is r = (N + 1)·P/100: below
    /// rank 1 the smallest value, from rank N the largest, at a whole rank that value, and between
    /// two ranks the mean of their two values. The 50th percentile is the median.</summary>
    internal static double Percentile(IReadOnlyList<object> sorted, int p)
    {
        int n = sorted.Count, scaled = (n + 1) * Math.Clamp(p, 0, 100), rank = scaled / 100;
        if (rank < 1) return (double)sorted[0];
        if (rank >= n) return (double)sorted[n - 1];
        return scaled % 100 == 0 ? (double)sorted[rank - 1] : ((double)sorted[rank - 1] + (double)sorted[rank]) / 2;
    }

    /// <summary>One running total between resets: what it has added and the value it prints.</summary>
    private sealed class State(Total total, ValueComparer comparer)
    {
        private readonly List<object> sorted = [];
        private readonly Dictionary<object, int> frequency = new(comparer);
        private int count;
        private double sum, mean, m2, meanY, sumY, comoment, m2Y, weighted;
        private object? extreme;
        private bool changed = true;
        private object? last;

        internal void Clear()
        {
            sorted.Clear();
            frequency.Clear();
            count = 0;
            sum = mean = m2 = meanY = sumY = comoment = m2Y = weighted = 0;
            extreme = null;
            changed = true;
        }

        internal void Add(object? x, object? y)
        {
            if (x == null || total.Operation is 10 or 11 or 12 && y == null) return;
            changed = true;
            count++;
            switch (total.Operation)
            {
                // Of equal values the first printed one shows.
                case 4: if (extreme == null || comparer.Compare(x, extreme) > 0) extreme = x; return;
                case 5: if (extreme == null || comparer.Compare(x, extreme) < 0) extreme = x; return;
                case 6: return;
                case 9 or 17 or 18: frequency[x] = frequency.GetValueOrDefault(x) + 1; return;
                case 13 or 14 or 15 or 16:
                    // After the equal values already added, as the first of them: an Nth value
                    // among equal strings shows the first printed spelling, as SP40 prints it.
                    int at = sorted.BinarySearch(x, comparer);
                    if (at < 0) at = ~at;
                    else
                    {
                        x = sorted[at];
                        while (at < sorted.Count && comparer.Compare(sorted[at], x) == 0) at++;
                    }
                    sorted.Insert(at, x);
                    return;
            }
            double value = (double)x;
            sum += value;
            // Welford's update keeps the variances exact enough for two printed decimals.
            double delta = value - mean;
            mean += delta / count;
            m2 += delta * (value - mean);
            if (y is double second)
            {
                double deltaY = second - meanY;
                meanY += deltaY / count;
                comoment += delta * (second - meanY);
                m2Y += deltaY * (second - meanY);
                sumY += second;
                weighted += value * second;
            }
        }

        internal object? Result()
        {
            if (!changed) return last;
            changed = false;
            return last = Convert(Compute());
        }

        private object? Compute()
        {
            int operation = total.Operation;
            if (operation == 6) return count;
            if (operation == 9) return frequency.Count;
            if (count == 0) return null;
            int n = total.Native.Parameter;
            return operation switch
            {
                0 => sum,
                1 => sum / count,
                2 => count > 1 ? m2 / (count - 1) : 0d,
                3 => count > 1 ? Math.Sqrt(m2 / (count - 1)) : 0d,
                4 or 5 => extreme,
                7 => m2 / count,
                8 => Math.Sqrt(m2 / count),
                10 => m2 * m2Y is > 0 and var product ? comoment / Math.Sqrt(product) : 1d,
                11 => comoment / count,
                12 => sumY == 0 ? null : weighted / sumY,
                13 => Percentile(sorted, 50),
                14 => Percentile(sorted, n),
                // N 0 is the first.
                15 => Math.Max(n, 1) <= sorted.Count ? sorted[^Math.Max(n, 1)] : null,
                16 => Math.Max(n, 1) <= sorted.Count ? sorted[Math.Max(n, 1) - 1] : null,
                // The most frequent value; of equally frequent values, the smallest.
                17 => Frequent(1),
                18 => n == 0 ? null : Frequent(n),
                _ => null
            };
        }

        private object? Frequent(int n) => frequency.OrderByDescending(p => p.Value).ThenBy(p => p.Key, comparer)
            .Skip(n - 1).Select(p => p.Key).FirstOrDefault();

        private object? Convert(object? value) => value switch
        {
            null => null,
            int whole => whole,
            double number when total.Result is ValueKind.Int => double.IsFinite(number) ? (object)(int)Math.Round(number) : null,
            double number when total.Result is ValueKind.Number or ValueKind.Currency =>
                double.IsFinite(number) && Math.Abs(number) < 7.9e27 ? (decimal)number : null,
            _ => value
        };
    }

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
        if (computed.Count == 0) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var fields = doc.Root.Element(ns + "DataSets")?.Elements(ns + "DataSet")
            .FirstOrDefault(d => (string?)d.Attribute("Name") == "DataSet1")?.Element(ns + "Fields");
        if (fields == null) return rdl;
        foreach (var total in computed)
        {
            var field = fields.Elements(ns + "Field").FirstOrDefault(f => (string?)f.Attribute("Name") == total.Field);
            if (field == null) continue;
            field.RemoveNodes();
            field.Add(new XElement(ns + "Value", "=Fields!" + total.Column + ".Value"));
            fields.Add(new XElement(ns + "Field", new XAttribute("Name", total.Column),
                new XElement(ns + "DataField", total.Column), new XElement(ns + "TypeName", TypeName(total.Result))));
        }
        MarkPageFooters(doc, ns, fields);
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    // Crystal prints a page footer after the page's last record, and a running total there
    // shows its value at that record. The engine evaluates the page footer rows at the end of
    // the table (its footer rows at the foot of the page) with the record that opens the next
    // page. Each page footer total is marked with its total, and each item of the details,
    // group and report footer rows with the record it shows (a group header its group's first
    // record, a group footer its last), so the page pass can read each page's last record.
    // The marks ride at the end of the item's tooltip, after any text another pass set there,
    // and ReadMarks removes them before any other pass reads a built page's tooltips.
    private void MarkPageFooters(XDocument doc, XNamespace ns, XElement fields)
    {
        var table = doc.Descendants(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1");
        if (recordColumn == null || table == null ||
            !int.TryParse((string?)table.Element(ns + "Custom")?.Element(ns + "FooterRowsAtBottomOfPage"), NumberStyles.None, CultureInfo.InvariantCulture, out int count))
            return;
        var footerRows = table.Element(ns + "Footer")?.Element(ns + "TableRows")?.Elements(ns + "TableRow").ToArray() ?? [];
        if (count <= 0 || count > footerRows.Length) return;
        var byValue = computed.ToDictionary(t => "=Fields!" + t.Field + ".Value", StringComparer.Ordinal);
        foreach (var box in footerRows[^count..].SelectMany(row => row.Descendants(ns + "Textbox")))
        {
            if (!byValue.TryGetValue(((string?)box.Element(ns + "Value"))?.Trim() ?? "", out var total)) continue;
            Mark(box, $"\"{prefix}p|{pageFooterTotals.Count.ToString(CultureInfo.InvariantCulture)}\"");
            pageFooterTotals.Add(total);
        }
        if (pageFooterTotals.Count == 0) return;
        fields.Add(new XElement(ns + "Field", new XAttribute("Name", recordColumn),
            new XElement(ns + "DataField", recordColumn), new XElement(ns + "TypeName", "Int32")));
        string tag = $"\"{prefix}r|\" & CStr(Fields!{recordColumn}.Value)";
        var groupRows = table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup")
            .SelectMany(group => new[] { group.Element(ns + "Header"), group.Element(ns + "Footer") }) ?? [];
        var bands = groupRows.Append(table.Element(ns + "Details"))
            .SelectMany(band => band?.Element(ns + "TableRows")?.Elements(ns + "TableRow") ?? [])
            .Concat(footerRows[..^count]);
        // Every item that can print, so a page that shows only a band rectangle or a line of a
        // section still counts its record.
        foreach (var item in bands.SelectMany(row => row.Descendants()).Where(e =>
                     (e.Name == ns + "Textbox" || e.Name == ns + "Rectangle" || e.Name == ns + "Line" || e.Name == ns + "Image") &&
                     ((string?)e.Attribute("Name"))?.EndsWith("_NoRows", StringComparison.Ordinal) != true).ToArray())
            Mark(item, tag);

        // The item's tooltip, then the mark. A tooltip of the variable pass keeps its leading
        // text, which the object flow reads from the report definition.
        void Mark(XElement item, string mark)
        {
            if (item.Element(ns + "ToolTip") is not { } tooltip)
            {
                item.Add(new XElement(ns + "ToolTip", "=" + mark));
                return;
            }
            string value = tooltip.Value;
            string original = !value.StartsWith('=') ? "\"" + value.Replace("\"", "\"\"") + "\""
                : PrintVariables.IsMarked(value) ? value[1..] : "(" + value[1..] + ")";
            tooltip.Value = "=" + original + " & " + mark;
        }
    }

    /// <summary>Reads and removes this pass's marks from the tooltips of built pages: the
    /// highest record each page prints and the page footer totals. Run it before any other pass
    /// reads the pages' tooltips.</summary>
    internal void ReadMarks(Pages pages)
    {
        lastRecords = new int[pages.Count];
        pageFooterTexts.Clear();
        if (pageFooterTotals.Count == 0) return;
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
            }

        static int? Number(ReadOnlySpan<char> tag, string kind) =>
            tag.StartsWith(kind, StringComparison.Ordinal) &&
            int.TryParse(tag[kind.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : null;
    }

    /// <summary>Sets each page footer total that <see cref="ReadMarks"/> found to its value at
    /// the last record printed on or before its page (before any record its initial value). SP40
    /// formats a group or report footer that prints after the last record, suppressed records
    /// included, so then the last page shows the total's final value.</summary>
    internal void ApplyPages(Pages pages)
    {
        if (pageFooterTexts.Count == 0) return;
        var last = new int[lastRecords.Length];
        for (int n = 0; n < last.Length; n++) last[n] = Math.Max(lastRecords[n], n > 0 ? last[n - 1] : 0);
        bool closing = layout.Sections.Any(s => (s.Name.StartsWith("Group footer", StringComparison.Ordinal) ||
            s.Name.StartsWith("Report footer", StringComparison.Ordinal)) && !s.Suppressed && s.SuppressFormula == null);
        foreach (var (page, text, total) in pageFooterTexts)
        {
            object? value;
            if (closing && page == pages.Count - 1 && total.Values.Length > 0) value = total.Values[^1];
            else if (page < last.Length && last[page] > 0) value = total.Values.ElementAtOrDefault(last[page] - 1);
            else value = new State(total, comparer).Result();
            text.Text = Display(value, text);
        }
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
                string operand = "Fields!" + RdlConverter.SubreportRdlName("", sum.SummarizedFieldName[1..]) + ".Value";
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
