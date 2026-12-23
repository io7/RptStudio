using System.Globalization;
using System.Text;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// Crystal distinguishes {Entry.Amount}, {@Amount} and {#Amount}. The converter
// flattens all three to Fields!Amount.Value and keeps one definition. Give only
// colliding running totals distinct identifiers in the disposable print model.
internal static class PrintRunningTotalNames
{
    internal static Dictionary<string, string>? Choose(ReportDefinition report)
    {
        var totals = report.Fields.OfType<RunningTotalField>().ToArray();
        if (totals.Length == 0) return null;
        var occupied = report.Fields.OfType<DatabaseField>().Select(f => f.ColumnName)
            .Concat(report.Fields.OfType<FormulaField>().Select(f => f.Name.TrimStart('@')))
            .Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var duplicate = totals.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Skip(1).Any());
        if (duplicate != null) throw new InvalidDataException($"Cannot print two running totals with the same name, #{duplicate.Key}.");
        var reserved = new HashSet<string>(occupied, StringComparer.OrdinalIgnoreCase);
        reserved.UnionWith(totals.Select(f => Key(f.Name)));
        Dictionary<string, string>? aliases = null;
        int next = 0;
        foreach (var total in totals)
        {
            if (occupied.Add(Key(total.Name))) continue;
            string alias;
            do alias = "RptStudioTotal" + (++next).ToString(CultureInfo.InvariantCulture); while (!reserved.Add(alias));
            (aliases ??= new(StringComparer.OrdinalIgnoreCase)).Add(total.Name, alias);
        }
        return aliases;

