using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// The converter names a field of the print by its column or formula name alone, with each character
// other than a letter, digit or underscore made an underscore, and keeps one field per name. So
// "Net-Amount" and "Net_Amount", or the formulas "Total %" and "Total $", printed one value.
//
// This is the one place that gives such a field a print name of its own. The report, its layout and its
// data keep the report's names. Only the print definition (RDL) has the others: Convert puts them in the
// report while the converter reads it, and code that looks a field up in the RDL asks Own.
// PlacedFieldBindings tells columns with the same name in two tables apart, and PrintRunningTotalNames
// a running total from a column or formula.
//
// Every formula that the converter reads comes through here. So this is also where its quoted texts are kept from the
// converter's edits (see QuotedText), where its summaries get the names of their groups (see PrintSummaryGroups), and
// where it gets its test for nulls (see PrintNullGuards).
internal sealed class PrintFieldNames
{
    private static readonly ConditionalWeakTable<ReportDefinition, PrintFieldNames> Chosen = new();
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly List<(ReportField Field, string Name)> renamed = [];
    // The reference to a field ("sales.Net_Amount", "@Total $" or a bare column name), and the same with its print name.
    private readonly Dictionary<string, string> references = new(Names);
    private readonly HashSet<string> qualified = new(Names);
    // A chart can name a column as its captions do: "sales Net_Amount".
    private readonly Dictionary<string, string> captions = new(Names);
    private bool inForce;
    // A report that needs no print names.
    private static readonly PrintFieldNames None = new();

    /// <summary>Chooses the names for a report and its subreports. A report that the print works on beside its copy
    /// (SubreportCompanions) gets the names of the copy.</summary>
    internal static void Choose(ReportDefinition report, ReportDefinition? original = null)
    {
        var definitions = Definitions(report);
        // The print engine takes one parameter per name, and stops at a second.
        if (report.Fields.OfType<ParameterField>().DistinctBy(p => p.Name, Names).GroupBy(RdlConverter.ParameterRdlName).FirstOrDefault(g => g.Skip(1).Any()) is { } same)
            throw new ArgumentException($"RptStudio cannot print this report: the names of the parameters {string.Join(" and ", same.Select(p => "?" + p.Name.TrimStart('?')))} " +
                "differ only in spaces or special characters. Rename one of them.");
        // A print name is never the name of a field. The names depend only on the fields of a definition, so the copies
        // of one subreport, which share their columns and groups, have the same.
        var taken = definitions.SelectMany(d => d.Fields).SelectMany(f => f is DatabaseField c ? new[] { c.Name, c.ColumnName } : [f.Name])
            .Select(name => Key(name.TrimStart('@', '#', '?'))).ToHashSet(Names);
        foreach (var definition in definitions)
        {
            Chosen.Remove(definition);
            var names = new PrintFieldNames(definition, new(taken, Names));
            if (names.renamed.Count > 0) Chosen.Add(definition, names);
        }
        if (original == null || original == report) return;
        Chosen.Remove(original);
        if (Chosen.TryGetValue(report, out var own)) Chosen.Add(original, own);
    }

    private static ReportDefinition[] Definitions(ReportDefinition report) => PrintData.Descendants(report).Select(s => s.Report!).Prepend(report).Distinct().ToArray();

    private PrintFieldNames() { }

