using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core.Legacy85;

namespace RptStudio.Core;

public sealed partial class ReportDocument
{
    // A chart over the detail records, with its group condition, its generated order
    // formula and group-name field, and a drawing template stream of its own.
    private byte[] InsertChart(ReportDefinitionPart part, ReportLayout layout, NativeSection section, NewControl request)
    {
        if (request.Binding != null || request.BindingKind != null || request.Text != null)
            throw new ArgumentException("A chart takes a type, its fields and a placement.");
        // RptStudio prints a chart over every record of the main report.
        if (request.Scope.Length > 0 || (uint)request.Section >= layout.Sections.Count ||
            layout.Sections[request.Section].Name is not ("Report header" or "Report footer"))
            throw new ArgumentException("Place a chart in the main report's report header or report footer.");
        var fields = part.DatabaseFields;
        var spec = request.Chart ?? DefaultChart(fields);
        var type = ChartTypes.Find(spec.Type) ?? throw new ArgumentException("Choose a chart type that RptStudio prints.");
        if (spec.Values is not { Count: 1 or 2 }) throw new ArgumentException("Choose one or two values for the chart.");
        if (!NativeChart.Categories(fields).Contains(spec.Category, StringComparer.Ordinal))
            throw new ArgumentException("Choose a database field of this report to group the chart on.");
        var values = new List<(string Field, string Summary, byte Operation)>();
        foreach (var value in spec.Values)
        {
            var summary = ChartTypes.Summaries.FirstOrDefault(s => s.Name == value.Summary);
            if (summary.Name == null || !NativeChart.Values(fields).Contains(value.Field, StringComparer.Ordinal))
                throw new ArgumentException("Choose a number field of this report and a summary for each chart value.");
            values.Add((value.Field, summary.Name, summary.Operation));
        }
        // Declare a field that the report does not list yet, one at a time.
        foreach (string source in values.Select(v => v.Field).Prepend(spec.Category))
            if (fields.Resolve(source).Declaration is { } pending)
            {
                var pool = NativeFieldPool.Locate(part.Payload, part.Records) ?? throw new ArgumentException("This report's field list cannot take a chart.");
                var declared = pool.Append(NativeFieldPool.Database, NativeControlWriter.DatabaseDeclaration(pending));
                return Open(WriteContents(part, ContentsCodec.Encode(declared, part.Envelope))).InsertControl(request with { Chart = spec });
            }
        var category = NativeGroupField.Database(fields.Resolve(spec.Category));
        int number = NativeChart.NextNumber(part);
        var manager = NativeFieldPool.Locate(part.Payload, part.Records);
        if (manager == null || !manager.Consistent(NativeFieldPool.Formula) || !manager.Consistent(NativeFieldPool.GroupName))
            throw new ArgumentException("This report's field list cannot take a chart.");
        int formulaSlot = manager.Count(NativeFieldPool.Formula), nameSlot = manager.Count(NativeFieldPool.GroupName);
        var captions = NativeChart.Captions(spec.Category, values.Select(v => (v.Field, v.Summary)).ToArray());
        var condition = NativeChart.Condition(category, number, nameSlot, formulaSlot);
        var summaries = values.Select(v => NativeChart.Value(fields.Resolve(v.Field), v.Operation)).ToArray();
        int highest = part.Controls.Select(c => c.Chart?.Template ?? 0).DefaultIfEmpty(0).Max();
        return WriteContents(part, storage =>
        {
            int template = Math.Max(highest, NativeChart.TemplateNumbers(storage).DefaultIfEmpty(0).Max()) + 1;
            var body = NativeChart.Body(request, type, captions, template, condition, summaries);
            byte[] payload = section.InsertChart(part, request, body);
            // The field manager precedes every section, so the section edit above keeps its place.
            var pool = NativeFieldPool.Locate(payload, TslvReader.ReadAll(payload))!;
            payload = pool.Append(NativeFieldPool.Formula, NativeGroupRecords.OrderFormula(category, NativeChart.OrderName(number)));
            pool = NativeFieldPool.Locate(payload, TslvReader.ReadAll(payload))!;
            payload = pool.Append(NativeFieldPool.GroupName, NativeGroupRecords.NameField(category, number - 1, 3));
            // A template has no header of its own: it is enciphered like the Contents stream beside it.
            using (var stream = storage.CreateStream($"CHART {template}l"))
                stream.Write(ContentsCodec.Encode(LegacyChartTemplate.BuildVerticalBar(), part.Envelope).AsSpan(ContentsCodec.HeaderSize));
            return ContentsCodec.Encode(payload, part.Envelope);
        });
    }

