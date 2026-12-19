namespace RptStudio.Core;

public sealed record NewSubreportClock(string Scope, string Design, int Day, int Seconds);

public sealed partial class ReportDocument
{
    public NewSubreportClock? CaptureNewSubreportClock(string scope, DateTime? localCreationTime)
    {
        var (part, _) = WritableScope(scope);
        if (scope.Length == 0 || NativeSubreportDirectory.Read(part.Records.FirstOrDefault()) is not { } header) return null;
        var clock = localCreationTime.HasValue ? LocalClock(localCreationTime.Value) : header.Modification;
        return new(scope, header.NewChildDesign(part.Payload, part.PromptManager), clock.Day, clock.Seconds);
    }

    private static bool SamePrompts(ReportDefinitionPart current, ReportDefinitionPart? previous) =>
        current.PromptManager == null
            ? previous?.PromptManager == null
            : previous?.PromptManager != null && current.PromptManager.AsSpan().SequenceEqual(previous.PromptManager);

    private static SavedReportClock LocalClock(DateTime local) =>
        new(DateOnly.FromDateTime(local).DayNumber + 1_721_425, (int)local.TimeOfDay.TotalSeconds);

    /// <summary>Apply the durable clocks from a saved report, or date a changed design at the given local save time.</summary>
    public byte[] WithModificationClocks(ReadOnlySpan<byte> savedBytes, DateTime? localSaveTime,
        IReadOnlyList<NewSubreportClock>? newChildren = null)
    {
        if (rootPart == null || (newChildren is not { Count: > 0 } && original.AsSpan().SequenceEqual(savedBytes))) return (byte[])original.Clone();
        var saved = savedBytes.IsEmpty ? null : Open(savedBytes).rootPart;
        var now = localSaveTime.HasValue ? LocalClock(localSaveTime.Value) : null;
        var stamps = new List<(ReportDefinitionPart Part, NativeSubreportDirectory Header, SavedReportClock Value)>();
        Visit(rootPart, saved);
        if (stamps.Count == 0) return (byte[])original.Clone();
        return WriteCopy(storage =>
        {
            foreach (var (part, header, value) in stamps)
                ReplaceContents(storage, part, _ => ContentsCodec.Encode(header.SetModification(part.Payload, value), part.Envelope));
        });

        bool Visit(ReportDefinitionPart part, ReportDefinitionPart? previous)
        {
            var header = NativeSubreportDirectory.Read(part.Records.FirstOrDefault());
            var oldHeader = NativeSubreportDirectory.Read(previous?.Records.FirstOrDefault());
            bool changed = previous?.Children.Count != part.Children.Count;
            foreach (var (slot, child) in part.Children)
                changed |= Visit(child, previous?.Children.GetValueOrDefault(slot));
            if (header == null) return changed || previous == null || !part.Payload.AsSpan().SequenceEqual(previous.Payload) || !SamePrompts(part, previous);
            var wanted = oldHeader?.Modification;
            if (newChildren?.FirstOrDefault(c => c.Scope == part.Scope) is { } origin)
            {
                // SAP keeps an untouched child at creation/import time. Its first edited save dates it with the parent.
                changed = true;
                wanted = new(origin.Day, origin.Seconds);
                if (now != null && !header.MatchesNewChildDesign(origin.Design, part.Payload, part.PromptManager)) wanted = now;
            }
            else if (now != null && (part == rootPart || oldHeader != null))
            {
                changed |= oldHeader == null || previous == null || !header.SameDesign(part.Payload, oldHeader, previous.Payload) || !SamePrompts(part, previous);
                if (changed) wanted = now;
            }
            if (wanted != null && header.Modification != wanted) stamps.Add((part, header, wanted));
            return changed;
        }
    }
}
