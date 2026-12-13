using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private readonly Action<TemplatePictureBinding> setPictureBinding;
    private readonly Label pictureFieldLabel = new() { Content = "_Picture field", Padding = new Thickness(0, 0, 0, 4) };
    private readonly StackPanel previewPanel = new() { Visibility = Visibility.Collapsed };
    private readonly ComboBox previewMeasures = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly StackPanel measurePanel = new();
    private readonly TextBox previewRows = new() { AcceptsReturn = true, MaxLength = 1024 * 1024,
        MinLines = 2, MaxLines = 4, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly ListView previewTable = new() { MaxHeight = 150, Visibility = Visibility.Collapsed };
    private readonly TextBlock previewError = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button calculate = new() { Content = "Calculate preview" };
    private readonly Button deleteControlButton = new() { Content = "Delete control", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };

    private void OpenSelectedSubreport()
    {
        if (selected?.SubreportId is not string id) return;
        var target = documents.Items.Cast<TemplateSubreport>().FirstOrDefault(d => d.Id == id);
        if (target != null) documents.SelectedItem = target;
    }

    private void BuildInspector(StackPanel inspector)
    {
        formatObjectButton.Click += (_, _) => _ = OpenObjectFormatAsync();
        AutomationProperties.SetAutomationId(formatObjectButton, "RptStudioFormatObject");
        inspector.Children.Add(formatObjectButton);
        BuildGroupInspector(inspector);
        BuildSuppressInspector(inspector);
        BuildFormatRulesInspector(inspector);
        BuildFontSelector(inspector);
        BuildDrawingInspector(inspector);
        openSubreport.Margin = new Thickness(0, 4, 0, 0);
        AutomationProperties.SetAutomationId(openSubreport, "RptStudioOpenSubreport");
        openSubreport.Click += (_, _) => OpenSelectedSubreport();
        pictureFieldLabel.Target = bindings;
        inspector.Children.Add(pictureFieldLabel);
        AutomationProperties.SetAutomationId(bindings, "RptStudioBinding");
        bindings.SelectionChanged += (_, _) =>
        {
            if (updating || readOnly || selected is not { } obj || bindings.SelectedItem is not string source) return;
            if (obj.DatabasePictureIndex is int index)
            {
                if (showingPreview || string.Equals(source, obj.Binding, StringComparison.OrdinalIgnoreCase)) return;
                setPictureBinding(new TemplatePictureBinding { Scope = Selection.Scope, PictureIndex = index, Source = source });
                // A declined edit or a writer error leaves the previous source selected.
                if (ReferenceEquals(selected, obj))
                {
                    updating = true;
                    bindings.SelectedItem = obj.Binding;
                    updating = false;
                }
                return;
            }
            if (obj.BindingType == null) return;
            if (source == (edits.Bindings.TryGetValue(obj.Id, out var value) ? value : obj.Binding)) return;
            bool dirty = IsDirty;
            if (!dirty && source != obj.Binding && !canEdit()) { Select(obj); return; }
            ClearGroupHistory();
            if (obj.Binding == source) edits.Bindings.Remove(obj.Id); else edits.Bindings[obj.Id] = source;
            visuals[obj].Text.Text = TextOf(obj);
            if (dirty != IsDirty) dirtyChanged(IsDirty);
        };
        inspector.Children.Add(bindings);
        inspector.Children.Add(openSubreport);
        AutomationProperties.SetAutomationId(openLinks, "RptStudioOpenSubreportLinks");
        openLinks.Click += (_, _) => OpenSubreportLinks();
        inspector.Children.Add(openLinks);
        string[] names = { "Left", "Top", "Width", "Height" };
        for (int i = 0; i < names.Length; i++)
        {
            var input = coordinates[i] = new TextBox { Width = 56, VerticalContentAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(input, names[i] + " in twips");
            AutomationProperties.SetAutomationId(input, "RptStudioPosition" + names[i]);
            AddPropertyField(geometry, names[i], input);
        }
        var apply = new Button { Content = "Apply position and size", Margin = new Thickness(0, 0, 0, 4), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(apply, "RptStudioApplyBounds");
        apply.Click += (_, _) => ApplyBounds();
        geometry.Margin = new Thickness(0, 8, 0, 0);
        geometry.ToolTip = "Position and size in twips (1,440 twips = 1 inch)";
        geometry.Children.Add(apply);
        inspector.Children.Add(geometry);
        AutomationProperties.SetAutomationId(gridLines, "RptStudioGridLines");
        foreach (var check in new[] { gridLines, rowTotals, columnTotals })
        {
            check.Margin = new Thickness(0, 4, 10, 0);
            check.Checked += (_, _) => ApplyGrid();
            check.Unchecked += (_, _) => ApplyGrid();
            gridOptions.Children.Add(check);
        }
        var preview = new Button { Content = "Preview with JSON data…" };
        AutomationProperties.SetAutomationId(preview, "RptStudioShowGridPreview");
        preview.Click += (_, _) =>
        {
            previewPanel.Visibility = previewPanel.IsVisible ? Visibility.Collapsed : Visibility.Visible;
            if (previewPanel.Visibility == Visibility.Visible) previewRows.Focus();
        };
        gridOptions.Children.Add(preview);
        inspector.Children.Add(gridOptions);

        AutomationProperties.SetAutomationId(previewMeasures, "RptStudioPreviewMeasures");
        AutomationProperties.SetName(previewMeasures, "Preview summaries");
        measurePanel.Children.Add(new Label { Content = "Preview summaries", Target = previewMeasures });
        measurePanel.Children.Add(previewMeasures);
        previewPanel.Children.Add(measurePanel);
        previewMeasures.SelectionChanged += (_, _) => ClearGridResult();
        previewRows.TextChanged += (_, _) => ClearGridResult();
        AutomationProperties.SetAutomationId(previewRows, "RptStudioPreviewRows");
        previewPanel.Children.Add(new Label { Content = "JSON rows", Target = previewRows });
        previewPanel.Children.Add(previewRows);
        var actions = new WrapPanel();
        var browse = new Button { Content = "Open JSON file…" };
        browse.Click += (_, _) =>
        {
            try
            {
                var picker = new OpenFileDialog { Filter = "JSON data (*.json)|*.json", Title = "Choose cross-tab preview rows" };
                if (picker.ShowDialog() != true) return;
                if (new FileInfo(picker.FileName).Length > 1024 * 1024) throw new InvalidDataException("Choose a JSON file of 1 MiB or less.");
                previewRows.Text = File.ReadAllText(picker.FileName);
                previewError.Text = "";
            }
            catch (Exception ex) { previewError.Text = ex.Message; }
        };
        AutomationProperties.SetAutomationId(calculate, "RptStudioCalculateGrid");
        calculate.Click += (_, _) => _ = CalculatePreviewAsync();
        actions.Children.Add(browse);
        actions.Children.Add(calculate);
        previewPanel.Children.Add(actions);
        UseDesignerTextColor(previewError);
        previewPanel.Children.Add(previewError);
        AutomationProperties.SetAutomationId(previewTable, "RptStudioPreviewTable");
        previewPanel.Children.Add(previewTable);
        inspector.Children.Add(previewPanel);
        AutomationProperties.SetAutomationId(deleteControlButton, "RptStudioDeleteControl");
        deleteControlButton.Click += (_, _) => DeleteSelectedControl();
        inspector.Children.Add(deleteControlButton);
    }

    private static void AddPropertyField(WrapPanel row, string name, Control input)
    {
        var pair = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 12, 4) };
        var fieldLabel = new Label { Content = name, Target = input, Padding = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetLabeledBy(input, fieldLabel);
        pair.Children.Add(fieldLabel);
        pair.Children.Add(input);
        row.Children.Add(pair);
    }

    private void ClearGridResult()
    {
        previewTable.Visibility = Visibility.Collapsed;
        previewError.Text = "";
    }

    private async Task CalculatePreviewAsync()
    {
        var control = selected;
        if (control?.CrossTab == null) return;
        int choice = previewMeasures.SelectedIndex;
        int? measure = choice == control.CrossTab.Measures.Length ? (int?)null : Math.Max(0, choice);
        string data = previewRows.Text;
        bool IsCurrent() => ReferenceEquals(control, selected) && choice == previewMeasures.SelectedIndex && data == previewRows.Text;
        calculate.IsEnabled = false;
        ClearGridResult();
        try
        {
            var result = await previewGrid(control.Id, data, measure);
            if (!IsCurrent()) return;
            var view = new GridView();
            for (int i = 0; i < result.Headers.Length; i++)
                view.Columns.Add(new GridViewColumn { Header = result.Headers[i], DisplayMemberBinding = new Binding("[" + i + "]") });
            previewTable.View = view;
            previewTable.ItemsSource = result.Rows;
            previewTable.Visibility = Visibility.Visible;
        }
        catch (Exception ex) { if (IsCurrent()) previewError.Text = ex.Message; }
        finally { calculate.IsEnabled = true; }
    }

    private void UpdateInspector(TemplateObject? obj)
    {
        ShowSuppress(obj);
        ShowFont(obj);
        ShowDrawingStyle(obj);
        ShowDestination(obj);
        previewTable.Visibility = previewPanel.Visibility = Visibility.Collapsed;
        previewError.Text = "";
        label.Visibility = caption.Visibility = obj?.Editable == true ? Visibility.Visible : Visibility.Collapsed;
        openLinks.Visibility = openSubreport.Visibility = obj?.SubreportId != null ? Visibility.Visible : Visibility.Collapsed;
        geometry.Visibility = obj?.CanSetBounds == true ? Visibility.Visible : Visibility.Collapsed;
        geometry.IsEnabled = !readOnly;
        gridOptions.Visibility = obj?.CrossTab != null ? Visibility.Visible : Visibility.Collapsed;
        var grid = obj?.CrossTab;
        bool choiceAvailable = grid?.Measures.Length > 1;
        measurePanel.Visibility = choiceAvailable ? Visibility.Visible : Visibility.Collapsed;
        if (!ReferenceEquals(previewMeasures.Tag, grid))
        {
            previewMeasures.Tag = grid;
            previewMeasures.ItemsSource = choiceAvailable ? grid!.Measures.Select(m => m.Label).Concat(new[] { "All summaries" }).ToArray() : null;
            previewMeasures.SelectedIndex = choiceAvailable ? 0 : -1;
        }
        bool picture = obj?.DatabasePictureIndex != null;
        pictureFieldLabel.Visibility = picture ? Visibility.Visible : Visibility.Collapsed;
        bindings.Visibility = picture || obj?.BindingType != null ? Visibility.Visible : Visibility.Collapsed;
        bindings.IsEnabled = !readOnly && (!picture || !showingPreview);
        AutomationProperties.SetName(bindings, picture ? "Picture field" : "Database field");
        deleteControlButton.Visibility = obj?.CanDelete == true ? Visibility.Visible : Visibility.Collapsed;
        deleteControlButton.IsEnabled = !readOnly && !showingPreview && obj?.CanDelete == true;
        if (picture)
        {
            var fields = current.ReportFields.Where(f => f.Kind == "Database picture").Select(f => f.Source).ToArray();
            bindings.ItemsSource = fields;
            bindings.SelectedItem = fields.FirstOrDefault(s => string.Equals(s, obj!.Binding, StringComparison.OrdinalIgnoreCase));
        }
        else if (obj?.BindingType != null)
        {
            bindings.ItemsSource = current.Bindings.Where(b => b.Type == obj.BindingType).Select(b => b.Source).OrderBy(s => s).ToArray();
            bindings.SelectedItem = edits.Bindings.TryGetValue(obj.Id, out var source) ? source : obj.Binding;
        }
        if (obj == null) return;
        var b = Bounds(obj);
        int[] values = { b.Left, b.Top, b.Width, b.Height };
        for (int i = 0; i < values.Length; i++)
        {
            coordinates[i].Text = values[i].ToString(CultureInfo.InvariantCulture);
            coordinates[i].IsReadOnly = obj.VerticalBoundsReadOnly && (i == 1 || i == 3);
        }
        if (obj.CrossTab != null)
        {
            var opt = edits.Grids.TryGetValue(obj.Id, out var changed) ? changed : obj.CrossTab.Options;
            gridLines.IsChecked = opt.ShowGrid; rowTotals.IsChecked = opt.RowGrandTotals; columnTotals.IsChecked = opt.ColumnGrandTotals;
            gridLines.IsEnabled = rowTotals.IsEnabled = columnTotals.IsEnabled = !readOnly && obj.CrossTab.CanEditOptions;
        }
    }

    private void ApplyBounds()
    {
        var obj = selected;
        if (obj == null || !obj.CanSetBounds || readOnly) return;
        if (Extended && obj.Kind == "Line" && coordinates.Skip(2).Any(c => c.Text.TrimStart().StartsWith("-", StringComparison.Ordinal)))
        {
            ShowError(DownwardOnly);
            return;
        }
        var numbers = new int[4];
        for (int i = 0; i < numbers.Length; i++)
        {
            int maximum = i < 2 ? short.MaxValue : ushort.MaxValue;
            if (int.TryParse(coordinates[i].Text, NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]) && numbers[i] <= maximum) continue;
            description.Text = $"Use whole twips between 0 and {maximum:N0}.";
            coordinates[i].Focus();
            return;
        }
        SetBounds(obj, new TemplateBounds { Left = numbers[0], Top = numbers[1], Width = numbers[2], Height = numbers[3] });
    }

    private void SetBounds(TemplateObject obj, TemplateBounds bounds)
    {
        if (readOnly || !obj.CanSetBounds || bounds.SameAs(Bounds(obj))) return;
        if (obj.Endpoint?.At(obj.Bounds, bounds) is { } end && (end.X < 0 || end.X > end.MaxX || end.Y < 0 || end.Y > end.MaxY))
        {
            ShowError($"The shape endpoint must stay between 0 and {end.MaxX:N0} twips horizontally and 0 and {end.MaxY:N0} twips vertically.");
            return;
        }
        if (DrawingRefusal(obj, bounds) is { } refusal)
        {
            ShowError(refusal);
            return;
        }
        if (obj.Kind == "Line" && !obj.VerticalBoundsReadOnly &&
            (obj.IsDiagonal || bounds.Width != 0 && bounds.Height != 0) && obj.FormatIndex is int index)
        {
            // Use the same native transaction and undo entry as Format Object. Once accepted,
            // this size can still be saved or redone after the user returns to SAP compatible.
            TemplatePropertyEdit Coordinate(string key, int value) => new() { Key = key, Value = value.ToString(CultureInfo.InvariantCulture) };
            setObjectFormat(new TemplateObjectFormat
            {
                Target = new TemplateFormatTarget { Scope = Selection.Scope, Index = index },
                Properties = new[] { Coordinate("Left", bounds.Left), Coordinate("Top", bounds.Top),
                    Coordinate("Width", bounds.Width), Coordinate("Height", bounds.Height) }
            });
            return;
        }
        // A sample-row preview takes no edits, as a style change does not.
        if (showingPreview) return;
        var before = Bounds(obj);
        string scope = Selection.Scope, id = obj.Id;
        int? placement = obj.FormatIndex;
        if (!PutBounds(obj, bounds)) return;
        // A drag or Apply bounds is one step, like a style change. Earlier steps stay.
        RecordGroupEdit(() => RestoreBounds(scope, placement, id, before), () => RestoreBounds(scope, placement, id, bounds));
    }

    private bool PutBounds(TemplateObject obj, TemplateBounds bounds)
    {
        bool wasDirty = IsDirty;
        bool original = bounds.SameAs(obj.Bounds);
        if (!wasDirty && !original && !canEdit()) { Select(obj); return false; }
        if (original) edits.Bounds.Remove(obj.Id);
        else edits.Bounds[obj.Id] = bounds;
        Render(current, obj);
        if (IsDirty != wasDirty) dirtyChanged(IsDirty);
        return true;
    }

    // Saving a caption with more paragraphs moves the record IDs of later objects. The placement
    // ordinal survives that save, so Undo and Redo find the object by placement, in its own scope.
    private bool RestoreBounds(string scopeId, int? placement, string id, TemplateBounds bounds)
    {
        var scope = documents.Items.Cast<TemplateSubreport>().FirstOrDefault(s => s.Id == scopeId);
        if (scope == null) return MissingHistoryTarget();
        documents.SelectedItem = scope;
        var objects = scope.Layout.Sections.SelectMany(section => section.Objects);
        var obj = placement is int index ? objects.FirstOrDefault(o => o.FormatIndex == index) : objects.FirstOrDefault(o => o.Id == id);
        if (obj == null || !obj.CanSetBounds) return MissingHistoryTarget();
        return PutBounds(obj, bounds);
    }

    // Mirror the engine before committing a native edit. A stored diagonal can move in both modes.
    private string? DrawingRefusal(TemplateObject obj, TemplateBounds bounds)
    {
        if (obj.Kind is not ("Line" or "Box")) return null;
        if (bounds.Width == obj.Bounds.Width && bounds.Height == obj.Bounds.Height) return null;
        if (bounds.Width == 0 && bounds.Height == 0) return "Give the drawing a nonzero width or height.";
        if (obj.Kind != "Line" || bounds.Width == 0 || (bounds.Height == 0 && !obj.VerticalBoundsReadOnly)) return null;
        const string straight = "Only vertical or horizontal lines are supported. ";
        if (!obj.VerticalBoundsReadOnly)
        {
            if (!Extended) return straight + "Give the line a width of 0 or a height of 0.";
            if (!obj.CanDrawDiagonal || obj.FormatIndex == null) return "This line cannot be made diagonal. Insert a new diagonal in the same section.";
            var style = edits.DrawingStyles.TryGetValue(obj.Id, out var pending) ? pending : obj.DrawingStyle;
            return style?.Pattern is 1 or 3 or 4 ? null : "Choose Single, Dashed or Dotted for a diagonal line.";
        }
        // A line with a width moves its end back before its size changes, as its end move names; a vertical
        // line keeps its width of 0.
        if (obj.Bounds.Width != 0) return straight + "A horizontal line ends in its own section, level with its start.";
        return straight + "A line that ends in another section must have a width of 0.";
    }

    private void ApplyGrid()
    {
        var obj = selected;
        if (updating || obj?.CrossTab?.CanEditOptions != true || readOnly) return;
        var b = obj.CrossTab.Options;
        var opt = new GridSettings { ShowGrid = gridLines.IsChecked == true, RowGrandTotals = rowTotals.IsChecked == true,
            ColumnGrandTotals = columnTotals.IsChecked == true };
        var previous = edits.Grids.TryGetValue(obj.Id, out var change) ? change : b;
        if (previous.ShowGrid == opt.ShowGrid && previous.RowGrandTotals == opt.RowGrandTotals && previous.ColumnGrandTotals == opt.ColumnGrandTotals) return;
        bool wasDirty = IsDirty;
        bool original = b.ShowGrid == opt.ShowGrid && b.RowGrandTotals == opt.RowGrandTotals && b.ColumnGrandTotals == opt.ColumnGrandTotals;
        if (!wasDirty && !original && !canEdit()) { Select(obj); return; }
        ClearGroupHistory();
        if (original) edits.Grids.Remove(obj.Id); else edits.Grids[obj.Id] = opt;
        Render(current, obj);
        if (IsDirty != wasDirty) dirtyChanged(IsDirty);
    }
}