    // A deleted chart's drawing template goes with it when the template is the chart's both by
    // number and by place. The print reader pairs the k-th chart with the k-th stream in number
    // order, so the remaining charts then keep their templates by either reading.
    private static byte[] RemoveChartTemplate(OpenMcdf.Storage storage, ReportDefinitionPart part, ControlRecord control, byte[] design)
    {
        var charts = part.Controls.Where(c => c.Chart != null).ToList();
        if (OwnTemplate(charts.Select(c => c.Chart!.Template).ToArray(), NativeChart.TemplateNumbers(storage), charts.IndexOf(control),
                part.Records.Count(r => r.Tag == 180)) is int template)
            storage.Delete(FormattableString.Invariant($"CHART {template}l"));
        return design;
    }

    // The template number of the chart at position, when every stored chart (stored counts the
    // chart records, numbers the charts RptStudio places) has a known number that no other chart
    // names, and the stream at that place in number order carries it.
    internal static int? OwnTemplate(IReadOnlyList<int?> numbers, IEnumerable<int> streams, int position, int stored)
    {
        var sorted = streams.Order().ToArray();
        if (position < 0 || stored != numbers.Count || sorted.Length != numbers.Count || numbers.Any(n => n == null) ||
            numbers.Distinct().Count() != numbers.Count)
            return null;
        return sorted[position] == numbers[position] ? numbers[position] : null;
    }

    // A bar chart of the first text field, or else date field, or else another number field, by
    // the first number field with a fraction, or else whole number field.
    private static NewChart DefaultChart(NativeDatabaseFields fields)
    {
        int Kind(string source) => NativeChart.TypeOf(fields.Resolve(source))?.Type ?? 0;
        bool Whole(string source) => Kind(source) is >= 2 and <= 5;
        var values = NativeChart.Values(fields).OrderBy(s => Whole(s) ? 1 : 0).ToArray();
        // A year or a number of a week groups as well as a text does. Prefer whole numbers to amounts.
        string? category = NativeChart.Categories(fields).Where(s => s != values.FirstOrDefault())
            .OrderBy(s => Kind(s) switch { 11 => 0, 9 or 15 => 1, _ when !values.Contains(s, StringComparer.Ordinal) => 2, _ => Whole(s) ? 3 : 4 })
            .FirstOrDefault();
        if (category == null || values.Length == 0)
            throw new ArgumentException("A chart needs a field to group on and a number field in this report.");
        return new("Bar", category, [new(values[0])]);
    }

