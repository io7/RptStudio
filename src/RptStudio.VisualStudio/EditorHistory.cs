using System;
using System.Collections.Generic;

namespace RptStudio.VisualStudio;

internal enum HistoryStep { Unchanged, Applied, MissingTarget }
internal delegate bool RestoreRevision(TemplateChanges pending);

internal sealed class EditorHistory
{
    private readonly Stack<(Func<bool> Undo, Func<bool> Redo)> undoSteps = new(), redoSteps = new();
    private bool missingTarget;

    internal void Record(Func<bool> undo, Func<bool> redo)
    {
        undoSteps.Push((undo, redo));
        redoSteps.Clear();
    }

    // A save can renumber later controls, or remove the last use of a database
    // field. Replay the change against the layout and bytes it was made on.
    // Only the pending dictionaries need a snapshot. The pane shares the file.
    internal void ChangeSidebar<T>(TemplateChanges pending, Func<TemplateChanges, Dictionary<string, T>> values,
        string id, T? value, RestoreRevision restore) where T : class
    {
        var before = pending.Copy();
        Put(values(pending), id, value);
        RecordChange(before, values, id, value, restore);
    }

    // A caption is in the pending changes while the user types. Its step starts from the changes before the first key.
    internal void RecordChange<T>(TemplateChanges before, Func<TemplateChanges, Dictionary<string, T>> values,
        string id, T? value, RestoreRevision restore) where T : class =>
        Record(() => restore(before), () =>
        {
            var after = before.Copy();
            Put(values(after), id, value);
            return restore(after);
        });

    private static void Put<T>(Dictionary<string, T> values, string id, T? value) where T : class
    {
        if (value == null) values.Remove(id);
        else values[id] = value;
    }

    internal void Clear()
    {
        undoSteps.Clear();
        redoSteps.Clear();
    }

    // An open edit counts as the next undo step. It invalidates redo only when committed.
    internal bool CanStep(bool redo, bool pendingEdit) =>
        redo ? redoSteps.Count > 0 && !pendingEdit : undoSteps.Count > 0 || pendingEdit;

    // Restore callbacks return false for a declined checkout. A missing object also makes
    // the rest of the history unsafe to replay, so the callback identifies that case.
    internal bool MissingTarget()
    {
        missingTarget = true;
        return false;
    }

    internal HistoryStep Step(bool redo)
    {
        var from = redo ? redoSteps : undoSteps;
        var to = redo ? undoSteps : redoSteps;
        if (from.Count == 0) return HistoryStep.Unchanged;

        var edit = from.Peek();
        missingTarget = false;
        bool done = redo ? edit.Redo() : edit.Undo();
        if (missingTarget)
        {
            Clear();
            return HistoryStep.MissingTarget;
        }
        if (!done) return HistoryStep.Unchanged;

        to.Push(from.Pop());
        return HistoryStep.Applied;
    }
}
