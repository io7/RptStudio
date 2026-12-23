using System.Text;
using System.Xml.Linq;

namespace RptStudio.Printing;

// The print variable pass records these RDL expressions before pagination.
// Record and group marks use conditions or row numbers. Section marks use text flags.
internal static class PrintBreakExpressions
{
    // A row of no height whose rectangle ends the page. It prints nothing, and with New Page Before
    // it stands on the old page with the record of the next.
    internal static bool IsBreakRow(XElement row, XNamespace ns) => (string?)row.Element(ns + "Height") == "0pt" &&
        row.Elements(ns + "TableCells").Elements(ns + "TableCell").Elements(ns + "ReportItems").Elements(ns + "Rectangle")
            .Elements(ns + "PageBreakAtEnd").Any(IsTrue);

    internal static string AfterSectionRow(XElement row, XNamespace ns)
    {
        // A Details row of zero height that holds a page break prints only when the page breaks after the record. The
        // last visible row of a group footer is followed by its group's page break.
        var footerGrouping = row.Parent?.Parent is { } footer && footer.Name == ns + "Footer" &&
            !row.ElementsAfterSelf(ns + "TableRow").Any(r => !IsAlwaysHidden(r, ns))
            ? footer.Parent?.Element(ns + "Grouping") : null;
        return (string?)row.Element(ns + "Height") == "0pt" && row.Descendants(ns + "Rectangle").Elements(ns + "PageBreakAtEnd").Any(IsTrue)
            ? "\"1\""
            : footerGrouping?.Element(ns + "PageBreakAtEnd") is { } atEnd && IsTrue(atEnd)
                ? BreakConditionExpr(footerGrouping.Element(ns + "PageBreakCondition")?.Value)
                : "\"0\"";
    }

    // The condition under which the page breaks after a Details record, or null when it never does. A stored New Page
    // After is a page break on the record's Details grouping, which breaks after every record without a condition. A
    // stored New Page Before is a page break at the start of that grouping: every record but the first starts a page, so
    // the page also breaks after every record (SAP SP40 dx_detnpb_hide_a2: a hidden R2 uses up the symbol of R3's page).
    // A New Page After or New Page Before formula is a hidden zero-height row with a page break, shown when the formula
    // is true; the rows after the record's own row break the page before the next record.
    internal static string? AfterRecord(XElement cell, XNamespace ns)
    {
        var conditions = new List<string>();
        var row = cell.Ancestors(ns + "TableRow").FirstOrDefault();
        foreach (var next in row?.ElementsAfterSelf(ns + "TableRow") ?? [])
        {
            if (!IsBreakRow(next, ns)) continue;
            string hidden = next.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value.Trim() ?? "";
            if (hidden.StartsWith('=')) conditions.Add("Not (" + hidden[1..] + ")");
            else if (!string.Equals(hidden, "true", StringComparison.OrdinalIgnoreCase)) conditions.Add("True");
        }
        var grouping = cell.Ancestors(ns + "Details").FirstOrDefault()?.Element(ns + "Grouping");
        if (grouping?.Element(ns + "PageBreakAtEnd") is { } atEnd && IsTrue(atEnd))
        {
            string? condition = grouping.Element(ns + "PageBreakCondition")?.Value.Trim();
            if (string.IsNullOrEmpty(condition)) conditions.Add("True");
            else if (condition.StartsWith('=')) conditions.Add(condition[1..]);
            else if (!string.Equals(condition, "false", StringComparison.OrdinalIgnoreCase)) conditions.Add("True");
        }
        if (grouping?.Element(ns + "PageBreakAtStart") is { } atStart && IsTrue(atStart) && grouping.Element(ns + "PageBreakCondition") == null)
            conditions.Add("True");
        // A group break at the end of a group fires after its last Details record even when the footer is suppressed
        // statically or by formula. When a footer prints, its own higher-order section mark takes precedence.
        var groups = cell.Ancestors(ns + "Table").FirstOrDefault()?.Element(ns + "TableGroups")?.Elements(ns + "TableGroup");
        foreach (var group in groups ?? [])
        {
            var groupGrouping = group.Element(ns + "Grouping");
            if (groupGrouping?.Element(ns + "PageBreakAtEnd") is not { } groupEnd || !IsTrue(groupEnd)) continue;
            if ((string?)groupGrouping.Attribute("Name") is not { Length: > 0 } groupName) continue;
            string lastInGroup = $"RowNumber(\"{groupName}\") = CountRows(\"{groupName}\")";
            string? cond = groupGrouping.Element(ns + "PageBreakCondition")?.Value.Trim();
            if (string.IsNullOrEmpty(cond)) conditions.Add(lastInGroup);
            else if (cond.StartsWith('=')) conditions.Add($"({lastInGroup}) AndAlso ({cond[1..]})");
            else if (!string.Equals(cond, "false", StringComparison.OrdinalIgnoreCase)) conditions.Add(lastInGroup);
        }
        return conditions.Count == 0 ? null : string.Join(" OrElse ", conditions.Select(c => "(" + c + ")"));
    }

