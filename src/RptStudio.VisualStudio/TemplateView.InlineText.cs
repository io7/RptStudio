using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Microsoft.VisualStudio.Shell;

namespace RptStudio.VisualStudio;

// Edit Text Object, as in Crystal Reports: the caption of a text object or field heading is
// edited in place on the canvas, with no dialog. Each change of the text goes at once through
// SetLabel, the same checkout, pending edit and dirty notification as the sidebar label. So the
// first change of a clean report checks it out and marks it dirty: Save is available, Close asks
// to save, and Save or an operation writes the typed text. Ctrl+Enter or moving the focus
// elsewhere in the designer ends the edit. Escape puts back the caption that the object had
// when the edit started; when that was the only change, the report is clean again. While the
// box has focus, Ctrl+Z is the box's own; the ended edit is one step of the designer's Undo.
internal sealed partial class TemplateView
{
    private TextEdit? textEdit;

    private enum TextEditEnd
    {
        // Keep the typed text.
        Commit,
        // Escape: put back the caption from the start of the edit.
        Cancel,
        // A rerender or an operation: close the box. The typed text is already in the pending edits.
        Drop
    }

    private sealed class TextEdit(TemplateObject obj, Border frame, TextBlock text, TextBox editor, TemplateLayout layout, object? scope,
        string original, string? label)
    {
        public TemplateObject Object { get; } = obj;
        public Border Frame { get; } = frame;
        public TextBlock Text { get; } = text;
        public TextBox Editor { get; } = editor;
        public TemplateLayout Layout { get; } = layout;
        public object? Scope { get; } = scope;
        // The caption and the pending label (null: the stored caption) when the edit started.
        public string Original { get; } = original;
        public string? Label { get; } = label;
        // True while a change goes through the checkout, which can show a dialog and take the focus.
        public bool Applying { get; set; }
    }

    private bool CanEditText(TemplateObject? obj) =>
        obj is { Editable: true, Kind: "Text" or "Field heading" } && !readOnly && !showingPreview && IsEnabled &&
        ReferenceEquals(Content, designSurface);

