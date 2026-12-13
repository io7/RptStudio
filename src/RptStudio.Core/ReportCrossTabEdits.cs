namespace RptStudio.Core;

public sealed partial class ReportDocument
{
    private byte[] SetCrossTabProperties(ObjectFormatChange change)
    {
        var sheet = InspectFormat(change.Target);
        static bool Definition(PropertyEdit p) => p.Key is NativeCrossTabRow.Key or NativeCrossTabColumn.Key ||
            p.Key.StartsWith("Summary", StringComparison.Ordinal);
        var style = change.Properties.Where(p => !Definition(p)).ToArray();
        var settings = CrossTabExpert.Translate(change with { Properties = style }, sheet);
        if (style.Length == change.Properties.Count) return SetObjectFormat(settings);

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var edit in change.Properties.Where(Definition))
        {
            if (edit.ChangesFormula || edit.Value == null || !values.TryAdd(edit.Key, edit.Value) ||
                !sheet.Properties.Any(p => p.Key == edit.Key && p.Input is "number" or "choice"))
                throw new ArgumentException("Choose each available cross-tab setting once.");
        }
        var (part, layout) = WritableScope(change.Target.Scope);
        var edits = new SortedDictionary<int, (int Size, byte[] Data)>();
        var summaries = NativeCrossTabEdit.Read(part, layout, change.Target.Index, out var grid);
        if (values.Remove(NativeCrossTabRow.Key, out string? rowField))
        {
            var row = NativeCrossTabRow.Read(part, change.Target.Index, grid)
                ?? throw new ArgumentException("This cross-tab row cannot be changed.");
            row.Change(rowField, edits);
        }
        if (values.Remove(NativeCrossTabColumn.Key, out string? field))
        {
            var column = NativeCrossTabColumn.Read(part, change.Target.Index, grid)
                ?? throw new ArgumentException("This cross-tab column cannot be changed.");
            column.Change(field, edits);
        }
        foreach (var item in summaries)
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
        // The new field names and captions can change the offsets of the style records. Reopen
        // the in-memory copy before applying the rest of this one dialog edit.
        return style.Length == 0 ? bytes : Open(bytes).SetObjectFormat(settings);
    }
}