    private static bool IsAlwaysHidden(XElement row, XNamespace ns) =>
        string.Equals(row.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    internal static string? BeforeGroupRow(XElement cell, XNamespace ns)
    {
        // Record the 1-based start row of the outermost group whose break fired before this group started:
        // either PageBreakAtStart (evaluated in the group's first-record context) or an unconditional PageBreakAtEnd
        // (which separates consecutive groups even if both adjacent records across the boundary are hidden).
        // A group's first record is always positive. Use the next level as the false arm of
        // each test so a nested group never has to repeat the entire outer expression.
        var expression = new StringBuilder();
        int depth = 0;
        var groups = cell.Ancestors(ns + "Table").FirstOrDefault()?.Element(ns + "TableGroups")?.Elements(ns + "TableGroup");
        foreach (var group in groups ?? [])
        {
            var groupGrouping = group.Element(ns + "Grouping");
            if ((string?)groupGrouping?.Attribute("Name") is not { Length: > 0 } groupName) continue;
            bool atStart = groupGrouping.Element(ns + "PageBreakAtStart") is { } s && IsTrue(s);
            bool atEnd = groupGrouping.Element(ns + "PageBreakAtEnd") is { } e && IsTrue(e);
            string? cond = groupGrouping.Element(ns + "PageBreakCondition")?.Value.Trim();
            string startRow = $"(RowNumber(Nothing) - RowNumber(\"{groupName}\") + 1)";
            string condition;
            if (atStart)
            {
                if (string.Equals(cond, "false", StringComparison.OrdinalIgnoreCase)) continue;
                if (cond?.StartsWith('=') != true)
                    return expression.Append(startRow).Append(')', depth).ToString();
                condition = System.Text.RegularExpressions.Regex.Replace(
                    cond[1..].Trim(),
                    @"\bFields!([A-Za-z0-9_]+)\.Value\b",
                    $"First(Fields!$1.Value, \"{groupName}\")");
            }
            else if (atEnd && (string.IsNullOrEmpty(cond) || (!cond.StartsWith('=') && !string.Equals(cond, "false", StringComparison.OrdinalIgnoreCase))))
            {
                // Unconditional PageBreakAtEnd fires before every group after the first.
                condition = $"{startRow} > 1";
            }
            else continue;
            expression.Append("IIf(").Append(condition).Append(", ").Append(startRow).Append(", ");
            depth++;
        }
        return depth == 0 ? null : expression.Append('0').Append(')', depth).ToString();
    }

    private static string BreakConditionExpr(string? raw)
    {
        string? cond = raw?.Trim();
        if (string.IsNullOrEmpty(cond)) return "\"1\"";
        if (cond.StartsWith('=')) return $"IIf({cond[1..]}, \"1\", \"0\")";
        return string.Equals(cond, "false", StringComparison.OrdinalIgnoreCase) ? "\"0\"" : "\"1\"";
    }

    private static bool IsTrue(XElement element) => string.Equals(element.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase);
}
