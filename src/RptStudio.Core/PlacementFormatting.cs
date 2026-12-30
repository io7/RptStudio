using System.Globalization;
using static RptStudio.Core.ObjectPropertySheet;

namespace RptStudio.Core;

public sealed partial class ReportDocument
{
    public ObjectFormatEditor InspectFormat(FormatTarget target)
    {
        if (target.TextElement.HasValue)
        {
            var (owner, _) = WritableScope(target.Scope);
            var element = SelectedTextElement(owner, target);
            string scope = owner.Controls[target.Index].Name + " · " + (element.Index + 1) + ". " + element.Text.Trim();
            return new(scope, element.Entries(owner).Select(e => e.Property).ToArray());
        }
        if (target.CrossTabExpert)
        {
            if (target.ChartExpert || target.IncludeSections) throw new ArgumentException("Choose one expert.");
            var sheet = InspectFormat(target with { CrossTabExpert = false, FormatDialog = false });
            var (owner, scope) = WritableScope(target.Scope);
            var edits = NativeCrossTabEdit.Read(owner, scope, target.Index, out var grid);
            // A grid that RptStudio wrote is edited by writing it again, levels and summary together.
            if (NativeCrossTabLayout.Read(owner, target.Index, grid) is { } written)
                return CrossTabExpert.Describe(sheet, written);
            return CrossTabExpert.Describe(sheet, edits, grid,
                NativeCrossTabColumn.Read(owner, target.Index, grid),
                NativeCrossTabRow.Read(owner, target.Index, grid),
                NativeCrossTabPair.Read(owner, target.Index, grid));
        }
        if (target.ChartExpert)
        {
            var sheet = InspectFormat(target with { ChartExpert = false });
            var chart = sheet.Properties.Where(p => p.Tab == "Chart").ToArray();
            if (!chart.Any(p => p.Key == "ChartFamily")) throw new ArgumentException("Select a chart to open the Chart Expert.");
            var (owner, scope) = WritableScope(target.Scope);
            // Where RptStudio does not print its chart. An on-demand subreport of the main report opens
            // as a report of its own.
            var placements = Layout.Sections.SelectMany(s => s.Objects).Where(o => o.SubreportId == target.Scope).ToArray();
            string? unprinted = null;
            if (target.Scope.Length > 0 && !(placements.Length > 0 && placements.All(o => o.SubreportFormat?.OnDemand == true)))
                unprinted = "in a subreport";
            else if (scope.Sections.FirstOrDefault(s => s.Objects.Any(o => o.FormatIndex == target.Index))?.Name is not ("Report header" or "Report footer"))
                unprinted = "in this section";
            else if (!string.IsNullOrWhiteSpace(scope.GroupSelectionFormula) ||
                scope.Groups.Any(g => g.Order.StartsWith("Top ", StringComparison.Ordinal) || g.Order.StartsWith("Bottom ", StringComparison.Ordinal)))
                unprinted = "with a group selection";
            return new(sheet.Name, ChartExpertRows(owner, owner.Controls[target.Index],
                chart.Select(p => p with { Tab = p.Key is "ChartFamily" or "ChartSubtype" ? "Type" : "Text" }), target.Scope.Length == 0, unprinted).ToArray());
        }
        if (target.Group != null)
        {
            var (groupLayout, group) = PropertyGroup(target);
            IEnumerable<FormatChoice> Choices(IEnumerable<string> source) => source.Select(s => new FormatChoice(s, s));
            var rows = new List<FormatProperty> { Row("GroupField", "Common", "Group field", group.Field) };
            if ((uint)group.HeaderSection < groupLayout.Sections.Count) rows.Add(Row("SectionName", "Common", "Section", groupLayout.Sections[group.HeaderSection].Name));
            string order = group.Order switch { "Specified" => "Specified order", "Formula" => "Determined by formula", "OriginalOrder" => "Original order", _ => group.Order };
            rows.Add(Row("Order", "Group", "Group order", order, group.CanEditOrder ? "choice" : "readonly",
                group.CanEditOrder ? Choices(["Ascending", "Descending"]).ToArray() : null));
            if (group.Interval != null) rows.Add(Row("Interval", "Group", "Group interval", group.Interval,
                group.CanEditInterval ? "choice" : "readonly", group.CanEditInterval ? Choices(group.Intervals!).ToArray() : null));
            return new("Group by " + group.Field, rows);
        }
        if (target.Declaration != null)
        {
            if (target.Scope != "" || target.Index != -1 || target.Section != null || target.Placement != null ||
                Layout.LegacyArchive?.DeclaredControls.Contains(target.Declaration, StringComparer.Ordinal) != true)
                throw new ArgumentException("Choose a declared class in this archive.");
            return new(target.Declaration, [
                Row("ClassName", "Common", "Declared class", target.Declaration),
                Row("ArchiveFormat", "Common", "Archive format", "Pre-Unicode Crystal report"),
                Row("PlacementData", "Common", "Individual placements", "Unavailable in this archive format")]);
        }
        var (part, layout) = WritableScope(target.Scope);
        if (target.Index == -1 && target.Section is int number && (uint)number < layout.Sections.Count)
        {
            var section = layout.Sections[number];
            if (target.Placement == null)
            {
                if (!target.IncludeSections) return SectionFormatting.Inspect(part, section);
                var pages = SectionFormatting.Pages(part, layout);
                return new(section.Name, pages[number].Properties) { Sections = pages };
            }
            if (target.Placement is int place && (uint)place < section.Objects.Count && section.Objects[place] is { FormatIndex: null } obj)
                return DescribePlacement(layout, section, obj, [], target.FormatDialog);
        }
        if (target.Index < 0 || target.Section != null || target.Placement != null)
            throw new ArgumentException("Select a control in this report.");
        var native = new ObjectFormatting(part, target.Index);
        var formats = native.Entries.Select(e => e.Property).ToList();
        if (NativeSubreportFormat.Read(part, native.Control) is { } subreport)
            foreach (var setting in CaptionSettings)
                if (SubreportCaptionProperty(part, subreport, setting) is { } caption) formats.Add(caption);
        foreach (var section in layout.Sections)
            foreach (var obj in section.Objects)
                if (obj.FormatIndex == target.Index) return DescribePlacement(layout, section, obj, formats, target.FormatDialog, NativePictureFormat.Read(part, native.Control));
        return new(native.Control.Name, formats)
        {
            NumberStyles = target.FormatDialog && native.Control.Kind == "Field" &&
                formats.Any(p => p.Tab == "Number" && p.Key != "SystemDefaults")
                ? NumberFormatPresets.All : null
        };
    }

