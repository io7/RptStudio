using System.Data;
using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class PrintRecordFormulas
{
    private static IEnumerable<string> Fields(CrossTabObject grid) =>
        grid.RowGroupFields.Concat(grid.ColumnGroupFields).Concat(grid.Cells.Select(c => c.FieldName)).Where(f => f.StartsWith('@'));

    internal static bool HasFormulas(ReportDefinition report) =>
        report.Groups.Any(g => g.FieldName.StartsWith('@')) ||
        report.Sections.SelectMany(s => s.Objects).Any(o => o is CrossTabObject grid && Fields(grid).Any()
            || o is SubreportObject { Report: { } child } && HasFormulas(child));

    /// <summary>Adds the values of the formulas that a cross-tab or a top N of a subreport reads, for which a parameter has its value only
    /// when the subreport opens: the first table has the supplied records, the second has the same ones for this place.</summary>
    internal delegate DataTable Opening(DataTable source, DataTable opened, IReadOnlyDictionary<string, object?> answers);

    /// <summary>Each step sees the values of the steps before it.</summary>
    internal static void AddOpening(Dictionary<ReportDefinition, Opening> openings, ReportDefinition definition, Opening next) =>
        openings[definition] = openings.GetValueOrDefault(definition) is { } first ? (source, opened, answers) => next(source, first(source, opened, answers), answers) : next;

    internal static Dictionary<FieldObject, string> Apply(ReportDefinition report, ReportLayout layout, RuntimeOverrides data,
        IReadOnlyDictionary<DataRow, JsonElement> originals, PrintClock printClock, Dictionary<ReportDefinition, PrintScripts.RecordFormulaNames>? scripts = null, Dictionary<FieldObject, string>? civilText = null,
        IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading = null, Dictionary<ReportDefinition, Opening>? openings = null)
    {
        long remaining = PrintData.AvailableCells(data);
        var errors = new Dictionary<FieldObject, string>();
        civilText ??= [];
        foreach (var (definition, scope) in PrintData.Scopes(report, layout, data))
        {
            string prefix = SubreportMessages.Prefix(report, definition);
            var asked = reading?.GetValueOrDefault(scope.Layout)?.Source ?? scope.Layout;
            var answers = definition == report ? data.Parameters : SubreportAnswers.Typed(definition, asked, SubreportAnswers.Known(report, definition, asked, data.Parameters).Where(a => a.Value != null).ToDictionary(StringComparer.OrdinalIgnoreCase));
            SubreportMessages.Run(prefix, () => Bind(definition, ReadTimeFormulas.ForRecords(report, definition, scope.Layout, reading), scope.Tables, originals, printClock, Reserve,
                scripts?.GetValueOrDefault(definition) ?? new(), answers, errors, civilText, definition == report || PrintScripts.Opens(report, definition), reading?.GetValueOrDefault(scope.Layout),
                ReadTimeFormulas.ReadsPerChildInvocation(report, definition) ? reading?.GetValueOrDefault(scope.Layout)?.Columns : null, Unanswered(definition),
                openings == null ? null : open => AddOpening(openings, definition, (source, opened, own) =>
                    open(source, opened, SubreportAnswers.Typed(definition, asked, own))), prefix));
        }
        return errors;

        // The parameters of a subreport that a link or the data gives a value of its own, or that have no answer in the main report.
        HashSet<string> Unanswered(ReportDefinition definition) => definition == report ? [] : definition.Fields.OfType<ParameterField>().Select(p => p.Name.TrimStart('?'))
            .Except(report.Fields.OfType<ParameterField>().Select(p => p.Name.TrimStart('?')), StringComparer.OrdinalIgnoreCase)
            .Concat(PrintData.Descendants(report).Where(s => s.Report == definition).SelectMany(s => s.Links.Keys.Concat(s.ParameterValueOverrides.Keys)))
            .Select(name => "?" + name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        void Reserve(long cells)
        {
            remaining -= cells;
            if (remaining < 0) throw new ArgumentException("Choose fewer rows or calculated fields. Print preview can contain up to two million cells.");
        }
    }

    private static void Bind(ReportDefinition report, ReportLayout layout, HashSet<DataTable> tables,
        IReadOnlyDictionary<DataRow, JsonElement> originals, PrintClock printClock, Action<long> reserve, PrintScripts.RecordFormulaNames names,
        IReadOnlyDictionary<string, object?> parameters, Dictionary<FieldObject, string> errors, Dictionary<FieldObject, string> civilText,
        bool opens, ReadTimeFormulas? reading, IReadOnlyDictionary<string, string>? readColumns, HashSet<string> unanswered, Action<Opening>? opening, string subreport)
    {
        var scripts = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var helpers = report.Fields.OfType<FormulaField>().Where(f => (scripts.Contains(f.Name) || names.Divided.Contains(f.Name)) && !layout.Formulas.ContainsKey(f.Name)).ToArray();
        // The report engine applies this selection. It is a formula only while its divisions are checked.
        var dividedSelection = helpers.FirstOrDefault(f => f.Name.StartsWith(ReportEngineFormulas.DividedSelection, StringComparison.Ordinal));
        if (dividedSelection != null) report.Fields.Remove(dividedSelection);
        var selectionField = helpers.Select(f => "@" + f.Name)
            .FirstOrDefault(field => report.RecordSelectionFormula?.EndsWith("{" + field + "}", StringComparison.Ordinal) == true);
        // An error in an on-demand subreport waits until someone opens it, as in a linked one.
        bool linkedSelection = selectionField != null && (!opens || report.RecordSelectionFormula != "{" + selectionField + "}");
        if (helpers.Length > 0)
        {
            var formulas = new Dictionary<string, ReportFormula>(layout.Formulas, StringComparer.OrdinalIgnoreCase);
            foreach (var helper in helpers) formulas.Add(helper.Name, new(helper.FormulaText));
            layout = layout with { Formulas = formulas };
        }
        // A report header can still print its formulas when the supplied tables have no records.
        if (!tables.Any(table => table.Rows.Count > 0))
        {
            // A division among constants fails without a record too.
            scripts.UnionWith(names.Divided.Where(name => layout.Formulas.TryGetValue(name, out var formula) && PrintScripts.RecordIndependent(formula, layout)));
            PrintScripts.FoldConstants(report, layout, scripts, printClock, parameters, civilText, errors: errors, subreport: subreport);
            // No row supplied a Boolean column for the selection. Its helper still has
            // the original date literals, which the report engine cannot compile.
            foreach (var helper in helpers)
                helper.FormulaText = PrintTimeFunctions.WithDates(helper.FormulaText);
            // The report engine compiles each formula, also for no record, and one that it cannot compile stops a subreport.
            var unknown = report.Fields.OfType<FormulaField>().Where(f => scripts.Contains(f.Name) && !ReportEngineFormulas.Compiles(new(f.FormulaText, f.Syntax == FormulaSyntax.Basic))).ToArray();
            foreach (var formula in unknown.Intersect(helpers)) (formula.FormulaText, formula.Syntax) = ("True", FormulaSyntax.Crystal);
            var others = unknown.Where(f => layout.Formulas.ContainsKey(f.Name)).ToArray();
            var values = PrintScripts.WithoutRecord(others, layout, DatabaseInputs(layout, others.Select(f => "@" + f.Name).ToArray()).Select(i => i.Field), printClock, parameters);
            foreach (var formula in others)
                (formula.FormulaText, formula.Syntax) = (PrintEngineCalls.Write(layout.Formulas[formula.Name], formula.ResultType, layout, report.ConvertOtherNulls)
                    ?? values.GetValueOrDefault(formula.Name, "Switch(False, 0, False, Null)"), FormulaSyntax.Crystal);
            return;
        }
        // The saved clock and selection text still print in a heading when selection removes every row.
        if (scripts.Count > 0)
        {
            // A record can bring its own answer to a parameter, and the selection reads that one.
            var compared = names.Compared.Where(name => "@" + name != selectionField).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var answered = tables.SelectMany(t => t.Columns.Cast<DataColumn>()).Select(c => c.ColumnName).Where(name => name.StartsWith('?')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Details and the groups print once without a record, and their formulas are blank there.
            bool Prints(Section section) => section.Type is not (SectionType.Details or SectionType.GroupHeader or SectionType.GroupFooter);
            var withRecords = report.Sections.Where(s => !Prints(s)).SelectMany(s => s.Objects).OfType<FieldObject>().Where(o => o.FieldName.StartsWith('@')).Select(o => o.FieldName[1..])
                .Concat(PrintDivisions.InText(report, layout).Where(p => !Prints(p.Section)).Select(p => p.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var headings = scripts.Where(name => "@" + name != selectionField && !withRecords.Contains(name) && layout.Formulas.TryGetValue(name, out var formula) && PrintScripts.IsHeading(formula, layout, answered))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            PrintScripts.FoldConstants(report, layout, scripts, printClock, parameters, civilText, independentOnly: true, compared: compared, headings: headings);
        }
        var grids = report.Sections.SelectMany(s => s.Objects).OfType<CrossTabObject>().ToArray();
        // In a subreport with a parameter, the column of a formula that is calculated while the records are read is empty
        // until the subreport prints.
        bool IsRead(string field) => readColumns?.ContainsKey(field) == true;
        if (grids.SelectMany(Fields).Any(IsRead)) ReadFrom(readColumns!);
        var gridKeys = grids.SelectMany(Fields).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groupKeys = report.Groups.Select(g => g.FieldName).Where(f => f.StartsWith('@') && !IsRead(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groups = groupKeys.Count > 0 && !report.ConvertDatabaseNulls && tables.Any(t => t.Rows.Count > 0)
            ? report.Fields.OfType<FormulaField>().Where(f => groupKeys.Contains("@" + f.Name) &&
                // A Basic formula has the value in the report engine too, which needs no column more.
                layout.Formulas.TryGetValue(f.Name, out var source) && !source.Basic && CrystalExpressions.IsNumericRecordGroup(f) &&
                // The columns of a subreport with a parameter have their values when it opens. The group reads them then.
                reading?.WaitsForOpening(layout.Formulas[f.Name], layout) != true).ToArray() : [];
        var computed = report.Fields.OfType<FormulaField>().Where(f => scripts.Contains(f.Name)).Concat(groups).Distinct().ToArray();
        // Only a failed division in these matters here.
        var divided = names.Divided.Select(name => "@" + name).Except(gridKeys.Concat(computed.Select(f => "@" + f.Name)), StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fields = gridKeys.Concat(computed.Select(f => "@" + f.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (fields.Length + divided.Count == 0) return;

        var sourceColumns = tables.ToDictionary(t => t, t => t.Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToArray());
        var used = report.Fields.Select(f => f.Name.TrimStart('@', '?', '#')).Concat(sourceColumns.Values.SelectMany(names => names))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fallbackFlags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var placed = report.Sections.SelectMany(s => s.Objects).OfType<FieldObject>().ToLookup(o => o.FieldName, StringComparer.OrdinalIgnoreCase);
        var inText = PrintDivisions.InText(report, layout).ToLookup(p => "@" + p.Name, StringComparer.OrdinalIgnoreCase);
        var chartInputs = layout.Sections.SelectMany(s => s.Objects).SelectMany(o => o.Chart?.FormulaInputs ?? []);
        var selectedFields = gridKeys.Concat(groupKeys).Concat(report.SortFields.Select(sort => sort.FieldName)).Concat(chartInputs)
            .Concat(FormulaStatistics(layout))
            .Concat(placed.SelectMany(group => group).Where(site => site.SummaryFunction != null).Select(site => site.FieldName))
            .Concat(PrintScripts.InText(report, layout).Where(f => f.Total).Select(f => f.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The summary that ranks a group reads every record too. Its helper has the values of a formula of the report.
        var ranking = PrintTopN.Helpers(report);
        selectedFields.UnionWith(ranking.Keys);
        HashSet<string>? formulaAggregates = null;
        var errorColumns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long rowCount = tables.Sum(t => (long)t.Rows.Count);
        int next = 0;
        foreach (string field in fields)
        {
            var formula = report.Fields.OfType<FormulaField>().FirstOrDefault(f => f.Name.TrimStart('@').Equals(field[1..], StringComparison.OrdinalIgnoreCase));
            // A report at the limit of cells prints with the report engine, so these must not stop it.
            columns.Add(field, AddColumn(formula?.ResultType ?? "String", DBNull.Value, counted: !names.Added.Contains(field[1..])));
        }
        // A crosstab key shares the design grid's strict inputs and column lookup. Its
        // internal sort formula can read the same field, so project the two input sets separately.
        var late = gridKeys.Concat(ranking.Keys).Where(Waits).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var recordFields = fields.Where(f => !gridKeys.Contains(f)).Concat(divided).ToArray();
        var databaseInputs = DatabaseInputs(layout, recordFields);
        if (late.Count > 0) opening!(Open);
        bool Waits(string field) => opening != null && layout.Formulas.TryGetValue(field[1..], out var formula) &&
            (reading?.WaitsForOpening(formula, layout) == true || unanswered.Count > 0 && PrintGroupSelection.Dependencies(formula, layout.Formulas, layout.Functions)
                .Any(check => check.References.Any(r => unanswered.Contains(r.Name))));
        bool UsedForEverySelectedRow(string field)
        {
            if (selectedFields.Contains(field)) return true;
            formulaAggregates ??= SummaryInputs(layout, placed.Select(g => g.Key).Concat(inText.Select(g => g.Key)).Concat(selectedFields));
            return formulaAggregates.Contains(field);
        }
        foreach (var (table, sources) in sourceColumns)
        {
            void OnFieldError(int index, string field, FormulaEngine.Answer answer)
            {
                if (!answer.NativeError && divided.Contains(field)) return;
                if (field == "@" + dividedSelection?.Name) throw new ArgumentException($"Record selection on row {index + 1}: {answer.Error}");
                if (field == selectionField)
                {
                    string diagnostic = $"Record selection on row {index + 1}: {answer.Error}";
                    // The report engine printed a selection that is here for its comparisons only, and can still take what this one does not.
                    bool compared = selectionField == "@" + names.ComparedSelection;
                    if (!linkedSelection && (answer.NativeError || !compared)) throw new ArgumentException(diagnostic);
                    if (answer.NativeError)
                    {
                        // Keep the row eligible for the actual parent link. Only an invocation
                        // selecting this record reports the diagnostic.
                        table.Rows[index].RowError = diagnostic;
                        table.Rows[index][columns[field]] = true;
                        return;
                    }
                    // Let the renderer evaluate unsupported expressions after binding the parent.
                }
                if (gridKeys.Contains(field) && !answer.NativeError)
                {
                    // Defer non-native cross-tab input errors (such as omitted sparse fields) until
                    // record selection and parent links identify the rows the cross-tab actually reads.
                    string message = $"{field}: {answer.Error}";
                    if (string.IsNullOrWhiteSpace(report.RecordSelectionFormula)) throw new ArgumentException(message);
                    if (!table.Rows[index].HasErrors) table.Rows[index].RowError = message;
                    return;
                }
                if (answer.NativeError)
                {
                    // The same formula may appear in Details or just a header. Carry the
                    // diagnostic with the record until its actual placement has been paginated.
                    string message = $"{subreport}{ranking.GetValueOrDefault(field, field)} on row {index + 1}: {answer.Error}";
                    if (UsedForEverySelectedRow(field))
                    {
                        // Group keys, sorts and summaries read every selected record before formatting.
                        if (!table.Rows[index].HasErrors) table.Rows[index].RowError = message;
                        return;
                    }
                    if (!placed.Contains(field) && !inText.Contains(field)) return;
                    if (!errorColumns.TryGetValue(field, out var column))
                    {
                        errorColumns.Add(field, column = AddColumn("String", DBNull.Value));
                        foreach (var site in placed[field]) errors.Add(site, $"Fields!{column}.Value");
                        // A text object shows more than this formula, so a hidden field beside it carries the message.
                        foreach (var (section, _, bounds) in inText[field].DistinctBy(p => p.Section))
                        {
                            var marker = new FieldObject { Name = column, FieldName = column, Bounds = new(bounds.Left, bounds.Top, 1, 1), SuppressOverride = true };
                            section.Objects.Add(marker);
                            errors.Add(marker, $"Fields!{column}.Value");
                        }
                    }
                    table.Rows[index][column] = message;
                    return;
                }
                if (!fallbackFlags.TryGetValue(field, out var flag))
                {
                    flag = AddColumn("Boolean", false);
                    fallbackFlags.Add(field, flag);
                }
                table.Rows[index][flag] = true;
            }
            void Project(IReadOnlyList<string> requested, (string Field, string? Alias)[] inputs)
            {
                if (requested.Count == 0) return;
                var rows = table.Rows.Cast<DataRow>();
                var values = RecordFormulas.Project(rows.Select(row => Inputs(row, row, sources, inputs, [], parameters)), layout, requested, printClock, OnFieldError, typedDates: true);
                foreach (var (row, record) in rows.Zip(values)) Store(row, record, requested);
            }
            Project(gridKeys.Except(late, StringComparer.OrdinalIgnoreCase).ToArray(), []);
            Project(recordFields.Except(late, StringComparer.OrdinalIgnoreCase).ToArray(), databaseInputs);
        }

        // Pair results with the row that supplied the inputs, including sparse overrides.
        JsonElement Inputs(DataRow row, DataRow origin, IEnumerable<string> sources, (string Field, string? Alias)[] inputs, IEnumerable<string> read,
            IReadOnlyDictionary<string, object?> answers)
        {
            var supplied = originals.TryGetValue(origin, out var sparse) ? sparse.EnumerateObject().Select(f => f.Name) : sources;
            var values = supplied.Union(read, StringComparer.OrdinalIgnoreCase).ToDictionary(name => name, name => row.IsNull(name) ? null : row[name], StringComparer.OrdinalIgnoreCase);
            // A missing declared database field is SQL NULL. An omitted @formula override must
            // still be evaluated, and qualified and unique short column names denote the same input.
            foreach (var (field, alias) in inputs)
                if (!values.ContainsKey(field)) values.Add(field, alias == null ? null : values.GetValueOrDefault(alias));
            foreach (var parameter in answers) values.TryAdd("?" + parameter.Key.TrimStart('?'), parameter.Value);
            return JsonSerializer.SerializeToElement(values);
        }

        void Store(DataRow row, JsonElement record, IEnumerable<string> requested)
        {
            foreach (string field in requested.Where(columns.ContainsKey))
            {
                var value = record.GetProperty(field);
                if (value.ValueKind != JsonValueKind.Null) row[columns[field]] = value.ValueKind switch {
                    // The name of a group shows every decimal of its value. The report engine gives a comparison 2, not 2.0.
                    JsonValueKind.Number when value.TryGetDecimal(out var number) =>
                        names.Compared.Contains(field[1..]) && number == decimal.Truncate(number) ? decimal.Truncate(number) : number,
                    JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
                    // The data can give the value of a formula itself, and that of a time has no date or another one.
                    JsonValueKind.String when layout.Formulas.GetValueOrDefault(field.TrimStart('@'))?.ResultKind == TimeValues.Kind && row.Table.Columns[columns[field]]!.DataType == typeof(DateTime) &&
                        TimeValues.TryRead(value, out var time) => TimeValues.OnDay(time),
                    JsonValueKind.String => value.GetString()!,
                    // The text of a time has no date, and a column of dates would read it as a time of today.
                    JsonValueKind.Object when value.TryGetProperty("iso", out var iso) => row.Table.Columns[columns[field]]!.DataType == typeof(DateTime) &&
                        iso.TryGetDateTime(out var moment) ? moment : value.GetProperty("display").GetString()!,
                    _ => throw new ArgumentException($"Report formula '{field}' must return a scalar value.") };
            }
        }

        DataTable Open(DataTable source, DataTable opened, IReadOnlyDictionary<string, object?> answers)
        {
            var table = ReferenceEquals(source, opened) ? source.Copy() : opened;
            // The records can be a copy with more column names. The read pass has filled its columns for this place.
            var origin = tables.Contains(source) || tables.Count > 1 ? source : tables.Single();
            var sources = sourceColumns.GetValueOrDefault(origin) ?? source.Columns.Cast<DataColumn>().Select(c => c.ColumnName).Except(columns.Values).ToArray();
            var read = readColumns?.Values ?? [];
            Project(gridKeys.Where(late.Contains).ToArray(), []);
            Project(ranking.Keys.Where(late.Contains).ToArray(), databaseInputs);
            return table;

            void Project(string[] requested, (string Field, string? Alias)[] inputs)
            {
                if (requested.Length == 0) return;
                var values = RecordFormulas.Project(table.Rows.Cast<DataRow>().Select((row, i) => Inputs(row, origin.Rows[i], sources, inputs, read, answers)), layout, requested, printClock, (index, field, answer) =>
                {
                    // Only a record that this place selects reports it.
                    if (!table.Rows[index].HasErrors) table.Rows[index].RowError = $"{ranking.GetValueOrDefault(field, field)} on row {index + 1}: {answer.Error}";
                }, typedDates: true);
                foreach (var (row, record) in table.Rows.Cast<DataRow>().Zip(values)) Store(row, record, requested);
            }
        }

        string? recordColumn = null;
        var empty = PrintScripts.WithoutRecord(computed.Where(f => names.Compared.Contains(f.Name) && !groupKeys.Contains("@" + f.Name) && "@" + f.Name != selectionField &&
            layout.Formulas.ContainsKey(f.Name)).ToArray(), layout, databaseInputs.Select(i => i.Field), printClock, parameters);
        foreach (var formula in computed)
        {
            string field = "@" + formula.Name;
            string value = "{" + columns[field] + "}";
            // A group is read after record selection, including a child's per-placement links.
            // On an unevaluable row let the renderer read the original expression at that point.
            if (fallbackFlags.TryGetValue(field, out var flag))
            {
                // A Basic formula that got too long for the renderer has its author's text here.
                string fallback = formula.FormulaText == BasicFormulas.NoValue && layout.Formulas.TryGetValue(formula.Name, out var own) ? own.Text : formula.FormulaText;
                if (formula.DefaultValuesForNulls && !report.ConvertDatabaseNulls) fallback = ReportEngineFormulas.WithZeros(fallback, formula.Syntax == FormulaSyntax.Basic, layout.Inputs);
                if (formula.Syntax == FormulaSyntax.Basic || fallback.Contains(';'))
                {
                    // The renderer can still interpret functions the row interpreter does
                    // not implement. Keep the original statements in their own formula.
                    string name = "RptStudioOriginal" + formula.Name;
                    while (!used.Add(name)) name += "_";
                    report.Fields.Add(new FormulaField { Name = name, FormulaText = fallback, Syntax = formula.Syntax,
                        ResultType = formula.ResultType, DateOnly = formula.DateOnly, DefaultValuesForNulls = formula.DefaultValuesForNulls });
                    fallback = "{@" + name + "}";
                }
                value = $"If Not {{{flag}}} Then {value} Else\n{fallback}";
            }
            if (empty.TryGetValue(formula.Name, out string? literal))
            {
                recordColumn ??= AddColumn("Boolean", true, counted: false);
                value = $"If IsNull({{{recordColumn}}}) Then {literal} Else {value}";
            }
            // The report engine had these itself.
            formula.FormulaText = names.Added.Contains(formula.Name) ? PrintEngineCalls.KeepBreaks(value, formula.FormulaText) : value;
            formula.Syntax = FormulaSyntax.Crystal;
            if (field == selectionField && !fallbackFlags.ContainsKey(field))
                report.RecordSelectionFormula = report.RecordSelectionFormula!.Replace("{" + field + "}", $"({{{columns[field]}}} = True)", StringComparison.Ordinal);
        }
        ReadFrom(columns);

        void ReadFrom(IReadOnlyDictionary<string, string> source)
        {
            string Column(string field) => source.GetValueOrDefault(field, field);
            foreach (var grid in grids)
            {
                for (int i = 0; i < grid.RowGroupFields.Count; i++) grid.RowGroupFields[i] = Column(grid.RowGroupFields[i]);
                for (int i = 0; i < grid.ColumnGroupFields.Count; i++) grid.ColumnGroupFields[i] = Column(grid.ColumnGroupFields[i]);
                for (int i = 0; i < grid.Cells.Count; i++)
                    if (source.TryGetValue(grid.Cells[i].FieldName, out var name)) grid.Cells[i] = grid.Cells[i] with { FieldName = name };
            }
        }

        string AddColumn(string type, object defaultValue, bool counted = true)
        {
            // A mark on the records takes a byte in each, so a report at the limit still prints.
            if (counted) reserve(rowCount);
            string name;
            do { name = "RptStudioRecordValue" + (++next).ToString(CultureInfo.InvariantCulture); } while (!used.Add(name));
            Type dataType = type switch {
                "DateTime" => typeof(DateTime), "Boolean" => typeof(bool),
                "Int16" or "Int32" or "Int64" or "Float32" or "Float64" or "Currency" or "Decimal" => typeof(decimal),
                _ => typeof(string) };
            foreach (var table in tables)
                table.Columns.Add(new DataColumn(name, dataType) { DefaultValue = defaultValue });
            report.Fields.Add(new DatabaseField { Name = name, ColumnName = name, DataType = type });
            return name;
        }
    }

    // These summary functions are assigned only when the report is converted for printing.
    private static IEnumerable<string> FormulaStatistics(ReportLayout layout) =>
        layout.Sections.SelectMany(s => s.Objects).Select(o => o.PrintedSummary?.Definition)
            .Where(s => s is { Source: ['@', ..], Problem: null, ShareOf: null }).Select(s => s!.Source!);

    /// <summary>The formulas that every selected record needs before a band prints: group and sort fields, and what a summary adds up.</summary>
    internal static IEnumerable<string> ReadForEveryRecord(ReportDefinition report, ReportLayout layout)
    {
        var objects = report.Sections.SelectMany(s => s.Objects).ToArray();
        var placed = objects.OfType<FieldObject>().ToArray();
        var direct = report.Groups.Select(g => g.FieldName).Concat(report.SortFields.Select(s => s.FieldName))
            .Concat(FormulaStatistics(layout))
            .Concat(layout.Sections.SelectMany(s => s.Objects).SelectMany(o => o.Chart?.FormulaInputs ?? []))
            .Concat(placed.Where(site => site.SummaryFunction != null).Select(site => site.FieldName))
            .Concat(PrintScripts.InText(report, layout).Where(f => f.Total).Select(f => f.Name)).Where(f => f.StartsWith('@')).ToArray();
        return direct.Concat(SummaryInputs(layout, placed.Select(site => site.FieldName).Concat(PrintDivisions.InText(report, layout).Select(p => "@" + p.Name)).Concat(direct)))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static HashSet<string> SummaryInputs(ReportLayout layout, IEnumerable<string> placed)
    {
        var names = layout.Formulas.Keys.ToArray();
        var checks = FormulaEngine.CheckFormulas(names.Select(name => layout.Formulas[name]).ToArray(), functions: layout.Functions);
        var byName = names.Zip(checks).ToDictionary(p => "@" + p.First, p => p.Second.References, StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>(placed.Where(field => field.StartsWith('@')));
        var aggregateFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var objects = layout.Sections.SelectMany(section => section.Objects).ToArray();
        var conditions = layout.Sections.SelectMany(section => section.StoredFormatRules ?? [])
            .Concat(objects.SelectMany(site => site.StoredFormatRules ?? [])).Select(rule => rule.Expression)
            .Concat(objects.Select(site => site.StoredSuppression).OfType<ReportFormula>())
            .Append(new(layout.Selections.Group))
            .Where(source => source.Text.Contains("{@", StringComparison.Ordinal)).Distinct().ToArray();
        foreach (var check in FormulaEngine.CheckFormulas(conditions, functions: layout.Functions))
            Visit(check.References);
        while (pending.TryDequeue(out var name))
            if (visited.Add(name) && byName.TryGetValue(name, out var references)) Visit(references);
        return aggregateFields;

        void Visit(IReadOnlyList<FormulaEngine.Reference> references)
        {
            foreach (var reference in references.Where(r => r.Name.StartsWith('@')))
            {
                if (reference.Summary != null) aggregateFields.Add(reference.Name);
                pending.Enqueue(reference.Name);
            }
        }
    }

    private static (string Field, string? Alias)[] DatabaseInputs(ReportLayout layout, IReadOnlyList<string> roots)
    {
        if (layout.Inputs?.Nulls?.Fields is not { } schema) return [];
        var checkedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = roots.Select(field => field[1..]).ToList();
        while (pending.Count > 0)
        {
            var formulas = pending.Where(checkedNames.Add).Where(layout.Formulas.ContainsKey).Select(n => layout.Formulas[n]).ToArray();
            if (formulas.Length == 0) break;
            pending.Clear();
            foreach (var check in FormulaEngine.CheckFormulas(formulas, functions: layout.Functions))
                foreach (var reference in check.References)
                    if (reference.Name.StartsWith('@')) pending.Add(reference.Name[1..]);
                    else if (schema.ContainsKey(reference.Name.ToLowerInvariant())) fields.Add(reference.Name);
        }
        var aliases = schema.Keys.Where(n => n.Contains('.')).ToLookup(n => n[(n.LastIndexOf('.') + 1)..], StringComparer.OrdinalIgnoreCase);
        return fields.Select(field =>
        {
            int dot = field.LastIndexOf('.');
            string shortName = field[(dot + 1)..];
            string? alias = aliases[shortName].Take(2).ToArray() is [var qualified] ? (dot >= 0 ? shortName : qualified) : null;
            return (field, alias);
        }).ToArray();
    }
}
