using System.Globalization;

namespace RptStudio.Core;

internal static class ObjectPropertySheet
{
    internal static readonly HashSet<string> EditableKeys =
        ["ObjectName", "Left", "Top", "Width", "Height", "ScaleWidth", "ScaleHeight", "Caption", "Subtitle", "Footnote", "CategoryAxis", "ValueAxis", "SourceField", "ReportName", "OnDemand", "SuppressBlankSubreport", "StrokePattern", "StrokeWidth", "ShowGrid", "RowTotals", "ColumnTotals"];

    internal static FormatProperty Row(string key, string tab, string label, string value, string input = "readonly", IReadOnlyList<FormatChoice>? choices = null) =>
        new(key, tab, label, value, input, choices, null, null, null);

    internal static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
    internal static string YesNo(bool value) => value ? "Yes" : "No";

    internal static List<FormatProperty> Describe(ReportLayout layout, LayoutSection section, LayoutObject obj, NativePictureFormat? picture = null)
    {
        bool native = obj.FormatIndex.HasValue;
        var rows = new List<FormatProperty>();
        void Add(string key, string tab, string label, string? value, string input = "readonly", IReadOnlyList<FormatChoice>? choices = null)
        {
            if (value != null) rows.Add(Row(key, tab, label, value, native ? input : "readonly", native ? choices : null));
        }
        rows.Add(Row("ObjectName", "Common", "Object name", obj.CanRename || obj.Name.Length > 0 ? obj.Name : "Unnamed", obj.CanRename ? "text" : "readonly"));
        Add("ObjectType", "Common", "Object type", obj.Kind);
        Add("SectionName", "Common", "Section", section.Name);
        if (obj.GridId != null)
            Add("ParentGrid", "Common", "Cross-tab", section.Objects.FirstOrDefault(o => o.Id == obj.GridId)?.Name);
        var box = obj.Bounds;
        string horizontal = obj.CanSetBounds ? "number" : "readonly";
        string vertical = obj.VerticalBoundsReadOnly ? "readonly" : horizontal;
        Add("Left", "Position", "Left (twips)", Number(box.Left), horizontal);
        Add("Top", "Position", "Top (twips)", Number(box.Top), vertical);
        string sizeTab = obj.Kind is "Picture" or "BLOB field" or "OLE object" ? "Picture" : "Position";
        Add("Width", sizeTab, "Width (twips)", Number(box.Width), horizontal);
        Add("Height", sizeTab, "Height (twips)", Number(box.Height), vertical);
        void Scale(string key, string label, NativePictureFormat.Axis? axis, string access)
        {
            if (axis != null) rows.Add(Row(key, "Picture", label, axis.Percent, access == "readonly" ? access : "percent")
                with { UnscaledTwips = axis.UnscaledTwips });
        }
        Scale("ScaleWidth", "Scale width (%)", picture?.Width, horizontal);
        Scale("ScaleHeight", "Scale height (%)", picture?.Height, vertical);

        string tab = obj.Kind switch { "BLOB field" => "Picture", "OLE object" => "OLE", "Field heading" => "Text", _ => obj.Kind };
        bool caption = obj.Kind is "Text" or "Field heading" or "Map" or "Chart";
        if (caption) Add("Caption", tab, obj.Kind is "Chart" or "Map" ? "Title" : "Text", obj.Text, obj.Editable ? "text" : "readonly");
        if (obj.MapValue != null) Add("MapValue", tab, "Value", obj.MapValue);
        if (obj.Binding is { Length: > 0 } source)
        {
            var sources = obj.DatabasePictureIndex != null ? layout.ReportFields.Where(f => f.Kind == "Database picture").Select(f => f.Source) :
                obj.BindingType != null ? layout.Bindings.Where(f => f.Type == obj.BindingType).Select(f => f.Source) : [];
            var choices = sources.Distinct(StringComparer.OrdinalIgnoreCase).Select(s => new FormatChoice(s, s)).ToArray();
            Add("SourceField", tab, obj.Kind == "BLOB field" ? "Picture field" : "Source field", source,
                choices.Length > 0 ? "choice" : "readonly", choices.Length > 0 ? choices : null);
        }
        if (obj.Stroke is { } stroke)
        {
            var style = obj.DrawingStyle;
            string[] patterns = ["None", "Single", "Double", "Dashed", "Dotted"];
            int pattern = style?.Pattern ?? stroke.Style;
            Add("StrokePattern", tab, "Line style", style == null && (uint)pattern < patterns.Length ? patterns[pattern] : Number(pattern),
                style != null ? "choice" : "readonly", style == null ? null : patterns.Select((p,i) => new FormatChoice(Number(i), p))
                    .Where(c => !obj.IsDiagonal || c.Value is "1" or "3" or "4").ToArray());
            Add("StrokeWidth", tab, "Line width (twips)", Number(style?.WidthTwips ?? stroke.Twips), style != null ? "number" : "readonly");
            if (stroke.EndSection is int end && (uint)end < layout.Sections.Count)
            {
                Add("EndSection", tab, "End section", layout.Sections[end].Name);
                Add("EndBottom", tab, "End position (twips)", Number(stroke.EndBottom));
            }
        }
        if (obj.Chart is { } chart)
        {
            Add("ChartFamily", tab, "Chart type", chart.Family);
            Add("ChartSubtype", tab, "Stored subtype", Number(chart.Subtype));
            void ChartText(string key, string label, string value) => Add(key, tab, label, value, chart.CanEditText(key) ? "text" : "readonly");
            ChartText("Subtitle", "Subtitle", chart.Subtitle);
            ChartText("Footnote", "Footnote", chart.Footnote);
            ChartText("CategoryAxis", "Group title", chart.CategoryAxis);
            ChartText("ValueAxis", "Data title", chart.ValueAxis);
        }
        if (obj.PictureId != null && layout.Pictures.TryGetValue(obj.PictureId, out var image))
        {
            if (image.Ole is { } ole)
            {
                Add("OleStorage", tab, "Stored as", ole.Linked ? "Linked object" : "Embedded object");
                Add("OleType", tab, "Object type", ole.Type);
                if (ole.Linked) Add("OleSource", tab, "Linked file", ole.Source ?? "Not readable");
            }
            Add("ImageType", tab, "Stored preview", image.StoredMimeType ?? "Unavailable");
            if (image.Size is { } size)
            {
                Add("PixelWidth", tab, "Image width (px)", Number(size.Width));
                Add("PixelHeight", tab, "Image height (px)", Number(size.Height));
            }
        }
        if (obj.Kind == "Subreport")
        {
            string name = obj.StoredSubreportName ?? "";
            Add("ReportName", tab, "Subreport name", name.Length > 0 || obj.CanRenameSubreport ? name : "Not stored",
                obj.CanRenameSubreport ? "text" : "readonly");
            if (obj.SubreportFormat is { } sub)
            {
                Add("OnDemand", tab, "On-demand subreport", sub.OnDemand ? "true" : "false", "boolean");
                if (sub.SuppressBlank is bool blank)
                    Add("SuppressBlankSubreport", tab, "Suppress blank subreport", blank ? "true" : "false", "boolean");
            }
            if (obj.SubreportLinks is { Count: > 0 } links)
                Add("Links", tab, "Linked fields", string.Join("\n", links.Select(l => l.Source + " → " + l.Parameter)));
        }
        if (obj.CrossTab is { } grid)
        {
            static string Axes(IEnumerable<CrossTabAxis> axes) => string.Join("\n", axes.Select(a => a.Period == null ? a.Field : a.Field + " (" + a.Period + ")"));
            Add("RowFields", tab, "Rows", Axes(grid.Rows));
            Add("ColumnFields", tab, "Columns", Axes(grid.Columns));
            Add("Measures", tab, "Summaries", string.Join("\n", grid.Measures.Select(m => m.Label)));
            void Option(string key, string label, bool value) =>
                Add(key, tab, label, grid.CanEditOptions ? (value ? "true" : "false") : YesNo(value), grid.CanEditOptions ? "boolean" : "readonly");
            Option("ShowGrid", "Grid lines", grid.Options.ShowGrid);
            Option("RowTotals", "Row totals", grid.Options.RowGrandTotals);
            Option("ColumnTotals", "Column totals", grid.Options.ColumnGrandTotals);
        }
        if (obj.OlapGrid is { } cube)
        {
            Add("RowLevels", tab, "Row levels", string.Join("\n", cube.Rows));
            Add("ColumnLevels", tab, "Column levels", string.Join("\n", cube.Columns));
            Add("CubeFilters", tab, "Filters", string.Join("\n", cube.Filters.Select(f => f.Member == null ? f.Dimension : f.Dimension + " = " + f.Member)));
            Add("DataCells", tab, "Data cell definitions", Number(cube.DataCells));
        }
        else if (obj.Kind == "OLAP grid") Add("CubeLayout", tab, "Cube layout", obj.Detail);
        return rows;
    }
}