    private static NativeTextElement SelectedTextElement(ReportDefinitionPart part, FormatTarget target)
    {
        if (target.Section == null && target.Group == null && target.Placement == null && target.Declaration == null &&
            !target.ChartExpert && !target.CrossTabExpert && !target.IncludeSections && (uint)target.Index < part.Controls.Count &&
            target.TextElement is int index && part.Controls[target.Index].TextElements is { } elements && (uint)index < elements.Count)
            return elements[index];
        throw new ArgumentException("Select a text element in this report.");
    }

    private (ReportLayout Layout, LayoutGroup Group) PropertyGroup(FormatTarget target)
    {
        var (_, groupLayout) = WritableScope(target.Scope);
        if (target.Index != -1 || target.Section != null || target.Placement != null || target.Declaration != null ||
            groupLayout.Groups.FirstOrDefault(g => g.Id == target.Group) is not { } group)
            throw new ArgumentException("Select a group in this report.");
        return (groupLayout, group);
    }

    private byte[] SetGroupProperties(ObjectFormatChange change)
    {
        var (_, group) = PropertyGroup(change.Target);
        var edits = new DesignChanges();
        foreach (var p in change.Properties)
        {
            if (p.ChangesFormula || p.Value == null) throw new ArgumentException("Choose a group setting.");
            if (p.Key == "Order" && edits.GroupOrders.TryAdd(group.Id, p.Value)) continue;
            if (p.Key == "Interval" && edits.GroupIntervals.TryAdd(group.Id, p.Value)) continue;
            throw new ArgumentException("Specify each writable group property once.");
        }
        return SaveDesign(edits);
    }

