using System.Text.RegularExpressions;
using Majorsilence.Crystal.Converter;

namespace RptStudio.Core.Legacy85;

// The printer binds chart and grid expressions by dataset name. A column's
// table can still be ambiguous after pruning unused field declarations,
// because the print reader resolves names against the entire query schema.
internal sealed class LegacyPrintFields
{
    internal IReadOnlySet<int> Referenced { get; }
    private readonly HashSet<int> shared = [];
    private readonly HashSet<int> unresolved = [];
    private readonly bool formulaClash;

    // Match the print reader's braced and bare references. It assigns table
    // names from raw formula text, including comments and string literals
    // that have no entry in the saved dependency list.
    private static readonly Regex Braced = new(@"\{([A-Za-z_][A-Za-z0-9_ ]*(?:;\d+)?)\.([A-Za-z_][A-Za-z0-9_ ]*)\}");
    private static readonly Regex Bare = new(@"(?<![{@#?.\w])([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)(?!\w)");

    private static IEnumerable<(string Table, string Column)> Claims(string text, QuerySessionWriter query)
    {
        // The reader runs two passes over the same text. A name containing
        // spaces can also contain a shorter, bare reference. The first claim
        // wins within a formula. A later braced reference can still create
        // another field if that table and column exist in the query.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var match in Braced.Matches(text).Concat(Bare.Matches(text)))
        {
            string table = match.Groups[1].Value, column = match.Groups[2].Value;
            bool first = seen.Add(column);
            if (first) yield return (table, column);
            // Only the secondary schema lookup trims the names.
            if (match.Value[0] != '{') continue;
            var key = (table.Trim(), column.Trim());
            if ((!first || key != (table, column)) && query.Fields.ContainsKey(key))
                yield return key;
        }
    }

    internal LegacyPrintFields(LegacyModel model, QuerySessionWriter query, LegacyCrossTabPlan? grid)
    {
        var referenced = LegacyFieldManagerWriter.CollectReferencedFieldIds(model);
        Referenced = referenced;
        if (grid != null)
            referenced.UnionWith([grid.Rows.Field, grid.Columns.Field, grid.Measure]);
        else if (!model.Objects.Any(o => o.Kind == 7)) return;

        var schema = query.Fields.Keys.ToLookup(f => PrintName(f.Column), StringComparer.OrdinalIgnoreCase);
        var claims = model.FieldPools[1].Concat(model.SelectionFormulas)
            .Select(id => model.Fields.GetValueOrDefault(id)?.Source ?? "")
            .SelectMany(text => Claims(text, query))
            .ToLookup(c => c.Column, c => c.Table, StringComparer.OrdinalIgnoreCase);
        var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (int id in model.FieldPools[0].Where(referenced.Contains))
        {
            string source = model.Fields[id].Source ??
                throw new InvalidDataException("Database field is missing its table.column source.");
            int dot = source.IndexOf('.');
            if (dot <= 0 || dot >= source.Length - 1) throw new InvalidDataException($"Invalid database field source '{source}'.");
            string column = source[(dot + 1)..];
            string name = PrintName(column);
            if (!columns.TryAdd(name, id))
            {
                shared.Add(columns[name]);
                shared.Add(id);
            }
            // Formula claims are applied before the query schema is consulted.
            // Even the name of a table no longer in the report can take the field.
            if (claims[column].Any(table => !table.Equals(source[..dot], StringComparison.OrdinalIgnoreCase)))
                shared.Add(id);
            if (schema[name].Skip(1).Any()) unresolved.Add(id);
        }

        // RdlConverter.ShadowedColumns disables formula/column disambiguation
        // throughout a report containing a chart or cross-tab, even outside it.
        formulaClash = model.FieldPools[1].Any(id => columns.ContainsKey(PrintName(model.Fields[id].Name)));
    }

    private static string PrintName(string name) => RdlConverter.SubreportRdlName("", name);

    // Report groups and grids retain their qualified bindings. Only a chart
    // series loses its table name and needs a unique owner in the full schema.
    internal string? ChartProblem(int category, int value) =>
        Problem(shared.Contains(category) || shared.Contains(value) || unresolved.Contains(value));
    internal string? GridProblem(int row, int column, int measure) =>
        Problem(shared.Contains(row) || shared.Contains(column) || shared.Contains(measure));

    private string? Problem(bool ambiguous)
    {
        if (formulaClash) return "The print engine cannot distinguish a formula and a column with the same name.";
        if (ambiguous) return "A field used here matches columns in more than one table.";
        return null;
    }
}
