using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser;

namespace RptStudio.Core;

/// <summary>
/// The formula fields of a design. The list of fields (111 to 112) holds them, and beside them the conditions of formats and
/// running totals. The selections follow after it. A record stores what its formula is for, and a formula field can have any
/// name. The parser goes by the name: it takes a field "Record Selection" for the selection and leaves a field "Font_Size" out.
/// </summary>
internal static class StoredFormulaFields
{
    /// <summary>The number of formula records in the list of fields. Their ordinals start at 0.</summary>
    internal static int Listed(ReportDefinitionPart part)
    {
        int end = part.Records.FindIndex(r => r.Tag == 112);
        return end < 0 ? 0 : part.Records.Take(end).Count(r => r.Tag == 119);
    }

    /// <summary>Gives the model the formula fields and the selections that the file stores. True when that changed it.</summary>
    internal static bool Restore(ReportDefinition report, ReportDefinitionPart part)
    {
        int listed = Listed(part);
        var fields = part.Formulas.OfType<NativeFormula>().Where(f => f.Ordinal < listed && f.Purpose == 0)
            .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1).Select(g => g.First()).ToArray();
        var stored = part.Formulas.OfType<NativeFormula>().ToLookup(f => f.Name, StringComparer.OrdinalIgnoreCase);
        bool changed = false;
        foreach (var field in fields)
        {
            var read = report.Fields.OfType<FormulaField>().Where(f => f.Name.TrimStart('@').Equals(field.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            var named = stored[field.Name].ToArray();
            // The parser read every record of this name. Its field stays: in its text the custom functions are written out.
            // A condition can have the name of the field. Nothing refers to a condition by its name.
            if (read.Length == named.Length)
            {
                for (int i = 0; i < read.Length; i++)
                {
                    if (named[i] != field) changed |= report.Fields.Remove(read[i]);
                    else if (read[i].FormulaText != field.Text) changed |= Expand(field, read[i], part);
                }
                continue;
            }
            if (read is [var only] && only.FormulaText == field.Text) continue;
            int at = read.Length > 0 ? report.Fields.IndexOf(read[0]) : report.Fields.Count;
            foreach (var other in read) report.Fields.Remove(other);
            var added = new FormulaField
            {
                Name = field.Name, FormulaText = field.Text, ResultType = Type(field.ResultCode), DateOnly = field.ResultCode == 9,
                DefaultValuesForNulls = field.DefaultValuesForNulls == true
            };
            Expand(field, added, part);
            report.Fields.Insert(at, added);
            changed = true;
        }
        if (Selection("Record Selection", report.RecordSelectionFormula) is { } record) (report.RecordSelectionFormula, changed) = (record.Text, true);
        if (Selection("Group Selection", report.GroupSelectionFormula) is { } group) (report.GroupSelectionFormula, changed) = (group.Text, true);
        return changed;

        // Only where a field has the name can the parser have taken the wrong text.
        (string? Text, bool _)? Selection(string name, string? read)
        {
            if (!fields.Any(f => f.Name == name)) return null;
            string? selection = part.Formulas.OfType<NativeFormula>().LastOrDefault(f => f.Ordinal >= listed && f.Name == name)?.Text;
            return selection == read ? null : (selection, true);
        }
    }

    // The parser expands a function name followed by an opening parenthesis even in a quoted
    // label. Hide both parentheses in text and comments so a comment inside
    // an argument cannot close the actual function call.
    private static bool Expand(NativeFormula source, FormulaField field, ReportDefinitionPart part)
    {
        if (part.CustomFunctions.Count == 0) return false;
        char[]? protectedText = null;
        const char opening = '\uFDD3', closing = '\uFDD4';
        FormulaReferences.Rename(source.Text, source.Basic, _ => null, (start, length) =>
        {
            for (int i = start; i < start + length; i++)
                if (source.Text[i] is '(' or ')') (protectedText ??= source.Text.ToCharArray())[i] = source.Text[i] == '(' ? opening : closing;
        });
        if (protectedText == null && source.Text != field.FormulaText) return false;
        string original = field.FormulaText;
        if (protectedText != null) field.FormulaText = new(protectedText);
        RptParser.ExpandCustomFunctions(field, part.Records);
        if (protectedText != null) field.FormulaText = field.FormulaText.Replace(opening, '(').Replace(closing, ')');
        return field.FormulaText != original;
    }

    /// <summary>The formula field of a name that conditions of formats can have too.</summary>
    internal static ReportFormula? Field(ReportDefinitionPart part, string name)
    {
        int listed = Listed(part);
        var named = part.Formulas.OfType<NativeFormula>().Where(f => f.Ordinal < listed && f.Purpose == 0 && f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return named is [var field] ? field.Expression with { ResultKind = ReportScripts.ResultKind(field.ResultCode) } : null;
    }

    /// <summary>What a formula selects: 1 the records and 2 the groups. A report can store its selection without that purpose,
    /// after the list of fields. 0 for any other formula.</summary>
    internal static int Selects(NativeFormula formula, int listed) => formula.Purpose is 1 or 2 ? formula.Purpose
        : formula.Purpose != 0 || formula.Ordinal < listed ? 0
        : formula.Name switch { "Record Selection" => 1, "Group Selection" => 2, _ => 0 };

    // As the parser names the types.
    private static string? Type(byte code) => code switch
    {
        6 => "Float64", 7 => "Currency", 8 => "Boolean", 9 or 10 or 15 => "DateTime", 11 or 12 or 13 => "String", _ => null
    };
}
