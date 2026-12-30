namespace RptStudio.Core;

internal static class CrossTabExpert
{
    internal static ObjectFormatEditor Describe(ObjectFormatEditor sheet,
        IReadOnlyList<NativeCrossTabEdit> calculations, CrossTabDefinition? grid,
        NativeCrossTabColumn? column, NativeCrossTabRow? row = null, NativeCrossTabPair? pair = null)
    {
        var properties = sheet.Properties.Where(p => p.Tab == "Cross-tab").Select(p => p.Key switch {
            NativeCrossTabRow.Key when row != null => row.Describe(p) with { Tab = "Cross-Tab" },
            NativeCrossTabColumn.Key when column != null => column.Describe(p) with { Tab = "Cross-Tab" },
            "Measures" when pair != null => pair.Property,
            "Measures" => p with { Tab = "Cross-Tab", Label = "Summarized fields" },
            "ShowGrid" => p with { Tab = "Customize Style" },
            "RowTotals" => Suppression(p, "SuppressRowGrandTotals", "Suppress row grand totals"),
            "ColumnTotals" => Suppression(p, "SuppressColumnGrandTotals", "Suppress column grand totals"),
            _ => p with { Tab = "Cross-Tab" }
        }).ToArray();
        if (!properties.Any(p => p.Key == "RowFields")) throw new ArgumentException("Select a cross-tab to open the Cross-Tab Expert.");
        // A saved pair has a single source selector. If its custom cells prevent rebinding,
        // the independently editable plain Sum can still offer its original calculations.
        if (pair != null || calculations.Count == 0 || grid == null) return new(sheet.Name, properties);

        // Do not show the saved calculation next to a different pending selection.
        var editable = calculations.Select(c => c.Index).ToHashSet();
        var others = grid.Measures.Where((_, i) => !editable.Contains(i)).Select(m => m.Label).ToArray();
        var rows = properties.Where(p => p.Key != "Measures").ToList();
        rows.AddRange(calculations.SelectMany(c => c.Properties()));
        if (others.Length > 0)
            rows.Add(properties.Single(p => p.Key == "Measures") with
                { Label = "Other summaries", Value = string.Join("\n", others) });
        return new(sheet.Name, rows);
    }

    // The levels and the summary of a grid that RptStudio wrote. The read-only lists stay as a summary.
    internal static ObjectFormatEditor Describe(ObjectFormatEditor sheet, NativeCrossTabLayout grid)
    {
        var properties = Describe(sheet, [], null, null).Properties.Where(p => p.Key != "Measures").ToList();
        int at = properties.FindLastIndex(p => p.Tab == "Cross-Tab") + 1;
        properties.InsertRange(at, grid.Properties());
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