    private PrintFieldNames(ReportDefinition report, HashSet<string> taken)
    {
        var columns = report.Fields.OfType<DatabaseField>().Where(f => f.ColumnName.Length > 0).ToArray();
        var formulas = report.Fields.OfType<FormulaField>().Where(f => f.Name.TrimStart('@').Length > 0).ToArray();
        var owners = new Dictionary<string, FormulaField>(Names);
        foreach (var formula in formulas)
            if (!owners.TryAdd(Key(formula.Name.TrimStart('@')), formula) && !Names.Equals(owners[Key(formula.Name.TrimStart('@'))].Name, formula.Name))
                Add(formula, "@" + formula.Name.TrimStart('@'));
        // The first column keeps the plain name. It gives way to a formula, unless that only reads the column.
        var kept = new Dictionary<string, string>(Names);
        foreach (var column in columns)
        {
            string key = Key(column.ColumnName);
            bool formula = owners.TryGetValue(key, out var owner) && !Reads(owner, column);
            if (column.ColumnName[0] is '@' or '#' or '?' or '%' || formula || !kept.TryAdd(key, column.ColumnName) && !Names.Equals(kept[key], column.ColumnName)) Add(column, null);
        }
        if (renamed.Count == 0) return;

        var tables = report.DataSources.SelectMany(s => s.Tables).ToArray();
        // A column can have the name by which formulas mean another field: "@Rate", "?Limit" or "#Total".
        var others = report.Fields.Select(f => f switch { FormulaField => "@", ParameterField => "?", RunningTotalField => "#", _ => "" } + f.Name.TrimStart('@', '?', '#'))
            .Where(name => name is ['@' or '?' or '#', ..]).ToHashSet(Names);
        var print = renamed.ToDictionary(r => r.Field, r => r.Name);
        foreach (var column in columns)
        {
            // A formula can name the table by its alias where the field keeps the name in the database.
            var owned = tables.Where(t => Names.Equals(t.Name, column.TableName) && t.Alias.Length > 0).ToArray();
            string[] prefixes = column.TableName.Length == 0 ? [] : owned is [var table] ? [column.TableName, table.Alias] : [column.TableName];
            string? name = print.GetValueOrDefault(column);
            foreach (string prefix in prefixes)
                if (qualified.Add(prefix + "." + column.ColumnName) && name != null) references.TryAdd(prefix + "." + column.ColumnName, prefix + "." + name);
        }
        // The converter gives a bare name to the first column that has it.
        foreach (var column in columns.DistinctBy(c => c.ColumnName, Names))
            if (print.TryGetValue(column, out var name))
            {
                if (!others.Contains(column.ColumnName)) references.TryAdd(column.ColumnName, name);
                // A chart has no parameter or running total. Its formulas start with "@".
                else if (column.ColumnName[0] != '@') captions.TryAdd(column.ColumnName, name);
            }
        foreach (var column in columns.Where(c => c.TableName.Length > 0).DistinctBy(c => c.TableName + " " + c.ColumnName, Names))
            if (print.TryGetValue(column, out var name) && !columns.Any(c => Names.Equals(c.ColumnName, column.TableName + " " + column.ColumnName)))
                captions.TryAdd(column.TableName + " " + column.ColumnName, name);

        void Add(ReportField field, string? reference)
        {
            string stem = Key(field is DatabaseField column ? column.ColumnName : field.Name.TrimStart('@')), name;
            int next = 2;
            do { name = stem + "_" + (next++).ToString(CultureInfo.InvariantCulture); } while (!taken.Add(name));
            renamed.Add((field, name));
            if (reference != null) references.TryAdd(reference, "@" + name);
        }
        static bool Reads(FormulaField? formula, DatabaseField column) => formula != null && formula.FormulaText.Trim().TrimEnd(';').Trim() is ['{', .., '}'] text &&
            (Names.Equals(text[1..^1].Trim(), column.TableName + "." + column.ColumnName) || Names.Equals(text[1..^1].Trim(), column.ColumnName));
    }

    private static string Key(string name) => RdlConverter.SubreportRdlName("", name);

    /// <summary>The name in the RDL of the field that a reference reads, or null when the converter's own rule gives it.</summary>
    internal static string? Own(ReportDefinition? report, string source) =>
        report != null && Chosen.TryGetValue(report, out var names) && names.Find(source) is { } print
            ? print[0] == '@' ? print[1..] : print[(print.LastIndexOf('.') + 1)..] : null;

    /// <summary>The name in the RDL of a field that a chart or a group names.</summary>
    internal static string OfChart(ReportDefinition report, string source) =>
        Own(report, source) ?? (Chosen.TryGetValue(report, out var names) ? names.captions.GetValueOrDefault(source) : null) ?? Key(source.TrimStart('@'));

    /// <summary>The reference that the converter must get in place of one of the report's own.</summary>
    internal static string Reference(ReportDefinition report, string source) =>
        Chosen.TryGetValue(report, out var names) ? names.Find(source) ?? source : source;

    // A later table's column, or a column with the name of a formula, can have
    // its own dataset field. Use the same qualified references for captions and
    // formatted text as the converter uses for formulas.
    internal static Dictionary<string, string> QualifiedColumns(ReportDefinition report)
    {
        var columns = GroupedColumns(null, report);
        var shadowed = ShadowedColumns(null, report);
        if (shadowed.Count > 0)
            foreach (var field in report.Fields.OfType<DatabaseField>())
                if (shadowed.TryGetValue(Key(field.ColumnName), out var column))
                    columns.TryAdd(field.TableName + "." + field.ColumnName, column);
        return columns;
    }

