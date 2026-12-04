using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

/// <summary>
/// Evaluates stored Crystal and Basic conditional font/color and section rules with the same
/// formula engine used by design preview, binds per-row results as synthetic columns, and
/// applies them to the generated RDL without altering reports that have no conditional rules.
/// </summary>
internal static class PrintConditionalFormats
{
    private const string SentinelPrefix = "__RPTSTUDIO_FMT_";

    internal sealed class Plan
    {
        internal Dictionary<string, (string? RealForeColor, string WeightColumn, string StyleColumn)> StyleTokens { get; } = new(StringComparer.Ordinal);

        internal void RewriteRdl(ref string mainRdl, Dictionary<string, string>? subreportRdls)
        {
            if (StyleTokens.Count == 0) return;
            if (mainRdl.Contains(SentinelPrefix, StringComparison.Ordinal))
                mainRdl = RewriteOne(mainRdl);
            if (subreportRdls == null) return;
            foreach (var key in subreportRdls.Keys.ToList())
                if (subreportRdls[key].Contains(SentinelPrefix, StringComparison.Ordinal))
                    subreportRdls[key] = RewriteOne(subreportRdls[key]);
        }

        private string RewriteOne(string rdl)
        {
            var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
            XNamespace ns = doc.Root!.Name.Namespace;
            bool changed = false;
            foreach (var color in doc.Descendants(ns + "Color").ToArray())
            {
                if (color.Parent is not { Name.LocalName: "Style" } style) continue;
                if (StyleTokens.TryGetValue(color.Value, out var entry))
                {
                    if (entry.RealForeColor != null) color.Value = entry.RealForeColor;
                    else color.Remove();
                    SetStyleElement(style, ns, "FontWeight", $"=Fields!{entry.WeightColumn}.Value");
                    SetStyleElement(style, ns, "FontStyle", $"=Fields!{entry.StyleColumn}.Value");
                    changed = true;
                    continue;
                }
                if (!color.Value.Contains(SentinelPrefix, StringComparison.Ordinal)) continue;
                foreach (var (token, embedded) in StyleTokens)
                {
                    if (!color.Value.Contains(token, StringComparison.Ordinal)) continue;
                    color.Value = color.Value.Replace(token, embedded.RealForeColor ?? "#000000", StringComparison.Ordinal);
                    SetStyleElement(style, ns, "FontWeight", $"=Fields!{embedded.WeightColumn}.Value");
                    SetStyleElement(style, ns, "FontStyle", $"=Fields!{embedded.StyleColumn}.Value");
                    changed = true;
                    break;
                }
            }
            return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
        }

        private static void SetStyleElement(XElement style, XNamespace ns, string name, string value)
        {
            var existing = style.Element(ns + name);
            if (existing != null) existing.Value = value;
            else style.Add(new XElement(ns + name, value));
        }
    }

    internal static bool HasRules(ReportLayout layout) =>
        layout.Sections.Any(s => s.FormatRules is { Count: > 0 } || s.Objects.Any(o => o.FormatRules is { Count: > 0 })) ||
        layout.Subreports.Any(sub => HasRules(sub.Layout));

    internal static Plan? Apply(ReportDefinition report, ReportLayout layout, RuntimeOverrides data,
        IReadOnlyDictionary<DataRow, JsonElement>? originals, DateOnly reportDate)
    {
        if (!HasRules(layout)) return null;
        var plan = new Plan();
        long remaining = PrintData.AvailableCells(data);
        foreach (var (definition, scope) in PrintData.Scopes(report, layout, data))
            Bind(definition, scope.Layout, scope.Tables, data.Parameters, originals, reportDate, plan, Reserve);
        return plan.StyleTokens.Count > 0 ? plan : null;

        void Reserve(long cells)
        {
            remaining -= cells;
            if (remaining < 0) throw new ArgumentException("Choose fewer rows or conditional rules. Print preview can contain up to two million cells.");
        }
    }

