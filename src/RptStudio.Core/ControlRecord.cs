using System.Buffers.Binary;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

// Coordinates in an object header and in its following placement are in different XOR scopes.
internal sealed class ControlRecord
{
    private readonly record struct Location(int Offset, byte Mask, bool Schema7 = false)
    {
        public void Set(byte[] bytes, int offset, ReadOnlySpan<byte> value)
        {
            for (int i = 0; i < value.Length; i++) bytes[Offset + offset + i] = (byte)(value[i] ^ Mask);
        }
    }

    public int FormatIndex { get; init; }
    public required int Section { get; init; }
    public int BindingTailAt { get; private set; } = -1;
    public int? FormulaOrdinal { get; private set; }
    internal int? SummarySlot { get; private set; }
    internal int? SpecialFieldSlot { get; private set; }
    internal int? OlderSpecialFieldSlot { get; private set; }
    internal int? RunningTotalSlot { get; private set; }
    internal (byte Pool, int Slot)? GridField { get; private set; }
    public required string Id { get; init; }
    public required string Name { get; init; }
    internal NativeObjectName? ObjectName { get; init; }
    internal ObjectLinkFormat? LinkFormat { get; init; }
    public required string Kind { get; init; }
    public required ObjectBounds Bounds { get; init; }
    public string? GridId { get; init; }
    public string? Reference { get; init; }
    public int? Subdocument { get; init; }
    public TextRecord? Label { get; init; }
    internal PlainCaption? Caption { get; private set; }
    internal IReadOnlyList<NativeTextElement>? TextElements { get; private set; }
    public int? Embedding { get; init; }
    internal NativeDatabasePicture? DatabasePicture { get; init; }
    internal int? DatabasePictureIndex { get; init; }
    public ChartDefinition? Chart { get; init; }
    public List<FontRecord> Fonts { get; } = [];
    public ReportFont? UniformFont => Fonts.Count > 0 && Fonts.All(f => f.Format == Fonts[0].Format) ? Fonts[0].Format : null;
    public string Display { get; init; } = "";
    public required int Start { get; init; }
    public required int End { get; init; }
    private Location header, placement;
    private Location? textLineLimit;
    private Location paragraphCount;
    internal int? ParagraphCount { get; private set; }
    internal int? TextMaxLines { get; private set; }
    internal NativeShapeGeometry? Shape { get; private set; }
    internal NativeDrawingStyle? Drawing { get; private set; }
    private Location? gridStyle, totalStyle;
    internal bool? GridLines { get; private set; }
    public bool HasWritableGeometry => Kind is not ("Line" or "Box") || Shape != null;
    // Set by the layout once the drawing is matched to its section: true when it ends in its own
    // section, false when it ends in a later one, null when that is unknown.
    internal bool? EndsInOwnSection { get; set; }
    // The bounds the layout shows and edits: a drawing that ends in its own section is read from its tail.
    internal ObjectBounds LayoutBounds =>
        EndsInOwnSection == true && Shape?.OwnSectionBounds(Bounds.Left, Bounds.Top, Kind == "Box") is { } own ? own : Bounds;
    public bool Rising => (signedWidth < 0) != (signedHeight < 0);
    public ShapeEndpoint? Endpoint => Shape is { } shape ? new(shape.Right, shape.Bottom, signedWidth < 0, signedHeight < 0) : null;
    public bool SupportsGridOptions => gridStyle.HasValue && totalStyle.HasValue;
    private int signedWidth, signedHeight;

    internal IEnumerable<TslvRecord> FormatRecords(List<TslvRecord> records) => records
        .Skip(Start + 1).Take(End - Start - 1)
        .TakeWhile(r => r.Tag is not (159 or 161 or 163 or 165 or 167 or 170 or 172 or 175 or 177 or 180 or 182 or 185));