        static string Key(string name) => RdlConverter.SubreportRdlName("", name);
    }

    // Restore native placements and select their number formats by the original
    // name first. Keep the original definitions for calculations and warnings.
    internal static void Bind(ReportDefinition report, Dictionary<string, string>? aliases)
    {
        if (aliases == null || aliases.Count == 0) return;
        for (int i = 0; i < report.Fields.Count; i++)
        {
            if (report.Fields[i] is FormulaField formula)
                formula.FormulaText = Rename(formula.FormulaText, formula.Syntax == FormulaSyntax.Basic);
            if (report.Fields[i] is not RunningTotalField total) continue;
            total.EvaluateCondition = Condition(total.EvaluateCondition, total.EvaluateOn);
            total.ResetCondition = Condition(total.ResetCondition, total.ResetOn);
            string source = Reference(total.SummarizedFieldName);
            if (!aliases.TryGetValue(total.Name, out string? name) && source == total.SummarizedFieldName) continue;
            report.Fields[i] = new RunningTotalField
            {
                Name = name ?? total.Name, Kind = total.Kind, DataType = total.DataType,
                SummarizedFieldName = source, Function = total.Function,
                EvaluateOn = total.EvaluateOn, EvaluateCondition = total.EvaluateCondition, EvaluateGroup = total.EvaluateGroup,
                ResetOn = total.ResetOn, ResetCondition = total.ResetCondition, ResetGroup = total.ResetGroup
            };
        }
        if (report.GroupSelectionFormula != null) report.GroupSelectionFormula = Rename(report.GroupSelectionFormula);
        if (report.RecordSelectionFormula != null) report.RecordSelectionFormula = Rename(report.RecordSelectionFormula);
        foreach (var group in report.Groups)
        {
            group.FieldName = Reference(group.FieldName);
            if (group.TopN != null) group.TopN.FieldName = Reference(group.TopN.FieldName);
        }
        foreach (var sort in report.SortFields) sort.FieldName = Reference(sort.FieldName);
        for (int b = 0; b < report.Sections.Count; b++)
        {
            var band = report.Sections[b];
            for (int i = 0; i < band.Objects.Count; i++)
            {
                var obj = band.Objects[i];
                if (obj.SuppressFormula != null) obj.SuppressFormula = Rename(obj.SuppressFormula);
                // A format can depend on a total even when the placed value is a database field.
                var format = obj.Format;
                if (format.CurrencySymbolFormula != null || format.CurrencySymbolTypeFormula != null || format.DateOrderFormula != null)
                    obj.Format = format with
                    {
                        CurrencySymbolFormula = Hook(format.CurrencySymbolFormula),
                        CurrencySymbolTypeFormula = Hook(format.CurrencySymbolTypeFormula),
                        DateOrderFormula = Hook(format.DateOrderFormula)
                    };
                if (obj is SubreportObject sub)
                    foreach (string parameter in sub.Links.Keys.ToArray()) sub.Links[parameter] = Reference(sub.Links[parameter]);
                if (obj is TextObject text) band.Objects[i] = Caption(text, aliases);
                if (obj is not FieldObject site) continue;
                string binding = Reference(site.FieldName);
                if (binding == site.FieldName) continue;
                band.Objects[i] = new FieldObject
                {
                    Name = site.Name, Bounds = site.Bounds, FieldName = binding, Format = site.Format,
                    SummaryFunction = site.SummaryFunction, PercentageOfGroupLevel = site.PercentageOfGroupLevel,
                    SuppressFormula = site.SuppressFormula, SuppressOverride = site.SuppressOverride
                };
            }
            string? suppress = Hook(band.SuppressFormula), background = Hook(band.BackColorFormula);
            string? before = Hook(band.NewPageBeforeFormula), after = Hook(band.NewPageAfterFormula), limit = Hook(band.NewPageAfterRecordsFormula);
            if (suppress != band.SuppressFormula || background != band.BackColorFormula || before != band.NewPageBeforeFormula ||
                after != band.NewPageAfterFormula || limit != band.NewPageAfterRecordsFormula)
                PrintConditionalFormats.ReplaceSection(report, b, band.Suppress, suppress, background, before, after, newPageAfterRecordsFormula: limit);
        }

        string? Hook(string? text) => text == null ? null : Rename(text);
        string Reference(string field) => field.StartsWith('#') && aliases.TryGetValue(field[1..], out string? name) ? "#" + name : field;
        string? Condition(string? text, RunningTotalCondition kind) =>
            text == null ? null : kind == RunningTotalCondition.OnFormula ? Rename(text) : Reference(text);
        string Rename(string text, bool basic = false) => PrintRunningTotalNames.Rename(text, basic, aliases);
    }

    internal static string Rename(string text, bool basic, Dictionary<string, string>? aliases)
    {
        foreach (var (name, alias) in aliases ?? [])
            text = FormulaReferences.Rename(text, basic, "#" + name, "#" + alias);
        return text;
    }

    // Inline fields in a caption use the same print names as placed fields.
    private static TextObject Caption(TextObject text, Dictionary<string, string> aliases) =>
        !text.Text.Contains("{#", StringComparison.Ordinal) ? text
            : RenameFields(text, aliases.Keys.Max(name => name.Length) + 1,
                source => source.StartsWith('#') && aliases.TryGetValue(source[1..], out string? alias) ? "#" + alias : null);

    // Offsets are in the original text. Keep each replacement together in the
    // run that opens it and move the following paragraphs by its length change.
    internal static TextObject RenameFields(TextObject text, int longest, Func<string, string?> rename)
    {
        string source = text.Text;
        var rewritten = new StringBuilder(source.Length);
        var offsets = new int[source.Length + 1];
        int pos = 0;
        while (pos < source.Length)
        {
            if (source[pos] == '{')
            {
                int end = source.IndexOf('}', pos + 1, Math.Min(source.Length - pos - 1, longest + 1));
                if (end >= 0 && rename(source[(pos + 1)..end]) is { } alias)
                {
                    rewritten.Append('{').Append(alias).Append('}');
                    while (pos <= end) offsets[++pos] = rewritten.Length;
                    continue;
                }
            }
            rewritten.Append(source[pos]);
            offsets[++pos] = rewritten.Length;
        }
        string value = rewritten.ToString();
        if (value == source) return text;

        if (text.Runs.Count > 0 && string.Concat(text.Runs.Select(r => r.Text)) != source ||
            text.Paragraphs.Any(p => (uint)p.Start > (uint)source.Length))
            throw new InvalidDataException($"Cannot match the formatting of {text.Name} to its fields.");
        var runs = new List<TextRun>();
        int start = 0;
        foreach (var run in text.Runs)
        {
            int end = start + run.Text.Length;
            runs.Add(run with { Text = value[offsets[start]..offsets[end]] });
            start = end;
        }
        return new TextObject
        {
            Name = text.Name, Bounds = text.Bounds, Text = value, Format = text.Format,
            SuppressOverride = text.SuppressOverride, SuppressFormula = text.SuppressFormula,
            Runs = runs, Paragraphs = text.Paragraphs.Select(p => p with { Start = offsets[p.Start] }).ToArray(),
            FieldFormats = RenameKeys(text.FieldFormats), FieldNumberFormats = RenameKeys(text.FieldNumberFormats)
        };

        Dictionary<string, T> RenameKeys<T>(Dictionary<string, T> formats) => formats.ToDictionary(
            p => rename(p.Key) ?? p.Key, p => p.Value, formats.Comparer);
    }
}
