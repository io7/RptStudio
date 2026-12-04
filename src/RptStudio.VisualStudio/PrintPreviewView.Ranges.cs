using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

internal sealed partial class PrintPreviewView
{
    private readonly Expander rangePanel = new() { Header = "Report parameters", Visibility = Visibility.Collapsed };
    private readonly StackPanel rangeInputs = new();
    private readonly Dictionary<string, PrintInterval[]> displayedRanges = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> changedRanges = new(StringComparer.OrdinalIgnoreCase);

    private Expander BuildRanges()
    {
        AutomationProperties.SetAutomationId(rangePanel, "RptStudioPrintRanges");
        var panel = new DockPanel();
        var buttons = new WrapPanel();
        AddButton(buttons, "Apply parameters", "RptStudioPrintRangesApply", () => _ = RenderAsync());
        AddButton(buttons, "Reset parameters", "RptStudioPrintRangesReset", () => { changedRanges.Clear(); _ = RenderAsync(); });
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        panel.Children.Add(new ScrollViewer { Content = rangeInputs, MaxHeight = 180, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        rangePanel.Content = panel;
        return rangePanel;
    }

    private Dictionary<string, PrintInterval[]> EditedRanges() => displayedRanges
        .Where(pair => changedRanges.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);

    private void ShowRanges(PrintRangePrompt[] prompts)
    {
        rangeInputs.Children.Clear();
        displayedRanges.Clear();
        rangePanel.Visibility = prompts.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        int index = 0;
        foreach (var prompt in prompts)
        {
            displayedRanges[prompt.Name] = prompt.Values;
            var group = new StackPanel();
            string title = prompt.Prompt.Length == 0 ? prompt.Name : prompt.Prompt;
            rangeInputs.Children.Add(new GroupBox { Header = title, Content = group });
            foreach (var interval in prompt.Values)
            {
                var row = new WrapPanel();
                group.Children.Add(row);
                AddEnd(row, true);
                AddEnd(row, false);
                index++;

                void AddEnd(Panel parent, bool lower)
                {
                    string which = lower ? "Lower" : "Upper";
                    string? saved = lower ? interval.Lower : interval.Upper;
                    bool stringRange = prompt.Type == "String";
                    string format = prompt.Type == "Date" ? " (YYYY-MM-DD)" : prompt.Type == "DateTime" ? " (YYYY-MM-DDTHH:mm:ss)" : "";
                    var editor = new TextBox
                    {
                        MinWidth = 98,
                        Margin = new Thickness(2),
                        VerticalContentAlignment = VerticalAlignment.Center,
                        Text = saved ?? "",
                        IsEnabled = !stringRange || saved != null
                    };
                    parent.Children.Add(new Label { Content = which + " bound" + format, Target = editor });
                    AutomationProperties.SetAutomationId(editor, "RptStudioRange" + index + which);
                    AutomationProperties.SetName(editor, prompt.Name + " " + which.ToLowerInvariant() + " bound");
                    parent.Children.Add(editor);
                    var included = new CheckBox
                    {
                        Content = "Inclusive",
                        Margin = new Thickness(4),
                        VerticalAlignment = VerticalAlignment.Center,
                        IsChecked = lower ? interval.IncludeLower : interval.IncludeUpper,
                        IsEnabled = saved != null
                    };
                    AutomationProperties.SetAutomationId(included, "RptStudioRange" + index + which + "Inclusive");
                    AutomationProperties.SetName(included, prompt.Name + " include " + which.ToLowerInvariant() + " bound");
                    parent.Children.Add(included);
                    editor.TextChanged += (_, _) => UpdateBound();
                    if (stringRange)
                    {
                        var open = new CheckBox { Content = "Unbounded", Margin = new Thickness(4),
                            IsChecked = saved == null, VerticalAlignment = VerticalAlignment.Center };
                        AutomationProperties.SetAutomationId(open, "RptStudioRange" + index + which + "Unbounded");
                        AutomationProperties.SetName(open, prompt.Name + " unbounded " + which.ToLowerInvariant());
                        parent.Children.Add(open);
                        open.Checked += SetOpen;
                        open.Unchecked += SetOpen;
                        void SetOpen(object sender, RoutedEventArgs e)
                        {
                            editor.IsEnabled = open.IsChecked != true;
                            UpdateBound();
                        }
                    }
                    void UpdateBound()
                    {
                        string? value = stringRange ? (editor.IsEnabled ? editor.Text : null)
                            : (string.IsNullOrWhiteSpace(editor.Text) ? null : editor.Text.Trim());
                        included.IsEnabled = value != null;
                        if (lower) interval.Lower = value; else interval.Upper = value;
                        changedRanges.Add(prompt.Name);
                    }
                    included.Checked += UpdateInclusive;
                    included.Unchecked += UpdateInclusive;
                    void UpdateInclusive(object sender, RoutedEventArgs e)
                    {
                        if (lower) interval.IncludeLower = included.IsChecked == true; else interval.IncludeUpper = included.IsChecked == true;
                        changedRanges.Add(prompt.Name);
                    }
                }
            }
        }
    }
}