    public static List<ControlRecord> Read(byte[] bytes, List<TslvRecord> chunks, string scope, List<NativeOlapGrid>? olapGrids = null)
    {
        olapGrids ??= NativeOlapGrid.Read(bytes, chunks);
        var result = new List<ControlRecord>();
        var ends = new Dictionary<int, int>();
        var nextEnds = new int[chunks.Count];
        int previousOlap = olapGrids.Count - 1;
        for (int i = chunks.Count - 1; i >= 0; i--)
        {
            if (previousOlap >= 0 && i == olapGrids[previousOlap].End - 1)
            {
                ends.Clear();
                i = olapGrids[previousOlap--].Start;
                continue;
            }
            int tag = chunks[i].Tag;
            if (TslvRecord.IsSectionEnd(tag)) ends.Clear();
            nextEnds[i] = ends.GetValueOrDefault(tag + 1, -1);
            ends[tag] = i;
        }
        bool section = false;
        int sectionIndex = -1;
        int nextOlap = 0;
        int pictureIndex = 0;
        string? grid = null;
        for (int i = 0; i + 1 < chunks.Count; i++)
        {
            if (nextOlap < olapGrids.Count && i == olapGrids[nextOlap].Start)
            {
                i = olapGrids[nextOlap++].End - 1;
                continue;
            }
            var wrapper = chunks[i];
            if (TslvRecord.IsSectionStart(wrapper.Tag)) { section = true; sectionIndex++; }
            if (TslvRecord.IsSectionEnd(wrapper.Tag)) { section = false; grid = null; }
            if (wrapper.Tag == 186) grid = null;
            if (!section || chunks[i + 1].Tag != 190 || chunks[i + 1].Data.Length != 4) continue;
            string? kind = wrapper.Tag switch
            {
                159 or 161 => "Field", 165 or 167 => "Text", 170 => "Line", 172 => "Box",
                163 => "Subreport", 175 => "Picture", 177 => "BLOB field", 180 => "Chart",
                182 => "Map", 185 => "Cross-tab", _ => null
            };
            if (kind is null) continue;
            bool cell = wrapper.Tag is 161 or 167;
            if (cell && grid is null) continue;
            // Write only the known enhanced, schema-bearing, 32-bit-length record form.
            if (bytes[wrapper.StreamOffset] != 0xf8 || bytes[chunks[i + 1].StreamOffset] != 0xf8) continue;
            var inner = wrapper;
            var location = new Location(wrapper.StreamOffset + 8, (byte)wrapper.Tag, wrapper.Schema == 0x700);
            var path = NativeObjectName.Children(wrapper.Tag);
            if (path.Length > 1 && !Descend(ref inner, ref location, path[0])) continue;
            if (path.Length > 2 && !Descend(ref inner, ref location, path[1])) continue;
            var info = inner;
            var header = location;
            if (!Descend(ref info, ref header, 158) || info.Data.Length < 20) continue;
            int afterHeader = 8 + info.Data.Length;
            int end = nextEnds[i];
            if (end < i + 2) continue;
            // Record order survives value edits and the addition of recognizers for other kinds.
            string id = scope + ":" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var place = chunks[i + 1];
            // A high bit introduces a four-byte coordinate. The in-place geometry writer handles compact pairs only.
            if (place.Data[0] >= 0x80 || place.Data[2] >= 0x80) continue;
            int width = info.ReadInt32BE(0), height = info.ReadInt32BE(4);
            if (width == int.MinValue || height == int.MinValue) continue;
            var binding = kind == "Field" ? inner.ReadMutf8String(afterHeader, out _) : null;
            if (wrapper.Tag == 177)
                binding = wrapper.ReadMutf8String(8 + inner.Data.Length, out _);
            TslvRecord? Child(int tag)
            {
                int k = chunks.FindIndex(i + 2, end - i - 2, c => c.Tag == tag);
                return k < 0 ? null : chunks[k];
            }
            TextRecord? title = null;
            var chart = kind == "Chart" && Child(289) is { } definition
                ? ChartDefinition.Read(bytes, definition, id, out title) : null;
            if (chart != null && Child(284) is { } source)
                chart = source.Data switch
                {
                    [_, _, 0, ..] => chart.ReadDetailFields(chunks, i + 2, end),
                    [_, _, 1, var group, ..] => chart with { ReportGroupIndex = group },
                    _ => chart
                };
            if (kind == "Map")
            {
                binding = Child(281)?.ReadMutf8String(0, out _);
                if (Child(283) is { Data: [0, 0, ..] } mapTitle)
                    title = TextRecord.AtString(bytes, mapTitle, 2, id);
            }
            if (kind == "Text" && !cell)
            {
                for (int k = i + 2; k < end; k++)
                    if (chunks[k].Tag == 358 && chunks[k].ReadMutf8String(0, out _) is { Length: > 0 } linked)
                    { kind = "Field heading"; binding = linked; break; }
            }
            var objectName = NativeObjectName.Read(info);
            var record = new ControlRecord
            {
                FormatIndex = result.Count, Section = sectionIndex, Id = id, Name = objectName?.Value ?? info.ReadMutf8String(16, out _) ?? "", Kind = kind,
                ObjectName = header.Schema7 ? objectName : null,
                LinkFormat = ObjectLinkFormat.Read(chunks.Skip(i + 2).Take(end - i - 2)),
                Bounds = new(BinaryPrimitives.ReadUInt16BigEndian(place.Data), BinaryPrimitives.ReadUInt16BigEndian(place.Data.AsSpan(2)),
                    Math.Abs(width), Math.Abs(height)), signedWidth = width, signedHeight = height,
                header = header, placement = new(place.StreamOffset + 8, 190), Start = i, End = end,
                GridId = cell ? grid : null, Reference = binding,
                DatabasePicture = wrapper.Tag == 177 ? NativeDatabasePicture.Read(wrapper) : null,
                // Field declarations can shift record IDs. The placement order survives a rebind.
                DatabasePictureIndex = wrapper.Tag == 177 ? pictureIndex++ : null,
                Subdocument = kind == "Subreport" && inner.Data.Length >= afterHeader + 4 ? inner.ReadInt32BE(afterHeader) : null,
                Label = kind is "Text" or "Field heading" ? TextRecord.SingleRun(bytes, chunks, i, end, id) : title,
                Embedding = kind == "Picture" && Child(189) is { Data.Length: >= 4 } embedding ? embedding.ReadInt32BE(0) : null,
                Chart = chart,
                Display = cell && kind == "Text" ? string.Concat(chunks.GetRange(i + 2, end - i - 2)
                    .Where(c => c.Tag == 194).Select(c => c.ReadMutf8String(0, out _))) : ""
            };
            if (wrapper.Tag is 159 or 161 && binding is { Length: > 0 })
            {
                inner.ReadMutf8String(afterHeader, out int n);
                int tail = afterHeader + n;
                // Database binding carries its ordinal twice. Retain the complete reference,
                // including both ordinals, when switching between compatible placed fields.
                if (wrapper.Tag == 159 && n > 0 && inner.Data.Length - tail == 12 && inner.Data[tail] == 0 && inner.Data[^1] == 0)
                    record.BindingTailAt = afterHeader;
                // Crystal 10 ends a special field's placement after the first of its two ordinals.
                if (wrapper.Tag == 159 && n > 0 && inner.Data.AsSpan(tail) is [3, var firstHi, var firstLo, 0, 0, 0, 0])
                    record.OlderSpecialFieldSlot = (firstHi << 8) | firstLo;
                // The placement stores its field manager pool and ordinal twice.
                if (n > 0 && inner.Data.AsSpan(tail) is [var pool, var hi, var lo, 0, 0, 0, 0, 0, 0, var endHi, var endLo, var endPool] &&
                    pool == endPool && hi == endHi && lo == endLo)
                {
                    int ordinal = (hi << 8) | lo;
                    if (wrapper.Tag == 159 && pool == 1) record.FormulaOrdinal = ordinal;
                    if (wrapper.Tag == 159 && pool == 2) record.SummarySlot = ordinal;
                    if (wrapper.Tag == 159 && pool == 3) record.SpecialFieldSlot = ordinal;
                    if (wrapper.Tag == 159 && pool == 9) record.RunningTotalSlot = ordinal;
                    if (wrapper.Tag == 161 && pool is 2 or 4) record.GridField = (pool, ordinal);
                }
            }
            // A text object's line count follows its nested object header. A cross-tab
            // text cell adds an enclosing record with its own XOR mask.
            if (inner.Tag == 165 && wrapper.Schema == 0x700 && inner.Data.Length >= afterHeader + 8)
            {
                if (location.Schema7 && inner.Data.Length >= afterHeader + 10)
                {
                    record.Caption = PlainCaption.Read(bytes, chunks, i, end, id, inner.ReadInt16BE(afterHeader + 8));
                    if (record.Caption == null && !cell) record.TextElements = NativeTextElement.Read(bytes, chunks, record);
                    record.paragraphCount = new(location.Offset + afterHeader + 8, location.Mask);
                    record.ParagraphCount = inner.ReadInt16BE(afterHeader + 8);
                }
                int limit = inner.ReadInt32BE(afterHeader + 4);
                if (limit >= 0)
                {
                    record.TextMaxLines = limit;
                    record.textLineLimit = new(location.Offset + afterHeader + 4, location.Mask);
                }
            }
            if (kind is "Text" or "Field heading" or "Field" or "Subreport")
            {
                for (int k = i + 2; k < end; k++)
                {
                    if (chunks[k].Tag != 8) continue;
                    if (FontRecord.Read(bytes, chunks[k], id) is not { } font) { record.Fonts.Clear(); break; }
                    record.Fonts.Add(font);
                }
            }
            if (kind is "Line" or "Box")
            {
                record.Shape = NativeShapeGeometry.Read(wrapper);
                int border = chunks.FindIndex(i + 2, end - i - 2, r => r.Tag == 237);
                if (border >= 0 && chunks.FindIndex(border + 1, end - border - 1, r => r.Tag == 237) < 0)
                    record.Drawing = NativeDrawingStyle.Read(bytes, chunks[border], kind == "Box", kind == "Line" && width == 0);
            }
            if (kind == "Cross-tab" && inner.Data.Length >= afterHeader + 16 &&
                wrapper.Data.Length >= 8 + inner.Data.Length + 4)
            {
                record.GridLines = inner.ReadInt16BE(afterHeader + 2) != 0;
                record.gridStyle = new(location.Offset + afterHeader, location.Mask);
                record.totalStyle = new(wrapper.StreamOffset + 16 + inner.Data.Length, (byte)wrapper.Tag);
            }
            result.Add(record);
            if (kind == "Cross-tab") grid = id;
        }
        return result;
    }

