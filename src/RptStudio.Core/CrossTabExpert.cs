namespace RptStudio.Core;

internal static class CrossTabExpert
{
    internal static ObjectFormatEditor Describe(ObjectFormatEditor sheet)
    {
        var properties = sheet.Properties.Where(p => p.Tab == "Cross-tab").Select(p => p.Key switch {
            "Measures" => p with { Tab = "Cross-Tab", Label = "Summarized fields" },
            "ShowGrid" => p with { Tab = "Customize Style" },
            "RowTotals" => Suppression(p, "SuppressRowGrandTotals", "Suppress row grand totals"),
            "ColumnTotals" => Suppression(p, "SuppressColumnGrandTotals", "Suppress column grand totals"),
            _ => p with { Tab = "Cross-Tab" }
        }).ToArray();
        if (!properties.Any(p => p.Key == "RowFields")) throw new ArgumentException("Select a cross-tab to open the Cross-Tab Expert.");
        return new(sheet.Name, properties);
    }

    private static FormatProperty Suppression(FormatProperty property, string key, string label) =>
        property with { Key = key, Tab = "Customize Style", Label = label,
            Value = property.Value switch { "Yes" => "No", "No" => "Yes", _ => Invert(property.Value) } };

    private static string Invert(string? value) => value switch {
        "true" => "false", "false" => "true", _ => throw new ArgumentException("Choose whether to suppress the grand totals.")
    };

    internal static ObjectFormatChange Translate(ObjectFormatChange change, ObjectFormatEditor sheet)
    {
        if (change.OtherSections != null || change.Properties.Any(e => e.ChangesFormula ||
            !sheet.Properties.Any(p => p.Key == e.Key && p.Input == "boolean")))
            throw new ArgumentException("Choose an editable cross-tab style setting.");
        var settings = change.Properties.Select(e => e.Key switch {
            "SuppressRowGrandTotals" => e with { Key = "RowTotals", Value = Invert(e.Value) },
            "SuppressColumnGrandTotals" => e with { Key = "ColumnTotals", Value = Invert(e.Value) },
            _ => e
        }).ToArray();
        return change with { Target = change.Target with { CrossTabExpert = false }, Properties = settings };
    }
}
