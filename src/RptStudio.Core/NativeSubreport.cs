using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

internal static class NativeSubreport
{
    internal static int FindSlot(ReportDefinitionPart parent, Storage storage)
    {
        var occupied = NativeSubreportDirectory.For(parent).Slots.ToHashSet();
        foreach (var record in parent.Records.Where(r => r.Tag == 163))
        {
            var header = record.ParseChildren().FirstOrDefault();
            if (header?.Tag == 158 && record.Data.Length - header.Data.Length >= 12)
                occupied.Add(record.ReadInt32BE(8 + header.Data.Length));
        }
        int slot = 1;
        while (occupied.Contains(slot) || storage.ContainsEntry(FormattableString.Invariant($"Subdocument {slot}"))) slot++;
        return slot;
    }

    internal static void Store(Storage parent, int slot, byte[] source, byte[] encodedDesign)
    {
        using var input = new MemoryStream(source, writable: false);
        using var document = RootStorage.Open(input);
        var embedded = parent.CreateStorage(FormattableString.Invariant($"Subdocument {slot}"));
        CopyStorage(document, embedded);
        embedded.CLSID = Guid.Empty;
        embedded.CreationTime = embedded.ModifiedTime = DateTime.FromFileTimeUtc(0);
        using (var design = embedded.OpenStream("Contents"))
        {
            design.SetLength(0);
            design.Write(encodedDesign);
        }
    }

    internal const int MaxStorageDepth = 64;

    // A damaged directory can nest without end, or name the same sectors many times. Copying and deleting are
    // recursive, so measure first. A sound file holds each 128-byte entry and each stream once. Returns the depth.
    internal static int CheckStorage(Storage document, int maxDepth = MaxStorageDepth)
    {
        int deepest = 0;
        int entries = ReportDocument.MaxFileSize / 128;
        long bytes = ReportDocument.MaxFileSize;
        var pending = new Stack<(Storage Storage, int Depth)>();
        pending.Push((document, 0));
        while (pending.TryPop(out var item))
        {
            foreach (var entry in item.Storage.EnumerateEntries())
            {
                bool isStorage = entry.Type == EntryType.Storage;
                if (!isStorage) bytes -= entry.Length;
                if (--entries < 0 || bytes < 0 || !isStorage && entry.Length < 0 || item.Depth == maxDepth)
                    throw new InvalidDataException("The report holds an object that is damaged or nested too deeply.");
                if (!isStorage) continue;
                pending.Push((item.Storage.OpenStorage(entry.Name), item.Depth + 1));
                deepest = Math.Max(deepest, item.Depth + 1);
            }
        }
        return deepest;
    }

    internal static void CopyStorage(Storage document, Storage embedded)
    {
        CheckStorage(document);
        document.CopyTo(embedded);
        // CopyTo preserves the streams but leaves new storage metadata at its defaults.
        // Restore it after all entries exist. OLE pictures use the storage class to identify their bitmap format.
        var pending = new Stack<(Storage From, Storage To)>();
        pending.Push((document, embedded));
        while (pending.TryPop(out var pair))
        {
            foreach (var entry in pair.From.EnumerateEntries().Where(e => e.Type == EntryType.Storage))
            {
                var child = pair.From.OpenStorage(entry.Name);
                var copy = pair.To.OpenStorage(entry.Name);
                copy.CLSID = child.CLSID;
                copy.StateBits = child.StateBits;
                copy.CreationTime = child.CreationTime;
                copy.ModifiedTime = child.ModifiedTime;
                pending.Push((child, copy));
            }
        }
    }

