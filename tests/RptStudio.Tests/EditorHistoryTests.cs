using RptStudio.VisualStudio;
using Xunit;

namespace RptStudio.Tests;

public sealed class EditorHistoryTests
{
    private const bool Undo = false, Redo = true;

    [Fact]
    public void RecordingDoesNotApplyTheEditAgainAndStepsFollowTheOriginalOrder()
    {
        var history = new EditorHistory();
        var log = new List<string>();
        bool Apply(string name) { log.Add(name); return true; }

        history.Record(() => Apply("remove field"), () => Apply("insert field"));
        history.Record(() => Apply("restore position"), () => Apply("align"));
        Assert.Empty(log);
        Assert.Equal(HistoryStep.Applied, history.Step(Undo));
        Assert.Equal(HistoryStep.Applied, history.Step(Undo));
        Assert.Equal(HistoryStep.Unchanged, history.Step(Undo));
        Assert.Equal(HistoryStep.Applied, history.Step(Redo));
        Assert.Equal(HistoryStep.Applied, history.Step(Redo));
        Assert.Equal(HistoryStep.Unchanged, history.Step(Redo));
        Assert.Equal(new[] { "restore position", "remove field", "insert field", "align" }, log);
    }

    [Fact]
    public void AnOpenCaptionTemporarilyHidesRedoAndCancellingKeepsIt()
    {
        var history = new EditorHistory();
        history.Record(() => true, () => true);
        Assert.Equal(HistoryStep.Applied, history.Step(Undo));
        Assert.True(history.CanStep(Undo, pendingEdit: true));
        Assert.False(history.CanStep(Redo, pendingEdit: true));
        Assert.False(history.CanStep(Undo, pendingEdit: false));
        Assert.True(history.CanStep(Redo, pendingEdit: false));
        Assert.Equal(HistoryStep.Applied, history.Step(Redo));
    }

    [Fact]
    public void ACommittedEditReplacesOnlyTheRedoBranch()
    {
        var history = new EditorHistory();
        int position = 2;
        bool Move(int to) { position = to; return true; }

        history.Record(() => Move(0), () => Move(1));
        history.Record(() => Move(1), () => Move(2));
        Assert.Equal(HistoryStep.Applied, history.Step(Undo));
        Assert.Equal(1, position);
        Move(3);
        history.Record(() => Move(1), () => Move(3));
        Assert.Equal(HistoryStep.Unchanged, history.Step(Redo));
        Assert.Equal(3, position);
        Assert.Equal(HistoryStep.Applied, history.Step(Undo));
        Assert.Equal(1, position);
        Assert.Equal(HistoryStep.Applied, history.Step(Undo));
        Assert.Equal(0, position);
        Assert.Equal(HistoryStep.Applied, history.Step(Redo));
        Assert.Equal(HistoryStep.Applied, history.Step(Redo));
        Assert.Equal(3, position);
    }

    [Theory]
    [InlineData(Undo)]
    [InlineData(Redo)]
    public void ADeclinedCheckoutLeavesTheSameStepAvailableForRetry(bool redo)
    {
        var history = new EditorHistory();
        bool allowed = true;
        int calls = 0;
        bool Restore() { calls++; return allowed; }

        history.Record(Restore, Restore);
        if (redo) Assert.Equal(HistoryStep.Applied, history.Step(Undo));
        calls = 0;
        allowed = false;
        Assert.Equal(HistoryStep.Unchanged, history.Step(redo));
        Assert.True(history.CanStep(redo, false));
        Assert.False(history.CanStep(!redo, false));
        allowed = true;
        Assert.Equal(HistoryStep.Applied, history.Step(redo));
        Assert.Equal(2, calls);
        Assert.False(history.CanStep(redo, false));
        Assert.True(history.CanStep(!redo, false));
    }

    [Theory]
    [InlineData(Undo)]
    [InlineData(Redo)]
    public void AMissingTargetClearsBothDirectionsAndTheNextEditStartsFresh(bool redo)
    {
        var history = new EditorHistory();
        bool exists = true;
        bool Restore() => exists || history.MissingTarget();

        for (int i = 0; i < 3; i++) history.Record(Restore, Restore);
        Assert.Equal(HistoryStep.Applied, history.Step(Undo));
        exists = false;
        Assert.Equal(HistoryStep.MissingTarget, history.Step(redo));
        Assert.False(history.CanStep(Undo, false));
        Assert.False(history.CanStep(Redo, false));
        history.Record(() => true, () => true);
        Assert.Equal(HistoryStep.Applied, history.Step(Undo));
        Assert.Equal(HistoryStep.Unchanged, history.Step(Undo));
    }

    [Fact]
    public void AnExceptionDoesNotTransferTheStep()
    {
        var history = new EditorHistory();
        bool failed = true;
        history.Record(() => failed ? throw new InvalidOperationException() : true, () => true);
        Assert.Throws<InvalidOperationException>(() => history.Step(Undo));
        Assert.False(history.CanStep(Redo, false));
        failed = false;
        Assert.Equal(HistoryStep.Applied, history.Step(Undo));
    }

    [Fact]
    public void ClearingOneDocumentDoesNotAffectAnother()
    {
        var first = new EditorHistory();
        var second = new EditorHistory();
        first.Record(() => true, () => true);
        first.Record(() => true, () => true);
        second.Record(() => true, () => true);
        Assert.Equal(HistoryStep.Applied, first.Step(Undo));
        first.Clear();
        Assert.Equal(HistoryStep.Unchanged, first.Step(Undo));
        Assert.Equal(HistoryStep.Unchanged, first.Step(Redo));
        Assert.Equal(HistoryStep.Applied, second.Step(Undo));
    }
}
