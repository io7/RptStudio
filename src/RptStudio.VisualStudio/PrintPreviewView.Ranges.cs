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
    // Entries shown as one value. Typing equal bounds into a range does not turn it into one.
    private readonly HashSet<PrintInterval> singleValues = new();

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
        singleValues.Clear();
        foreach (var prompt in prompts.Where(p => p.Multiple && p.Discrete))
            foreach (var value in prompt.Values.Where(v => v.Lower != null && v.Lower == v.Upper && v.IncludeLower && v.IncludeUpper))
                singleValues.Add(value);
        DrawRanges(prompts);
    }

    private void DrawRanges(PrintRangePrompt[] prompts, PrintInterval? focus = null)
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
                if (singleValues.Contains(interval)) AddValue(row);
                else
                {
                    AddEnd(row, true);
                    AddEnd(row, false);
                }
                if (prompt.Multiple && prompt.Values.Length > 1)
                {
                    var remove = AddButton(row, "Remove", "RptStudioRange" + index + "Remove",
                        () => SetEntries(prompt.Values.Where(v => v != interval).ToArray(), null));
                    AutomationProperties.SetName(remove, prompt.Name + " remove entry " + (Array.IndexOf(prompt.Values, interval) + 1));
                }
                index++;

                void AddValue(Panel parent)
                {
                    var editor = new TextBox
                    {
                        MinWidth = 98,
                        Margin = new Thickness(2),
                        VerticalContentAlignment = VerticalAlignment.Center,
                        Text = interval.Lower ?? ""
                    };
                    parent.Children.Add(new Label { Content = "Value" + FormatHint(), Target = editor });
                    AutomationProperties.SetAutomationId(editor, "RptStudioRange" + index + "Value");
                    AutomationProperties.SetName(editor, prompt.Name + " value");
                    parent.Children.Add(editor);
                    if (interval == focus) editor.Loaded += (_, _) => editor.Focus();
                    editor.TextChanged += (_, _) =>
                    {
                        interval.Lower = interval.Upper = prompt.Type == "String" ? editor.Text : editor.Text.Trim();
                        changedRanges.Add(prompt.Name);
                    };
                }

                string FormatHint() => prompt.Type == "Date" ? " (YYYY-MM-DD)" : prompt.Type == "DateTime" ? " (YYYY-MM-DDTHH:mm:ss)" : "";

                void AddEnd(Panel parent, bool lower)
                {
                    string which = lower ? "Lower" : "Upper";
                    string? saved = lower ? interval.Lower : interval.Upper;
                    bool stringRange = prompt.Type == "String";
                    var editor = new TextBox
                    {
                        MinWidth = 98,
                        Margin = new Thickness(2),
                        VerticalContentAlignment = VerticalAlignment.Center,
                        Text = saved ?? "",
                        IsEnabled = !stringRange || saved != null
                    };
                    parent.Children.Add(new Label { Content = which + " bound" + FormatHint(), Target = editor });
                    AutomationProperties.SetAutomationId(editor, "RptStudioRange" + index + which);
                    AutomationProperties.SetName(editor, prompt.Name + " " + which.ToLowerInvariant() + " bound");
                    parent.Children.Add(editor);
                    if (lower && interval == focus) editor.Loaded += (_, _) => editor.Focus();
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
            if (prompt.Multiple && prompt.Values.Length < 128)
            {
                var actions = new WrapPanel();
                group.Children.Add(actions);
                if (prompt.Discrete) AddEntry("Add value", "AddValue", true);
                AddEntry("Add range", "AddRange", false);

                void AddEntry(string text, string id, bool single)
                {
                    var add = AddButton(actions, text, "RptStudioRange" + index + id, () =>
                    {
                        // An empty new range is open at both ends. Empty text is itself a string bound.
                        string? end = single || prompt.Type == "String" ? "" : null;
                        var interval = new PrintInterval { Lower = end, Upper = end, IncludeLower = true, IncludeUpper = true };
                        if (single) singleValues.Add(interval);
                        SetEntries(prompt.Values.Concat(new[] { interval }).ToArray(), interval);
                    });
                    AutomationProperties.SetName(add, prompt.Name + " " + text.ToLowerInvariant());
                }
            }

            void SetEntries(PrintInterval[] values, PrintInterval? added)
            {
                prompt.Values = values;
                changedRanges.Add(prompt.Name);
                DrawRanges(prompts, added);
            }
        }
    }
}
