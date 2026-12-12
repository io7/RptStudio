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

    internal static int AreaCountOffset(TslvRecord setup, int expected)
    {
        int at = 0;
        for (int i = 0; i < 3; i++)
        {
            if (at >= setup.Data.Length) return -1;
            at += setup.Data[at] < 0x80 ? 1 : 2;
        }
        at += 38; // Four margins and 22 fixed bytes follow the three variable-width enums.
        return at <= setup.Data.Length - 2 && BinaryPrimitives.ReadUInt16BigEndian(setup.Data.AsSpan(at)) == expected ? at : -1;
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

    internal byte[] InsertPayload(ReportDefinitionPart part, NewControl control, NativeDatabaseFields.Field? field, byte fieldKind = 0)
    {
        return AddRecords(part, control, NativeControlWriter.Write(control, field, fieldKind), field);
    }

    internal byte[] InsertPicture(ReportDefinitionPart part, NewControl control, NativePicture picture, int ordinal) =>
        ContentsCodec.Encode(AddRecords(part, control, NativeControlWriter.Picture(control, picture, ordinal), null), part.Envelope);

    internal byte[] InsertDatabasePicture(ReportDefinitionPart part, NewControl control, NativeDatabaseFields.Field field, int cache) =>
        ContentsCodec.Encode(AddRecords(part, control, NativeControlWriter.DatabasePicture(control, field, cache), field), part.Envelope);

    internal byte[] InsertSubreport(ReportDefinitionPart part, NewControl control, int ordinal)
    {
        var payload = AddRecords(part, control, NativeControlWriter.Subreport(control, ordinal), null);
        return ContentsCodec.Encode(NativeSubreportDirectory.For(part).Add(payload, ordinal), part.Envelope);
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
    internal static readonly byte[] SubreportFont = TslvReader.ReadAll(FieldFormat)
        .Where(r => r.Tag is 257 or 8 or 258).SelectMany(r => Frame(r.Tag, r.Data)).ToArray();
    private static readonly byte[] SubreportFormat = GrowingFormat(Blank.Single(r => r.Tag == 253));

    // Crystal inserts a subreport with Can Grow on, so the placement takes the child's printed height.
    // A placement that cannot grow shows only the top of the child, as tall as the placement:
    // a child that opens with a blank report header then prints nothing.
    private static byte[] GrowingFormat(TslvRecord template)
    {
        var block = FormatProperties.Block.Read(template, 0, 8 + template.Data.Length)
            ?? throw new InvalidOperationException("The object format template has no native format block.");
        int canGrow = FormatProperties.Specs.Single(s => s.Key == "CanGrow").Field;
        return block.SetValue(block.Cells[canGrow], "1");
    }

    internal static TslvRecord PictureFormatTemplate(int tag) => Blank.Single(r => r.Tag == tag);

    private static byte[] Resource(string name)
    {
        using var stream = typeof(NativeControlWriter).Assembly.GetManifestResourceStream("RptStudio." + name + ".tslv")!;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    public static byte[] Write(NewControl control, NativeDatabaseFields.Field? field = null, byte fieldKind = 0)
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
            int format = Blank[2].StreamOffset;
            result.Write(BlankBytes, format, BlankCaption.Start - format);
            BlankCaption.Write(result, BlankBytes, lines);
            result.Write(BlankBytes.AsSpan(BlankCaption.End));
        }
        else if (field != null)
        {
            byte[] slot = UInt16(field.Slot);
            result.Write(Frame(159, [..common, ..String(field.Source), fieldKind, ..slot, 0, 0, 0, 0, 0, 0, ..slot, fieldKind]));
            result.Write(placement);
            result.Write(FieldFormat);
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
            result.Write(Frame(253, Blank.Single(r => r.Tag == 253).Data));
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

    private static (byte[] Header, byte[] Placement) Geometry(NewControl control)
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
        var format = Blank.Single(r => r.Tag == 253);
        var border = Blank.Single(r => r.Tag == 237);
        // Schema-7 static picture, its display scale in thousandths, then the OLE storage reference.
        return [..Frame(175, [..Frame(174, [..header, ..new byte[4]]), ..new byte[4]]), ..position,
            ..Frame(format.Tag, format.Data), ..Frame(border.Tag, border.Data),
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
            ..Frame(253, Blank.Single(r => r.Tag == 253).Data), ..Frame(237, Blank.Single(r => r.Tag == 237).Data),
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
