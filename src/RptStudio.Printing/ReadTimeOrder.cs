using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class ReadTimeOrder
{
    // A database-field selection and the leading database sort keys can run at retrieval.
    // A selection or sort that reads the counter itself must wait until the row has its value.
    internal static ReportDefinition? From(ReportDefinition report, string? selection, IReadOnlySet<string> ranges,
        IReadOnlyDictionary<string, ReportFormula> functions)
    {
        var database = report.Fields.OfType<DatabaseField>().ToArray();
        if (database.Length == 0) return null;
        if (string.Equals(selection?.Trim(), "true", StringComparison.OrdinalIgnoreCase)) selection = null;
        if (!string.IsNullOrWhiteSpace(selection))
        {
            var check = FormulaEngine.CheckFormulas([new(selection)], functions: functions)[0];
            if (check.Error != null || check.Variables.Count != 0 || FormulaDependencies.UsesRecord(check) || FormulaDependencies.UsesPage(check) ||
                check.Calls.Any(functions.ContainsKey) || check.Identifiers.Any(i => i is "whilereadingrecords" or "whileprintingrecords") ||
                check.References.Any(r => r.Name.StartsWith('@') || r.Name.StartsWith('#') || r.Summary != null ||
                    r.Name.StartsWith('?') && ranges.Contains(r.Name[1..])))
                selection = null;
        }
        var sorts = new List<SortField>();
        foreach (var group in report.Groups)
        {
            if (group.FieldName.StartsWith('@') || group.SortOrder is not (GroupSortOrder.Ascending or GroupSortOrder.Descending)) break;
            sorts.Add(new() { TableName = group.TableName, FieldName = group.FieldName,
                Direction = group.SortOrder == GroupSortOrder.Ascending ? SortDirection.Ascending : SortDirection.Descending });
        }
        if (sorts.Count == report.Groups.Count)
            sorts.AddRange(report.SortFields.TakeWhile(s => !s.FieldName.StartsWith('@')));
        if (sorts.Count == 0 && string.IsNullOrWhiteSpace(selection)) return null;

        var field = database[0];
        string binding = field.TableName.Length == 0 ? field.Name : field.TableName + "." + field.ColumnName;
        var detail = new Section { Type = SectionType.Details, HeightTwips = 240 };
        detail.Objects.Add(new FieldObject { Name = "ReadOrder", FieldName = binding, Bounds = new(0, 0, 1200, 240) });
        return new ReportDefinition
        {
            Page = report.Page, DataSources = report.DataSources, Language = report.Language,
            ConvertDatabaseNulls = report.ConvertDatabaseNulls, ConvertOtherNulls = report.ConvertOtherNulls,
            CaseInsensitiveStrings = report.CaseInsensitiveStrings,
            // A selection can read an SQL expression, which the parser keeps as a formula.
            Fields = report.Fields.Where(f => f is DatabaseField or ParameterField or FormulaField { Name: ['%', ..] }).ToList(), SortFields = sorts,
            Sections = [detail], RecordSelectionFormula = selection
        };
    }
}