    internal static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.IndexOfAny(['/', '\\', ':']) >= 0 ||
            name.Any(char.IsControl) || !TextRecord.IsSupported(name))
            throw new ArgumentException("Use a subreport name of up to 255 characters, without a path or control characters.");
    }

    internal static bool HasName(LayoutObject placement, string name)
    {
        static string Bare(string text) => text.EndsWith(".rpt", StringComparison.OrdinalIgnoreCase) ? text[..^4] : text;
        string wanted = Bare(name.Trim());
        return string.Equals(Bare(placement.Name), wanted, StringComparison.OrdinalIgnoreCase) ||
            placement.StoredSubreportName is { Length: > 0 } stored && string.Equals(Bare(stored), wanted, StringComparison.OrdinalIgnoreCase);
    }

    internal static TextRecord? DocumentName(ReportDefinitionPart child) =>
        child.Records.FirstOrDefault() is { Tag: 100, Schema: 0x700 } root
            ? TextRecord.AtString(child.Payload, root, 7, "") : null;

    internal static byte[] Rename(ReportDefinitionPart child, string name)
    {
        var text = DocumentName(child) ?? throw new ArgumentException("The subreport has no writable native document name.");
        using var output = new MemoryStream();
        output.Write(child.Payload.AsSpan(0, text.Offset));
        text.Write(output, child.Payload, name);
        output.Write(child.Payload.AsSpan(text.End));
        return ContentsCodec.Encode(output.ToArray(), child.Envelope);
    }

    // Imported reports number their parameters independently. Once embedded, all placements
    // share the parent's number space. Keep existing numbers and change only incoming collisions.
    private static Dictionary<int, byte[]> ParameterEdits(ReportDefinitionPart parent, byte[] report,
        ReportDefinitionPart source, byte[] file)
    {
        var incoming = new Dictionary<int, int>();
        foreach (var (index, record) in source.Records.Index())
        {
            if (record.Tag != NativeParameterRecord.Tag) continue;
            if (NativeParameterRecord.Read(record) is not { Source.Length: 0 } parameter ||
                parameter.Name.StartsWith("Pm-", StringComparison.OrdinalIgnoreCase) ||
                !incoming.TryAdd(parameter.Id, index)) return [];
        }
        if (incoming.Count == 0) return [];
        var used = NativeParameterAuthoring.ParameterIds(parent, report);
        used.UnionWith(NativeParameterAuthoring.LinkedIds(parent));
        if (!used.Overlaps(incoming.Keys)) return [];

        // The imported storage is copied verbatim. Never disconnect a saved selection from
        // its definition, or rewrite a parameter whose native format is ambiguous.
        using var storage = RootStorage.Open(new MemoryStream(file, writable: false));
        if (storage.EnumerateEntries().Any(e => e.Name.StartsWith("ReportParametersStream ", StringComparison.Ordinal))) return [];

        int last = Math.Max(used.Max(), incoming.Keys.Max());
        var edits = new Dictionary<int, byte[]>();
        foreach (var (id, index) in incoming)
        {
            if (!used.Contains(id)) continue;
            if (last >= ushort.MaxValue) return [];
            var record = source.Records[index];
            int afterHeader = 8 + BinaryPrimitives.ReadInt32BigEndian(record.Data.AsSpan(4));
            edits[index] = WithWord(record, afterHeader, ++last);
        }
        return edits;
    }

    internal static byte[] Prepare(ReportDefinitionPart parent, byte[] report, ReportDefinitionPart source, NewControl placement)
    {
        string name = placement.ReportName ?? (placement.CreateSubreport ? placement.Name : placement.Name + ".rpt");
        ValidateName(name);
        if (source.Records.Any(r => r.Tag == 163))
            throw new ArgumentException("Crystal subreports cannot contain another subreport.");

        var root = source.Records[0];
        if (root.Tag != 100 || root.ReadMutf8String(7, out int oldSize) == null)
            throw new ArgumentException("The report has no readable native document name.");
        var replacements = placement.Report is { } file ? ParameterEdits(parent, report, source, file) : [];
        replacements[0] = Like(root, [..root.Data.AsSpan(0, 7), ..String(name), ..root.Data.AsSpan(7 + oldSize)]);
        for (int i = 0; i < source.Records.Count; i++)
        {
            var record = source.Records[i];
            if (record.Tag != 322) continue;
            if (record.ReadMutf8String(0, out int pathSize) == null || pathSize > record.Data.Length - 17)
                throw new ArgumentException("The report's original re-import setting cannot be detached.");
            int setting = pathSize + 8;
            int settingSize = record.Data[setting] < 0x80 ? 1 : 2;
            if (setting + settingSize > record.Data.Length - 8)
                throw new ArgumentException("The report's original re-import setting cannot be detached.");
            // This embedded copy is independent. Keep the stored timestamp and any trailing
            // metadata, with an empty source, automatic re-import off and no source timestamp.
            // Crystal's setting turns Re-import When Opening off with 1 and on with 0.
            replacements[i] = Like(record, [..String(""), ..record.Data.AsSpan(pathSize, 8), 1,
                ..new byte[8], ..record.Data.AsSpan(setting + settingSize + 8)]);
        }
        var pages = source.Records.FindIndex(r => r.Tag == 132);
        if (pages >= 0) ConvertPageBands(source, replacements, pages, placement.CreateSubreport);
        else if (source.Records.Any(r => r.Tag is 133 or 145 or 146 or 147 or 148))
            throw UnsupportedBands();

        using var output = new MemoryStream();
        for (int i = 0; i < source.Records.Count; i++)
        {
            if (replacements.TryGetValue(i, out var replacement)) output.Write(replacement);
            else output.Write(Raw(source, i));
        }
        var payload = output.ToArray();
        TextRecord.ValidateFrames(payload);
        return ContentsCodec.Encode(payload, source.Envelope);
    }

    // Crystal appends page bands to the corresponding report area when it embeds a report.
    // The displayed order stays the same, including the section ordinals used by spanning drawings.
    private static void ConvertPageBands(ReportDefinitionPart source, Dictionary<int, byte[]> edits, int pages, bool fromBlank)
    {
        var records = source.Records;
        int report = records.FindIndex(r => r.Tag == 130);
        if (report < 0 || records.Count(r => r.Tag == 132) != 1 || records.Count(r => r.Tag == 130) != 1)
            throw UnsupportedBands();
        var pageAreas = Areas(records, pages, 1, 145);
        var reportAreas = Areas(records, report, 2, 141);
        int pageEnd = pageAreas[1].End + 1;
        if (!records[pages].Data.AsSpan().SequenceEqual(Frame(337, []))) throw UnsupportedBands();
        for (int i = pages; i <= pageEnd; i++) edits[i] = [];

        int expected = records.Count(r => r.Tag is 130 or 132 or 134 or 136);
        int setupIndex = records.FindIndex(r => r.Tag == 102);
        if (setupIndex < 0) throw UnsupportedBands();
        var setup = records[setupIndex];
        int at = NativeSection.AreaCountOffset(setup, expected);
        if (at < 0) throw UnsupportedBands();
        edits[setupIndex] = WithWord(setup, at, expected - 1);
        // A new embedded design starts with just a report header, details and report footer.
        // The built-in template's empty page bands can be omitted.
        if (fromBlank) return;

        for (int side = 0; side < pageAreas.Length; side++)
        {
            var from = pageAreas[side];
            var to = reportAreas[side];
            if (!CompatibleAreaHeader(records[from.Start], records[to.Start])) throw UnsupportedBands();
            if (from.Sections.Count == 0) continue;
            var formats = MergeAreaFormat(records, from, to, side == 0);
            foreach (var (index, frame) in formats)
                if (index >= to.Start && index < to.End) edits[index] = frame;

            int total = to.Sections.Count + from.Sections.Count;
            if (total > ushort.MaxValue) throw UnsupportedBands();
            edits[to.Start] = WithWord(records[to.Start], 4, total);
            using var appended = new MemoryStream();
            for (int i = 0; i < from.Sections.Count; i++)
            {
                var (start, end) = from.Sections[i];
                int tag = side == 0 ? 141 : 143;
                appended.Write(Like(records[start], records[start].Data, tag));
                appended.Write(Like(records[start + 1], [..Frame(156, records[to.Start + 1].Data), ..UInt16(to.Sections.Count + i)]));
                for (int j = start + 2; j < end; j++)
                    appended.Write(formats.TryGetValue(j, out var format) ? format : Raw(source, j));
                appended.Write(Like(records[end], records[end].Data, tag + 1));
            }
            appended.Write(Raw(source, to.End));
            edits[to.End] = appended.ToArray();
        }
    }

    private sealed record Area(int Start, int End, List<(int Start, int End)> Sections);

    private static Area[] Areas(List<TslvRecord> records, int pair, byte kind, int headerTag)
    {
        var owner = Frame(155, [kind, 0, 0]);
        if (pair + 2 >= records.Count || records[pair + 1].Tag != 155 ||
            !records[pair + 1].Data.AsSpan().SequenceEqual(new byte[] {kind, 0, 0})) throw UnsupportedBands();
        int next = pair + 2;
        var areas = new Area[2];
        for (int side = 0; side < areas.Length; side++)
        {
            int start = next;
            byte[] code = [..owner, ..UInt16(1 - side)];
            if (start + 3 >= records.Count || records[start].Tag != 138 || records[start].Data.Length < 6 ||
                records[start + 1].Tag != 156 || !records[start + 1].Data.AsSpan().SequenceEqual(code) ||
                records[start + 2].Tag != 255) throw UnsupportedBands();
            next += 3;
            int tag = headerTag + 2 * side;
            var sections = new List<(int, int)>();
            while (next < records.Count && records[next].Tag == tag)
            {
                int begin = next;
                byte[] sectionCode = [..Frame(156, code), ..UInt16(sections.Count)];
                if (++next >= records.Count || records[next].Tag != 157 || !records[next].Data.AsSpan().SequenceEqual(sectionCode))
                    throw UnsupportedBands();
                next = records.FindIndex(next + 1, r => TslvRecord.IsSectionEnd(r.Tag) || r.Tag == 139);
                if (next < 0 || records[next].Tag != tag + 1) throw UnsupportedBands();
                sections.Add((begin, next++));
            }
            if (next >= records.Count || records[next].Tag != 139 || records[next].Data.Length != 0 ||
                BinaryPrimitives.ReadUInt16BigEndian(records[start].Data.AsSpan(4)) != sections.Count)
                throw UnsupportedBands();
            areas[side] = new(start, next++, sections);
        }
        if (next >= records.Count || records[next].Tag != records[pair].Tag + 1 || records[next].Data.Length != 0) throw UnsupportedBands();
        return areas;
    }

    private static bool CompatibleAreaHeader(TslvRecord from, TslvRecord to)
    {
        // Only the section count and the former area's name are superseded by the merge.
        return from.ReadMutf8String(6, out int fromName) != null && to.ReadMutf8String(6, out int toName) != null &&
            6 + fromName <= from.Data.Length && 6 + toName <= to.Data.Length &&
            from.Data.AsSpan(0, 4).SequenceEqual(to.Data.AsSpan(0, 4)) &&
            from.Data.AsSpan(6 + fromName).SequenceEqual(to.Data.AsSpan(6 + toName));
    }

    private static Dictionary<int, byte[]> MergeAreaFormat(List<TslvRecord> records, Area from, Area to, bool header)
    {
        var source = records[from.Start + 2];
        var destination = records[to.Start + 2];
        if (!NativeDatabaseFields.Nested(source.Data, 254, out var page) ||
            !NativeDatabaseFields.Nested(destination.Data, 254, out var report) || page.Length != report.Length || page.Length < 23 ||
            !source.Data.AsSpan(8 + page.Length).SequenceEqual(destination.Data.AsSpan(8 + report.Length)))
            throw UnsupportedFormat();

        // Standard page/report defaults differ for new page before, keep together and footer placement.
        page[0] = report[0];
        if (header && page[10] == 0 && report[10] == 1) page[10] = 1;
        if (page[14] == 1 && report[14] == 0) page[14] = 0;
        if (!header && page[20] == 1 && report[20] == 0) page[20] = 0;
        var changes = new Dictionary<int, byte[]>();
        if (page[8] != report[8])
        {
            // Hide (Drill-Down OK) is area-wide. A permanently suppressed subsection
            // already stays hidden during drill-down, so it can share the hidden area.
            var shown = page[8] == 1 ? from : to;
            if (page[7] != 0 || report[7] != 0 || page[8] > 1 || report[8] > 1 ||
                !PermanentlySuppressed(records, shown))
                throw new ArgumentException("The page and report areas use different Hide (Drill-Down OK) settings. A subreport has only one area for those sections.");
            if (report[8] != 0) SetFlag(to.Start + 2, 8, 0);
            page[8] = report[8] = 0;
        }
        KeepBoundary(12, 3); // New Page After.
        KeepBoundary(18, 6); // Reset Page Number After.
        if (!page.AsSpan().SequenceEqual(report)) throw UnsupportedFormat();
        return changes.ToDictionary(e => e.Key, e => Like(records[e.Key], e.Value));

        void KeepBoundary(int offset, int hook)
        {
            if (page[offset] == report[offset]) return;
            if (page[offset - 1] != 0 || report[offset - 1] != 0 || page[offset] > 1 || report[offset] > 1 ||
                NativeConditions.Hooks(source, 254).Any(h => h.Entry == hook)) throw UnsupportedFormat();
            // An area's break or reset takes effect after its last subsection. Keep that
            // boundary when the former page/report areas have different settings.
            var owner = page[offset] == 1 ? from : to;
            if (owner.Sections.Count != 0)
            {
                var (start, end) = owner.Sections[^1];
                int index = start + 2;
                if (index >= end || records[index].Tag != 255 ||
                    !NativeDatabaseFields.Nested(records[index].Data, 254, out var section) || section.Length <= offset ||
                    (section[3] == 0 && section[4] == 0) || section[offset - 1] != 0 || section[offset] > 1 ||
                    NativeConditions.Hooks(records[index], 254).Any(h => h.Entry == hook)) throw UnsupportedFormat();
                SetFlag(index, offset, 1);
            }
            if (report[offset] != 0) SetFlag(to.Start + 2, offset, 0);
            page[offset] = report[offset] = 0;
        }

        void SetFlag(int index, int offset, byte value)
        {
            if (!changes.TryGetValue(index, out var data)) changes[index] = data = (byte[])records[index].Data.Clone();
            data[8 + offset] = (byte)(value ^ 254);
        }
    }

    private static bool PermanentlySuppressed(List<TslvRecord> records, Area area)
    {
        if (NativeConditions.Hooks(records[area.Start + 2], 254).Any(h => h.Entry == 0)) return false;
        foreach (var (start, end) in area.Sections)
        {
            if (start + 2 >= end || records[start + 2] is not { Tag: 255 } format ||
                !NativeDatabaseFields.Nested(format.Data, 254, out var section) || section.Length < 9 ||
                (section[3] == 0 && section[4] == 0) || section[5] != 0 || section[6] != 0 ||
                NativeConditions.Hooks(format, 254).Any(h => h.Entry == 0)) return false;
        }
        return true;
    }

    private static ArgumentException UnsupportedFormat() =>
        new("This report has page-area formatting that cannot be kept when its page sections become report sections.");

    private static byte[] WithWord(TslvRecord record, int offset, int value)
    {
        var data = (byte[])record.Data.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(offset), checked((ushort)value));
        return Like(record, data);
    }

    private static byte[] Like(TslvRecord record, byte[] data, int? tag = null)
    {
        var frame = Frame(tag ?? record.Tag, data);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), checked((ushort)record.Schema));
        return frame;
    }

    private static ReadOnlySpan<byte> Raw(ReportDefinitionPart source, int index)
    {
        int start = source.Records[index].StreamOffset;
        int end = index + 1 < source.Records.Count ? source.Records[index + 1].StreamOffset : source.Payload.Length;
        return source.Payload.AsSpan(start, end - start);
    }

    private static ArgumentException UnsupportedBands() =>
        new("This report’s native page-section layout cannot be preserved during subreport import.");
}
