using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualStudio.PlatformUI;

namespace RptStudio.VisualStudio;

internal sealed partial class PrintPreviewView
{
    private sealed class ReportTab(string caption, ReportTab? parent, int link, PrintSubreportTarget[] path)
    {
        public string Caption { get; } = string.IsNullOrEmpty(caption) ? "Subreport" : caption;
        public ReportTab? Parent { get; } = parent;
        public int Link { get; } = link;
        public PrintSubreportTarget[] Path { get; } = path;
        public int Page { get; set; } = 1;
        public byte[]? Pdf { get; set; }
        public PrintSubreportLink[] Links { get; set; } = Array.Empty<PrintSubreportLink>();
        public string Message { get; set; } = "";
    }

    private readonly Grid paper = new();
    private readonly Canvas linkLayer = new();
    private readonly DockPanel tabBar = new() { Visibility = Visibility.Collapsed };
    private readonly TabControl tabStrip = new() { Style = (Style)TemplateView.FormatStyles.Value["FormatTabs"] };
    private readonly List<ReportTab> openTabs = new();
    private Button closeTab = null!;
    private ReportTab? activeTab;
    private byte[] sourceReport = Array.Empty<byte>();
    private string sourceData = "[]";
    private bool savedSelection, rebuildingTabs;

    private void BuildTabs()
    {
        var buttons = new StackPanel();
        closeTab = AddButton(buttons, "Close subreport", "RptStudioPrintCloseTab", () =>
        {
            if (activeTab?.Parent is { } parent) _ = SelectTabAsync(parent, activeTab);
        });
        SetDock(buttons, Dock.Right); tabBar.Children.Add(buttons);
        tabStrip.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        AutomationProperties.SetName(tabStrip, "Report previews");
        AutomationProperties.SetAutomationId(tabStrip, "RptStudioPrintTabs");
        tabStrip.SelectionChanged += (_, e) =>
        {
            if (!rebuildingTabs && !busy && e.Source == tabStrip && tabStrip.SelectedItem is TabItem { Tag: ReportTab tab } && tab != activeTab)
                _ = SelectTabAsync(tab);
        };
        tabBar.Children.Add(tabStrip);
    }

    private void OpenMain(PrintSnapshot snapshot, byte[] candidate, string data, bool savedRows)
    {
        sourceReport = snapshot.Source;
        sourceData = data;
        savedSelection = savedRows;
        openTabs.Clear();
        activeTab = new ReportTab("Main report", null, -1, Array.Empty<PrintSubreportTarget>()) { Pdf = candidate, Links = snapshot.Links,
            Message = string.Join("\n", new[] { snapshot.RefreshMessage ?? snapshot.SavedRowsMessage }.Concat(snapshot.Warnings).Where(s => !string.IsNullOrEmpty(s))) };
        pdf = candidate;
        openTabs.Add(activeTab);
        UpdateTabs();
    }

    private void UpdateTabs()
    {
        rebuildingTabs = true;
        try
        {
            tabStrip.Items.Clear();
            foreach (var tab in openTabs)
            {
                var item = new TabItem { Header = tab.Caption, Tag = tab, Style = (Style)TemplateView.FormatStyles.Value["FormatTab"] };
                item.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
                item.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
                AutomationProperties.SetName(item, tab.Caption);
                tabStrip.Items.Add(item);
                if (activeTab == tab) tabStrip.SelectedItem = item;
            }
            bool child = activeTab?.Parent != null;
            tabBar.Visibility = openTabs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            closeTab.Visibility = child ? Visibility.Visible : Visibility.Collapsed;
            dataPanel.Visibility = child ? Visibility.Collapsed : Visibility.Visible;
            rangePanel.Visibility = !child && displayedRanges.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { rebuildingTabs = false; }
    }

    private void ShowLinks(int number)
    {
        linkLayer.Children.Clear();
        if (activeTab == null) return;
        var parent = activeTab;
        for (int i = 0; i < parent.Links.Length; i++)
        {
            var link = parent.Links[i];
            if (link.Page != number) continue;
            int index = i;
            var button = new Button { Style = (Style)TemplateView.FormatStyles.Value["PrintSubreportLink"],
                Cursor = Cursors.Hand, ToolTip = "Open subreport " + link.Caption, Width = link.Width * paper.Width, Height = link.Height * paper.Height };
            Canvas.SetLeft(button, link.X * paper.Width); Canvas.SetTop(button, link.Y * paper.Height);
            AutomationProperties.SetAutomationId(button, "RptStudioPrintLink" + i);
            AutomationProperties.SetName(button, (string)button.ToolTip);
            button.Click += (_, _) =>
            {
                var tab = openTabs.FirstOrDefault(t => t.Parent == parent && t.Link == index)
                    ?? new ReportTab(link.Caption, parent, index, parent.Path.Concat(new[] { link.Target }).ToArray());
                _ = SelectTabAsync(tab);
            };
            linkLayer.Children.Add(button);
        }
    }

    private async Task SelectTabAsync(ReportTab tab, ReportTab? close = null)
    {
        int version = ++revision;
        using var operation = new CancellationTokenSource();
        refresh?.Cancel();
        refresh = operation;
        SetBusy(true);
        try
        {
            byte[]? candidate = tab.Pdf;
            if (candidate == null)
            {
                var snapshot = await EngineClient.PrintSubreportAsync(sourceReport, sourceData, tab.Path, savedSelection, operation.Token);
                if (revision != version) return;
                candidate = Convert.FromBase64String(snapshot.Pdf);
                tab.Links = snapshot.Links;
                tab.Message = string.Join("\n", snapshot.Warnings);
            }
            var result = await EngineClient.PrintPageAsync(candidate, tab.Page, operation.Token);
            if (revision != version) return;
            if (close != null) openTabs.RemoveAll(t => DescendsFrom(t, close));
            if (activeTab?.Parent != null && activeTab != tab)
            {
                activeTab.Pdf = null;
                activeTab.Links = Array.Empty<PrintSubreportLink>();
            }
            if (!openTabs.Contains(tab)) openTabs.Add(tab);
            activeTab = tab; tab.Pdf = pdf = candidate;
            UpdateTabs(); DisplayPage(result);
            message.Text = tab.Message;
        }
        catch (Exception ex) { if (revision == version) { UpdateTabs(); message.Text = ex.Message; } }
        finally
        {
            if (ReferenceEquals(refresh, operation)) refresh = null;
            if (revision == version)
            {
                SetBusy(false);
                if (tabBar.IsVisible) (tabStrip.SelectedItem as TabItem)?.Focus();
                else if (linkLayer.Children.Count > 0) linkLayer.Children[0].Focus();
            }
        }
    }

    private static bool DescendsFrom(ReportTab tab, ReportTab parent)
    {
        for (ReportTab? current = tab; current != null; current = current.Parent) if (current == parent) return true;
        return false;
    }
}
