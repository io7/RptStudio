using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;

namespace RptStudio.Core;

public sealed record CrossTabPreview(IReadOnlyList<string> Headers, IReadOnlyList<string[]> Rows)
{
    /// <summary>Evaluate the selected measure against caller-supplied rows. The report is never connected to a database.</summary>
    public static CrossTabPreview Build(CrossTabDefinition grid, string json, int measureIndex = 0) =>
        Build(grid, json, measureIndex, null);

    public static CrossTabPreview BuildAll(CrossTabDefinition grid, string json) => Build(grid, json, null, null);

    internal static CrossTabPreview Build(CrossTabDefinition grid, string json, int? measureIndex, ReportLayout? layout,
        IReadOnlyDictionary<string, JsonElement>? saved = null)
    {
        if (grid.SummaryError != null) throw new ArgumentException(grid.SummaryError);
        if (grid.Measures.Count == 0 || (measureIndex is int index && (uint)index >= grid.Measures.Count))
            throw new ArgumentException("Choose an available cross-tab measure.");
        int measureCount = measureIndex.HasValue ? 1 : grid.Measures.Count;
        if (measureCount > 4096) throw new ArgumentException("The preview exceeds 4,096 cells.");
        LayoutSection? gridSection = null;
        LayoutObject? gridObject = null;
        if (layout != null)
        {
            foreach (var section in layout.Sections)
            {
                var match = section.Objects.FirstOrDefault(o => ReferenceEquals(o.CrossTab, grid));
                if (match != null) { gridSection = section; gridObject = match; break; }
            }
            if (gridObject == null)
            {
                foreach (var section in layout.Sections)
                {
                    var match = section.Objects.FirstOrDefault(o => o.CrossTab == grid);
                    if (match != null) { gridSection = section; gridObject = match; break; }
                }
            }
        }
        var fields = gridObject == null ? null : gridSection!.Objects
            .Where(o => o.GridId == gridObject.Id && o.FormatIndex != null)
            .ToDictionary(o => o.FormatIndex!.Value);
        // The level of each row and column, by index: a subtotal of the outer k fields has level k.
        var depths = (Rows: new Dictionary<int, int>(), Columns: new Dictionary<int, int>());
        var measures = Enumerable.Range(measureIndex ?? 0, measureCount).Select(i => new Measure(grid, i, fields, depths)).ToArray();

        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("input", out var input)) data = input;
        var printClock = PrintClock.Read(data, layout?.FixedPrintClock);
        Dictionary<string, JsonElement>? explicitParameters = null;
        if (layout != null && data.ValueKind == JsonValueKind.Object && data.TryGetProperty("parameters", out var suppliedParameters))
        {
            if (suppliedParameters.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Supply preview parameters as a JSON object.");
            explicitParameters = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var parameter in suppliedParameters.EnumerateObject())
            {
                string name = parameter.Name.TrimStart('?');
                if (!layout.Parameters.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException($"Unknown preview parameter '{name}'.");
                layout.Inputs?.Prompts.GetValueOrDefault(name)?.CheckAnswer(parameter.Value);
                if (!explicitParameters.TryAdd("?" + name, parameter.Value))
                    throw new ArgumentException($"Duplicate preview parameter '{name}'.");
            }
        }
        Dictionary<string, JsonElement>? parameters = explicitParameters == null
            ? null : new Dictionary<string, JsonElement>(explicitParameters, StringComparer.OrdinalIgnoreCase);
        if (saved is { Count: > 0 })
        {
            parameters ??= new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in saved) parameters.TryAdd(pair.Key, pair.Value);
        }
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("rows", out var supplied)) data = supplied;
        if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() > 5000)
            throw new ArgumentException("Choose a JSON array of up to 5,000 rows.");
        foreach (var row in data.EnumerateArray()) layout?.Inputs?.CheckRowAnswers(row);

        IEnumerable<JsonElement> inputRows = data.EnumerateArray();
        if (layout != null && !string.IsNullOrWhiteSpace(layout.Selections.Record))
            inputRows = RecordFormulas.Filter(inputRows, layout, printClock, promptValues: parameters).ToArray();

        // A subtotal goes where the grand total goes on its axis: after its groups, or before them.
        var placement = measures.Length > 1 ? grid.PreviewArrangement() : default;
        var rows = new SortedDictionary<Group, int>(Comparer<Group>.Create((a, b) => a.Compare(b, placement.TotalAbove)));
        var columns = new SortedDictionary<Group, int>(Comparer<Group>.Create((a, b) => a.Compare(b, placement.TotalLeft)));
        var formulaFields = grid.Rows.Concat(grid.Columns).Select(a => a.Field).Concat(measures.Select(m => m.Definition.Field))
            .Where(f => f.StartsWith('@')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (layout != null && formulaFields.Length > 0)
        {
            // A precomputed grouping key needs no prompt. For a calculated key,
            // use the same missing-answer diagnostic as row preview and print,
            // accepting prompt answers supplied either globally or on each row.
            var globalKeys = parameters?.Keys.ToArray() ?? [];
            var checkedSignatures = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in inputRows)
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                var missing = formulaFields.Where(field => !row.TryGetProperty(field, out _)).ToArray();
                if (missing.Length == 0) continue;
                var rowPromptKeys = row.EnumerateObject()
                    .Select(p => p.Name)
                    .Where(name => name.StartsWith('?'))
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                string signature = string.Join('\0', missing) + "\n" + string.Join('\0', rowPromptKeys);
                if (!checkedSignatures.Add(signature)) continue;
                NativeParameterPrompt.RequireAnswers(layout,
                    rowPromptKeys.Length == 0 ? globalKeys : globalKeys.Concat(rowPromptKeys),
                    missing.Select(field => new ReportFormula("{" + field + "}")));
            }
        }
        bool lastBoundary = gridSection?.Name.EndsWith("footer", StringComparison.OrdinalIgnoreCase) == true;
        JsonElement boundaryRow = default;
        foreach (var row in RecordFormulas.Project(inputRows, layout, formulaFields, printClock, promptValues: parameters))
        {
            if (row.ValueKind != JsonValueKind.Object) throw new ArgumentException("Every preview row must be a JSON object.");
            if (lastBoundary || boundaryRow.ValueKind == JsonValueKind.Undefined) boundaryRow = row.Clone();
            var y = Indexes(rows, depths.Rows, Axis(row, grid.Rows), grid.Rows);
            var x = Indexes(columns, depths.Columns, Axis(row, grid.Columns), grid.Columns);
            if ((long)rows.Count * columns.Count * measureCount > 4096)
                throw new ArgumentException("The preview exceeds 4,096 cells.");
            foreach (var measure in measures)
                measure.Add(y, x, Field(row, measure.Definition.Field));
        }

        var culture = CultureInfo.InvariantCulture;
        if (grid.NumberLanguage is { } language)
        {
            try { culture = CultureInfo.GetCultureInfo(language); }
            catch (CultureNotFoundException) { /* Use invariant formatting on runtimes without this culture. */ }
        }
        bool multiple = measures.Length > 1;
        var arrangement = multiple ? grid.PreviewArrangement() : default;
        bool stacked = multiple && arrangement.Stacked;
        var ys = Labels(rows, grid.Options.ColumnGrandTotals && (!multiple || grid.Rows.Count > 0 || rows.Count == 0),
            multiple && arrangement.TotalAbove);
        var xs = Labels(columns, grid.Options.RowGrandTotals && (!multiple || grid.Columns.Count > 0 || columns.Count == 0),
            multiple && arrangement.TotalLeft);
        bool showRowLabel = !(stacked && grid.Rows.Count == 0);
        var headers = new List<string>();
        if (showRowLabel) headers.Add(string.Join(" / ", grid.Rows.Select(a => a.Field)));
        if (stacked) headers.Add("Summary");
        foreach (var column in xs)
        {
            if (multiple && !stacked)
                headers.AddRange(measures.Select(m => column.Label.Length == 0 ? m.Definition.Label : column.Label + " · " + m.Definition.Label));
            else headers.Add(column.Label);
        }

        if (layout != null)
            foreach (var measure in measures)
                measure.EvaluateDecimals(ys, xs, layout, printClock, boundaryRow, explicitParameters, saved);

        var result = new List<string[]>();
        foreach (var row in ys)
        {
            if (stacked)
            {
                foreach (var measure in measures)
                {
                    var line = new List<string>();
                    if (showRowLabel) line.Add(row.Label);
                    line.Add(measure.Definition.Label);
                    line.AddRange(xs.Select(column => measure.Format(row.Index, column.Index, culture)));
                    result.Add(line.ToArray());
                }
            }
            else
            {
                var line = new List<string> { row.Label };
                foreach (var column in xs)
                    line.AddRange(measures.Select(m => m.Format(row.Index, column.Index, culture)));
                result.Add(line.ToArray());
            }
        }
        return new(headers, result);
    }

    private static int Index(SortedDictionary<Group, int> groups, Group key)
    {
        if (!groups.TryGetValue(key, out int index)) groups.Add(key, index = groups.Count);
        return index;
    }

    // A record counts in its own row and in the subtotal of each outer level that has an inner one:
    // with Region and City, in "North / Oslo" and in "North / Total", unless Region leaves out its subtotal.
    private static int[] Indexes(SortedDictionary<Group, int> groups, Dictionary<int, int> depths, Group key, IReadOnlyList<CrossTabAxis> axes)
    {
        List<int> indexes = [];
        Add(key, key.Depth);
        for (int depth = key.Depth - 1; depth > 0; depth--)
            if (!axes[depth - 1].SuppressSubtotal) Add(key.Prefix(depth), depth);
        return [..indexes];

        void Add(Group group, int depth)
        {
            int index = Index(groups, group);
            indexes.Add(index);
            depths[index] = depth;
        }
    }

    private static List<(int? Index, string Label)> Labels(SortedDictionary<Group, int> groups, bool total, bool first)
    {
        var labels = groups.Select(pair => ((int?)pair.Value, pair.Key.Label)).ToList();
        if (total) labels.Insert(first ? 0 : labels.Count, (null, "Total"));
        return labels;
    }

    private sealed class Measure
    {
        private sealed record NumberRule(FormulaEngine.Rule? Decimals, FormulaEngine.Rule? Rounding, NumberDisplay Number, string? Pattern, string? Language, CurrencyDisplay? Currency);
        public CrossTabMeasure Definition { get; }
        private readonly CrossTabDefinition grid;
        private readonly Dictionary<(int? Row, int? Column), CrossTabStatistics> values = [];
        private readonly Dictionary<(int RowLevel, int ColumnLevel), (string? Format, int? RoundPlaces)> formats = [];
        private readonly Dictionary<(int RowLevel, int ColumnLevel), NumberRule> numberRules = [];
        private readonly Dictionary<((int RowLevel, int ColumnLevel) Level, decimal Raw), string?> evaluatedNumbers = [];

        private readonly (Dictionary<int, int> Rows, Dictionary<int, int> Columns) depths;

        public Measure(CrossTabDefinition grid, int index, Dictionary<int, LayoutObject>? fields,
            (Dictionary<int, int> Rows, Dictionary<int, int> Columns) depths)
        {
            this.grid = grid;
            this.depths = depths;
            Definition = grid.Measures[index];
            if (!CrossTabStatistics.Supports(Definition))
                throw new ArgumentException($"The preview does not support {Definition.Label}.");
            foreach (var cell in grid.CellLayouts)
            {
                var (style, formatIndex, roundPlaces) = grid.SummaryCell(cell, index);
                if (style?.FormatString is { Length: > 0 } format && format.IndexOfAny(['0', '#']) >= 0 &&
                    !format.Contains(ObjectFormat.CurrencySymbolStandIn))
                    formats.TryAdd((cell.RowLevel, cell.ColumnLevel), (format, roundPlaces));
                LayoutObject? placement = fields != null && formatIndex is int id ? fields.GetValueOrDefault(id) : null;
                if ((placement?.NumberDisplay ?? grid.SummaryNumber(cell, index)) is { } number)
                {
                    var decRule = placement?.AppliedFormatRules.FirstOrDefault(r => r.Property == "DecimalPlaces");
                    var rndRule = placement?.AppliedFormatRules.FirstOrDefault(r => r.Property == "Rounding");
                    var currency = number.ResolveCurrency(style);
                    if (decRule != null || rndRule != null || currency is { HasFormulas: true } || number.HasExtendedFormulas || number.NeedsStaticOverride)
                        numberRules.TryAdd((cell.RowLevel, cell.ColumnLevel), new(
                            decRule == null ? null : new FormulaEngine.Rule("DecimalPlaces", decRule.Expression, "RptStudioMatrixValue"),
                            rndRule == null ? null : new FormulaEngine.Rule("Rounding", rndRule.Expression, "RptStudioMatrixValue"),
                            number, placement?.NumberPattern ?? style?.FormatString, placement?.NumberLanguage ?? grid.NumberLanguage,
                            currency));
                }
            }
        }

        public void Add(int[] rows, int[] columns, JsonElement value)
        {
            foreach (int row in rows)
            {
                foreach (int column in columns) Include(row, column);
                if (grid.Options.RowGrandTotals) Include(row, null);
            }
            if (grid.Options.ColumnGrandTotals || Definition.ColumnPercentage)
            {
                foreach (int column in columns) Include(null, column);
                if (grid.Options.RowGrandTotals) Include(null, null);
            }

            void Include(int? y, int? x)
            {
                if (!values.TryGetValue((y, x), out var acc)) values[(y, x)] = acc = new(Definition);
                try { acc.Add(value); }
                catch (OverflowException) { throw new ArgumentException("The numeric total exceeds the supported range."); }
            }
        }

        private decimal? RawValue(int? row, int? column, out (int RowLevel, int ColumnLevel) level,
            out (string? Format, int? RoundPlaces) format, out NumberRule? rule)
        {
            level = (row is int y ? depths.Rows.GetValueOrDefault(y, grid.Rows.Count) : 0,
                column is int x ? depths.Columns.GetValueOrDefault(x, grid.Columns.Count) : 0);
            formats.TryGetValue(level, out format);
            numberRules.TryGetValue(level, out rule);
            values.TryGetValue((row, column), out var acc);
            if (acc == null && grid.HasStoredSummaries && row.HasValue && column.HasValue && !Definition.ColumnPercentage) return 0;
            decimal? value;
            try
            {
                value = acc?.Result();
                if (Definition.ColumnPercentage)
                    return CrossTabStatistics.Percentage(value, values.GetValueOrDefault((null, column))?.Result());
            }
            catch (OverflowException) { throw new ArgumentException("The cross-tab summary exceeds the supported numeric range."); }
            if (value == null && (acc != null || (row.HasValue && column.HasValue))
                && (Definition.Function == "DistinctCount" || ((format.Format != null || rule != null) && Definition.Function is "Sum" or "Count")))
                value = 0;
            return value;
        }

        public void EvaluateDecimals(List<(int? Index, string Label)> ys, List<(int? Index, string Label)> xs,
            ReportLayout layout, PrintClock printClock, JsonElement boundaryRow,
            Dictionary<string, JsonElement>? explicitParameters, IReadOnlyDictionary<string, JsonElement>? savedParameters)
        {
            if (numberRules.Count == 0) return;
            var pending = new Dictionary<(int RowLevel, int ColumnLevel), List<decimal>>();
            var seen = new HashSet<((int RowLevel, int ColumnLevel), decimal)>();
            foreach (var row in ys)
            foreach (var column in xs)
            {
                if (RawValue(row.Index, column.Index, out var level, out _, out var rule) is not decimal raw || rule == null) continue;
                if (!seen.Add((level, raw))) continue;
                if (!pending.TryGetValue(level, out var list)) pending[level] = list = [];
                list.Add(raw);
            }
            if (pending.Count == 0) return;
            var declaredParameters = layout.Parameters.Select(p => p.Name).ToArray();
            var baseInput = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            if (savedParameters != null)
                foreach (var (name, value) in savedParameters)
                    baseInput[name] = value;
            if (boundaryRow.ValueKind == JsonValueKind.Object)
                foreach (var property in boundaryRow.EnumerateObject())
                    baseInput[property.Name] = property.Value;
            if (explicitParameters != null)
                foreach (var (name, value) in explicitParameters)
                    baseInput[name] = value;
            foreach (var (level, rawValues) in pending)
            {
                var rule = numberRules[level];
                var activeRules = new List<FormulaEngine.Rule>(2);
                if (rule.Decimals != null) activeRules.Add(rule.Decimals);
                if (rule.Rounding != null) activeRules.Add(rule.Rounding);
                if (rule.Currency?.SymbolFormula is { } symbolFormula)
                    activeRules.Add(new("CurrencySymbol", symbolFormula, "RptStudioMatrixValue"));
                if (rule.Currency?.SymbolTypeFormula is { } typeFormula)
                    activeRules.Add(new("CurrencySymbolType", typeFormula, "RptStudioMatrixValue"));
                if (rule.Currency?.SymbolPositionFormula is { } posFormula)
                    activeRules.Add(new("CurrencyPosition", posFormula, "RptStudioMatrixValue"));
                foreach (var ext in rule.Number.ExtendedFormulas)
                    activeRules.Add(new(ext.Property, ext.Formula, "RptStudioMatrixValue"));
                // Only the selected measure and intersections with values need their format prompts.
                NativeParameterPrompt.RequireAnswers(layout, baseInput.Keys, activeRules.Select(r => r.Formula));
                foreach (var (value, rowResult) in EvaluateCells(rawValues, activeRules))
                {
                    var overrides = new NumberFormatOverrides();
                    bool invalid = false;
                    if (rowResult.TryGetValue("CurrencySymbol", out var symAnswer))
                    {
                        if (symAnswer.Error != null) invalid = true;
                        else if (!symAnswer.Default)
                        {
                            try { overrides.CurrencySymbol = FormatResult.CurrencySymbol(symAnswer.Value); }
                            catch (ArgumentException) { invalid = true; }
                        }
                    }
                    if (!invalid && rowResult.TryGetValue("CurrencySymbolType", out var typeAnswer))
                    {
                        if (typeAnswer.Error != null) invalid = true;
                        else if (!typeAnswer.Default && typeAnswer.Value.ValueKind != JsonValueKind.Null)
                        {
                            if (FormatResult.CurrencySymbolType(typeAnswer.Value) is { } t) overrides.CurrencySymbolType = t;
                            else invalid = true;
                        }
                    }
                    if (!invalid && rowResult.TryGetValue("CurrencyPosition", out var posAnswer))
                    {
                        if (posAnswer.Error != null) invalid = true;
                        else if (!posAnswer.Default && posAnswer.Value.ValueKind != JsonValueKind.Null)
                        {
                            if (FormatResult.CurrencyPosition(posAnswer.Value) is { } p) overrides.CurrencyPosition = p;
                            else invalid = true;
                        }
                    }
                    if (!invalid && rule.Decimals != null)
                    {
                        var answer = rowResult["DecimalPlaces"];
                        if (answer.Error != null) invalid = true;
                        else if (!answer.Default)
                        {
                            if (FormatResult.DecimalPlaces(answer.Value) is { } d) overrides.Decimals = d;
                            else invalid = true;
                        }
                    }
                    if (!invalid && rule.Rounding != null)
                    {
                        var answer = rowResult["Rounding"];
                        if (answer.Error != null) invalid = true;
                        else if (!answer.Default)
                        {
                            if (FormatResult.RoundingPlaces(answer.Value) is { } r) overrides.RoundPlaces = r;
                            else invalid = true;
                        }
                    }
                    foreach (var ext in rule.Number.ExtendedFormulas)
                    {
                        if (invalid || !rowResult.TryGetValue(ext.Property, out var extAnswer)) continue;
                        if (extAnswer.Error != null) { invalid = true; continue; }
                        if (extAnswer.Default || extAnswer.Value.ValueKind == JsonValueKind.Null) continue;
                        try
                        {
                            switch (ext.Property)
                            {
                                case "Zero": overrides.SuppressZero = FormatResult.BooleanOrNull(extAnswer.Value, ext.Label); break;
                                case "Negative":
                                    if (FormatResult.NegativeFormat(extAnswer.Value) is { } n) overrides.Negative = n;
                                    else invalid = true;
                                    break;
                                case "Thousands": overrides.Thousands = FormatResult.BooleanOrNull(extAnswer.Value, ext.Label); break;
                                case "LeadingZero": overrides.LeadingZero = FormatResult.BooleanOrNull(extAnswer.Value, ext.Label); break;
                                case "ThousandsSymbol": overrides.ThousandsSymbol = FormatResult.StringOrNull(extAnswer.Value, ext.Label); break;
                                case "DecimalSymbol": overrides.DecimalSymbol = FormatResult.StringOrNull(extAnswer.Value, ext.Label); break;
                                case "DisplayReverseSign": overrides.ReverseSign = FormatResult.BooleanOrNull(extAnswer.Value, ext.Label); break;
                                case "OneCurrencySymbolPerPage": _ = FormatResult.BooleanOrNull(extAnswer.Value, ext.Label); break;
                            }
                        }
                        catch (ArgumentException) { invalid = true; }
                    }
                    // Crystal leaves this intersection empty when its conditional precision, rounding, or enum is invalid.
                    evaluatedNumbers[(level, value)] = invalid ? "" :
                        overrides.HasAnyValue || rule.Currency is { HasFormulas: true } || rule.Number.HasExtendedFormulas || rule.Number.NeedsStaticOverride
                            ? rule.Number.Format(value, overrides, rule.Pattern, rule.Language, rule.Currency) : null;
                }
            }

            IEnumerable<(decimal Value, Dictionary<string, FormulaEngine.Answer> Answers)> EvaluateCells(
                List<decimal> values, List<FormulaEngine.Rule> rules)
            {
                if (rules.Count == 0)
                {
                    var empty = new Dictionary<string, FormulaEngine.Answer>();
                    foreach (var value in values) yield return (value, empty);
                    yield break;
                }

                JsonElement Input(decimal value)
                {
                    baseInput["RptStudioMatrixValue"] = JsonSerializer.SerializeToElement(value);
                    var serialized = JsonSerializer.SerializeToElement(baseInput);
                    return layout.Inputs?.Bind(serialized) ?? serialized;
                }

                // Each cell reads the same boundary row and its own aggregate. Size the window
                // before copying a wide row and shrink it if formulas or results hit a limit.
                var first = Input(values[0]);
                int window = values.Count == 1 ? 1 :
                    Math.Clamp(FormulaEngine.MaxRequestBytes / JsonSerializer.SerializeToUtf8Bytes(first).Length, 1, 64);
                for (int start = 0; start < values.Count;)
                {
                    int count = Math.Min(window, values.Count - start);
                    var inputs = new JsonElement[count];
                    for (int i = 0; i < count; i++)
                        inputs[i] = start + i == 0 ? first : Input(values[start + i]);
                    Dictionary<string, FormulaEngine.Answer>[] results;
                    try
                    {
                        results = FormulaEngine.EvaluateRows(inputs, layout.Formulas, rules, printClock, false,
                            declaredParameters, layout.Functions, selections: layout.Selections, inputs: layout.Inputs);
                    }
                    catch (Exception ex) when (count > 1 && FormulaEngine.ReachedLimit(ex))
                    {
                        window = count / 2;
                        continue;
                    }
                    for (int i = 0; i < count; i++) yield return (values[start + i], results[i]);
                    start += count;
                }
            }
        }

        public string Format(int? row, int? column, CultureInfo culture)
        {
            decimal? value = RawValue(row, column, out var level, out var format, out var rule);
            if (!value.HasValue) return "";
            if (rule != null && evaluatedNumbers.TryGetValue((level, value.Value), out var text) && text != null)
                return text;
            if (format.RoundPlaces is { } places) value = CrossTabDefinition.RoundSummary(value.Value, places);
            return value.Value.ToString(format.Format ?? "G29", culture);
        }
    }

    private readonly record struct Quarter(int Year, int Number)
    {
        public override string ToString() => FormattableString.Invariant($"{Number}/{Year:0000}");
    }

    // Keep typed group values: numeric 2 sorts before 10 and text "2" is a distinct group.
    // A group with fewer values than the axis has fields is the subtotal of those outer values.
    private sealed class Group(object?[] parts, int fields) : IComparable<Group>
    {
        private readonly object?[] values = parts;
        public int Depth => values.Length;
        public Group Prefix(int depth) => new(values[..depth], fields);
        public string Label => string.Join(" / ", values.Select(v =>
            v is DateOnly day ? MachineFormats.Current.ShortDate(day.ToDateTime(TimeOnly.MinValue)) : Convert.ToString(v, CultureInfo.InvariantCulture))
            .Concat(values.Length < fields ? ["Total"] : []));

        // A subtotal follows the groups it adds up, as Crystal prints it below and to the right,
        // or precedes them when the grid prints its totals first.
        public int CompareTo(Group? other) => Compare(other, false);

        public int Compare(Group? other, bool subtotalFirst)
        {
            if (other == null) return 1;
            for (int i = 0; i < Math.Min(values.Length, other.values.Length); i++)
            {
                var a = values[i];
                var b = other.values[i];
                int result = (a, b) switch
                {
                    (decimal x, decimal y) => x.CompareTo(y),
                    (DateOnly x, DateOnly y) => x.CompareTo(y),
                    (Quarter x, Quarter y) => (x.Year, x.Number).CompareTo((y.Year, y.Number)),
                    (string x, string y) => StringComparer.Ordinal.Compare(x, y),
                    (bool x, bool y) => x.CompareTo(y),
                    _ => Convert.GetTypeCode(a).CompareTo(Convert.GetTypeCode(b))
                };
                if (result != 0) return result;
            }
            return subtotalFirst ? values.Length.CompareTo(other.values.Length) : other.values.Length.CompareTo(values.Length);
        }
    }

    private static Group Axis(JsonElement row, IReadOnlyList<CrossTabAxis> axes)
    {
        var values = new object?[axes.Count];
        for (int i = 0; i < axes.Count; i++)
        {
            var axis = axes[i];
            var cell = Field(row, axis.Field);
            if (cell.ValueKind == JsonValueKind.Null) continue;
            if (axis.IsDate && cell.ValueKind == JsonValueKind.String && TryDay(cell, out var date))
            {
                values[i] = date;
                continue;
            }
            if (axis.Period is "Annually" or "Quarterly")
            {
                if (cell.ValueKind != JsonValueKind.String || !cell.TryGetDateTime(out var stamp))
                    throw new ArgumentException($"{axis.Period} groups require ISO dates or timestamps.");
                values[i] = axis.Period == "Annually" ? stamp.Year.ToString("0000", CultureInfo.InvariantCulture)
                    : new Quarter(stamp.Year, (stamp.Month - 1) / 3 + 1);
                continue;
            }
            if (axis.Period == "Monthly")
            {
                string? text = cell.ValueKind == JsonValueKind.String ? cell.GetString() : null;
                if (text == null || !DateOnly.TryParseExact(text[..Math.Min(10, text.Length)],
                    new[] { "yyyy-MM-dd", "yyyy-MM" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    throw new ArgumentException("Monthly groups require ISO dates (YYYY-MM-DD) or months (YYYY-MM).");
                values[i] = day.ToString("yyyy-MM", CultureInfo.InvariantCulture);
                continue;
            }
            values[i] = cell.ValueKind switch
            {
                JsonValueKind.String => cell.GetString(),
                JsonValueKind.Number when cell.TryGetDecimal(out decimal n) => n,
                JsonValueKind.True or JsonValueKind.False => cell.GetBoolean(),
                _ => throw new ArgumentException("Group fields must contain text, numbers, booleans or null.")
            };
        }
        return new(values, values.Length);
    }

    private static bool TryDay(JsonElement cell, out DateOnly day)
    {
        // Database values are ISO dates. An evaluated formula can supply
        // the same day as an invariant short date.
        if (cell.TryGetDateTime(out var date) && date.TimeOfDay == TimeSpan.Zero)
        {
            day = DateOnly.FromDateTime(date);
            return true;
        }
        return DateOnly.TryParseExact(cell.GetString(), "M/d/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
    }

    private static JsonElement Field(JsonElement row, string field)
    {
        if (row.TryGetProperty(field, out var exact)) return exact;
        string shortName = field[(field.LastIndexOf('.') + 1)..];
        if (shortName != field && row.TryGetProperty(shortName, out var shortValue)) return shortValue;
        throw new ArgumentException($"Preview data is missing the field '{field}'.");
    }
}
