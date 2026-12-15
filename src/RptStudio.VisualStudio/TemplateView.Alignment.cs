using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

// Align with Object…: line up a text or field with another one in the open report scope, as the
// VS Code designer does. The result is one pending bounds edit and one designer Undo step.
internal sealed partial class TemplateView
{
    private readonly MenuItem alignMenuItem = new() { Header = "_Align with Object…" };

    // The first slice aligns movable text and fields with a real size in the open scope only.
    // Drawings, pictures, grids, cross-tabs and subreport objects keep their own move rules.
    private bool Alignable(TemplateObject? obj) =>
        obj is { Kind: "Text" or "Field heading" or "Field", CanSetBounds: true, Endpoint: null } &&
        !readOnly && !showingPreview && current.LegacyArchive == null && ReferenceEquals(Content, designSurface) &&
        visuals.ContainsKey(obj) && CanvasAlignment.Sized(AlignBoxOf(obj));

    private AlignBox AlignBoxOf(TemplateObject obj)
    {
        var b = Bounds(obj);
        return new AlignBox(b.Left, b.Top, b.Width, b.Height);
    }

    // The menu needs only the first possible reference. Labels are built when the dialog opens.
    private bool CanAlign(TemplateObject? obj) =>
        Alignable(obj) && current.Sections.Any(s => s.Objects.Any(o => !ReferenceEquals(o, obj) && Alignable(o)));

    private List<(TemplateObject Object, int Section, string Label)> AlignmentChoices(TemplateObject target)
    {
        var found = new List<(TemplateObject Object, int Section)>();
        for (int i = 0; i < current.Sections.Length; i++)
            foreach (var obj in current.Sections[i].Objects)
                if (!ReferenceEquals(obj, target) && Alignable(obj)) found.Add((obj, i));
        var labels = CanvasAlignment.ChoiceLabels(found.Select(c =>
            (current.Sections[c.Section].Name + " · " + CanvasAlignment.ObjectLabel(c.Object.Kind, c.Object.Name, TextOf(c.Object)),
             c.Object.Name)).ToList());
        return found.Select((c, i) => (c.Object, c.Section, labels[i])).ToList();
    }

    private void OpenAlignment()
    {
        if (selected is not { } target) return;
        CommitTextEdit();
        EndCanvasMove();
        if (!CanAlign(target)) return;
        var choices = AlignmentChoices(target);
        if (choices.Count == 0) return;
        var layout = current;
        var scope = documents.SelectedItem;
        int home = System.Array.FindIndex(layout.Sections, s => s.Objects.Contains(target));

        var window = FormatWindow(Window.GetWindow(this) ?? Application.Current.MainWindow, "Align with Object", "RptStudioAlignObject", 470, 270);
        window.SizeToContent = SizeToContent.Height;
        window.MaxHeight = SystemParameters.WorkArea.Height;
        var body = new DockPanel { Margin = new Thickness(16) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var apply = DialogButton("Apply", "RptStudioAlignApply");
        apply.IsDefault = true;
        actions.Children.Add(apply);
        actions.Children.Add(DialogButton("Cancel", "RptStudioAlignCancel", true));
        DockPanel.SetDock(actions, Dock.Bottom);
        body.Children.Add(actions);
        var content = new StackPanel();
        body.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });

        var intro = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
            Text = "Align " + CanvasAlignment.ObjectLabel(target.Kind, target.Name, TextOf(target)) + " with another object. Only its left edge or width changes." };
        UseDesignerTextColor(intro);
        // Leave the reference, alignment and result visible even for a multi-paragraph caption.
        content.Children.Add(new ScrollViewer { Content = intro, MaxHeight = 76, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var reference = new ComboBox { ItemsSource = choices.Select(c => c.Label).ToArray(), IsTextSearchEnabled = true, MinWidth = 260, MaxWidth = 600,
            SelectedIndex = CanvasAlignment.DefaultReference(AlignBoxOf(target), home, choices.Select(c => (c.Section, AlignBoxOf(c.Object))).ToList()) };
        var edge = new ComboBox { ItemsSource = CanvasAlignment.Edges.Select(e => e.Text).ToArray(), SelectedIndex = 0, MinWidth = 160, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(reference, "Reference object");
        AutomationProperties.SetAutomationId(reference, "RptStudioAlignReference");
        AutomationProperties.SetName(edge, "Align");
        AutomationProperties.SetAutomationId(edge, "RptStudioAlignEdge");
        var fields = new Grid();
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        fields.ColumnDefinitions.Add(new ColumnDefinition());
        void AddField(int row, string name, Control control)
        {
            fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new Label { Content = name, Target = control, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(0, 3, 12, 3) };
            control.Margin = new Thickness(0, 2, 0, 2);
            Grid.SetRow(label, row); fields.Children.Add(label);
            Grid.SetRow(control, row); Grid.SetColumn(control, 1); fields.Children.Add(control);
        }
        AddField(0, "_Reference object", reference);
        AddField(1, "_Align", edge);
        content.Children.Add(fields);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        AutomationProperties.SetAutomationId(status, "RptStudioAlignStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Assertive);
        UseDesignerTextColor(status);
        content.Children.Add(status);
        void ShowStatus(string message)
        {
            if (status.Text == message) return;
            status.Text = message;
            if (message.Length > 0 && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                UIElementAutomationPeer.CreatePeerForElement(status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
        reference.SelectionChanged += (_, _) => ShowStatus("");
        edge.SelectionChanged += (_, _) => ShowStatus("");

        apply.Click += (_, _) =>
        {
            var other = (uint)reference.SelectedIndex < (uint)choices.Count ? choices[reference.SelectedIndex].Object : null;
            // Recheck the scope, the objects and editability: the report may have changed meanwhile.
            if (!ReferenceEquals(current, layout) || !ReferenceEquals(documents.SelectedItem, scope) || !Alignable(target) || !Alignable(other))
            {
                ShowStatus(CanvasAlignment.Changed);
                return;
            }
            var now = AlignBoxOf(target);
            string? value = (uint)edge.SelectedIndex < (uint)CanvasAlignment.Edges.Length ? CanvasAlignment.Edges[edge.SelectedIndex].Value : null;
            var (result, error) = CanvasAlignment.Align(now, AlignBoxOf(other!), value, layout.WidthTwips);
            if (error != null || result is not { } aligned) { ShowStatus(error ?? CanvasAlignment.NoEdge); return; }
            if (aligned.SameAs(now)) { ShowStatus(CanvasAlignment.AlreadyAligned); return; }
            var bounds = new TemplateBounds { Left = aligned.Left, Top = aligned.Top, Width = aligned.Width, Height = aligned.Height };
            // The same call as the end of a drag: one pending bounds edit and one Undo step.
            SetBounds(target, bounds);
            // A refused checkout leaves the bounds as they were. Keep the dialog open to say so.
            if (!Bounds(target).SameAs(bounds)) { ShowStatus("The report could not be changed. Check write access and try again."); return; }
            window.DialogResult = true;
        };
        window.Content = body;
        window.ContentRendered += (_, _) => reference.Focus();
        window.ShowDialog();
        // Apply, Cancel and Escape give focus back to the object. Apply rebuilt the outline while the
        // dialog was open, and WPF adds the new nodes to the visual tree only in its next layout
        // pass. That pass has not run when ShowDialog returns, and a node outside the visual tree
        // cannot take keyboard focus, so lay the outline out first.
        if (ReferenceEquals(Content, designSurface) && visuals.TryGetValue(target, out var visual))
        {
            visual.Node.IsSelected = true;
            tree.UpdateLayout();
            visual.Node.Focus();
        }
    }
}
