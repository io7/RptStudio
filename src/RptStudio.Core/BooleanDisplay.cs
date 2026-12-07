using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

internal sealed record BooleanDisplay(int OutputFormat, ReportFormula? OutputFormatFormula)
{
    internal bool HasFormula => OutputFormatFormula != null;
    internal bool NeedsFormatting => HasFormula || OutputFormat != 0;

    internal static BooleanDisplay? Read(List<TslvRecord> records, ControlRecord control, byte? fieldType,
        IReadOnlyList<NativeFormula?>? formulas = null)
    {
        if (fieldType != 8) return null;
        var record = control.FormatRecords(records).FirstOrDefault(r => r.Tag == 239);
        if (record?.ParseChildren().FirstOrDefault(r => r.Tag == 238) is not { Data.Length: >= 1 } inner) return null;
        int output = inner.Data[0];
        if (output is < 0 or > 4) output = 0;
        ReportFormula? formula = null;
        if (formulas != null)
        {
            var hook = NativeConditions.Hooks(record, 238, formulaPoolOnly: true).FirstOrDefault(h => h.Entry == 0);
            if (hook.Name != null && hook.Name.Equals("Boolean_Output_Type", StringComparison.OrdinalIgnoreCase) &&
                (uint)hook.Ordinal < (uint)formulas.Count && formulas[hook.Ordinal] is { } stored &&
                stored.Name.Equals(hook.Name, StringComparison.OrdinalIgnoreCase) &&
                !NativeFormula.IsCommentsOnly(stored.Text, stored.Basic))
                formula = stored.Expression;
        }
        return new(output, formula);
    }

    internal string Format(bool value, int? outputOverride = null)
    {
        int mode = outputOverride ?? OutputFormat;
        return mode switch
        {
            1 => value ? "T" : "F",
            2 => value ? "Yes" : "No",
            3 => value ? "Y" : "N",
            4 => value ? "1" : "0",
            _ => value ? "True" : "False"
        };
    }
}