    // The Chart Expert's type and data rows. A chart that RptStudio prints, over one database
    // field and one or two summarised number fields, takes a new type, category and values.
    // RptStudio prints its charts in the main report only.
    // unprinted says where RptStudio does not print its chart ("in a subreport"), or is null.
    private static IEnumerable<FormatProperty> ChartExpertRows(ReportDefinitionPart part, ControlRecord control, IEnumerable<FormatProperty> rows, bool main,
        string? unprinted = null)
    {
        var chart = part.ReportFields.Chart(control)!;
        bool editable = main && chart.Type != null && chart.Data is { Editable: true };
        // There the report engine prints a chart of one value, and only one of two values.
        string printing = chart.Printing;
        if (unprinted != null && chart.Type != null && chart.Data is { Editable: true } data2)
            printing = data2.Values.Count == 1 ? "Printed by the report engine" : "Not printed " + unprinted;
        static FormatChoice[] Choices(IEnumerable<string> values) => values.Select(v => new FormatChoice(v, v)).ToArray();
        foreach (var row in rows)
        {
            if (row.Key == "ChartFamily" && editable)
                yield return ObjectPropertySheet.Row("ChartType", "Type", "Chart type", chart.Type!.Name, "choice",
                    Choices(ChartTypes.Offered.Select(t => t.Name)));
            else yield return row;
            if (row.Key == "ChartSubtype")
                yield return ObjectPropertySheet.Row("ChartPrinting", "Type", "Printing", printing);
        }
        if (!editable) yield break;
        var data = chart.Data!;
        var fields = part.DatabaseFields;
        string category = data.Categories[0].Name;
        var categories = NativeChart.Categories(fields).Append(category).Distinct(StringComparer.Ordinal).ToArray();
        var values = NativeChart.Values(fields).Concat(data.Values.Select(v => v.Field.Name)).Distinct(StringComparer.Ordinal).ToArray();
        var summaries = Choices(ChartTypes.Summaries.Select(s => s.Name));
        yield return ObjectPropertySheet.Row("ChartCategory", "Data", "Group on", category, "choice", Choices(categories));
        yield return ObjectPropertySheet.Row("ChartValue1", "Data", "Value", data.Values[0].Field.Name, "choice", Choices(values));
        yield return ObjectPropertySheet.Row("ChartSummary1", "Data", "Summary", ChartTypes.SummaryName(data.Values[0].Operation)!, "choice", summaries);
        var second = data.Values.ElementAtOrDefault(1);
        yield return ObjectPropertySheet.Row("ChartValue2", "Data", "Second value", second?.Field.Name ?? NativeChart.NoValue, "choice",
            Choices(values.Prepend(NativeChart.NoValue)));
        if (second != null)
            yield return ObjectPropertySheet.Row("ChartSummary2", "Data", "Second summary", ChartTypes.SummaryName(second.Operation)!, "choice", summaries);
    }

