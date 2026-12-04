using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private readonly Func<string, string, Task<string>> checkFormat;
    private readonly StackPanel formatRulesPanel = new() { Margin = new Thickness(0, 4, 0, 4), Visibility = Visibility.Collapsed };
    private TemplateSection? selectedSection;

    private void BuildFormatRulesInspector(Panel inspector)
    {
        inspector.Children.Add(formatRulesPanel);
    }

    private string ActiveFormatFormula(TemplateFormatRule rule) =>
        edits.FormatFormulas.TryGetValue(rule.Id, out var changed) ? changed : rule.Formula;

    private IEnumerable<TemplateFormatRule> ActiveFormatRules(TemplateObject? obj, TemplateSection? section) =>
        obj?.FormatRules ?? section?.FormatRules ?? Enumerable.Empty<TemplateFormatRule>();

    private void ShowFormatRules(TemplateObject? obj, TemplateSection? section)
    {
        formatObjectButton.Visibility = obj != null || section != null || selectedGroup != null || (current.LegacyArchive != null && tree.SelectedItem is TreeViewItem { Tag: string }) ? Visibility.Visible : Visibility.Collapsed;
        formatRulesPanel.Children.Clear();
        var rules = ActiveFormatRules(obj, section).ToArray();
        formatRulesPanel.Visibility = rules.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var rule in rules)
        {
            var container = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
            var input = new TextBox
            {
                AcceptsReturn = true, MaxLength = 65534, MinLines = 2, MaxLines = 4,
                MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Text = ActiveFormatFormula(rule), IsReadOnly = readOnly
            };
            var heading = new Label { Content = rule.Label + " formula (" + rule.Syntax + ")", Target = input, Padding = new Thickness(0, 0, 0, 2) };
            AutomationProperties.SetName(input, rule.Label + " formula");
            AutomationProperties.SetAutomationId(input, "RptStudioFormatFormula_" + rule.Property);

            var apply = new Button { Content = "Apply " + rule.Label.ToLowerInvariant(), Margin = new Thickness(0, 4, 6, 0), IsEnabled = !readOnly };
            AutomationProperties.SetAutomationId(apply, "RptStudioApplyFormat_" + rule.Property);
            var revert = new Button { Content = "Revert " + rule.Label.ToLowerInvariant(), Margin = new Thickness(0, 4, 0, 0), IsEnabled = !readOnly && edits.FormatFormulas.ContainsKey(rule.Id) };
            AutomationProperties.SetAutomationId(revert, "RptStudioRevertFormat_" + rule.Property);
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };
            UseDesignerTextColor(error);
            AutomationProperties.SetAutomationId(error, "RptStudioFormatError_" + rule.Property);

            apply.Click += (_, _) => _ = ApplyFormatRuleAsync(rule, obj, section, input, apply, revert, error);
            revert.Click += (_, _) =>
            {
                if (readOnly) return;
                error.Text = "";
                input.Text = rule.Formula;
                if (!edits.FormatFormulas.ContainsKey(rule.Id)) return;
                bool wasDirty = IsDirty;
                ClearGroupHistory();
                edits.FormatFormulas.Remove(rule.Id);
                Select(obj, selectedGroup, section);
                if (wasDirty != IsDirty) dirtyChanged(IsDirty);
            };

            var actions = new WrapPanel();
            actions.Children.Add(apply);
            actions.Children.Add(revert);
            container.Children.Add(heading);
            container.Children.Add(input);
            container.Children.Add(actions);
            container.Children.Add(error);
            formatRulesPanel.Children.Add(container);
        }
    }

    private async Task ApplyFormatRuleAsync(TemplateFormatRule rule, TemplateObject? obj, TemplateSection? section,
        TextBox input, Button apply, Button revert, TextBlock error)
    {
        if (readOnly) return;
        string candidate = input.Text;
        apply.IsEnabled = false;
        error.Text = "";
        try
        {
            string normalized = await checkFormat(rule.Id, candidate);
            if (!ReferenceEquals(obj, selected) || !ReferenceEquals(section, selectedSection)) return;
            string active = ActiveFormatFormula(rule);
            if (normalized == active)
            {
                input.Text = normalized;
                revert.IsEnabled = !readOnly && edits.FormatFormulas.ContainsKey(rule.Id);
                return;
            }
            bool original = normalized == rule.Formula, dirty = IsDirty;
            if (!dirty && !original && !canEdit()) { Select(obj, selectedGroup, section); return; }
            ClearGroupHistory();
            if (original) edits.FormatFormulas.Remove(rule.Id); else edits.FormatFormulas[rule.Id] = normalized;
            Select(obj, selectedGroup, section);
            if (dirty != IsDirty) dirtyChanged(IsDirty);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(obj, selected) && ReferenceEquals(section, selectedSection)) error.Text = ex.Message;
        }
        finally
        {
            apply.IsEnabled = !readOnly;
        }
    }
}