    private static ObjectFormatEditor DescribePlacement(ReportLayout layout, LayoutSection section, LayoutObject obj, IReadOnlyList<FormatProperty> formats, bool formatDialog, NativePictureFormat? picture = null)
    {
        var rows = Describe(layout, section, obj, picture);
        if (!formats.Any(p => p.Key == "Suppress"))
        {
            rows.Add(Row("Visibility", "Common", "Suppressed", YesNo(obj.Suppressed)));
            if (!string.IsNullOrWhiteSpace(obj.SuppressFormula)) rows.Add(Row("StoredSuppress", "Common", "Suppress formula", obj.SuppressFormula));
        }
        if (!formats.Any(p => p.Tab == "Font") && obj.Kind is "Text" or "Field" or "Field heading")
        {
            if (obj.FontName is { Length: > 0 } font) rows.Add(Row("StoredFace", "Font", "Font", font));
            if (obj.FontSize is double size) rows.Add(Row("StoredSize", "Font", "Size (points)", size.ToString(CultureInfo.InvariantCulture)));
            if (obj.Color != null) rows.Add(Row("StoredColor", "Font", "Font color", obj.Color));
        }
        IEnumerable<FormatProperty> properties = rows.Where(p => p.Tab == "Common").Concat(formats).Concat(rows.Where(p => p.Tab != "Common"));
        if (formatDialog && obj.Kind is "Text" or "Field heading")
        {
            // SAP's text-object Font tab edits the literal text run. Fields offer conditional fonts.
            properties = properties.Where(p => p.Tab is ("Common" or "Border" or "Font" or "Paragraph" or "Hyperlink")
                    && p.Key is not ("ObjectType" or "SectionName" or "DisplayString"))
                .Select(p => p.Tab == "Font" || p.Key == "SuppressDuplicate"
                    ? p with { ResultType = null, Formula = null, Syntax = null, DefaultValuesForNulls = null } : p);
        }
        // Placement coordinates and bindings remain available in the Properties window.
        if (formatDialog && obj.Kind is "Field" or "Picture" or "BLOB field")
        {
            properties = properties.Where(p => p.Tab is not ("Position" or "Field"));
            if (obj.Kind is "Picture" or "BLOB field")
                properties = properties.OrderBy(p => p.Tab switch { "Common" => 0, "Picture" => 1, _ => 2 });
        }
        if (formatDialog && obj.Kind == "Cross-tab")
            properties = properties.Where(p => p.Tab is "Common" or "Border" or "Hyperlink");
        if (formatDialog && obj.Kind == "Subreport")
            properties = properties.Where(p => p.Key != "Links" && p.Tab is ("Common" or "Border" or "Font" or "Subreport"))
                .OrderBy(p => p.Tab switch { "Common" => 0, "Border" => 1, "Font" => 2, _ => 3 });
        var finalProperties = properties.ToArray();
        bool hasNumberStyles = formatDialog && obj.Kind == "Field" &&
            finalProperties.Any(p => p.Tab == "Number" && p.Key != "SystemDefaults");
        return new(string.IsNullOrEmpty(obj.Name) ? obj.Kind : obj.Name, finalProperties)
        {
            NumberStyles = hasNumberStyles ? NumberFormatPresets.All : null
        };
    }

