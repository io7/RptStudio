using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace RptStudio.VisualStudio;

public sealed partial class ReportPane
{
    private readonly SelectionContainer propertySelection = new();
    private ITrackSelection? selectionTracker;
    private DispatcherTimer? propertyTimer;
    private long selectionVersion;

    private void InitializePropertyBrowser()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        selectionTracker = GetService(typeof(STrackSelection)) as ITrackSelection;
        propertyTimer = new DispatcherTimer(DispatcherPriority.Background, surface.Dispatcher) { Interval = TimeSpan.FromMilliseconds(100) };
        propertyTimer.Tick += PublishProperties;
        surface.PropertySelectionChanged += QueueProperties;
        surface.IsVisibleChanged += VisibilityChanged;
        surface.PropertiesRequested += ShowPropertyBrowser;
        QueueProperties();
    }

    private void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => QueueProperties();

    private void QueueProperties()
    {
        selectionVersion++;
        propertyTimer?.Stop();
        if (surface.IsVisible && selectionTracker != null) propertyTimer?.Start();
    }

    private void PublishProperties(object sender, EventArgs args)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        propertyTimer?.Stop();
        PublishPropertiesAsync().FileAndForget("RptStudio/Properties");
    }

    private async Task PublishPropertiesAsync()
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        long version = selectionVersion;
        var target = surface.FormatTargetForSelection();
        object[] objects = Array.Empty<object>();
        try
        {
            if (target != null)
            {
                var sheet = await InspectFormatAsync(target);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (version != selectionVersion) return;
                objects = new object[] { new ReportPropertySelection(sheet, surface.SelectionReadOnly, edit =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    if (version != selectionVersion || !surface.IsVisible) throw new InvalidOperationException("The report selection changed.");
                    var change = new TemplateObjectFormat { Target = target, Properties = new[] { edit } };
                    ThreadHelper.JoinableTaskFactory.Run(() => CheckObjectFormatAsync(change));
                    if (!SetObjectFormat(change, false)) throw new InvalidOperationException("The report could not accept this change.");
                }) };
            }
        }
        catch (Exception error)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (version != selectionVersion) return;
            surface.ShowError(error.Message);
        }
        if (version != selectionVersion || !surface.IsVisible || selectionTracker == null) return;
        propertySelection.SelectableObjects = objects;
        propertySelection.SelectedObjects = objects;
        selectionTracker.OnSelectChange(propertySelection);
    }

    private void ShowPropertyBrowser()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (GetService(typeof(SVsUIShell)) is not IVsUIShell shell) return;
        var id = new Guid(ToolWindowGuids.PropertyBrowser);
        if (ErrorHandler.Succeeded(shell.FindToolWindow((uint)__VSFINDTOOLWIN.FTW_fForceCreate, ref id, out var frame))) frame?.Show();
        QueueProperties();
    }

    private void ClosePropertyBrowser()
    {
        selectionVersion++;
        propertyTimer?.Stop();
        surface.PropertySelectionChanged -= QueueProperties;
        surface.PropertiesRequested -= ShowPropertyBrowser;
        surface.IsVisibleChanged -= VisibilityChanged;
        if (propertyTimer != null) propertyTimer.Tick -= PublishProperties;
        selectionTracker = null;
    }
}