    private static bool Descend(ref TslvRecord record, ref Location location, int tag)
    {
        if (record.Data.Length < 8 || record.Data[0] != 0xf8 || record.Data[1] != tag) return false;
        int n = BinaryPrimitives.ReadInt32BigEndian(record.Data.AsSpan(4));
        if (n < 0 || n > record.Data.Length - 8) return false;
        var data = record.Data.AsSpan(8, n).ToArray();
        for (int i = 0; i < data.Length; i++) data[i] ^= (byte)tag;
        bool schema7 = location.Schema7 && record.Data[2] == 7 && record.Data[3] == 0;
        record = new TslvRecord { Tag = tag, Data = data };
        location = new(location.Offset + 8, (byte)(location.Mask ^ tag), schema7);
        return true;
    }

    public ObjectFormat CellFormat(List<TslvRecord> records)
    {
        var f = new ObjectFormat();
        for (int i = Start + 2; i < End; i++)
        {
            var r = records[i];
            if (r.Tag == 8 && r.ReadMutf8String(0, out int n) is { } name && r.Data.Length >= n + 13)
            {
                int flags = r.ReadInt32BE(n + 5);
                f = f with { FontName = name, FontSize = r.Data[n + 4], Bold = r.ReadInt32BE(n + 9) >= 600,
                    Italic = (flags & 0x10000) != 0, Underline = (flags & 1) != 0 };
            }
            if (r.Tag == 257 && r.ParseChildren().FirstOrDefault(c => c.Tag == 256) is { Data.Length: >= 4 } c)
                f = f with { ForeColor = $"#{c.Data[3]:X2}{c.Data[2]:X2}{c.Data[1]:X2}" };
        }
        return f;
    }

