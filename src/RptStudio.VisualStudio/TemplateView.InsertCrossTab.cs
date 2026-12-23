using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.VisualStudio.Shell;

namespace RptStudio.VisualStudio;

// A new cross-tab takes one row and one column field. The Cross-Tab Expert adds the other levels.
internal sealed partial class TemplateView
{
    private sealed class CrossTabBand
    {
        public CrossTabBand(int index, string name) => (Index, Name) = (index, name);
        public int Index { get; }
        public string Name { get; }
        public override string ToString() => Name;
    }

    private static readonly (string Function, string Label)[] CrossTabCalculations =
    [
        ("Sum", "Sum"), ("Average", "Average"), ("Maximum", "Maximum"), ("Minimum", "Minimum"),
        ("Count", "Count"), ("DistinctCount", "Distinct count")
    ];

    private readonly Action<TemplateNewCrossTab> insertCrossTab;
    private readonly Button newCrossTabTool = new();
    private readonly WrapPanel newCrossTabForm = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(4) };
    private readonly ComboBox newCrossTabRows = new(), newCrossTabColumns = new(), newCrossTabValue = new(),
        newCrossTabCalculation = new(), newCrossTabSection = new();

    private static bool CrossTabBandName(string name) => name is "Report header" or "Report footer";

    private void BuildInsertCrossTab()
    {
        AutomationProperties.SetAutomationId(newCrossTabTool, "RptStudioToolCrossTab");
        newCrossTabTool.SetResourceReference(StyleProperty, VsResourceKeys.ThemedDialogButtonStyleKey);
        SetToolCaption(newCrossTabTool, "Insert _cross-tab…");
        newCrossTabTool.Margin = new Thickness(4, 0, 0, 4);
        toolbar.Children.Add(newCrossTabTool);
        newCrossTabCalculation.ItemsSource = CrossTabCalculations.Select(c => c.Label).ToArray();
        newCrossTabTool.Click += (_, _) =>
        {
            if (current.CrossTabFields is not { } fields) return;
            selectTool.IsChecked = true;
            newCrossTabRows.ItemsSource = fields.Levels;
            newCrossTabRows.SelectedIndex = 0;
            newCrossTabColumns.ItemsSource = fields.Levels;
            newCrossTabColumns.SelectedIndex = fields.Levels.Length > 1 ? 1 : 0;
            newCrossTabCalculation.SelectedIndex = fields.Numbers.Length > 0 ? 0 : 4;
            ShowValues();
            newCrossTabSection.ItemsSource = current.Sections.Select((s, i) => (s, i))
                .Where(p => p.s.CanInsert && CrossTabBandName(p.s.Name)).Select(p => new CrossTabBand(p.i, p.s.Name)).ToArray();
            newCrossTabSection.SelectedIndex = 0;
            newCrossTabForm.Visibility = Visibility.Visible;
            newCrossTabRows.Focus();
        };
        AddChoice("_Rows", newCrossTabRows, "RptStudioNewCrossTabRows");
        AddChoice("Co_lumns", newCrossTabColumns, "RptStudioNewCrossTabColumns");
        AddChoice("Summari_zed field", newCrossTabValue, "RptStudioNewCrossTabValue");
        AddChoice("C_alculation", newCrossTabCalculation, "RptStudioNewCrossTabCalculation");
        AddChoice("S_ection", newCrossTabSection, "RptStudioNewCrossTabSection");
        newCrossTabCalculation.SelectionChanged += (_, _) => ShowValues();

        var insert = new Button { Content = "_Insert", Margin = new Thickness(2) };
        AutomationProperties.SetAutomationId(insert, "RptStudioInsertCrossTab");
        insert.Click += (_, _) =>
        {
            if (newCrossTabRows.SelectedItem is not string row || newCrossTabColumns.SelectedItem is not string column ||
                newCrossTabValue.SelectedItem is not string value || newCrossTabSection.SelectedItem is not CrossTabBand band ||
                newCrossTabCalculation.SelectedIndex < 0) return;
            // Below everything in the section, at its left edge. An object moved but not saved counts where it shows.
            int top = current.Sections[band.Index].Objects.Select(o => Bounds(o).Top + Bounds(o).Height).DefaultIfEmpty(0).Max();
            insertCrossTab(new TemplateNewCrossTab
            {
                Scope = Selection.Scope, Section = band.Index, Top = Math.Max(0, top),
                Rows = [row], Columns = [column], Summarized = value,
                Function = CrossTabCalculations[newCrossTabCalculation.SelectedIndex].Function
            });
        };
        newCrossTabForm.Children.Add(insert);
        var cancel = new Button { Content = "_Cancel", Margin = new Thickness(2) };
        AutomationProperties.SetAutomationId(cancel, "RptStudioCancelCrossTab");
        cancel.Click += (_, _) => CloseForm();
        newCrossTabForm.Children.Add(cancel);
        newCrossTabForm.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            CloseForm();
            e.Handled = true;
        };

        void ShowValues()
        {
            if (current.CrossTabFields is not { } fields) return;
            bool counts = newCrossTabCalculation.SelectedIndex >= 4;
            var previous = newCrossTabValue.SelectedItem as string;
            var choices = counts ? fields.Counted : fields.Numbers;
            newCrossTabValue.ItemsSource = choices;
            newCrossTabValue.SelectedIndex = previous != null && choices.Contains(previous) ? Array.IndexOf(choices, previous) : 0;
        }

        void CloseForm()
        {
            newCrossTabForm.Visibility = Visibility.Collapsed;
            newCrossTabTool.Focus();
        }

        void AddChoice(string text, ComboBox choice, string id)
        {
            var pair = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2) };
            var label = new Label { Content = text, Target = choice };
            pair.Children.Add(label);
            choice.MinWidth = 88;
            choice.MaxWidth = 300;
            AutomationProperties.SetLabeledBy(choice, label);
            AutomationProperties.SetAutomationId(choice, id);
            pair.Children.Add(choice);
            newCrossTabForm.Children.Add(pair);
        }
    }

    private void UpdateCrossTabTool(TemplateLayout layout)
    {
        bool canInsert = layout.CrossTabFields != null && layout.Sections.Any(s => s.CanInsert && CrossTabBandName(s.Name));
        newCrossTabTool.IsEnabled = canInsert;
        newCrossTabTool.ToolTip = canInsert ? "Summarize a field by a row and a column field in the report header or footer"
            : "This report’s stored design does not support inserting a cross-tab here";
        ToolTipService.SetShowOnDisabled(newCrossTabTool, true);
    }
}