    internal static Dictionary<string, string> PrintColumns(ReportDefinition report) => Run(report, () => QualifiedColumns(report));

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GroupedColumns")]
    private static extern Dictionary<string, string> GroupedColumns(RdlConverter? _, ReportDefinition report);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ShadowedColumns")]
    private static extern Dictionary<string, string> ShadowedColumns(RdlConverter? _, ReportDefinition report);

    /// <summary>Formula text for a call of the converter outside Convert. Its result goes through QuotedText.Restore.</summary>
    internal static string Text(ReportDefinition? report, string text, bool basic = false)
    {
        if (report != null) text = PrintSummaryGroups.Bind(report, text, basic);
        return QuotedText.Protect(report != null && Chosen.TryGetValue(report, out var names) ? FormulaReferences.Rename(text, basic, names.Find) : text, basic);
    }

    private string? Find(string source)
    {
        if (references.TryGetValue(source, out var print)) return print;
        // The converter drops a table that it does not know.
        int dot = source.IndexOf('.');
        return dot > 0 && source[0] is not ('@' or '#' or '?') && !qualified.Contains(source) && references.TryGetValue(source[(dot + 1)..], out print)
            ? source[..(dot + 1)] + print : null;
    }

    /// <summary>Runs the converter on a report that has the print names, in the culture that RDL needs.</summary>
    internal static string? Convert(ReportDefinition report, Func<string?> convert) => Run(report, convert) is { } written ? Restore(written) : null;

    /// <summary>The expressions that the converter gives a subreport's parameters, by name.</summary>
    internal static List<(string Name, string Expression)> Convert(ReportDefinition report, Func<List<(string Name, string Expression)>> convert) =>
        [.. Run(report, convert).Select(b => (b.Name, Restore(b.Expression)))];

    private static string Restore(string written) => QuotedText.Restore(PrintNullGuards.Restore(written));

    private static T Run<T>(ReportDefinition report, Func<T> convert)
    {
        var undo = new Stack<Action>();
        try
        {
            // A formula finds its group by the report's own name of the field, and the copies of one subreport share
            // their groups. So the groups get the print names after every formula has been read.
            var groups = new List<Action>();
            foreach (var definition in Definitions(report))
            {
                var names = Chosen.TryGetValue(definition, out var chosen) ? chosen : None;
                if (!names.inForce) names.PutInForce(definition, undo, groups);
            }
            foreach (var rename in groups) rename();
            return RdlCulture.Convert(convert);
        }
        finally { while (undo.TryPop(out var restore)) restore(); }
    }

    /// <summary>Converts a report, or one of its subreports. The fields of the RDL read the report's own columns.</summary>
    internal static string ConvertReport(ReportDefinition report, Func<string> convert, ReportDefinition? part = null)
    {
        using var places = new PrintBandPlaces(report);
        return ReadOwnColumns(part ?? report, WithoutTables(report, () => Convert(report, convert)!));
    }

    internal static (string Main, Dictionary<string, string> Subreports) ConvertReport(ReportDefinition report, Func<(string Main, Dictionary<string, string> Subreports)> convert)
    {
        using var places = new PrintBandPlaces(report);
        var (main, children) = WithoutTables(report, () => Run(report, convert));
        main = Restore(main);
        foreach (string name in children.Keys.ToArray()) children[name] = Restore(children[name]);
        if (Definitions(report).Any(d => Chosen.TryGetValue(d, out _)))
        {
            var placements = SubreportCompilation.PlacementsOf(report);
            foreach (string name in children.Keys.ToArray())
                if (placements.GetValueOrDefault(name)?.Report is { } child) children[name] = ReadOwnColumns(child, children[name]);
        }
        return (ReadOwnColumns(report, main), children);
    }

    // The converter writes a query from the tables that the print reads. The print never runs it. Where a formula reads
    // a table that is no longer in the report, and nothing reads another, the query would have no table and the converter
    // would stop. This text makes it write the query from the fields.
    private static T WithoutTables<T>(ReportDefinition report, Func<T> convert)
    {
        var sources = Definitions(report).Where(d => d.DataSources.FirstOrDefault() is { SqlQuery: null, Tables.Count: > 0 } source &&
            !source.Tables.Any(t => d.ReadsTable(t.Alias.Length > 0 ? t.Alias : t.Name))).Select(d => d.DataSources[0]).Distinct().ToArray();
        try
        {
            foreach (var source in sources) SetQuery(source, "SELECT * FROM <TableName>");
            return convert();
        }
        finally { foreach (var source in sources) SetQuery(source, null); }
    }