    // Apply any caption edits of the same change, then the Chart Expert's type and data settings.
    // typed names the captions this change sets, which the data edit then leaves as they are.
    private byte[] SetChartData(ObjectFormatChange change, ObjectFormatEditor sheet, IReadOnlySet<string>? typed = null)
    {
        // Captions first, against the sheet that offered them: a pie has no axis titles to edit.
        var text = change.Properties.Where(e => !NativeChart.DataKeys.Contains(e.Key)).ToArray();
        if (text.Length > 0)
            return Open(SetObjectFormat(change with { Properties = text }))
                .SetChartData(change with { Properties = change.Properties.Except(text).ToArray() }, sheet, text.Select(e => e.Key).ToHashSet());
        // Chart Expert offers a chart's type and data in the main report only.
        if (change.Target.Scope.Length != 0 && change.Properties.Count > 0)
            throw new ArgumentException("RptStudio changes a chart's type and data in the main report only.");
        var (part, _) = WritableScope(change.Target.Scope);
        var control = part.Controls[change.Target.Index];
        var chart = control.Chart!;
        if (chart.Type is not { } type || chart.Data is not { Editable: true } data)
            throw new ArgumentException("RptStudio cannot change this chart's data.");
        var edits = new Dictionary<string, string>();
        foreach (var edit in change.Properties.Where(e => NativeChart.DataKeys.Contains(e.Key)))
        {
            // The sheet lists a second summary once there is a second value; a change may add both.
            var property = sheet.Properties.FirstOrDefault(p => p.Key == edit.Key);
            var choices = property?.Choices?.Select(c => c.Value) ?? (edit.Key == "ChartSummary2" ? ChartTypes.Summaries.Select(s => s.Name) : []);
            if (edit.Value == null || !choices.Contains(edit.Value) || !edits.TryAdd(edit.Key, edit.Value))
                throw new ArgumentException("Choose a valid " + (property?.Label ?? "second summary").ToLowerInvariant() + ".");
        }
        // A second summary left over from before the second value was taken away does not apply.
        if (edits.GetValueOrDefault("ChartValue2") == NativeChart.NoValue) edits.Remove("ChartSummary2");
        var fields = part.DatabaseFields;
        string oldCategory = data.Categories[0].Name;
        string category = edits.GetValueOrDefault("ChartCategory", oldCategory);
        var oldValues = data.Values.Select(v => (Field: v.Field.Name, Summary: ChartTypes.SummaryName(v.Operation)!)).ToList();
        var values = oldValues.ToList();
        if (edits.TryGetValue("ChartValue1", out var first)) values[0] = values[0] with { Field = first };
        if (edits.TryGetValue("ChartSummary1", out var firstSummary)) values[0] = values[0] with { Summary = firstSummary };
        if (edits.TryGetValue("ChartValue2", out var second))
        {
            if (second == NativeChart.NoValue) values.RemoveRange(1, values.Count - 1);
            else if (values.Count == 1) values.Add((second, "Sum"));
            else values[1] = values[1] with { Field = second };
        }
        if (edits.TryGetValue("ChartSummary2", out var secondSummary))
        {
            if (values.Count < 2) throw new ArgumentException("Choose a second value before its summary.");
            values[1] = values[1] with { Summary = secondSummary };
        }
        var newType = edits.TryGetValue("ChartType", out var typeName) ? ChartTypes.Find(typeName)! : type;
        if (category != oldCategory && !NativeChart.Categories(fields).Contains(category, StringComparer.Ordinal))
            throw new ArgumentException("Choose a database field of this report to group the chart on.");
        // Count counts any field; the other summaries need a number field.
        if (values.Any(v => !NativeChart.Values(fields).Contains(v.Field, StringComparer.Ordinal) &&
                !(v.Summary == "Count" && oldValues.Any(o => o.Field == v.Field))))
            throw new ArgumentException("Choose a number field of this report for each chart value, or count it.");
        // Declare a field that the report does not list yet, then apply the change to the new design.
        foreach (string source in values.Select(v => v.Field).Prepend(category))
            if (fields.Resolve(source).Declaration is { } pending)
            {
                var pool = NativeFieldPool.Locate(part.Payload, part.Records) ?? throw new ArgumentException("This report's field list cannot take the field.");
                var declared = pool.Append(NativeFieldPool.Database, NativeControlWriter.DatabaseDeclaration(pending));
                return Open(WriteContents(part, ContentsCodec.Encode(declared, part.Envelope))).SetChartData(change, sheet, typed);
            }

        var records = part.Records;
        int End(int k) => records[k + 1].StreamOffset;
        var splices = new List<(int Start, int End, byte[] Bytes)>();
        var span = Enumerable.Range(control.Start + 2, control.End - control.Start - 2).ToArray();
        int[] conditions = span.Where(k => records[k].Tag == 229).ToArray();
        int[] summaries = span.Where(k => records[k].Tag == 127).ToArray();
        int definition = span.Single(k => records[k].Tag == 289);
        if (conditions is not [var conditionAt] || summaries.Length == 0)
            throw new ArgumentException("RptStudio cannot change this chart's data.");
        if (category != oldCategory)
        {
            var stored = NativeChart.ReadCondition(records[conditionAt]) ?? throw new ArgumentException("RptStudio cannot change this chart's grouping.");
            // The generated fields must be this chart's alone.
            if (records.Where((r, k) => r.Tag == 229 && k != conditionAt).Select(NativeChart.ReadCondition)
                .Any(other => other != null && (other.NameSlot == stored.NameSlot || other.FormulaSlot == stored.FormulaSlot)))
                throw new ArgumentException("RptStudio cannot change this chart's grouping.");
            if (fields.Resolve(oldCategory).NativeType == null || fields.Resolve(category).NativeType == null)
                throw new ArgumentException("RptStudio cannot change this chart's grouping.");
            var oldField = NativeGroupField.Database(fields.Resolve(oldCategory));
            var newField = NativeGroupField.Database(fields.Resolve(category));
            var manager = NativeFieldPool.Locate(part.Payload, records) ?? throw new ArgumentException("This report's field list cannot be read.");
            var order = manager.Entries(NativeFieldPool.Formula).ElementAtOrDefault(stored.FormulaSlot);
            var name = manager.Entries(NativeFieldPool.GroupName).ElementAtOrDefault(stored.NameSlot);
            byte[] Stored(TslvRecord? record) => record == null ? [] : part.Payload[record.StreamOffset..End(records.IndexOf(record))];
            // The generated fields must be the chart's own, as Crystal and RptStudio write them.
            if (!Stored(order).AsSpan().SequenceEqual(NativeGroupRecords.OrderFormula(oldField, NativeChart.OrderName(stored.Number))) ||
                !Stored(name).AsSpan().SequenceEqual(NativeGroupRecords.NameField(oldField, stored.Number - 1, 3)))
                throw new ArgumentException("RptStudio cannot change this chart's grouping.");
            splices.Add((order!.StreamOffset, End(records.IndexOf(order)), NativeGroupRecords.OrderFormula(newField, NativeChart.OrderName(stored.Number))));
            splices.Add((name!.StreamOffset, End(records.IndexOf(name)), NativeGroupRecords.NameField(newField, stored.Number - 1, 3)));
            splices.Add((records[conditionAt].StreamOffset, End(conditionAt),
                NativeChart.Condition(newField, stored.Number, stored.NameSlot, stored.FormulaSlot)));
        }
        if (!values.SequenceEqual(oldValues))
        {
            byte[] replaced = [..values.SelectMany((v, i) => i < oldValues.Count && oldValues[i] == v
                ? part.Payload[records[summaries[i]].StreamOffset..End(summaries[i])]
                : NativeChart.Value(fields.Resolve(v.Field), ChartTypes.Summaries.First(s => s.Name == v.Summary).Operation))];
            splices.Add((records[summaries[0]].StreamOffset, End(summaries[0]), replaced));
            foreach (int k in summaries.Skip(1)) splices.Add((records[k].StreamOffset, End(k), []));
        }
        var captions = NativeChart.Captions(category, values);
        var previous = NativeChart.Captions(oldCategory, oldValues);
        var current = NativeChart.Strings(records[definition]);
        // A caption that still reads as RptStudio wrote it follows the new fields.
        var recaptioned = new Dictionary<int, string>();
        foreach (int slot in new[] { 0, 5, 6 })
            if (typed?.Contains(ChartDefinition.TextKeys[slot]!) != true && current[slot] == previous[slot] && captions[slot] != previous[slot])
                recaptioned[slot] = captions[slot];
        // A legend names the series of a chart with two values, or the slices of a pie.
        bool legend = values.Count > 1 || newType.Pie;
        bool relegend = (values.Count > 1) != (oldValues.Count > 1) || newType.Pie != type.Pie;
        if (newType != type || recaptioned.Count > 0 || relegend)
        {
            var record = newType == type ? records[definition] : TslvReader.ReadAll(NativeChart.Retype(records[definition], chart, newType))[0];
            if (recaptioned.Count > 0) record = TslvReader.ReadAll(NativeChart.Recaption(record, recaptioned))[0];
            byte[] frame = relegend ? NativeChart.Legend(record, legend) : NativeControlWriter.Frame(289, record.Data);
            splices.Add((records[definition].StreamOffset, End(definition), frame));
        }
        var result = splices.Count == 0 ? this : Open(WriteContents(part, ContentsCodec.Encode(NativeFieldPool.Splice(part.Payload, splices), part.Envelope)));
        return result.SaveDesign(new());
    }
}