    internal void SetTextMaxLines(byte[] bytes, int value)
    {
        if (textLineLimit is not { } field || value < 0) throw new ArgumentException("Enter a nonnegative line limit.");
        field.Set(bytes, 0, NativeControlWriter.Int32(value));
    }

    internal void SetParagraphCount(byte[] bytes, int count) =>
        paragraphCount.Set(bytes, 0, NativeControlWriter.UInt16(count));

    public void SetGrid(byte[] bytes, CrossTabOptions options)
    {
        if (gridStyle is not { } grid || totalStyle is not { } totals) throw new ArgumentException("Unsupported cross-tab settings.");
        // SP40 reads Show Grid from the second word and sets both words on an explicit toggle.
        // A totals-only edit must preserve an existing pair that differs.
        if (options.ShowGrid != GridLines)
        {
            byte value = (byte)(options.ShowGrid ? 1 : 0);
            grid.Set(bytes, 0, [0, value, 0, value]);
        }
        totals.Set(bytes, 0, [0, (byte)(options.ColumnGrandTotals ? 0 : 1), 0, (byte)(options.RowGrandTotals ? 0 : 1)]);
    }

    public byte[]? SetBounds(byte[] payload, TslvRecord wrapper, ObjectBounds value)
    {
        if ((uint)value.Left > short.MaxValue || (uint)value.Top > short.MaxValue ||
            (uint)value.Width > ushort.MaxValue || (uint)value.Height > ushort.MaxValue)
            throw new ArgumentException("Use positions up to 32,767 twips and sizes up to 65,535 twips.");
        var shown = LayoutBounds;
        bool resized = value.Width != shown.Width || value.Height != shown.Height;
        if (Kind is ("Line" or "Box") && value.Width == 0 && value.Height == 0 && resized)
            throw new ArgumentException(DrawingWithoutSize);
        int dx = signedWidth < 0 ? -value.Width : value.Width;
        int dy = signedHeight < 0 ? -value.Height : value.Height;
        long right = 0, bottom = 0;
        int placeLeft = value.Left, placeTop = value.Top;
        if (Shape is { } shape)
        {
            right = (long)shape.Right + value.Left - Bounds.Left + dx - signedWidth;
            bottom = (long)shape.Bottom + value.Top - Bounds.Top + dy - signedHeight;
            // On a move, preserve a stored diagonal, a line that ends in a later section with a width,
            // or a drawing of no size. A move keeps its stored
            // sizes (also a negative stored height, as main keeps it; review of 4b0d128, TM-2), kind word
            // and border edges, which decide how SP40 reads and prints it, and shifts its stored end with
            // it. RAS moves main's horizontal line that ends in a later section much that way: it keeps
            // word 1 and adds the move to the right, and it also sets the end section back to the start
            // section; SP40 prints both the same (review of f71025b, M2).
            bool line = Kind == "Line";
            bool storedDiagonal = line && (signedWidth != 0 && signedHeight != 0 || shown.Width != 0 && shown.Height != 0);
            if (!resized && (storedDiagonal || line && EndsInOwnSection == false && value.Width != 0 ||
                value.Width == 0 && value.Height == 0))
            {
                (dx, dy) = (signedWidth, signedHeight);
                (placeLeft, placeTop) = (Bounds.Left + value.Left - shown.Left, Bounds.Top + value.Top - shown.Top);
                right = (long)shape.Right + placeLeft - Bounds.Left;
                bottom = (long)shape.Bottom + placeTop - Bounds.Top;
            }
            // Store a drawing that ends in its own section as SP40 saves it: positive sizes from the new
            // placement to the new right and bottom.
            else if (EndsInOwnSection == true)
            {
                (dx, dy) = (value.Width, value.Height);
                // A diagonal stores its width in the header, with its right at the placement (R-042 V1c).
                bool diagonal = line && dx != 0 && dy != 0;
                right = diagonal ? value.Left : (long)value.Left + value.Width;
                bottom = (long)value.Top + value.Height;
                MarkDrawing(payload, wrapper, value.Width == 0 || diagonal, false);
            }
            // One that ends in a later section keeps its end; SP40 reads that drawing from its end
            // section and bottom, not from the height, and saves the height as a positive number. SP40
            // stores a line that ends in a later section with the right of its end at its left.
            else if (EndsInOwnSection == false)
            {
                dy = value.Height;
                bottom = shape.Bottom;
                if (Kind == "Line") right = value.Left;
                MarkDrawing(payload, wrapper, value.Width == 0, true);
            }
            else if (!line || value.Width == 0 || value.Height == 0)
                MarkDrawing(payload, wrapper, value.Width == 0, false);
        }
        Span<byte> sizes = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(sizes, dx);
        BinaryPrimitives.WriteInt32BigEndian(sizes[4..], dy);
        header.Set(payload, 0, sizes);
        PutPair(payload, placement, placeLeft, placeTop);
        return Shape?.Move(payload, wrapper, right, bottom);
    }

