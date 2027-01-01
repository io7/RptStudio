using System.Buffers.Binary;
using System.Text;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

public sealed record NewControl(string Scope, int Section, string Kind, string Name, ObjectBounds Bounds, string? Text = null)
{
    public string? Binding { get; init; }
    public string? BindingKind { get; init; }
    public byte[]? Image { get; init; }
    public byte[]? Report { get; init; }
    public string? ReportName { get; init; }
    public bool CreateSubreport { get; init; }
    public bool AllowDiagonalLines { get; init; }
    /// <summary>Extended mode: the later section a new diagonal line ends in, and its bottom there.</summary>
    public int? EndSection { get; init; }
    public int? EndBottomTwips { get; init; }
    public NewChart? Chart { get; init; }
}

// A writable section has a paired end record and a schema-7 header containing its object count.
internal sealed record NativeSection(int Header, byte Mask, int End)
{
    public static Dictionary<int, NativeSection> Read(byte[] payload, List<TslvRecord> records)
    {
        var sections = new Dictionary<int, NativeSection>();
        TslvRecord? start = null;
        int index = -1;
        foreach (var record in records)
        {
            if (TslvRecord.IsSectionStart(record.Tag)) { start = record; index++; }
            if (!TslvRecord.IsSectionEnd(record.Tag)) continue;
            if (start != null && record.Tag == start.Tag + 1 && start.Schema == 0x0700
                && payload[start.StreamOffset] == 0xf8 && start.Data.Length >= 16
                && start.Data.AsSpan(0, 4).SequenceEqual(new byte[] { 0xf8, 140, 7, 0 })
                && ValidHeaderLength(start.Data))
                sections.Add(index, new(start.StreamOffset + 16, (byte)(start.Tag ^ 140), record.StreamOffset));
            start = null;
        }
        return sections;
    }

    internal static int AreaCountOffset(TslvRecord setup, int? expected = null)
    {
        int at = 0;
        for (int i = 0; i < 3; i++)
        {
            if (at >= setup.Data.Length) return -1;
            at += setup.Data[at] < 0x80 ? 1 : 2;
        }
        at += 38; // Four margins and 22 fixed bytes follow the three variable-width enums.
        if (at > setup.Data.Length - 2 || expected != null && BinaryPrimitives.ReadUInt16BigEndian(setup.Data.AsSpan(at)) != expected) return -1;
        return at;
    }