    private static void Bind(ReportDefinition report, ReportLayout layout, HashSet<DataTable> tables,
        IReadOnlyDictionary<string, object?> parameters, IReadOnlyDictionary<DataRow, JsonElement>? originals,
        DateOnly reportDate, Plan plan, Action<long> reserve)
    {
        if (tables.Count == 0 || !tables.Any(t => t.Rows.Count > 0)) return;
        var rules = new List<FormulaEngine.Rule>();
        var objectTargets = new List<(ReportObject Obj, FormatRule Rule, string Key)>();
        var sectionTargets = new List<(int FileIndex, Section Section, FormatRule Rule, string Key)>();

        foreach (var layoutSection in layout.Sections)
        {
            int fileIndex = layoutSection.FileIndex;
            if (fileIndex < 0 || fileIndex >= report.Sections.Count) continue;
            var section = report.Sections[fileIndex];
            foreach (var rule in layoutSection.FormatRules ?? [])
            {
                if (rule.Property is not ("SectionBackColor" or "SectionSuppress")) continue;
                if (rule.Property == "SectionSuppress" && rule.Syntax != "Basic") continue;
                string key = "sec_" + rules.Count.ToString(CultureInfo.InvariantCulture);
                rules.Add(new(key, new(rule.Formula, rule.Syntax == "Basic")));
                sectionTargets.Add((fileIndex, section, rule, key));
            }
            foreach (var layoutObj in layoutSection.Objects.Where(o => o.FormatRules is { Count: > 0 }))
            {
                var matches = section.Objects.Where(o => o.Name == layoutObj.Name && o.Bounds == layoutObj.Bounds).Take(2).ToArray();
                if (matches.Length != 1) continue;
                var modelObj = matches[0];
                foreach (var rule in layoutObj.FormatRules!)
                {
                    if (rule.Property is not ("FontColor" or "FontStyle" or "BackColor")) continue;
                    string key = "obj_" + rules.Count.ToString(CultureInfo.InvariantCulture);
                    rules.Add(new(key, new(rule.Formula, rule.Syntax == "Basic"), layoutObj.Binding));
                    objectTargets.Add((modelObj, rule, key));
                }
            }
        }
        if (rules.Count == 0) return;

        var sourceColumns = tables.ToDictionary(t => t, t => t.Columns.Cast<DataColumn>()
            .Where(c => c.DataType != typeof(byte[])).Select(c => c.ColumnName).ToArray());
        var pictureFields = layout.Sections.SelectMany(s => s.Objects)
            .Where(o => o.Kind == "BLOB field" && o.Binding != null)
            .SelectMany(o => new[] { o.Binding!, o.Binding![(o.Binding!.LastIndexOf('.') + 1)..] })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var declaredParameters = layout.Parameters.Select(p => p.Name).ToArray();
        var used = report.Fields.Select(f => f.Name.TrimStart('@', '?', '#')).Concat(sourceColumns.Values.SelectMany(names => names))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        long rowCount = tables.Sum(t => (long)t.Rows.Count);
        int next = 0;

        string AddColumn(string type, object defaultValue)
        {
            reserve(rowCount);
            string name;
            do { name = "RptStudioFormatValue" + (++next).ToString(CultureInfo.InvariantCulture); } while (!used.Add(name));
            Type dataType = type == "Boolean" ? typeof(bool) : typeof(string);
            foreach (var table in tables)
                table.Columns.Add(new DataColumn(name, dataType) { DefaultValue = defaultValue });
            report.Fields.Add(new DatabaseField { Name = name, ColumnName = name, DataType = type });
            return name;
        }

        // Allocate synthetic columns up front.
        var objectColumns = new List<(ReportObject Obj, FormatRule Rule, string Key, string Primary, string? Secondary)>();
        foreach (var (obj, rule, key) in objectTargets)
        {
            if (rule.Property == "FontColor")
                objectColumns.Add((obj, rule, key, AddColumn("String", obj.Format.ForeColor ?? "#000000"), null));
            else if (rule.Property == "BackColor")
                objectColumns.Add((obj, rule, key, AddColumn("String", obj.Format.BackColor ?? "Transparent"), null));
            else if (rule.Property == "FontStyle")
                objectColumns.Add((obj, rule, key,
                    AddColumn("String", obj.Format.Bold ? "Bold" : "Normal"),
                    AddColumn("String", obj.Format.Italic ? "Italic" : "Normal")));
        }

        var sectionColumns = new List<(int FileIndex, Section Section, FormatRule Rule, string Key, string Column)>();
        foreach (var (fileIndex, section, rule, key) in sectionTargets)
        {
            string col = rule.Property == "SectionSuppress"
                ? AddColumn("Boolean", section.Suppress)
                : AddColumn("String", section.BackColor ?? "Transparent");
            sectionColumns.Add((fileIndex, section, rule, key, col));
        }

        // Evaluate all rules per row in bounded batches using the same WASM engine and typed bindings as design preview.
        foreach (var (table, names) in sourceColumns)
        {
            var rows = table.Rows.Cast<DataRow>().ToArray();
            if (rows.Length == 0) continue;
            foreach (var batch in rows.Chunk(64))
            {
                var inputs = batch.Select(row =>
                {
                    var supplied = originals != null && originals.TryGetValue(row, out var sparse)
                        ? sparse.EnumerateObject().Select(f => f.Name) : names;
                    var fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var name in supplied)
                    {
                        if (!table.Columns.Contains(name)) continue;
                        var column = table.Columns[name]!;
                        if (column.DataType == typeof(byte[]) || pictureFields.Contains(name)) continue;
                        object? cell = row.IsNull(column) ? null : row[column];
                        if (cell is byte[]) continue;
                        fields[name] = cell;
                    }
                    foreach (var (paramName, paramValue) in parameters)
                        if (paramValue != null) fields["?" + paramName] = paramValue;
                    var raw = JsonSerializer.SerializeToElement(fields);
                    return layout.Inputs?.Bind(raw) ?? raw;
                }).ToArray();

                var evaluated = FormulaEngine.EvaluateRows(inputs, layout.Formulas, rules, reportDate, false, declaredParameters, layout.Functions);
                for (int r = 0; r < batch.Length; r++)
                {
                    var row = batch[r];
                    var answers = evaluated[r];
                    foreach (var (obj, rule, key, primary, secondary) in objectColumns)
                    {
                        if (!answers.TryGetValue(key, out var answer)) continue;
                        if (rule.Property is "FontColor" or "BackColor")
                        {
                            if (FormulaEngine.TryDecodeColor(answer, out var color, out _) && color != null)
                                row[primary] = color == "transparent" ? "Transparent" : color;
                        }
                        else if (rule.Property == "FontStyle")
                        {
                            if (FormulaEngine.TryDecodeFontStyle(answer, out var bold, out var italic, out _))
                            {
                                if (bold.HasValue) row[primary] = bold.Value ? "Bold" : "Normal";
                                if (italic.HasValue && secondary != null) row[secondary] = italic.Value ? "Italic" : "Normal";
                            }
                        }
                    }
                    foreach (var (_, _, rule, key, col) in sectionColumns)
                    {
                        if (!answers.TryGetValue(key, out var answer)) continue;
                        if (rule.Property == "SectionSuppress")
                        {
                            if (answer.Error == null && answer.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                                row[col] = answer.Value.GetBoolean();
                        }
                        else if (FormulaEngine.TryDecodeColor(answer, out var color, out _) && color != null)
                        {
                            row[col] = color == "transparent" ? "Transparent" : color;
                        }
                    }
                }
            }
        }

        // Bind synthetic columns onto model objects (apply colors first, then style tokens).
        foreach (var (obj, rule, _, primary, _) in objectColumns)
        {
            if (rule.Property == "FontColor")
                obj.Format = obj.Format with { ForeColor = $"=Fields!{primary}.Value" };
            else if (rule.Property == "BackColor")
                obj.Format = obj.Format with { BackColor = $"=Fields!{primary}.Value" };
        }
        foreach (var (obj, rule, _, primary, secondary) in objectColumns)
        {
            if (rule.Property != "FontStyle" || secondary == null) continue;
            string token = SentinelPrefix + (plan.StyleTokens.Count + 1).ToString(CultureInfo.InvariantCulture) + "__";
            plan.StyleTokens[token] = (obj.Format.ForeColor, primary, secondary);
            obj.Format = obj.Format with { ForeColor = token };
        }

        // Bind synthetic section rules onto cloned Section instances, preserving ShapeObject.EndSection links.
        foreach (var group in sectionColumns.GroupBy(x => x.FileIndex))
        {
            int idx = group.Key;
            var oldSection = report.Sections[idx];
            string? backFormula = oldSection.BackColorFormula;
            string? suppressFormula = oldSection.SuppressFormula;
            foreach (var item in group)
            {
                if (item.Rule.Property == "SectionBackColor") backFormula = "{" + item.Column + "}";
                else if (item.Rule.Property == "SectionSuppress") suppressFormula = "{" + item.Column + "}";
            }
            var replacement = new Section
            {
                Type = oldSection.Type, GroupLevel = oldSection.GroupLevel, HeightTwips = oldSection.HeightTwips,
                Suppress = oldSection.Suppress, SuppressFormula = suppressFormula, SuppressBlank = oldSection.SuppressBlank,
                NewPageBefore = oldSection.NewPageBefore, NewPageBeforeFormula = oldSection.NewPageBeforeFormula,
                NewPageAfter = oldSection.NewPageAfter, NewPageAfterFormula = oldSection.NewPageAfterFormula,
                NewPageAfterRecords = oldSection.NewPageAfterRecords, NewPageAfterRecordsFormula = oldSection.NewPageAfterRecordsFormula,
                ResetPageNumber = oldSection.ResetPageNumber, PrintAtBottomOfPage = oldSection.PrintAtBottomOfPage,
                Underlay = oldSection.Underlay, KeepTogether = oldSection.KeepTogether, RepeatGroupHeader = oldSection.RepeatGroupHeader,
                BackColor = oldSection.BackColor, BackColorFormula = backFormula
            };
            foreach (var obj in oldSection.Objects) replacement.Objects.Add(obj);
            report.Sections[idx] = replacement;
            foreach (var shape in report.Sections.SelectMany(s => s.Objects).OfType<ShapeObject>())
                if (ReferenceEquals(shape.EndSection, oldSection)) shape.EndSection = replacement;
        }
    }
}
