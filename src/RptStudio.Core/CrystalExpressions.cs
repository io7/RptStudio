using Irony.Parsing;
using Majorsilence.Crystal.Converter.Formula;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;

namespace RptStudio.Core;

internal static class CrystalExpressions
{
    private static readonly Lazy<LanguageData> Language = new(() => new LanguageData(new CrystalFormulaGrammar()));

    internal static ParseTree Parse(string expression) => new Parser(Language.Value).Parse(expression);

    // A group used by a child placement may read a parent parameter. Only evaluate
    // arithmetic whose entire syntax tree can use this row's database values alone.
    internal static bool IsNumericRecordGroup(FormulaField formula, IEnumerable<string>? dependencies = null)
    {
        if (formula.Syntax != FormulaSyntax.Crystal || formula.DefaultValuesForNulls || formula.FormulaText.Length > 4096 ||
            formula.ResultType is not ("Int16" or "Int32" or "Int64" or "Float32" or "Float64" or "Currency" or "Decimal"))
            return false;
        var tree = Parse(formula.FormulaText);
        var used = dependencies == null ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return tree.Root != null && !tree.HasErrors() && IsRecordExpression(tree.Root, 0, used)
            && (used == null || used.SetEquals(dependencies!));
    }

    private static bool IsRecordExpression(ParseTreeNode node, int depth, HashSet<string>? fields)
    {
        if (depth > 48) return false;
        var children = node.ChildNodes;
        bool IsOperand(ParseTreeNode child) => IsRecordExpression(child, depth + 1, fields);
        switch (node.Term.Name)
        {
            case CrystalFormulaGrammar.StmtListRule:
                return children.Count == 1 && IsOperand(children[0]);
            case CrystalFormulaGrammar.ExprRule:
                return children.Count switch
                {
                    1 => IsOperand(children[0]),
                    2 => children[0].Token?.Text is "+" or "-" && IsOperand(children[1]),
                    3 => children[1].Token?.Text.ToLowerInvariant() is "+" or "-" or "*" or "/" or "\\" or "mod" or "^" &&
                        IsOperand(children[0]) && IsOperand(children[2]),
                    _ => false
                };
            case CrystalFormulaGrammar.FuncCallRule:
                return children.Count == 2 && children[0].Token?.Text.ToLowerInvariant() is
                    "abs" or "cdbl" or "fix" or "truncate" or "int" or "round" or "year" or "month" or "day" or "datediff" &&
                    children[1].ChildNodes.All(IsOperand);
            case CrystalFormulaGrammar.FieldRefTerm:
                var name = node.Token.Text.AsSpan(1, node.Token.Text.Length - 2).Trim();
                if (name.Length == 0 || name[0] is '@' or '?' or '#' or '%') return false;
                fields?.Add(name.ToString());
                return true;
            default:
                return node.Term.Name is CrystalFormulaGrammar.NumberTerm or CrystalFormulaGrammar.DateLitTerm
                    or CrystalFormulaGrammar.StringDqTerm or CrystalFormulaGrammar.StringSqTerm;
        }
    }
}