    private const string DrawingWithoutSize = "Give the drawing a nonzero width or height.";
    internal const string EndBelowTop = "Choose an endpoint below the top of the drawing, with a height of up to 65,535 twips.";

    // SP40 writes a vertical or diagonal line with word 0 and its pattern in the left border
    // edge, a horizontal line with word 1 and the top edge, and a box with word FFFF. A line that
    // ends in another section takes word 0 as well. Each geometry edit stores that form again.
    private void MarkDrawing(byte[] payload, TslvRecord wrapper, bool leftEdge, bool spanning)
    {
        Shape!.WriteKind(payload, wrapper, Kind == "Box", leftEdge || spanning);
        if (Kind == "Line") Drawing?.MoveLineEdge(payload, leftEdge);
    }

    // Only a box or a line of no width gets here (ReportDocument refuses the others; see SetHorizontalEnd).
    // ownSectionHeight is the height of the section the drawing starts in.
    internal byte[] SetDestination(ReportDefinitionPart part, int ownSection, DrawingDestination end, int ownSectionHeight)
    {
        var shape = Shape!;
        var wrapper = part.Records[Start];
        byte[] payload = (byte[])part.Payload.Clone();
        bool own = end.Section == ownSection;
        bool line = Kind == "Line";
        int height = end.BottomTwips - Bounds.Top;
        if (own && ((uint)height > ushort.MaxValue || (height == 0 && (line || Bounds.Width == 0))))
            throw new ArgumentException(EndBelowTop);
        // SP40 stores the distance from the top to the end bottom as the height, also when the end lies
        // in a later section, where it may lie higher than the top. It reads such a drawing from its end
        // section and bottom, and it writes that distance as a positive number when it saves a report.
        // RAS stores height 0 when the end lies level with the top (R-019 round 3, M3-RasStore). The
        // parser RptStudio reads with drops a line of no width and no height, so RptStudio stores such
        // a line with the rest of its own section as its height instead; SP40 prints both the same.
        height = Math.Abs(height);
        if (!own && line && height == 0) height = Math.Clamp(ownSectionHeight - Bounds.Top, 1, ushort.MaxValue);
        header.Set(payload, 4, NativeControlWriter.Int32(height));
        // A line here is vertical: its width is 0 in the header, and SP40 stores its end with the right
        // at its left, also when the end lies in a later section.
        if (line) header.Set(payload, 0, NativeControlWriter.Int32(0));
        MarkDrawing(payload, wrapper, line, !own);
        long right = line ? Bounds.Left : shape.Right;
        return Encode(part, payload, wrapper, shape.Move(payload, wrapper, right, end.BottomTwips, end.Section));
    }