    private static bool ValidHeaderLength(byte[] data)
    {
        int size = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(4));
        return size >= 8 && size <= data.Length - 8;
    }

    public byte[] Insert(ReportDefinitionPart part, NewControl control)
    {
        if (control.BindingKind is string kind)
        {
            if (control.Kind != "Field") throw new ArgumentException("Only a field placement can have a field kind.");
            var (binding, pool) = part.ReportFields.Resolve(kind, control.Binding);
            return ContentsCodec.Encode(InsertPayload(part, control, binding, pool), part.Envelope);
        }
        var field = control.Kind == "Field" ? part.DatabaseFields.Resolve(control.Binding) : null;
        return ContentsCodec.Encode(InsertPayload(part, control, field), part.Envelope);
    }

    internal byte[] InsertPayload(ReportDefinitionPart part, NewControl control, NativeDatabaseFields.Field? field, byte fieldKind = 0,
        bool percentage = false)
    {
        return AddRecords(part, control, NativeControlWriter.Write(control, field, fieldKind, percentage), field);
    }

    internal byte[] InsertPicture(ReportDefinitionPart part, NewControl control, NativePicture picture, int ordinal) =>
        ContentsCodec.Encode(AddRecords(part, control, NativeControlWriter.Picture(control, picture, ordinal), null), part.Envelope);

    internal byte[] InsertDatabasePicture(ReportDefinitionPart part, NewControl control, NativeDatabaseFields.Field field, int cache) =>
        ContentsCodec.Encode(AddRecords(part, control, NativeControlWriter.DatabasePicture(control, field, cache), field), part.Envelope);

    internal byte[] InsertChart(ReportDefinitionPart part, NewControl control, byte[] body)
    {
        NativeChart.CheckOrder(part, End);
        return AddRecords(part, control, NativeControlWriter.Chart(control, body), null);
    }

    internal byte[] InsertSubreport(ReportDefinitionPart part, NewControl control, int ordinal)
    {
        var payload = AddRecords(part, control, NativeControlWriter.Subreport(control, ordinal), null);
        return ContentsCodec.Encode(NativeSubreportDirectory.For(part).Add(payload, ordinal), part.Envelope);
    }

    // A cross-tab also adds field-pool entries, so the caller encodes the payload.
    internal byte[] AddGrid(ReportDefinitionPart part, NewControl control, byte[] records) => AddRecords(part, control, records, null);

    // Replace the records [start, end) of one object in this section. The object count stays; the section
    // grows when the new records reach below it.
    internal byte[] ReplaceObject(byte[] payload, int start, int end, byte[] records, int bottom)
    {
        if (start < Header + 8 || end > End || end <= start)
            throw new ArgumentException("The selected control lies outside its writable section.");
        byte[] bytes = [..payload.AsSpan(0, start), ..records, ..payload.AsSpan(end)];
        if (bytes.Length > ContentsCodec.MaxPayloadSize) throw new InvalidDataException("The edit exceeds the report design size limit.");
        var header = bytes.AsSpan(Header, 8);
        for (int i = 0; i < header.Length; i++) header[i] ^= Mask;
        int height = BinaryPrimitives.ReadInt32BigEndian(header);
        if (Math.Abs((long)height) < bottom) BinaryPrimitives.WriteInt32BigEndian(header, height < 0 ? -bottom : bottom);
        for (int i = 0; i < header.Length; i++) header[i] ^= Mask;
        TextRecord.ValidateFrames(bytes);
        return bytes;
    }

    private byte[] AddRecords(ReportDefinitionPart part, NewControl control, byte[] records, NativeDatabaseFields.Field? field)
    {
        var definition = field?.Declaration is { } pending ? NativeControlWriter.DatabaseDeclaration(pending) : null;
        var bytes = new byte[checked(part.Payload.Length + records.Length)];
        if ((long)bytes.Length + (definition?.Length ?? 0) > ContentsCodec.MaxPayloadSize) throw new InvalidDataException("The inserted control exceeds the report design size limit.");
        part.Payload.AsSpan(0, End).CopyTo(bytes);
        records.CopyTo(bytes, End);
        part.Payload.AsSpan(End).CopyTo(bytes.AsSpan(End + records.Length));
        var header = bytes.AsSpan(Header, 8);
        for (int i = 0; i < header.Length; i++) header[i] ^= Mask;
        int count = BinaryPrimitives.ReadUInt16BigEndian(header[6..]);
        if (count == ushort.MaxValue) throw new ArgumentException("This section is full.");
        BinaryPrimitives.WriteUInt16BigEndian(header[6..], (ushort)(count + 1));
        int height = BinaryPrimitives.ReadInt32BigEndian(header);
        int bottom = control.Bounds.Top + control.Bounds.Height;
        if (Math.Abs((long)height) < bottom) BinaryPrimitives.WriteInt32BigEndian(header, height < 0 ? -bottom : bottom);
        for (int i = 0; i < header.Length; i++) header[i] ^= Mask;
        if (definition != null) bytes = part.DatabaseFields.AppendDeclaration(bytes, field!.Slot, definition, Header);
        TextRecord.ValidateFrames(bytes);
        return bytes;
    }

    public byte[] Delete(ReportDefinitionPart part, ControlRecord control, int? removedSubreport)
    {
        if (control.GridId != null)
            throw new ArgumentException("Delete the cross-tab rather than an individual cell.");
        if (control.Start < 0 || control.End <= control.Start || control.End >= part.Records.Count)
            throw new ArgumentException("The selected control cannot be deleted from this report.");
        var startRecord = part.Records[control.Start];
        var endRecord = part.Records[control.End];
        if (endRecord.Tag != startRecord.Tag + 1)
            throw new ArgumentException("The selected control does not have a matching native closing record.");
        int removeStart = startRecord.StreamOffset;
        int removeEnd = control.End + 1 < part.Records.Count ? part.Records[control.End + 1].StreamOffset : part.Payload.Length;
        if (removeStart < Header + 8 || removeEnd > End || removeEnd <= removeStart)
            throw new ArgumentException("The selected control lies outside its writable section.");

        int removedLength = removeEnd - removeStart;
        var bytes = new byte[part.Payload.Length - removedLength];
        part.Payload.AsSpan(0, removeStart).CopyTo(bytes);
        part.Payload.AsSpan(removeEnd).CopyTo(bytes.AsSpan(removeStart));

        var header = bytes.AsSpan(Header, 8);
        for (int i = 0; i < header.Length; i++) header[i] ^= Mask;
        int count = BinaryPrimitives.ReadUInt16BigEndian(header[6..]);
        if (count == 0) throw new ArgumentException("This section already has no recorded objects.");
        BinaryPrimitives.WriteUInt16BigEndian(header[6..], (ushort)(count - 1));
        for (int i = 0; i < header.Length; i++) header[i] ^= Mask;

        if (removedSubreport is int slot) bytes = NativeSubreportDirectory.For(part).Remove(bytes, slot);
        TextRecord.ValidateFrames(bytes);
        return ContentsCodec.Encode(bytes, part.Envelope);
    }
}

