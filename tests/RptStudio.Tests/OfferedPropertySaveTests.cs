using System.Globalization;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

// Every value the Properties window or the Format Editor offers for an object or a section is saved
// and read back after the report is opened again, and so is every formula the Format Editor offers.
// A refusal is allowed: the editors show its message and the report keeps its value.
public sealed class OfferedPropertySaveTests
{
    private static byte[] Report()
    {
        var bytes = ReportDocument.CreateFromTable("customer", [
            new("name", TableColumnType.Text), new("credit_limit", TableColumnType.Decimal), new("tier", TableColumnType.Text)]);
        var doc = ReportDocument.Open(bytes);
        int Section(string name) => doc.Layout.Sections.ToList().FindIndex(s => s.Name == name);
        void Insert(NewControl control) { bytes = doc.InsertControl(control); doc = ReportDocument.Open(bytes); }
        Insert(new("", Section("Report header"), "Text", "Heading", new(200, 40, 3000, 260), "Customers"));
        Insert(new("", Section("Report header"), "Line", "Rule", new(200, 400, 3000, 0)));
        Insert(new("", Section("Report header"), "Box", "Frame", new(3600, 40, 1800, 500)));
        Insert(new("", Section("Details"), "Field", "Name", new(200, 0, 2600, 240)) { Binding = "customer.name" });
        Insert(new("", Section("Details"), "Field", "Credit", new(3000, 0, 2000, 240)) { Binding = "customer.credit_limit" });
        Insert(new("", Section("Report footer"), "Subreport", "Child", new(200, 0, 3000, 600)) { CreateSubreport = true, ReportName = "Child" });
        var child = doc.Layout.Subreports.Single();
        Insert(new(child.Id, 0, "Text", "ChildHeading", new(100, 40, 2000, 240), "Lines"));
        return bytes;
    }

    public static TheoryData<string> Targets()
    {
        var data = new TheoryData<string>();
        var doc = ReportDocument.Open(Report());
        foreach (var (scope, layout) in new[] { ("", doc.Layout) }.Concat(doc.Layout.Subreports.Select(s => (s.Id, s.Layout))))
            for (int i = 0; i < layout.Sections.Count; i++)
            {
                data.Add($"{scope}|{i}|");
                for (int j = 0; j < layout.Sections[i].Objects.Count; j++) data.Add($"{scope}|{i}|{j}");
            }
        return data;
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void EveryOfferedValueAndFormulaIsSavedAndReadBack(string where)
    {
        var parts = where.Split('|');
        var doc = ReportDocument.Open(Report());
        var layout = parts[0].Length == 0 ? doc.Layout : doc.Layout.Subreports.Single(s => s.Id == parts[0]).Layout;
        int section = int.Parse(parts[1], CultureInfo.InvariantCulture);
        FormatTarget target;
        if (parts[2].Length == 0) target = new(parts[0], Section: section);
        else
        {
            var obj = layout.Sections[section].Objects[int.Parse(parts[2], CultureInfo.InvariantCulture)];
            target = obj.FormatIndex is int index ? new(parts[0], index) : new(parts[0], Section: section, Placement: int.Parse(parts[2], CultureInfo.InvariantCulture));
        }
        var failures = new List<string>();
        var dialog = target.Section != null && target.Placement == null ? target with { IncludeSections = true } : target with { FormatDialog = true };
        foreach (var (sheet, inspect) in new[] { ("Properties", target), ("Format Editor", dialog) })
            foreach (var property in doc.InspectFormat(inspect).Properties)
            {
                if (property.Input is not ("readonly" or "formula") && Other(property) is { } value)
                    Check(sheet, inspect, property.Key, new(property.Key, value), after => after?.Value == value, failures, doc);
                if (sheet == "Format Editor" && property.ResultType != null && FormulaFor(property) is { } formula)
                    Check(sheet, inspect, property.Key, new(property.Key, Formula: formula, Syntax: "Crystal"),
                        after => after?.Formula?.Trim() == formula, failures, doc);
            }
        Assert.Empty(failures);
    }

    private static void Check(string sheet, FormatTarget inspect, string key, PropertyEdit edit, Func<FormatProperty?, bool> saved,
        List<string> failures, ReportDocument doc)
    {
        byte[] bytes;
        try { bytes = doc.SetObjectFormat(new(inspect, [edit])); }
        catch (ArgumentException) { return; }
        var after = ReportDocument.Open(bytes).InspectFormat(inspect).Properties.FirstOrDefault(p => p.Key == key);
        if (!saved(after)) failures.Add($"{sheet} {key}: set {edit.Value ?? edit.Formula}, reads {after?.Value ?? after?.Formula ?? "nothing"}");
    }

    private static string? Other(FormatProperty p)
    {
        string current = p.Value ?? "";
        return p.Input switch
        {
            "choice" => p.Choices?.FirstOrDefault(c => c.Value != current)?.Value,
            "boolean" => current == "true" ? "false" : "true",
            "number" when int.TryParse(current, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) =>
                (p.Key == "MaxLines" ? n + 1 : p.Key == "StrokeWidth" ? n + 40 : n + 240).ToString(CultureInfo.InvariantCulture),
            "number" => "240",
            "text" => p.Key switch
            {
                "Hyperlink" => "https://example.com/saved",
                "ThousandsSymbol" or "DecimalSymbol" => current == ";" ? ":" : ";",
                _ => current + "Zq"
            },
            "color" => current == "#FF0000" ? "#00AA00" : "#FF0000",
            "fill" => current == "#FFFF00" ? "#00FFFF" : "#FFFF00",
            "font" => current == "Courier New" ? "Arial" : "Courier New",
            "size" when double.TryParse(current, NumberStyles.Float, CultureInfo.InvariantCulture, out var size) => (size + 6).ToString(CultureInfo.InvariantCulture),
            "size" => "16",
            "percent" => "150",
            _ => null
        };
    }

    private static string? FormulaFor(FormatProperty p) => p.ResultType switch
    {
        "Boolean" => p.Value == "true" ? "false" : "true",
        "Number" when p.Input is "color" or "fill" => "255",
        "Number" when p.Choices?.FirstOrDefault(c => c.Value != p.Value) is { } choice => choice.Value,
        "Number" => p.Key is "DeltaX" or "DeltaWidth" ? "720" : "2",
        "String" when p.Key == "FontName" => "\"Courier New\"",
        "String" when p.Key == "Hyperlink" => "\"https://example.com/formula\"",
        "String" => "\"Zq\"",
        _ => null
    };
}
