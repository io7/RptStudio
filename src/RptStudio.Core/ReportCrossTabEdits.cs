namespace RptStudio.Core;

public sealed partial class ReportDocument
{
    /// <summary>Insert a cross-tab with one or more row and column levels in a report header or footer.</summary>
    public byte[] InsertCrossTab(NewCrossTab request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Rows);
        ArgumentNullException.ThrowIfNull(request.Columns);
        var (part, layout) = WritableScope(request.Scope);
        if (string.IsNullOrEmpty(request.Name))
        {
            // The editors leave the name to the report, as Crystal numbers CrossTab1, CrossTab2.
            var names = layout.Sections.SelectMany(s => s.Objects).Select(o => o.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int n = 1;
            while (names.Contains("CrossTab" + n.ToString(System.Globalization.CultureInfo.InvariantCulture))) n++;
            request = request with { Name = "CrossTab" + n.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        }
        ValidateControlName(layout, request.Name);
        var payload = NativeCrossTabLayout.Insert(part, layout, request);
        TextRecord.ValidateFrames(payload);
        return WriteContents(part, ContentsCodec.Encode(payload, part.Envelope));
    }

    private byte[] SetCrossTabProperties(ObjectFormatChange change)
    {
        var sheet = InspectFormat(change.Target);
        static bool Definition(PropertyEdit p) => p.Key is NativeCrossTabRow.Key or NativeCrossTabColumn.Key ||
            p.Key.StartsWith("Summary", StringComparison.Ordinal) || NativeCrossTabLayout.IsKey(p.Key);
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
        if (NativeCrossTabLayout.Read(part, change.Target.Index, grid) is { } written)
        {
            byte[] rewritten = written.Change(values, ReportScripts.LinkedFormulaSlots(part, rootPart));
            if (ReferenceEquals(rewritten, part.Payload)) return style.Length == 0 ? original : SetObjectFormat(settings);
            TextRecord.ValidateFrames(rewritten);
            byte[] saved = WriteContents(part, ContentsCodec.Encode(rewritten, part.Envelope));
            return style.Length == 0 ? saved : Open(saved).SetObjectFormat(settings);
        }
        NativeDatabaseFields.Field? selected = null;
        if (values.Remove(NativeCrossTabLayout.FieldKey, out string? source))
        {
            var pair = NativeCrossTabPair.Read(part, change.Target.Index, grid)
                ?? throw new ArgumentException("This cross-tab's summarized field cannot be changed.");
            selected = pair.Change(source, edits);
        }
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
        // The declarations precede both the summaries and the grid. Apply this insertion last so the
        // original offsets still address the same records throughout the combined dialog edit.
        if (selected?.Declaration is { } pending)
            payload = part.DatabaseFields.AppendDeclaration(payload, selected.Slot,
                NativeControlWriter.DatabaseDeclaration(pending), part.Records[part.Controls[change.Target.Index].Start].StreamOffset);
        TextRecord.ValidateFrames(payload);
        byte[] bytes = WriteContents(part, ContentsCodec.Encode(payload, part.Envelope));
        // The new field names and captions can change the offsets of the style records. Reopen
        // the in-memory copy before applying the rest of this one dialog edit.
        return style.Length == 0 ? bytes : Open(bytes).SetObjectFormat(settings);
    }
}