    private static string ReadOwnColumns(ReportDefinition report, string rdl)
    {
        if (!Chosen.TryGetValue(report, out var names)) return rdl;
        foreach (var (field, name) in names.renamed)
        {
            if (field is not DatabaseField column) continue;
            string prefix = column.TableName.Length == 0 ? "" : column.TableName + ".";
            rdl = rdl.Replace($"<DataField>{new XText(prefix + name)}</DataField>", $"<DataField>{new XText(prefix + column.ColumnName)}</DataField>", StringComparison.Ordinal);
        }
        return rdl;
    }

    private void PutInForce(ReportDefinition report, Stack<Action> undo, List<Action> groups)
    {
        if (this != None)
        {
            inForce = true;
            undo.Push(() => inForce = false);
        }
        void Set<T>(T old, T value, Action<T> set)
        {
            if (EqualityComparer<T>.Default.Equals(old, value)) return;
            set(value);
            undo.Push(() => set(old));
        }
        var nulls = new PrintNullGuards(report);
        void Text(string? old, Action<string?> set, bool basic = false, string? guarded = null) =>
            Set(old, (guarded ?? old) is not { } text ? null : QuotedText.Protect(FormulaReferences.Rename(PrintSummaryGroups.Bind(report, text, basic), basic, Find), basic), set);
        void Test(string? old, Action<string?> set) => Text(old, set, guarded: nulls.Condition(old));
        void Name(string old, Action<string> set) => Set(old, Find(old) ?? old, set);
        void Charted(string old, Action<string> set) => Set(old, Find(old) ?? captions.GetValueOrDefault(old, old), set);
        void Sort(string table, string old, Action<string> set) =>
            Set(old, old.Length > 0 && table.Length > 0 && old[0] != '@' && Find(table + "." + old) is { } print ? print[(print.LastIndexOf('.') + 1)..] : Find(old) ?? old, set);

        foreach (var field in report.Fields)
            switch (field)
            {
                case FormulaField formula: Text(formula.FormulaText, v => formula.FormulaText = v!, formula.Syntax == FormulaSyntax.Basic, nulls.Value(formula)); break;
                case RunningTotalField total:
                    Name(total.SummarizedFieldName, v => SetSummarized(total, v));
                    Condition(total.EvaluateOn, total.EvaluateCondition, v => total.EvaluateCondition = v);
                    Condition(total.ResetOn, total.ResetCondition, v => total.ResetCondition = v);
                    break;
            }
        void Condition(RunningTotalCondition kind, string? old, Action<string?> set)
        {
            // The converter knows {field} <> Previous({field}) by that text, and refuses the total where it knows no way to count.
            if (kind == RunningTotalCondition.OnFormula && old != null && PrintNullGuards.ReadsNeighbor(old)) Text(old, set);
            else if (kind == RunningTotalCondition.OnFormula) Test(old, set);
            else if (old != null) Name(old, set);
        }

        Text(report.RecordSelectionFormula, v => report.RecordSelectionFormula = v, guarded: nulls.Selection(report.RecordSelectionFormula));
        Text(report.GroupSelectionFormula, v => report.GroupSelectionFormula = v);
        foreach (var group in report.Groups) Text(group.SortOrderFormula, v => SetOrder(group, v));
        foreach (var sort in report.SortFields) Sort(sort.TableName, sort.FieldName, v => sort.FieldName = v);

        foreach (var band in report.Sections)
        {
            Test(band.SuppressFormula, v => SetSuppress(band, v));
            Text(band.BackColorFormula, v => SetBackColor(band, v));
            Test(band.NewPageBeforeFormula, v => SetBefore(band, v));
            Test(band.NewPageAfterFormula, v => SetAfter(band, v));
            Text(band.NewPageAfterRecordsFormula, v => SetLimit(band, v));
            for (int i = 0; i < band.Objects.Count; i++)
            {
                int index = i;
                var obj = band.Objects[i];
                Test(obj.SuppressFormula, v => obj.SuppressFormula = v);
                var format = obj.Format;
                if (format.CurrencySymbolFormula != null || format.CurrencySymbolTypeFormula != null || format.DateOrderFormula != null)
                {
                    Text(format.CurrencySymbolFormula, v => obj.Format = obj.Format with { CurrencySymbolFormula = v });
                    Text(format.CurrencySymbolTypeFormula, v => obj.Format = obj.Format with { CurrencySymbolTypeFormula = v });
                    Text(format.DateOrderFormula, v => obj.Format = obj.Format with { DateOrderFormula = v });
                }
                switch (obj)
                {
                    case FieldObject field: Name(field.FieldName, v => SetField(field, v)); break;
                    case ImageObject image: Name(image.FieldName, v => SetImageField(image, v)); break;
                    case TextObject text when text.Text.Contains('{'):
                        Set<ReportObject>(text, PrintRunningTotalNames.RenameFields(text, text.Text.Length, Embedded), v => band.Objects[index] = v);
                        break;
                    case CrossTabObject grid:
                        foreach (var list in new[] { grid.RowGroupFields, grid.ColumnGroupFields })
                            for (int f = 0; f < list.Count; f++) { int at = f; Name(list[f], v => list[at] = v); }
                        for (int c = 0; c < grid.Cells.Count; c++) { int at = c; Name(grid.Cells[c].FieldName, v => grid.Cells[at] = grid.Cells[at] with { FieldName = v }); }
                        break;
                    case ChartObject chart:
                        for (int f = 0; f < chart.CategoryFields.Count; f++) { int at = f; Charted(chart.CategoryFields[f], v => chart.CategoryFields[at] = v); }
                        Charted(chart.SeriesField, v => SetSeries(chart, v));
                        break;
                    case SubreportObject sub:
                        Text(sub.OnDemandCaptionFormula, v => SetCaption(sub, v));
                        foreach (var (parameter, source) in sub.Links.ToArray()) Name(source, v => sub.Links[parameter] = v);
                        // A link without an entry of its own is told by the parameter's name.
                        foreach (var parameter in sub.Report?.Fields.OfType<ParameterField>() ?? [])
                            if (parameter.Name.StartsWith("Pm-", StringComparison.OrdinalIgnoreCase) && Find(parameter.Name[3..]) is { } linked && sub.Links.TryAdd(parameter.Name, linked))
                                undo.Push(() => sub.Links.Remove(parameter.Name));
                        break;
                }
            }
        }
        // Selection and format formulas bind statistics by the original column
        // names. Give the converter its distinct names after reading them all.
        foreach (var (field, name) in renamed)
            if (field is DatabaseField column) Set(column.ColumnName, name, v => SetColumn(column, v));
            else Set(field.Name, name, v => SetName(field, v));
        foreach (var group in report.Groups)
            groups.Add(() =>
            {
                Sort(group.TableName, group.FieldName, v => group.FieldName = v);
                if (group.TopN is { } top) Sort(top.TableName, top.FieldName, v => top.FieldName = v);
            });
    }