    // SP40 prints a line with word 0, a width, height 0, its right at its left and its end in a later
    // section as a diagonal from (left, top) down to (left + width, its end bottom in the end section),
    // and both SP40 saves keep it (R-042 V7a, V7e). That is how RAS stores such a line, with the top edge.
    // A dashed or dotted diagonal prints at width 0 (R-042), so the style is stored that way.
    internal byte[] SetSpanningDiagonal(ReportDefinitionPart part, DrawingDestination end, ObjectBounds shown, DrawingStyle style)
    {
        var shape = Shape!;
        var wrapper = part.Records[Start];
        byte[] payload = (byte[])part.Payload.Clone();
        if (style != Drawing!.Original) Drawing.Write(payload, style);
        Span<byte> sizes = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(sizes, shown.Width);
        header.Set(payload, 0, sizes);
        // A line stored from its other end shows its start elsewhere; the diagonal starts where it shows.
        PutPair(payload, placement, shown.Left, shown.Top);
        MarkDrawing(payload, wrapper, false, true);
        return Encode(part, payload, wrapper, shape.Move(payload, wrapper, shown.Left, end.BottomTwips, end.Section));
    }

    // RAS accepts moving the end of a horizontal line back to the line's own section, level with its
    // top, and SP40 then reads and prints it as a horizontal line there. Store it as SP40 saves such a
    // line: its width and a height of 0 in the header, word 1, the top edge and the right at left + width.
    internal byte[] SetHorizontalEnd(ReportDefinitionPart part, int ownSection, ObjectBounds shown)
    {
        var shape = Shape!;
        var wrapper = part.Records[Start];
        byte[] payload = (byte[])part.Payload.Clone();
        Span<byte> sizes = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(sizes, shown.Width);
        header.Set(payload, 0, sizes);
        PutPair(payload, placement, shown.Left, shown.Top);
        MarkDrawing(payload, wrapper, shown.Width == 0, false);
        return Encode(part, payload, wrapper, shape.Move(payload, wrapper, (long)shown.Left + shown.Width, shown.Top, ownSection));
    }

    private static byte[] Encode(ReportDefinitionPart part, byte[] payload, TslvRecord wrapper, byte[]? frame)
    {
        if (frame != null)
        {
            int next = wrapper.StreamOffset + 8 + wrapper.Data.Length;
            if ((long)payload.Length - (next - wrapper.StreamOffset) + frame.Length > ContentsCodec.MaxPayloadSize)
                throw new InvalidDataException("The edited drawing exceeds the report design size limit.");
            payload = [..payload.AsSpan(0, wrapper.StreamOffset), ..frame, ..payload.AsSpan(next)];
        }
        TextRecord.ValidateFrames(payload);
        return ContentsCodec.Encode(payload, part.Envelope);
    }

    private static void PutPair(byte[] payload, Location loc, int x, int y)
    {
        if ((uint)x > short.MaxValue || (uint)y > short.MaxValue) throw new ArgumentException("The shape endpoint must be between 0 and 32,767 twips.");
        Span<byte> pair = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(pair, (ushort)x);
        BinaryPrimitives.WriteUInt16BigEndian(pair[2..], (ushort)y);
        loc.Set(payload, 0, pair);
    }
}