    private ReportDocument ApplyPlacementProperties(FormatTarget target, IReadOnlyList<PropertyEdit> edits, bool allowDiagonalLines)
    {
        var (part, layout) = WritableScope(target.Scope);
        var control = part.Controls.ElementAtOrDefault(target.Index) ?? throw new ArgumentException("Select a control in this report.");
        if (!controls.TryGetValue(control.Id, out var obj)) throw new ArgumentException("This placement is unavailable.");
        var section = layout.Sections.First(s => s.Objects.Contains(obj));
        var sizing = NativePictureFormat.Read(part, control);
        var supported = Describe(layout, section, obj, sizing).ToDictionary(p => p.Key);
        string? objectName = null, subreportName = null;
        var chartText = new Dictionary<string, string>();
        bool? onDemand = null, suppressBlank = null;
        int? scaleWidth = null, scaleHeight = null;
        var changes = new DesignChanges { AllowDiagonalLines = allowDiagonalLines };
        var bounds = obj.Bounds;
        var drawing = obj.DrawingStyle;
        var grid = obj.CrossTab?.Options;
        DatabasePictureBinding? picture = null;
        foreach (var edit in edits)
        {
            if (edit.ChangesFormula || edit.Value == null || !supported.TryGetValue(edit.Key, out var property) ||
                property.Input == "readonly") throw new ArgumentException("This property is available for inspection only.");
            string value = edit.Value;
            if (property.Choices != null && !property.Choices.Any(c => c.Value == value) ||
                property.Input == "boolean" && value is not ("true" or "false"))
                throw new ArgumentException("Choose a valid " + property.Label.ToLowerInvariant() + ".");
            if (allowDiagonalLines && obj.Kind == "Line" && edit.Key is "Width" or "Height" && value.StartsWith('-'))
                throw new ArgumentException(NativeShapeGeometry.DownwardOnly);
            int Integer() => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                ? n : throw new ArgumentException("Enter a nonnegative whole number for " + property.Label + ".");
            switch (edit.Key)
            {
                case "ObjectName": objectName = value; break;
                case "ReportName": subreportName = value; break;
                case "OnDemand": onDemand = value == "true"; break;
                case "SuppressBlankSubreport": suppressBlank = value == "true"; break;
                case "Left": bounds = bounds with {Left = Integer()}; break;
                case "Top": bounds = bounds with {Top = Integer()}; break;
                case "Width": bounds = bounds with {Width = Integer()}; break;
                case "Height": bounds = bounds with {Height = Integer()}; break;
                case "ScaleWidth": scaleWidth = sizing!.Width!.ParsePercent(value); break;
                case "ScaleHeight": scaleHeight = sizing!.Height!.ParsePercent(value); break;
                case "Caption" when obj.Chart?.CanEditText("Caption") == true:
                case "Subtitle" or "Footnote" or "CategoryAxis" or "ValueAxis":
                    if (value != property.Value) chartText.Add(edit.Key, value);
                    break;
                case "Caption": changes.Labels.Add(obj.Id, value); break;
                case "SourceField" when obj.DatabasePictureIndex is int index: picture = new(target.Scope, index, value); break;
                case "SourceField": changes.Bindings.Add(obj.Id, value); break;
                case "StrokePattern": drawing = drawing! with {Pattern = Integer()}; break;
                case "StrokeWidth": drawing = drawing! with {WidthTwips = Integer()}; break;
                case "ShowGrid": grid = grid! with {ShowGrid = value == "true"}; break;
                case "RowTotals": grid = grid! with {RowGrandTotals = value == "true"}; break;
                case "ColumnTotals": grid = grid! with {ColumnGrandTotals = value == "true"}; break;
            }
        }
        void CheckSize(int? scale, NativePictureFormat.Axis? axis, string key, int size)
        {
            if (scale.HasValue && edits.Any(e => e.Key == key) && axis!.Dimension(scale.Value) != size)
                throw new ArgumentException("The picture size and scale disagree. Enter one value for each axis.");
        }
        CheckSize(scaleWidth, sizing?.Width, "Width", bounds.Width);
        CheckSize(scaleHeight, sizing?.Height, "Height", bounds.Height);
        // The scale edit writes the exact percentage and its rounded frame dimension together.
        if (scaleWidth.HasValue) bounds = bounds with { Width = obj.Bounds.Width };
        if (scaleHeight.HasValue) bounds = bounds with { Height = obj.Bounds.Height };
        if (bounds != obj.Bounds) changes.Bounds.Add(obj.Id, bounds);
        if (drawing != null && drawing != obj.DrawingStyle) changes.DrawingStyles.Add(obj.Id, drawing);
        if (grid != null && grid != obj.CrossTab?.Options) changes.Grids.Add(obj.Id, grid);
        var edited = Open(SaveDesign(changes));
        if (chartText.Count > 0)
        {
            var (after, _) = edited.WritableScope(target.Scope);
            edited = Open(edited.WriteContents(after, ChartDefinition.WriteText(after, after.Controls[target.Index], chartText)));
        }
        if (scaleWidth.HasValue && scaleWidth != sizing?.Width?.Scale || scaleHeight.HasValue && scaleHeight != sizing?.Height?.Scale)
        {
            var (after, _) = edited.WritableScope(target.Scope);
            var selected = after.Controls[target.Index];
            var format = NativePictureFormat.Read(after, selected)!;
            edited = Open(edited.WriteContents(after, format.WithScale(after, selected, scaleWidth, scaleHeight)));
        }
        if (onDemand.HasValue && onDemand != obj.SubreportFormat?.OnDemand ||
            suppressBlank.HasValue && suppressBlank != obj.SubreportFormat?.SuppressBlank)
        {
            var (after, _) = edited.WritableScope(target.Scope);
            var format = NativeSubreportFormat.Read(after, after.Controls[target.Index])
                ?? throw new ArgumentException("The subreport placement settings are unavailable.");
            edited = Open(edited.WriteContents(after, format.Write(after, onDemand, suppressBlank)));
        }
        if (subreportName != null && subreportName != obj.StoredSubreportName)
        {
            NativeSubreport.ValidateName(subreportName);
            if (layout.Sections.SelectMany(s => s.Objects).Any(p => p.Kind == "Subreport" && p.SubreportId != obj.SubreportId &&
                NativeSubreport.HasName(p, subreportName)))
                throw new ArgumentException("Choose a unique subreport name in this report.");
            var (child, _) = edited.WritableScope(obj.SubreportId!);
            edited = Open(edited.WriteContents(child, NativeSubreport.Rename(child, subreportName)));
        }
        if (picture != null) edited = Open(edited.SetDatabasePictureField(picture));
        if (objectName == null || objectName == obj.Name) return edited;
        ValidateControlName(layout, objectName, obj);
        var (renamedPart, _) = edited.WritableScope(target.Scope);
        var placement = renamedPart.Controls[target.Index];
        if (placement.ObjectName == null) throw new ArgumentException("The object name is unavailable in this report.");
        return Open(edited.WriteContents(renamedPart, placement.ObjectName.Rename(renamedPart, placement.Start, objectName, placement.Kind == "Field")));
    }
}