internal static class NativeControlWriter
{
    private static readonly byte[] BlankBytes = Resource("BlankText");
    private static readonly List<TslvRecord> Blank = TslvReader.ReadAll(BlankBytes);
    private static readonly TslvRecord BlankHeader = Blank[0].ParseChildren()[0];
    private static readonly PlainCaption BlankCaption = PlainCaption.Read(BlankBytes, Blank, 0, Blank.Count - 1, "", 1)!;
    private static readonly byte[] FieldFormat = Resource("FieldFormat");
    private static readonly byte[] FieldFormatTail = TailAfterFormat(FieldFormat);
    private static readonly byte[] PercentageFormatTail = PercentageTail(FieldFormatTail);
    internal static readonly byte[] SubreportFont = TslvReader.ReadAll(FieldFormat)
        .Where(r => r.Tag is 257 or 8 or 258).SelectMany(r => Frame(r.Tag, r.Data)).ToArray();
    // What follows the font of a value embedded in text (records 234 to 235) equals what follows it in a field object.
    private static readonly byte[] EmbeddedFormat = FieldFormat.AsSpan(TslvReader.ReadAll(FieldFormat).Single(r => r.Tag == 234).StreamOffset).ToArray();
    private static readonly TslvRecord DefaultFormatRecord = ObjectFormatRecord(alignment: 0, canGrow: false);
    private static readonly byte[] DefaultFormat = Frame(253, DefaultFormatRecord.Data);
    private static readonly byte[] SubreportFormat = Frame(253, ObjectFormatRecord(alignment: 1, canGrow: true).Data);

    // Crystal's tag-253 common format wrapper holds an inner 66-byte tag-252 record and 14 empty
    // conditional-formula hook slots. Byte 2 is Horizontal_Alignment (0 = Default for lines, boxes,
    // text, fields and pictures; 1 = Left for subreport placements, with Can Grow on at byte 9).
    // Modern Crystal appends a 21-byte Display Method trailer (version 1, mode 1, "Fit to box")
    // to every newly authored object.
    private static TslvRecord ObjectFormatRecord(byte alignment, bool canGrow)
    {
        var template = Blank.Single(r => r.Tag == 253);
        var properties = template.ParseChildren().Single(r => r.Tag == 252);
        byte[] payload = [..properties.Data, 0, 1, 0, 0, 0, 1, ..String("Fit to box")];
        payload[2] = alignment;
        payload[9] = (byte)(canGrow ? 1 : 0);
        byte[] data = [..Frame(252, payload), ..template.Data.AsSpan(8 + properties.Data.Length)];
        return TslvReader.ReadAll(Frame(253, data)).Single();
    }