    private void BeginTextEdit()
    {
        if (selected is not { } obj || !CanEditText(obj)) return;
        CommitTextEdit();
        if (!ReferenceEquals(selected, obj) || !visuals.TryGetValue(obj, out var visual) ||
            !ReferenceEquals(visual.Frame.Child, visual.Text) || visual.Frame.Visibility != Visibility.Visible) return;
        EndCanvasMove();
        selectTool.IsChecked = true;
        var text = visual.Text;
        string original = TextOf(obj);
        var editor = new TextBox
        {
            AcceptsReturn = obj.CanEditParagraphs, AcceptsTab = false, MaxLength = 2048,
            TextWrapping = text.TextWrapping,
            FontFamily = text.FontFamily, FontSize = text.FontSize, FontWeight = text.FontWeight, FontStyle = text.FontStyle,
            TextDecorations = text.TextDecorations, TextAlignment = text.TextAlignment,
            Foreground = text.Foreground, Background = text.Background ?? Brushes.White,
            BorderThickness = new Thickness(0), Padding = new Thickness(0), Margin = new Thickness(0),
            VerticalContentAlignment = VerticalAlignment.Top,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden
        };
        // The box's own Undo must stop at the starting caption, not at an empty box.
        editor.IsUndoEnabled = false;
        editor.Text = original;
        editor.IsUndoEnabled = true;
        AutomationProperties.SetAutomationId(editor, "RptStudioInlineText");
        AutomationProperties.SetName(editor, "Text of " + (obj.Name.Length > 0 ? obj.Name : obj.Kind));
        AutomationProperties.SetHelpText(editor, obj.CanEditParagraphs
            ? "Enter adds a line. Ctrl+Enter applies the text. Escape cancels."
            : "Enter applies the text. Escape cancels.");
        var edit = new TextEdit(obj, visual.Frame, text, editor, current, documents.SelectedItem, original,
            edits.Labels.TryGetValue(obj.Id, out var pending) ? pending : null);
        textEdit = edit;
        editor.TextChanged += (_, _) => ApplyTextEdit(edit);
        editor.PreviewKeyDown += (_, e) =>
        {
            if (!ReferenceEquals(textEdit, edit)) return;
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                EndTextEdit(TextEditEnd.Cancel, true);
            }
            else if (e.Key == Key.Enter && (Keyboard.Modifiers == ModifierKeys.Control ||
                !obj.CanEditParagraphs && Keyboard.Modifiers == ModifierKeys.None))
            {
                e.Handled = true;
                EndTextEdit(TextEditEnd.Commit, true);
            }
        };
        editor.LostKeyboardFocus += (_, e) =>
        {
            if (!ReferenceEquals(textEdit, edit) || edit.Applying || IsWithin(e.NewFocus as DependencyObject, editor) ||
                InMenuOf(e.NewFocus as DependencyObject, editor)) return;
            // An operation disables the designer and then rebuilds it. It already has the typed text.
            if (!IsEnabled) EndTextEdit(TextEditEnd.Drop, false);
            // Focus left Visual Studio or went to a native window. Keep the edit for the return.
            else if (e.NewFocus == null) return;
            else EndTextEdit(TextEditEnd.Commit, false);
        };
        visual.Frame.Child = editor;
        visual.Frame.BringIntoView();
        // Focus after the context menu has closed and given focus back, so its keys stay out of the box.
        ThreadHelper.JoinableTaskFactory.StartOnIdle(() =>
        {
            if (!ReferenceEquals(textEdit, edit)) return;
            editor.Focus();
            editor.SelectAll();
        }).Task.FileAndForget("RptStudio/EditTextObject");
    }

    // Save, Format Object, Undo and other operations call this before they read the pending edits.
    // Keyboard focus moves from the closed box to the object's outline node. The caption change of
    // the box or the sidebar label goes into the undo history first, as one step.
    internal void CommitTextEdit()
    {
        EndTextEdit(TextEditEnd.Commit, textEdit?.Editor.IsKeyboardFocusWithin == true);
        SealCaptionSession();
    }

    // The edit still belongs to the frame, scope and layout that it opened on.
    private bool TextEditIsCurrent(TextEdit edit) =>
        ReferenceEquals(current, edit.Layout) && ReferenceEquals(documents.SelectedItem, edit.Scope) &&
        visuals.TryGetValue(edit.Object, out var visual) && ReferenceEquals(visual.Frame, edit.Frame) && CanEditText(edit.Object);

    private string? PendingLabel(TemplateObject obj) => edits.Labels.TryGetValue(obj.Id, out var value) ? value : null;

    // Puts the text of the box into the pending edits, as the sidebar label does for each keystroke.
    private void ApplyTextEdit(TextEdit edit)
    {
        if (!ReferenceEquals(textEdit, edit) || edit.Applying || !TextEditIsCurrent(edit)) return;
        var obj = edit.Object;
        var box = edit.Editor;
        string typed = box.Text;
        // Unchanged text keeps its own line breaks (CRLF or LF). New breaks follow the caption, else Windows.
        bool unixLines = edit.Original.IndexOf('\n') >= 0 && edit.Original.IndexOf("\r\n", StringComparison.Ordinal) < 0;
        string text = Lines(typed, false) == Lines(edit.Original, false) ? edit.Original : Lines(typed, !unixLines);
        string? stored = text == edit.Original ? edit.Label : SameCaption(text, obj.Text) ? null : text;
        if (PendingLabel(obj) == stored) return;
        bool applied;
        edit.Applying = true;
        try { applied = SetLabel(obj, stored); }
        finally { edit.Applying = false; }
        // The checkout can reload the report, which ends this edit.
        if (!ReferenceEquals(textEdit, edit)) return;
        if (applied) ShowLabelText(obj);
        // The checkout was declined: the report stays as it was.
        else EndTextEdit(TextEditEnd.Cancel, true);
    }

    private void EndTextEdit(TextEditEnd end, bool restoreFocus)
    {
        if (textEdit is not { } edit) return;
        if (end == TextEditEnd.Commit) ApplyTextEdit(edit);
        // A declined checkout has ended the edit already.
        if (!ReferenceEquals(textEdit, edit)) return;
        textEdit = null;
        if (ReferenceEquals(edit.Frame.Child, edit.Editor)) edit.Frame.Child = edit.Text;
        var obj = edit.Object;
        // Also a blank caption or one with CRLF line breaks comes back exactly. When the edit was
        // the only change, SetLabel reports the report as clean again.
        if (end == TextEditEnd.Cancel && TextEditIsCurrent(edit) && PendingLabel(obj) != edit.Label && SetLabel(obj, edit.Label))
            ShowLabelText(obj);
        // The edit is one undo step. Escape has put back its starting caption, so it adds none.
        SealCaptionSession();
        if (restoreFocus && IsEnabled && visuals.TryGetValue(obj, out var entry)) entry.Node.Focus();
    }

    private void ShowLabelText(TemplateObject obj)
    {
        if (!ReferenceEquals(selected, obj)) return;
        updating = true;
        label.Text = TextOf(obj);
        updating = false;
    }

    private static string Lines(string text, bool windows)
    {
        string unix = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return windows ? unix.Replace("\n", "\r\n") : unix;
    }

    private static bool IsWithin(DependencyObject? node, DependencyObject root)
    {
        for (; node != null; node = node is Visual or Visual3D ? VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            if (ReferenceEquals(node, root)) return true;
        return false;
    }

    // The text box opens its own Cut, Copy and Paste menu. Focus in that menu stays in the edit.
    private static bool InMenuOf(DependencyObject? node, UIElement editor)
    {
        for (; node != null; node = node is Visual or Visual3D ? VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            if (node is ContextMenu menu) return ReferenceEquals(menu.PlacementTarget, editor) || IsWithin(menu.PlacementTarget, editor);
        return false;
    }
}