    // A text object can hold a field or a summary of one: "{Sum of sales.Net_Amount}".
    private string? Embedded(string source)
    {
        if (Find(source) is { } print) return print;
        int of = source.IndexOf(" of ", StringComparison.Ordinal);
        return of > 0 && Find(source[(of + 4)..].Trim()) is { } summarized ? source[..(of + 4)] + summarized : null;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_SqlQuery")]
    private static extern void SetQuery(DataSource source, string? query);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Name")]
    private static extern void SetName(ReportField field, string name);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ColumnName")]
    private static extern void SetColumn(DatabaseField field, string name);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_SummarizedFieldName")]
    private static extern void SetSummarized(RunningTotalField field, string name);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_FieldName")]
    private static extern void SetField(FieldObject field, string name);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_FieldName")]
    private static extern void SetImageField(ImageObject image, string name);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_SeriesField")]
    private static extern void SetSeries(ChartObject chart, string name);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_OnDemandCaptionFormula")]
    private static extern void SetCaption(SubreportObject sub, string? text);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_SortOrderFormula")]
    private static extern void SetOrder(GroupDefinition group, string? text);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_SuppressFormula")]
    private static extern void SetSuppress(Section section, string? text);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_BackColorFormula")]
    private static extern void SetBackColor(Section section, string? text);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_NewPageBeforeFormula")]
    private static extern void SetBefore(Section section, string? text);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_NewPageAfterFormula")]
    private static extern void SetAfter(Section section, string? text);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_NewPageAfterRecordsFormula")]
    private static extern void SetLimit(Section section, string? text);
}
