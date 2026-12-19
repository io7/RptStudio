using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.VisualStudio.Settings;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Settings;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private const string SettingsCollection = "RptStudio", ModeKey = "Extended";
    private const string DownwardOnly = "Draw the line from top left to bottom right. Upward diagonals are not supported.";
    private readonly RadioButton diagonalTool = new() { Visibility = Visibility.Collapsed };
    private readonly ComboBox compatibility = new()
    {
        ItemsSource = new[] { "SAP compatible", "Extended" }, SelectedIndex = 0,
        Margin = new Thickness(4, 0, 4, 4), VerticalAlignment = VerticalAlignment.Center,
        ToolTip = "Applies to all reports in Visual Studio. Extended mode allows diagonal lines. SAP’s designer may straighten them."
    };
    private readonly Expander features = new() { Margin = new Thickness(10, 2, 10, 6), Visibility = Visibility.Collapsed };
    private static readonly CompatibilityModeChannel ModeChanges = new();
    private Action? detachCompatibility;
    internal bool Extended { get; private set; }

    internal void BindCompatibility(IServiceProvider site)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        AutomationProperties.SetAutomationId(compatibility, "RptStudioCompatibilityMode");
        AutomationProperties.SetName(compatibility, "Compatibility mode");
        toolbar.Children.Add(compatibility);
        AutomationProperties.SetAutomationId(features, "RptStudioExtendedFeatures");
        WritableSettingsStore store;
        try
        {
            store = new ShellSettingsManager(site).GetWritableSettingsStore(SettingsScope.UserSettings);
        }
        catch (Exception e)
        {
            compatibility.IsEnabled = false;
            compatibility.ToolTip = "Cannot read Visual Studio settings. " + e.Message;
            ToolTipService.SetShowOnDisabled(compatibility, true);
            return;
        }

        void ShowMode(bool extended)
        {
            Extended = extended;
            compatibility.SelectedIndex = extended ? 1 : 0;
            if (!extended && insertKind == "Diagonal") selectTool.IsChecked = true;
            diagonalTool.Visibility = extended ? Visibility.Visible : Visibility.Collapsed;
        }
        detachCompatibility = () => ModeChanges.Detach(ShowMode);
        Loaded += (_, _) =>
        {
            if (detachCompatibility == null) return;
            ModeChanges.Attach(ShowMode);
            try
            {
                ShowMode(store.CollectionExists(SettingsCollection) && store.GetBoolean(SettingsCollection, ModeKey, false));
            }
            catch (Exception e)
            {
                ShowMode(false);
                ShowError("Cannot read the compatibility mode. " + e.Message);
            }
        };
        Unloaded += (_, _) => ModeChanges.Detach(ShowMode);
        compatibility.SelectionChanged += (_, _) =>
        {
            bool next = compatibility.SelectedIndex == 1;
            if (next == Extended) return;
            try
            {
                if (!store.CollectionExists(SettingsCollection)) store.CreateCollection(SettingsCollection);
                store.SetBoolean(SettingsCollection, ModeKey, next);
            }
            catch (Exception e)
            {
                ShowMode(Extended);
                ShowError("Cannot save the compatibility mode. " + e.Message);
                return;
            }
            ModeChanges.Publish(next);
        };
    }

    internal void Close()
    {
        detachCompatibility?.Invoke();
        detachCompatibility = null;
    }

    private bool Diagonal(TemplateObject obj)
    {
        if (obj.Kind != "Line") return false;
        var bounds = Bounds(obj);
        if (bounds.Width == obj.Bounds.Width && bounds.Height == obj.Bounds.Height) return obj.IsDiagonal;
        return obj.CanDrawDiagonal && bounds.Width > 0 && bounds.Height > 0;
    }

    private void ShowExtendedFeatures()
    {
        var list = new StackPanel();
        foreach (TemplateSubreport document in documents.Items)
        foreach (var section in document.Layout.Sections)
        foreach (var line in section.Objects.Where(Diagonal))
        {
            int index = Array.IndexOf(document.Layout.Sections, section) + 1;
            string label = $"{document.Name} · {section.Name} ({index}) · {line.Name}";
            var jump = new Button { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(0, 2, 0, 0), IsEnabled = !string.IsNullOrEmpty(line.Id) && !showingPreview };
            AutomationProperties.SetName(jump, label);
            jump.Click += (_, _) =>
            {
                features.IsExpanded = false;
                documents.SelectedItem = document;
                if (visuals.TryGetValue(line, out var visual))
                {
                    visual.Node.IsSelected = true;
                    FocusOutline();
                }
            };
            list.Children.Add(jump);
        }
        features.Visibility = list.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (list.Children.Count == 0) { features.IsExpanded = false; features.Content = null; return; }
        features.Header = $"Extended features ({list.Children.Count})";
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = "SAP Crystal Reports can print these diagonal lines. Editing the report in SAP’s designer may straighten them." });
        panel.Children.Add(new ScrollViewer { Content = list, MaxHeight = 144, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        features.Content = panel;
    }
}