    private static byte[] TailAfterFormat(byte[] template)
    {
        var records = TslvReader.ReadAll(template);
        if (records.Count < 2 || records[0].Tag != 253)
            throw new InvalidOperationException("The field format template must open with record 253.");
        return template.AsSpan(records[1].StreamOffset).ToArray();
    }

    // The format of the percentages in twelve public reports saved by Crystal: the object's own number format
    // instead of the system's, two decimals and a floating "%" after the number.
    private static byte[] PercentageTail(byte[] tail) => TslvReader.ReadAll(tail).SelectMany(record =>
    {
        if (record.Tag is not (241 or 249)) return Frame(record.Tag, record.Data);
        var inner = record.ParseChildren()[0];
        byte[] data = [..inner.Data];
        if (record.Tag == 241) data[3] = 0;
        else
        {
            data[10] = 2;
            data[13] = 3;
            inner.ReadMutf8String(14, out int thousands);
            inner.ReadMutf8String(14 + thousands, out int point);
            int symbol = 14 + thousands + point;
            inner.ReadMutf8String(symbol, out int size);
            data = [..data.AsSpan(0, symbol), ..String("%"), ..data.AsSpan(symbol + size)];
        }
        return Frame(record.Tag, [..Frame(inner.Tag, data), ..record.Data.AsSpan(8 + inner.Data.Length)]);
    }).ToArray();

    // The common format and border of a newly authored object, as a cross-tab wrapper carries them.
    internal static byte[] DefaultFormatAndBorder => [..DefaultFormat, ..Frame(237, Blank.Single(r => r.Tag == 237).Data)];

    internal static TslvRecord PictureFormatTemplate(int tag) =>
        tag == 253 ? DefaultFormatRecord : Blank.Single(r => r.Tag == tag);

