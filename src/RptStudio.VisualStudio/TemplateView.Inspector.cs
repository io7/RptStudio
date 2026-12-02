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
    private void BuildInspector(StackPanel inspector)
    {
        openSubreport.Margin = new Thickness(0, 4, 0, 0);
        AutomationProperties.SetAutomationId(openSubreport, "RptStudioOpenSubreport");
        openSubreport.Click += (_, _) =>
        {
            var target = documents.Items.Cast<TemplateSubreport>().FirstOrDefault(d => d.Id == selected?.SubreportId);
            if (target != null) documents.SelectedItem = target;
        };
        AutomationProperties.SetName(bindings, "Database field");
        bindings.SelectionChanged += (_, _) =>
        {
            if (updating || readOnly || selected is not { BindingType: not null } obj || bindings.SelectedItem is not string source) return;
            bool dirty = IsDirty;
            if (!dirty && source != obj.Binding && !canEdit()) { Select(obj); return; }
            if (obj.Binding == source) edits.Bindings.Remove(obj.Id); else edits.Bindings[obj.Id] = source;
            visuals[obj].Text.Text = TextOf(obj);
            if (dirty != IsDirty) dirtyChanged(IsDirty);
        };
        inspector.Children.Add(bindings);
        inspector.Children.Add(openSubreport);
        string[] names = { "Left", "Top", "Width", "Height" };
        for (int i = 0; i < names.Length; i++)
        {
            var input = coordinates[i] = new TextBox { MinWidth = 52, VerticalContentAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(input, names[i] + " in twips");
            geometry.Children.Add(new Label { Content = names[i], Target = input });
            geometry.Children.Add(input);
        }
        var apply = new Button { Content = "Apply position and size", Margin = new Thickness(6, 0, 0, 0), ToolTip = "1,440 twips = 1 inch" };
        apply.Click += (_, _) => ApplyBounds();
        geometry.Margin = new Thickness(0, 4, 0, 0);
        geometry.Children.Add(apply);
        inspector.Children.Add(geometry);
        foreach (var check in new[] { gridLines, rowTotals, columnTotals })
        {
            check.Margin = new Thickness(0, 4, 10, 0);
            check.Checked += (_, _) => ApplyGrid();
            check.Unchecked += (_, _) => ApplyGrid();
            gridOptions.Children.Add(check);
        }
        var preview = new Button { Content = "Preview with JSON data…" };
        preview.Click += PreviewClicked;
        gridOptions.Children.Add(preview);
        inspector.Children.Add(gridOptions);
    }

    private void PreviewClicked(object sender, RoutedEventArgs args) => _ = ShowPreviewAsync();

    private async Task ShowPreviewAsync()
    {
        if (selected == null) return;
        string id = selected.Id;
        try
        {
            var picker = new OpenFileDialog { Filter = "JSON data (*.json)|*.json", Title = "Choose cross-tab preview rows" };
            if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
            var file = new FileInfo(picker.FileName);
            if (file.Length > 1024 * 1024) throw new InvalidDataException("Choose a JSON file of 1 MiB or less.");
            var result = await previewGrid(id, File.ReadAllText(file.FullName));
            var list = new ListView { ItemsSource = result.Rows };
            var view = new GridView();
            for (int i = 0; i < result.Headers.Length; i++)
                view.Columns.Add(new GridViewColumn { Header = result.Headers[i], DisplayMemberBinding = new Binding("[" + i + "]") });
            list.View = view;
            new Window { Title = "Cross-tab preview", Content = list, Width = 620, Height = 350,
                Owner = Window.GetWindow(this), WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Cross-tab preview"); }
    }

    private void UpdateInspector(TemplateObject? obj)
    {
        label.Visibility = caption.Visibility = obj?.Editable == true ? Visibility.Visible : Visibility.Collapsed;
        openSubreport.Visibility = obj?.SubreportId != null ? Visibility.Visible : Visibility.Collapsed;
        geometry.Visibility = obj?.CanSetBounds == true ? Visibility.Visible : Visibility.Collapsed;
        geometry.IsEnabled = !readOnly;
        gridOptions.Visibility = obj?.CrossTab != null ? Visibility.Visible : Visibility.Collapsed;
        bindings.Visibility = obj?.BindingType != null ? Visibility.Visible : Visibility.Collapsed;
        bindings.IsEnabled = !readOnly;
        if (obj?.BindingType != null)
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
        var numbers = new int[4];
        for (int i = 0; i < numbers.Length; i++)
        {
            if (int.TryParse(coordinates[i].Text, NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]) && numbers[i] <= 65535) continue;
            description.Text = "Use whole twips between 0 and 65,535.";
            coordinates[i].Focus();
            return;
        }
        var b = obj.Bounds;
        bool wasDirty = IsDirty;
        bool original = numbers[0] == b.Left && numbers[1] == b.Top && numbers[2] == b.Width && numbers[3] == b.Height;
        if (!wasDirty && !original && !canEdit()) { Select(obj); return; }
        if (original) edits.Bounds.Remove(obj.Id);
        else edits.Bounds[obj.Id] = new TemplateBounds { Left = numbers[0], Top = numbers[1], Width = numbers[2], Height = numbers[3] };
        Render(current, obj);
        if (IsDirty != wasDirty) dirtyChanged(IsDirty);
    }

    private void ApplyGrid()
    {
        var obj = selected;
        if (updating || obj?.CrossTab?.CanEditOptions != true || readOnly) return;
        var b = obj.CrossTab.Options;
        var opt = new GridSettings { ShowGrid = gridLines.IsChecked == true, RowGrandTotals = rowTotals.IsChecked == true,
            ColumnGrandTotals = columnTotals.IsChecked == true };
        bool wasDirty = IsDirty;
        bool original = b.ShowGrid == opt.ShowGrid && b.RowGrandTotals == opt.RowGrandTotals && b.ColumnGrandTotals == opt.ColumnGrandTotals;
        if (!wasDirty && !original && !canEdit()) { Select(obj); return; }
        if (original) edits.Grids.Remove(obj.Id); else edits.Grids[obj.Id] = opt;
        Render(current, obj);
        if (IsDirty != wasDirty) dirtyChanged(IsDirty);
    }
}
