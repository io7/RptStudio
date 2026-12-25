using System.Runtime.CompilerServices;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;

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
                foreach (var other in read.Where((_, i) => named[i] != field)) changed |= report.Fields.Remove(other);
                continue;
            }
            if (read is [var only] && only.FormulaText == field.Text) continue;
            int at = read.Length > 0 ? report.Fields.IndexOf(read[0]) : report.Fields.Count;
            foreach (var other in read) report.Fields.Remove(other);
            report.Fields.Insert(at, new FormulaField
            {
                Name = field.Name, FormulaText = Expanded(part, field.Text), ResultType = Type(field.ResultCode), DateOnly = field.ResultCode == 9,
                DefaultValuesForNulls = field.DefaultValuesForNulls == true
            });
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

    /// <summary>What a formula selects: 1 the records and 2 the groups. A report can store its selection without that purpose,
    /// after the list of fields. 0 for any other formula.</summary>
    internal static int Selects(NativeFormula formula, int listed) => formula.Purpose is 1 or 2 ? formula.Purpose
        : formula.Purpose != 0 || formula.Ordinal < listed ? 0
        : formula.Name switch { "Record Selection" => 1, "Group Selection" => 2, _ => 0 };

    // The parser writes the report's own functions out in each formula field that it reads. The report engine has none.
    private static string Expanded(ReportDefinitionPart part, string text)
    {
        if (part.CustomFunctions.Count == 0) return text;
        object builder = NewBuilder();
        var field = new FormulaField { FormulaText = text };
        FieldsOf(builder).Add(field);
        ExpandCustomFunctionCalls(null, part.Records, builder);
        return field.FormulaText;
    }

    private const string Builder = "Majorsilence.Crystal.Parser.RptParser+ReportBuilder, Majorsilence.Crystal.Parser";

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType(Builder)]
    private static extern object NewBuilder();

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Fields")]
    private static extern List<ReportField> FieldsOf([UnsafeAccessorType(Builder)] object builder);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod)]
    private static extern void ExpandCustomFunctionCalls(RptParser? parser, List<TslvRecord> records, [UnsafeAccessorType(Builder)] object report);

    // As the parser names the types.
    private static string? Type(byte code) => code switch
    {
        6 => "Float64", 7 => "Currency", 8 => "Boolean", 9 or 10 or 15 => "DateTime", 11 or 12 or 13 => "String", _ => null
    };
}