    private static byte[] Resource(string name)
    {
        using var stream = typeof(NativeControlWriter).Assembly.GetManifestResourceStream("RptStudio." + name + ".tslv")!;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    public static byte[] Write(NewControl control, NativeDatabaseFields.Field? field = null, byte fieldKind = 0, bool percentage = false)
    {
        var b = control.Bounds;
        var (common, placement) = Geometry(control);
        bool text = control.Kind == "Text";
        if (control.Kind is not ("Text" or "Line" or "Box" or "Field")) throw new ArgumentException("Unknown control kind.");
        if (control.Kind == "Field" ? field == null : control.Binding != null)
            throw new ArgumentException("Only a database field takes a field source.");
        if (control.Text != null && !text) throw new ArgumentException("Only a text control accepts a caption.");
        if (control.Kind == "Line" && !control.AllowDiagonalLines && NativeShapeGeometry.Diagonal(b.Width, b.Height, false))
            throw new ArgumentException(NativeShapeGeometry.StraightLinesOnly + " Give the line a width of 0 or a height of 0.");
        using var result = new MemoryStream();
        if (text)
        {
            string[] lines = PlainCaption.Normalize(control.Text ?? "Text").Split('\n');
            byte[] tail = Blank[0].Data.AsSpan(8 + BlankHeader.Data.Length).ToArray();
            BinaryPrimitives.WriteUInt16BigEndian(tail.AsSpan(8), checked((ushort)lines.Length));
            result.Write(Frame(165, [..common, ..tail]));
            result.Write(placement);
            result.Write(DefaultFormat);
            int afterFormat = Blank[3].StreamOffset;
            result.Write(BlankBytes, afterFormat, BlankCaption.Start - afterFormat);
            BlankCaption.Write(result, BlankBytes, lines);
            result.Write(BlankBytes.AsSpan(BlankCaption.End));
        }
        else if (field != null)
        {
            byte[] slot = UInt16(field.Slot);
            result.Write(Frame(159, [..common, ..String(field.Source), fieldKind, ..slot, 0, 0, 0, 0, 0, 0, ..slot, fieldKind]));
            result.Write(placement);
            result.Write(DefaultFormat);
            result.Write(percentage ? PercentageFormatTail : FieldFormatTail);
            result.Write(Frame(160, []));
        }
        else
        {
            int tag = control.Kind == "Box" ? 172 : 170;
            // R-042 V1c. A diagonal uses the vertical line record. Width lives in the header alone.
            bool leftEdge = tag == 170 && b.Height != 0;
            int right = leftEdge ? b.Left : b.Left + b.Width;
            var drawing = Frame(169, [..common, ..UInt16(control.Section), ..NativeShapeGeometry.Coordinate(right), ..NativeShapeGeometry.Coordinate(b.Top + b.Height), 0, 0]);
            result.Write(Frame(tag, [..drawing, ..UInt16(NativeShapeGeometry.Kind(tag == 172, leftEdge))]));
            result.Write(placement);
            result.Write(DefaultFormat);
            var border = Blank.Single(r => r.Tag == 237);
            var edges = border.ParseChildren()[0];
            edges.Data[leftEdge ? 0 : 2] = 1;
            // The native border also identifies the drawing. A box wrapper alone prints as a line in some readers.
            edges.Data[25] = (byte)(tag == 172 ? 1 : 2);
            // The text template sets byte 24; SP40 writes 0 for lines and boxes.
            edges.Data[24] = 0;
            if (tag == 172) edges.Data[0] = edges.Data[1] = edges.Data[2] = edges.Data[3] = 1;
            result.Write(Frame(237, [..Frame(236, edges.Data), ..border.Data.AsSpan(8 + edges.Data.Length)]));
            result.Write(Frame(tag + 1, []));
        }
        return result.ToArray();
    }

    // A literal in a text object, without the font records that follow its first record.
    internal static byte[] LiteralRun(string text) => Frame(194, [..String(text), 0, 0, 0, 0]);

    // A value embedded in text names its field as a field object does, with ten zero bytes
    // between the two copies of the slot where a field object has six.
    internal static byte[] EmbeddedRun(string source, byte pool, int index)
    {
        byte[] slot = UInt16(index);
        return Frame(196, [..String(source), pool, ..slot, ..new byte[10], ..slot, pool]);
    }

    internal static byte[] CloseLiteral => Frame(195, []);
    internal static byte[] CloseEmbedded => [..EmbeddedFormat, ..Frame(197, [])];

    // A chart: the 180 wrapper with its drawing header and the size of its preview in twips,
    // then the placement, format and border every object has, the chart's own records and 181.
    internal static byte[] Chart(NewControl control, byte[] body)
    {
        var (header, position) = Geometry(control);
        byte[] drawing = Frame(174, [..header, ..Int32(0)]);
        return [..Frame(180, [..Frame(179, drawing), ..UInt16(1440), ..UInt16(1440)]), ..position,
            ..DefaultFormat, ..Frame(237, Blank.Single(r => r.Tag == 237).Data), ..body, ..Frame(181, [])];
    }

    internal static (byte[] Header, byte[] Placement) Geometry(NewControl control)
    {
        var b = control.Bounds;
        if (control is { Kind: "Line", AllowDiagonalLines: true } && b is { Width: not 0, Height: not 0 } &&
            (b.Width < 0 || b.Height < 0)) throw new ArgumentException(NativeShapeGeometry.DownwardOnly);
        if (b == null || (uint)b.Left > short.MaxValue || (uint)b.Top > short.MaxValue
            || (uint)b.Width > ushort.MaxValue || (uint)b.Height > ushort.MaxValue
            || (control.Kind == "Line" ? b.Width == 0 && b.Height == 0 : b.Width == 0 || b.Height == 0))
            throw new ArgumentException("Choose a visible control within the native coordinate range.");
        var header = BlankHeader;
        header.ReadMutf8String(16, out int oldNameSize);
        byte[] common = Frame(158, [..Int32(b.Width), ..Int32(b.Height), ..header.Data.AsSpan(8, 8),
            ..String(control.Name), ..header.Data.AsSpan(16 + oldNameSize)]);
        var placement = Frame(190, [..UInt16(b.Left), ..UInt16(b.Top)]);
        return (common, placement);
    }

    internal static byte[] Subreport(NewControl control, int ordinal)
    {
        var (header, position) = Geometry(control);
        byte[] noFormula = [..String(""), 0, ..UInt16(ushort.MaxValue)];
        // An inline placement has two empty caption expressions and an empty link table.
        return [..Frame(163, [..header, ..Int32(ordinal), ..UInt16(1), ..UInt16(0),
                ..noFormula, ..noFormula, ..UInt16(0)]), ..position,
            ..SubreportFormat, ..Frame(237, Blank.Single(r => r.Tag == 237).Data),
            ..SubreportFont, ..Frame(260, Frame(259, UInt16(0))), ..Frame(261, []), ..Frame(164, [])];
    }

    internal static byte[] Picture(NewControl control, NativePicture picture, int ordinal)
    {
        var (header, position) = Geometry(control);
        var border = Blank.Single(r => r.Tag == 237);
        // Schema-7 static picture, its display scale in thousandths, then the OLE storage reference.
        return [..Frame(175, [..Frame(174, [..header, ..new byte[4]]), ..new byte[4]]), ..position,
            ..DefaultFormat, ..Frame(border.Tag, border.Data),
            ..Frame(9, [..new byte[8], ..Int32(NativePicture.Scale(control.Bounds.Width, picture.Width)),
                ..Int32(NativePicture.Scale(control.Bounds.Height, picture.Height)), ..new byte[16]]),
            ..Frame(189, [..Int32(ordinal), 0, 0, 0, 0, 0, 1, 0, 0]), ..Frame(176, [])];
    }

    internal static byte[] DatabasePicture(NewControl control, NativeDatabaseFields.Field field, int cache)
    {
        var (header, position) = Geometry(control);
        int natural = NativeDatabasePicture.InitialSize;
        return [..Frame(177, [..Frame(174, [..header, ..new byte[4]]), ..String(field.Source), 0, ..UInt16(field.Slot),
                ..UInt16(natural), ..UInt16(natural), ..Int32(cache), ..UInt16(1), ..Int32(cache)]), ..position,
            ..DefaultFormat, ..Frame(237, Blank.Single(r => r.Tag == 237).Data),
            ..Frame(9, [..new byte[8], ..Int32(NativePicture.Scale(control.Bounds.Width, natural, 1440)),
                ..Int32(NativePicture.Scale(control.Bounds.Height, natural, 1440)), ..new byte[16]]), ..Frame(178, [])];
    }

    internal static byte[] DatabaseDeclaration(NativeDatabaseFields.NewDeclaration declaration)
    {
        var (column, type, suffix) = declaration;
        var descriptor = Frame(113, [..String(column.Name), type.Type, ..UInt16(type.Width), ..String(""), ..Int32(type.ByteLength)]);
        return Frame(115, [..Frame(114, descriptor), ..Int32(column.Id), ..new byte[suffix]]);
    }

    internal static byte[] Frame(int tag, byte[] data)
    {
        var result = new byte[(data.Length == 0 ? 4 : 8) + data.Length];
        result[0] = (byte)((data.Length == 0 ? 0x38 : 0xf8) | tag >> 8);
        result[1] = (byte)tag;
        result[2] = 7;
        if (data.Length > 0) BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(4), data.Length);
        for (int i = 0; i < data.Length; i++) result[8 + i] = (byte)(data[i] ^ tag);
        return result;
    }

    internal static byte[] String(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return [..Int32(bytes.Length + 1), ..bytes, 0];
    }

    internal static byte[] Int32(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    internal static byte[] UInt16(int value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, checked((ushort)value));
        return bytes;
    }
}
