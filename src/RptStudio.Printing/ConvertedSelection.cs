using System.Text.RegularExpressions;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// The converter makes a filter only of a record selection that has a comparison, And or Or in it, or that is a Boolean
// column. It left out "Not {@Large}", "If {@Large} Then True Else False" and also "False", and every record printed.
// Of a function that the report engine does not know, the filter gets the text "Function Sqr is not known." instead of
// a value, and of a word such as crRed the word itself. Then no record printed.
//
// The formula engine evaluates such a selection for each record where it can (PrintScripts). The report engine gets
// the others compared with True. A selection that neither can apply stops the print, unless PrintLateSelections has a
// warning for it.
internal static partial class ConvertedSelection
{
    private const string Untranslated = "=\"\"";
    // Names of a converted expression that need no check: operators, constants and the functions of most selections.
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        "And", "Or", "Not", "Xor", "AndAlso", "OrElse", "Mod", "Like", "True", "False", "Nothing",
        "IIf", "IsNothing", "CStr", "CDbl", "CBool", "CDate", "UCase", "LCase", "Trim", "Len", "Abs", "Round", "Year", "Month", "Day"
    };

    /// <summary>Whether the report engine would print other records than those of the selection. As written: without the whole numbers
    /// that PrintTimeFunctions puts in for a fraction.</summary>
    internal static bool Lost(ReportDefinition report, string selection, bool asWritten = true) =>
        LeftOut(report, selection) || Unknown(report, selection, formulas: true, asWritten) != null;

    // The constant True is left out as well, and keeps every record.
    private static bool LeftOut(ReportDefinition report, string selection) =>
        Expression(report, selection) is var expression && !Filters(expression, report) && !expression.Equals("=True", StringComparison.OrdinalIgnoreCase);

    private static string Expression(ReportDefinition report, string formula, FormulaSyntax syntax = FormulaSyntax.Crystal)
    {
        bool basic = syntax == FormulaSyntax.Basic;
        // In a report that converts nulls, the converter writes False for IsNull of a column. It does so only while it
        // converts a report. A picture has no value to convert a null to.
        if (report.ConvertDatabaseNulls)
            formula = FormulaCalls.Replace(formula, basic, call => call.Name.Equals("IsNull", StringComparison.OrdinalIgnoreCase) &&
                call.Arguments is [var argument] && FormulaCalls.Field(argument) is [not ('@' or '?' or '#' or '%'), ..] column && column.Contains('.') &&
                !report.Sections.SelectMany(s => s.Objects).OfType<ImageObject>().Any(i => i.FieldName.Equals(column, StringComparison.OrdinalIgnoreCase)) ? "False" : null);
        return FormulaTranspiler.ToRdlExpression(new FormulaField { Name = "", Syntax = syntax, FormulaText = QuotedText.Protect(formula, basic) }).Trim();
    }

    /// <summary>Whether the converter makes a filter of a selection with this expression.</summary>
    private static bool Filters(string expression, ReportDefinition report) => expression.IndexOfAny(['=', '<', '>'], 1) > 0 ||
        new[] { "Like", " And ", " Or " }.Any(word => expression.Contains(word, StringComparison.OrdinalIgnoreCase)) ||
        // Of two tables with such a column it knows only one.
        OneField().Match(expression) is { Success: true } column && report.Fields.OfType<DatabaseField>().Where(f =>
            RdlConverter.SubreportRdlName("", f.ColumnName).Equals(column.Groups[1].Value, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray() is [{ DataType: "Boolean" }];

    /// <summary>Gives the converter a selection that it makes a filter of. Call it last, after the saved data selection
    /// is added and optional prompts are folded. The message shows the text that the author wrote.</summary>
    internal static void Bind(ReportDefinition report, ReportLayout? layout = null, bool records = true, string? written = null, string? subreport = null)
    {
        if (report.RecordSelectionFormula is not { } selection || string.IsNullOrWhiteSpace(selection)) return;
        bool left = LeftOut(report, selection);
        // The last operand of a selection is Boolean, so it can take the comparison.
        if (left) report.RecordSelectionFormula = Operand(selection) + " = True";
        if (!records) return;
        string? problem = left && (Expression(report, selection) == Untranslated || LeftOut(report, report.RecordSelectionFormula!)) ? "" : Unknown(report, report.RecordSelectionFormula!, formulas: false);
        if (problem == null) return;
        // The print has a warning for this one.
        if (layout != null && PrintLateSelections.IsLate(layout, selection))
        {
            report.RecordSelectionFormula = selection;
            return;
        }
        written ??= selection;
        string place = subreport == null ? "" : $" in subreport {subreport}", reason = problem.Length == 0 ? "" : $" ({problem.TrimEnd('.')})";
        throw new ArgumentException($"RptStudio cannot apply this record selection{place}{reason}: {(written.Length > 300 ? written[..300] + "…" : written)}");
    }

    /// <summary>A selection without the comments and semicolons that can end it, so that more can follow.</summary>
    internal static string Operand(string selection) => FormulaCalls.WithoutComments(selection, false).Trim(';', ' ', '\t', '\r', '\n');

    /// <summary>Whether the report engine can calculate the condition of a suppression, with the formulas in it. One that it cannot compile would stop the whole report.</summary>
    internal static bool Knows(ReportDefinition report, string condition)
    {
        try { return Expression(report, condition) != Untranslated && Unknown(report, condition, formulas: true, suppression: true) == null; }
        catch (Exception)
        {
            // The condition alone is no report that the converter takes, so nobody can say that it is safe.
            return false;
        }
    }

    // What the report engine does not know in a selection or in a formula that it reads. With formulas, also a formula
    // that the converter cannot translate, which gives an empty text.
    private static string? Unknown(ReportDefinition report, string selection, bool formulas, bool asWritten = false, bool suppression = false)
    {
        var read = new Dictionary<string, FormulaField>(StringComparer.OrdinalIgnoreCase);
        var expressions = new List<string> { Expression(report, selection) };
        var pending = new Queue<(string Text, bool Basic)>([(selection, false)]);
        while (pending.TryDequeue(out var next))
            // The parser keeps an SQL expression as a formula named "%Code".
            foreach (string name in FormulaCalls.Fields(next.Text, next.Basic).Where(f => f is ['@' or '%', ..]).Select(f => f.TrimStart('@')))
                if (!read.ContainsKey(name) && report.Fields.OfType<FormulaField>().FirstOrDefault(f => f.Name.TrimStart('@').Equals(name, StringComparison.OrdinalIgnoreCase)) is { } formula)
                {
                    read.Add(name, formula);
                    pending.Enqueue((formula.FormulaText, formula.Syntax == FormulaSyntax.Basic));
                    string expression = Expression(report, formula.FormulaText, formula.Syntax);
                    if (formulas && expression == Untranslated && formula.FormulaText.Trim() is not ("" or "\"\"" or "''")) return $"RptStudio cannot read @{name} there.";
                    expressions.Add(expression);
                }
        bool calls = false;
        foreach (string expression in expressions)
            foreach (Match name in Name().Matches(expression).Where(m => m.Groups[1].Success && !Known.Contains(m.Groups[1].Value) &&
                !(suppression && m.Groups[1].Value.ToLowerInvariant() is "sum" or "count" or "countdistinct" or "avg" or "max" or "min")))
                if (name.Groups[2].Success) calls = true;
                else return $"{name.Groups[1].Value} is not known there.";
        return calls ? Compile(report, selection, read.Values, asWritten, suppression) : null;
    }

    // The report engine looks a function up by its name and the types of its arguments, so let it compile the selection.
    private static string? Compile(ReportDefinition report, string selection, IEnumerable<FormulaField> formulas, bool asWritten, bool suppression)
    {
        // A suppression can read a running total. A field with a name of its own stands for it here: a report can give a running
        // total the name of a formula, and the engine does not survive a formula that reads itself through another one.
        var totals = new Dictionary<string, DatabaseField>(StringComparer.OrdinalIgnoreCase);
        if (suppression)
        {
            foreach (var total in report.Fields.OfType<RunningTotalField>())
                totals.TryAdd("{#" + total.Name.TrimStart('#') + "}", new() { Name = "RptStudioTotal" + totals.Count, ColumnName = "RptStudioTotal" + totals.Count, DataType = total.DataType });
            selection = WithTotals(selection, false);
            formulas = formulas.Select(f => WithTotals(f.FormulaText, f.Syntax == FormulaSyntax.Basic) is var text && text == f.FormulaText ? f
                : new FormulaField { Name = f.Name, Kind = f.Kind, Syntax = f.Syntax, ResultType = f.ResultType, DateOnly = f.DateOnly, DefaultValuesForNulls = f.DefaultValuesForNulls, FormulaText = text }).ToArray();
        }
        string WithTotals(string text, bool basic) => FormulaCalls.Replace(text, basic, _ => null, field => totals.TryGetValue(field, out var total) ? "{" + total.Name + "}" : null);
        var detail = new Section { Type = SectionType.Details, HeightTwips = 240 };
        if (report.Fields.OfType<DatabaseField>().FirstOrDefault() is { } field)
            detail.Objects.Add(new FieldObject { Name = "Selected", FieldName = field.TableName.Length == 0 ? field.ColumnName : field.TableName + "." + field.ColumnName, Bounds = new(0, 0, 1200, 240) });
        if (suppression) detail.Objects.Add(new TextObject { Name = "Hidden", Text = "Hidden", Bounds = new(1400, 0, 1200, 240), SuppressFormula = selection });
        var model = new ReportDefinition
        {
            Page = report.Page, DataSources = report.DataSources, Language = report.Language, ConvertDatabaseNulls = report.ConvertDatabaseNulls,
            ConvertOtherNulls = report.ConvertOtherNulls, CaseInsensitiveStrings = report.CaseInsensitiveStrings,
            Fields = [.. report.Fields.Where(f => f is DatabaseField or ParameterField), .. totals.Values, .. formulas], Sections = [detail], RecordSelectionFormula = suppression ? null : selection
        };
        PrintFieldNames.Choose(model);
        string rdl = PrintFieldNames.ConvertReport(model, () => new RdlConverter { OmitConnections = true }.Convert(model));
        return SubreportCompilation.Problem(PrintTimeFunctions.Rewrite(rdl, fractions: !asWritten));
    }

    [GeneratedRegex(@"(?i)^=\(*\s*(?:Not\s*\(*\s*)?Fields!(\w+)\.Value\s*\)*$")]
    private static partial Regex OneField();

    // Skip texts, dates, numbers and the values of fields and parameters.
    [GeneratedRegex(""""
        "(?:""|[^"])*"|\#[^#]*\#|\b(?:Fields|Parameters|Globals|User|ReportItems)!\w+(?:\.\w+)*|\b[0-9][\w.]*|(?<![\w.])([A-Za-z_][\w.]*)(\s*\()?
        """", RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Name();
}
