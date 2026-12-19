using System;
using System.Collections.Generic;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private readonly EditorHistory history = new();
    private readonly Func<RestoreRevision> captureRevision;

    private void EditSidebar<T>(Func<TemplateChanges, Dictionary<string, T>> values, string id, T? value,
        Action refresh) where T : class
    {
        bool dirty = IsDirty;
        if (!dirty && !canEdit()) { Select(selected, selectedGroup, selectedSection); return; }
        SealCaptionSession();
        history.ChangeSidebar(edits, values, id, value, captureRevision());
        refresh();
        if (dirty != IsDirty) dirtyChanged(IsDirty);
    }

    internal void RecordGroupEdit(Func<bool> undo, Func<bool> redo)
    {
        // The caption change happened before this edit, so it goes in first.
        SealCaptionSession();
        history.Record(undo, redo);
    }

    private void ClearGroupHistory()
    {
        history.Clear();
        captionSession = null;
    }

    private bool MissingHistoryTarget() => history.MissingTarget();

    // Navigating the design preserves undo. A text box owns undo while it has focus.
    internal bool CanStepGroupEdit(bool redo) => !readOnly && !showingPreview &&
        IsEnabled && Keyboard.FocusedElement is not TextBoxBase && ReferenceEquals(Content, designSurface) &&
        history.CanStep(redo, CaptionChanged);

    internal void StepGroupEdit(bool redo)
    {
        if (!CanStepGroupEdit(redo)) return;
        bool hadFocus = IsKeyboardFocusWithin;
        CommitTextEdit();
        if (!CanStepGroupEdit(redo)) return;

        switch (history.Step(redo))
        {
            case HistoryStep.Applied:
                HistoryStepped?.Invoke();
                if (hadFocus) FocusOutline();
                break;
            case HistoryStep.MissingTarget:
                captionSession = null;
                description.Text = "Undo history was reset because an object of the next step is no longer in the design.";
                break;
        }
    }

    // The pane checks whether the restored revision and pending edits equal the saved file.
    internal event Action? HistoryStepped;
}
