namespace RptStudio.Core;

public sealed partial class ReportDocument
{
    private byte[] SetCrossTabProperties(ObjectFormatChange change)
    {
        var sheet = InspectFormat(change.Target);
        var style = change.Properties.Where(p => !p.Key.StartsWith("Summary", StringComparison.Ordinal)).ToArray();
        var settings = CrossTabExpert.Translate(change with { Properties = style }, sheet);
        if (style.Length == change.Properties.Count) return SetObjectFormat(settings);

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var edit in change.Properties.Where(p => p.Key.StartsWith("Summary", StringComparison.Ordinal)))
        {
            if (edit.ChangesFormula || edit.Value == null || !values.TryAdd(edit.Key, edit.Value) ||
                !sheet.Properties.Any(p => p.Key == edit.Key && p.Input is "number" or "choice"))
                throw new ArgumentException("Choose each available cross-tab calculation setting once.");
        }
        var (part, layout) = WritableScope(change.Target.Scope);
        var edits = new SortedDictionary<int, (int Size, byte[] Data)>();
        foreach (var item in NativeCrossTabEdit.Read(part, layout, change.Target.Index, out _))
            item.Change(values, edits);

        if (edits.Count == 0) return style.Length == 0 ? original : SetObjectFormat(settings);
        using var output = new MemoryStream();
        int offset = 0;
        foreach (var (start, edit) in edits)
        {
            output.Write(part.Payload.AsSpan(offset, start - offset));
            output.Write(edit.Data);
            offset = start + edit.Size;
        }
        output.Write(part.Payload.AsSpan(offset));
        byte[] payload = output.ToArray();
        TextRecord.ValidateFrames(payload);
        byte[] bytes = WriteContents(part, ContentsCodec.Encode(payload, part.Envelope));
        // The new captions can change the offsets of the style records. Reopen
        // the in-memory copy before applying the rest of this one dialog edit.
        return style.Length == 0 ? bytes : Open(bytes).SetObjectFormat(settings);
    }
}
