using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core.Legacy85;

// Emits Schema-7 report header, area/section bands, object records, formatting blocks,
// and tail records from a decoded Crystal 8.5 model.
internal static partial class LegacyRecords
{
    private const int JulianDayOffset = 1_721_425;
    private static readonly byte[] Xml = Frame(337, []);
    private static readonly byte[] NoField = [.. String(""), 0, .. UInt16(ushort.MaxValue)];
    private static readonly byte[] UnrankedTrailer = new byte[13];

    // Standard tag-352 record for converted 8.5 reports (45 bytes).
    private static readonly byte[] ReportOptions352 = Convert.FromHexString(
        "000101000000000000000200010000000100000000000000010000000000000001000000010001000000000000");

    internal static byte[] BuildHeader100(DateTime savedAt)
    {
        var (day, seconds) = CrystalClock(savedAt);
        byte[] clock = Frame(0, [.. Int32(day), .. Int32(seconds), .. Int32(1), .. Int32(0), .. UInt16(0)]);
        // Matches SP40's 119-byte tag-100 layout with empty timezone string.
        return Frame(100, [
            0x00, 0x0e,
            .. new byte[8],
            0x01, 0x00, 0x00,
            .. Int32(-1), .. Int32(-1),
            .. Int32(0), .. Int32(1),
            .. clock,
            .. new byte[36],
            0x40, .. new byte[8],
            0x10, 0x01,
            .. String(""),
            .. new byte[5], 0x01, 0x00, 0x00, 0x00
        ]);
    }

    internal static byte[] BuildModClock322(DateTime savedAt)
    {
        var (day, seconds) = CrystalClock(savedAt);
        // Byte 13 = 0x01 marks the record as an upgraded/re-imported layout.
        return Frame(322, [
            .. Int32(1), 0x00,
            .. Int32(day), .. Int32(seconds),
            0x01,
            .. new byte[8]
        ]);
    }

    internal static byte[] BuildSetup102(TslvRecord blank102, int[] margins, int groupCount, int sortCount)
    {
        var data = blank102.Data.ToArray();
        if (data.Length != 122)
            throw new InvalidDataException("Unexpected BlankReport tag-102 length.");
        if (margins.Length == 4)
        {
            for (int i = 0; i < 4; i++)
                BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(3 + i * 4, 4), margins[i]);
        }
        data[32] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(37), checked((ushort)sortCount));
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(41), checked((ushort)(3 + groupCount)));
        data[54] = 1;
        data[58] = 90;
        data[94] = 1;
        data[98] = 1;
        return Frame(102, data);
    }

    internal static byte[] BuildPageSize398(
        TslvRecord blank398,
        int[] printer,
        LegacyConvertMode mode,
        List<LegacyConversionNotice> notices,
        List<LegacyConversionLoss> losses)
    {
        var data = blank398.Data.ToArray();
        if (data.Length != 42)
            throw new InvalidDataException("Unexpected BlankReport tag-398 length.");
        var (width, height, problem) = ResolvePageSize(printer);
        if (problem != null)
        {
            if (mode == LegacyConvertMode.Upgrade) losses.Add(new("PaperSize", problem));
            else notices.Add(new("PaperSize", problem));
        }
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(4, 4), height);
        return Frame(398, data);
    }

    internal static byte[] BuildOptions352() => Frame(352, ReportOptions352);

    internal static byte[] BuildFlag379() => Frame(379, Int32(1));

    internal static byte[] BuildEmptyGuidelines() =>
        [.. Frame(264, Frame(263, UInt16(0))), .. Frame(265, [])];

    internal static (int Width, int Height, string? Problem) ResolvePageSize(int[] printer)
    {
        // Default: US Letter portrait (8.5 x 11 in = 12240 x 15840 twips).
        int w = 12240, h = 15840;
        string? problem = null;
        if (printer.Length >= 4)
        {
            int orientation = printer[2]; // 1 = portrait, 2 = landscape
            int paper = printer[3];       // Windows DMPAPER_* code
            (int W, int H)? size = paper switch
            {
                0 or 1 or 2 => (12240, 15840), // Default / Letter / Letter Small (8.5 x 11 in)
                3 => (15840, 24480),      // Tabloid (11 x 17 in)
                4 => (24480, 15840),      // Ledger (17 x 11 in)
                5 => (12240, 20160),      // Legal (8.5 x 14 in)
                6 => (7920, 12240),       // Statement (5.5 x 8.5 in)
                7 => (10440, 15120),      // Executive (7.25 x 10.5 in)
                8 => (16838, 23811),      // A3 (297 x 420 mm)
                9 or 10 => (11906, 16838), // A4 / A4 Small (210 x 297 mm)
                11 => (8391, 11906),      // A5 (148 x 210 mm)
                12 => (14173, 20013),     // B4 (250 x 353 mm)
                13 => (10318, 14570),     // B5 (182 x 257 mm)
                14 => (12240, 18720),     // Folio (8.5 x 13 in)
                15 => (12189, 15591),     // Quarto (215 x 275 mm)
                _ => null
            };
            if (size is { } known)
            {
                (w, h) = known;
            }
            else
            {
                problem = $"Printer paper code {paper} is not recognized; defaulted to US Letter dimensions.";
            }
            if (orientation == 2) (w, h) = (h, w);
            else if (orientation is not (0 or 1))
            {
                string message = $"Printer orientation code {orientation} is not recognized. Defaulted to portrait.";
                problem = problem == null ? message : $"{problem} {message}";
            }
        }
        return (w, h, problem);
    }

    internal static byte[] BuildBands(
        LegacyModel model,
        LegacyFieldManagerWriter fm,
        Dictionary<int, LegacyChartPlan> charts,
        LegacyConvertMode mode,
        List<LegacyPlaceholder> placeholders,
        List<LegacyConversionNotice> notices,
        List<LegacyConversionLoss> losses,
        LegacyCrossTabPlan? crossTab = null,
        string? crossTabProblem = null)
    {
        var areasById = model.Areas.ToDictionary(a => a.Id);
        var sectionsById = model.Sections.ToDictionary(s => s.Id);
        var objectsById = model.Objects.ToDictionary(o => o.Id);
        // Shape endpoints and placeholder indexes refer to NativeShapeModel.PrintOrder.
        // The archive may list sections in header/footer pairs instead.
        var sectionIndexById = model.Areas.OrderBy(a => (a.Kind, a.Header) switch
            {
                (2, true) => 0,  // report header
                (1, true) => 1,  // page header
                (3, true) => 2,  // group headers, outermost first
                (4, true) => 3,  // details
                (3, false) => 4, // group footers, innermost first
                (2, false) => 5, // report footer
                (1, false) => 6, // page footer
                _ => throw new InvalidDataException("Unsupported Crystal 8.5 area.")
            })
            .ThenBy(a => a.Header ? a.Group : -a.Group)
            .SelectMany(a => a.Sections)
            .Select((id, index) => (id, index))
            .ToDictionary(s => s.id, s => s.index);

        int groupCount = model.Groups.Count;
        var groupsOrdered = model.Groups.Values.OrderBy(g => g.Index).ToArray();
        for (int i = 0; i < groupsOrdered.Length; i++)
        {
            if (groupsOrdered[i].Index != i)
                throw new InvalidDataException("Crystal 8.5 group indexes must be contiguous starting at zero.");
        }
        var groupByIndex = groupsOrdered.ToDictionary(g => g.Index);

        // Assign SAP-compatible object names in SectionOrder traversal order.
        var objectNames = AssignObjectNames(model, sectionsById, objectsById, fm, groupByIndex, charts);

        // Build section names for every section.
        var sectionNames = AssignSectionNames(model, areasById, sectionsById, groupCount);

        using var output = new MemoryStream();

        // 1. Page pair (132 .. 133): kind 1
        WriteAreaPair(output, 132, 133, 1, 0, Xml,
            model.Areas.Single(a => a.Kind == 1 && a.Header),
            model.Areas.Single(a => a.Kind == 1 && !a.Header),
            "PageHeaderArea1", "PageFooterArea1", 145, 147);

        // 2. Report pair (130 .. 131): kind 2
        WriteAreaPair(output, 130, 131, 2, 0, Xml,
            model.Areas.Single(a => a.Kind == 2 && a.Header),
            model.Areas.Single(a => a.Kind == 2 && !a.Header),
            "ReportHeaderArea1", "ReportFooterArea1", 141, 143);

        // 3. Group pairs (136 .. 229 230 137): kind 3, index 0..groupCount-1
        foreach (var group in groupsOrdered)
        {
            int g = group.Index;
            string headerAreaName = $"GroupHeaderArea{g + 1}";
            string footerAreaName = $"GroupFooterArea{groupCount - g}";
            var headerArea = model.Areas.Single(a => a.Kind == 3 && a.Group == g && a.Header);
            var footerArea = model.Areas.Single(a => a.Kind == 3 && a.Group == g && !a.Header);
            byte[] groupOpen = [.. new byte[8], .. Xml, .. Int32(0), .. NoField];
            output.Write(Frame(136, groupOpen));
            byte[] owner = Frame(155, [3, .. UInt16(g)]);
            output.Write(owner);
            WriteArea(output, owner, headerArea, headerAreaName, 151);
            WriteArea(output, owner, footerArea, footerAreaName, 153);
            WriteGroupCondition(output, group, fm, mode, notices, losses);
            output.Write(Frame(230, []));
            output.Write(Frame(137, []));
        }

        // 4. Detail pair (134 .. 135): kind 4
        var detailArea = model.Areas.Single(a => a.Kind == 4 && a.Header);
        output.Write(Frame(134, [.. UInt16(1), .. Xml]));
        byte[] detailOwner = Frame(155, [4, 0, 0]);
        output.Write(detailOwner);
        WriteArea(output, detailOwner, detailArea, "DetailArea1", 149);
        // Empty DetailFooter1 (matches BlankReport and every SAP upgrade).
        byte[] detailFooterCode = Frame(156, [.. detailOwner, .. UInt16(0)]);
        output.Write(Frame(138, [.. Int32(0), .. UInt16(0), .. String("DetailFooter1"), .. Int32(-1), .. Xml, .. UInt16(0)]));
        output.Write(detailFooterCode);
        output.Write(Frame(139, []));
        output.Write(Frame(135, []));

        return output.ToArray();

        void WriteAreaPair(Stream s, int openTag, int closeTag, byte kind, int groupIndex, byte[] openPayload,
            LegacyArea header, LegacyArea footer, string headerName, string footerName, int headerSecTag, int footerSecTag)
        {
            s.Write(Frame(openTag, openPayload));
            byte[] owner = Frame(155, [kind, .. UInt16(groupIndex)]);
            s.Write(owner);
            WriteArea(s, owner, header, headerName, headerSecTag);
            WriteArea(s, owner, footer, footerName, footerSecTag);
            s.Write(Frame(closeTag, []));
        }

        void WriteArea(Stream s, byte[] owner, LegacyArea area, string areaName, int sectionTag)
        {
            byte[] code = Frame(156, [.. owner, .. UInt16(area.Header ? 1 : 0)]);
            s.Write(Frame(138, [.. Int32(0), .. UInt16(area.Sections.Length), .. String(areaName), .. Int32(-1), .. Xml, .. UInt16(0)]));
            s.Write(code);
            s.Write(BuildBandFormat255(area.Kind, area.Header, section: false, area.Format));
            foreach (int sectionId in area.Sections)
            {
                var section = sectionsById[sectionId];
                int secIdx = sectionIndexById[sectionId];
                string secName = sectionNames[sectionId];
                var emitted = new List<LegacyObject>(section.Objects.Length);
                foreach (int objId in section.Objects)
                {
                    var obj = objectsById[objId];
                    var chart = obj.Kind == 7 ? charts[objId] : null;
                    if (chart is { Retained: true })
                        notices.Add(new("ChartAppearance", $"The chart in {secName} keeps its data, title, position and size. " +
                            "It gets the default bar chart colours, fonts, legend and gridlines. Check its appearance."));
                    else if (obj.Kind == 7 || obj.Kind == 8 && obj.Id != crossTab?.Grid.Id)
                    {
                        string kindName = obj.Kind == 7 ? "Chart" : "Cross-tab";
                        var bounds = new ObjectBounds(obj.Placement.Left, obj.Placement.Top, obj.Placement.Width, obj.Placement.Height);
                        placeholders.Add(new(secIdx, secName, kindName, obj.ChartTitle, bounds));
                        string msg = $"The converted report omits the {kindName.ToLowerInvariant()} in {secName}. " +
                            $"Original position and size in twips (left {bounds.Left}, top {bounds.Top}, width {bounds.Width}, height {bounds.Height}).";
                        string? problem = obj.Kind == 7 ? chart?.Problem : crossTabProblem;
                        if (problem != null) msg += " " + problem;
                        if (mode == LegacyConvertMode.Upgrade) losses.Add(new(kindName, msg));
                        else notices.Add(new(kindName, msg));
                        continue;
                    }
                    if (obj.Kind == 1 && fm.OmittedSummaries.TryGetValue(obj.Field, out string? summary))
                    {
                        var p = obj.Placement;
                        string msg = $"The converted report omits the field '{summary}' in {secName}. " +
                            $"Original position and size in twips (left {p.Left}, top {p.Top}, width {p.Width}, height {p.Height}).";
                        if (mode == LegacyConvertMode.Upgrade) losses.Add(new("Summary", msg));
                        else notices.Add(new("Summary", msg));
                        continue;
                    }
                    emitted.Add(obj);
                }

                byte[] descriptor = Frame(140, [
                    .. Int32(section.Height), .. UInt16(0), .. UInt16(emitted.Count),
                    .. String(secName), .. Int32(-1), .. Xml, .. UInt16(0)
                ]);
                s.Write(Frame(sectionTag, descriptor));
                s.Write(Frame(157, [.. code, .. UInt16(section.Number)]));
                s.Write(BuildBandFormat255(section.Kind, section.Header, section: true, section.Format));
                foreach (var obj in emitted)
                {
                    if (obj.Kind == 8)
                        WriteCrossTab(s, crossTab!, fm, secIdx, sectionIndexById, mode, notices, losses);
                    else
                        WriteObject(s, obj, objectNames[obj.Id], secIdx, sectionIndexById, fm, mode, notices, losses,
                            chart: obj.Kind == 7 ? charts[obj.Id] : null);
                }
                s.Write(Frame(sectionTag + 1, []));
            }
            s.Write(Frame(139, []));
        }
    }

    private static void WriteGroupCondition(
        Stream output,
        LegacyGroup group,
        LegacyFieldManagerWriter fm,
        LegacyConvertMode mode,
        List<LegacyConversionNotice> notices,
        List<LegacyConversionLoss> losses)
    {
        if (!fm.FieldsByLegacyId.TryGetValue(group.Field, out var fieldRef))
            throw new InvalidDataException("Group references an unknown field.");
        if (!fm.FieldsByLegacyId.TryGetValue(group.Formula, out var orderRef))
            throw new InvalidDataException("Group references an unknown order formula.");
        if (!fm.FieldsByLegacyId.TryGetValue(group.NameField, out var nameRef))
            throw new InvalidDataException("Group references an unknown group name field.");

        if (group.Order > byte.MaxValue || group.Direction > byte.MaxValue || group.SecondaryDirection > byte.MaxValue)
            throw new InvalidDataException("Group interval or sort direction does not fit in a native byte.");
        byte interval = (byte)group.Order;
        // An ordinary native group repeats its direction. Mismatched bytes leave the order unknown.
        byte direction = group.Direction switch
        {
            1 => 1,
            2 when group.SecondaryDirection == 2 => 2,
            _ => 0
        };
        if (group.Direction > 2 || group.Direction != group.SecondaryDirection)
        {
            string order = direction == 1 ? "descending" : "ascending";
            string msg = $"Check group #{group.Index + 1} sort directions ({group.Direction}, {group.SecondaryDirection}). Converted as {order}.";
            if (mode == LegacyConvertMode.Upgrade) losses.Add(new("GroupOrder", msg));
            else notices.Add(new("GroupOrder", msg));
        }

        byte[] data = [
            .. fieldRef.Encode(),
            interval, direction, direction,
            .. String("Others"), .. UInt16(0), .. UInt16(1), .. String("Others"),
            .. nameRef.Encode(),
            .. orderRef.Encode(),
            .. UInt16(ushort.MaxValue),
            .. new byte[10],
            .. NoField, .. UInt16(0), .. NoField, .. NoField,
            0, .. new byte[8], .. UInt16(0), .. UInt16(0),
            .. NoField, .. UInt16(0), .. NoField,
            .. UnrankedTrailer
        ];
        output.Write(Frame(229, data));
    }

    private static void WriteObject(
        Stream output,
        LegacyObject obj,
        string name,
        int sectionIndex,
        Dictionary<int, int> sectionIndexById,
        LegacyFieldManagerWriter fm,
        LegacyConvertMode mode,
        List<LegacyConversionNotice> notices,
        List<LegacyConversionLoss> losses,
        LegacyChartPlan? chart = null,
        // A grid cell is wrapped in its own record pair, and a row or column
        // heading binds to the grid's group name instead of its database field.
        bool cell = false,
        LegacyFieldManagerWriter.FieldRef? binding = null)
    {
        var p = obj.Placement;
        int endSec = obj.EndSection != 0 && sectionIndexById.TryGetValue(obj.EndSection, out int idx)
            ? idx : sectionIndex;
        // Native diagonals use the vertical line record with width in the header.
        bool verticalLine = obj.Kind == 3 && (p.Height != 0 || endSec != sectionIndex);
        // Both the placement reader and the in-place editor require compact coordinates.
        if ((uint)p.Left > short.MaxValue || (uint)p.Top > short.MaxValue)
            throw new InvalidDataException("The native editor requires object positions between 0 and 32,767 twips.");
        byte[] header158 = BuildObjectHeader158(p.Width, p.Height, name);
        byte[] pos190 = Frame(190, [.. UInt16(p.Left), .. UInt16(p.Top)]);
        var objFormat = obj.Kind == 2 ? obj.Format with { Grow = obj.DisplayFormat.Grow } : obj.Format;
        byte[] fmt253 = BuildObjectFormat253(objFormat);
        byte[] border237 = BuildBorder237(obj, verticalLine);

        switch (obj.Kind)
        {
            case 1: // Field (159 .. 160, or 161 .. 162 in a grid)
            {
                var fieldRef = binding;
                if (fieldRef == null && !fm.FieldsByLegacyId.TryGetValue(obj.Field, out fieldRef))
                    throw new InvalidDataException("Placed field references an unknown field definition.");
                byte[] slot = UInt16(fieldRef.Slot);
                byte[] placed = Frame(159, [
                    .. header158, .. String(fieldRef.Name), fieldRef.Pool, .. slot,
                    0, 0, 0, 0, 0, 0, .. slot, fieldRef.Pool
                ]);
                output.Write(cell ? Frame(161, placed) : placed);
                output.Write(pos190);
                output.Write(fmt253);
                output.Write(border237);
                WriteFontTriple(output, obj.Font!, scaleForText: false, name, mode, notices, losses);
                WriteFieldFormatBlock(output, obj.FieldFormat, fm, mode, notices, losses);
                output.Write(Frame(cell ? 162 : 160, []));
                break;
            }
            case 2: // Text (165 .. 166, or 167 .. 168 in a grid)
            {
                byte[] text = Frame(165, [
                    .. header158,
                    .. Int32(0), .. Int32(0),
                    .. UInt16(obj.Paragraphs.Length),
                    .. Int32(0), .. UInt16(0)
                ]);
                output.Write(cell ? Frame(167, text) : text);
                output.Write(pos190);
                output.Write(fmt253);
                output.Write(border237);
                var elements = obj.Paragraphs.SelectMany(p => p.Elements).ToArray();
                bool Visible(LegacyElement e) => e.Text != null ? !string.IsNullOrWhiteSpace(e.Text) : !fm.OmittedSummaries.ContainsKey(e.Field);
                int position = -1;
                foreach (var para in obj.Paragraphs)
                {
                    output.Write(Frame(192, [
                        .. Int32(0), .. Int32(0), .. Int32(0),
                        checked((byte)para.Alignment),
                        .. UInt16(0),
                        .. UInt16(para.Elements.Length),
                        .. UInt16(0), 0x01, 0x00, 0x00, 0x00
                    ]));
                    foreach (var elem in para.Elements)
                    {
                        position++;
                        // The text around a left-out summary stays; the summary becomes an empty run. It keeps
                        // its own face and size, which set the height of its line. The print takes the whole
                        // object's colour from its last run, so it takes the colour of the nearest visible element.
                        string? kept = elem.Text;
                        var font = elem.Font;
                        if (kept == null && fm.OmittedSummaries.TryGetValue(elem.Field, out string? summary))
                        {
                            string msg = $"The converted report omits the summary '{summary}' from the text object '{name}'.";
                            if (mode == LegacyConvertMode.Upgrade) losses.Add(new("Summary", msg));
                            else notices.Add(new("Summary", msg));
                            kept = "";
                            if ((elements[..position].LastOrDefault(Visible) ?? elements[(position + 1)..].FirstOrDefault(Visible)) is { } donor)
                                font = font with { Color = donor.Font.Color };
                        }
                        if (kept != null)
                        {
                            output.Write(Frame(194, [.. String(kept), .. Int32(0)]));
                            WriteFontTriple(output, font, scaleForText: true, name, mode, notices, losses);
                            output.Write(Frame(195, []));
                        }
                        else
                        {
                            if (!fm.FieldsByLegacyId.TryGetValue(elem.Field, out var fieldRef))
                                throw new InvalidDataException("Embedded text field references an unknown field definition.");
                            byte[] slot = UInt16(fieldRef.Slot);
                            output.Write(Frame(196, [
                                .. String(fieldRef.Name), fieldRef.Pool, .. slot,
                                0, 0, 0, 0, 0, 0, .. slot, fieldRef.Pool
                            ]));
                            WriteFontTriple(output, elem.Font, scaleForText: true, name, mode, notices, losses);
                            WriteFieldFormatBlock(output, elem.Format, fm, mode, notices, losses);
                            output.Write(Frame(197, []));
                        }
                    }
                    output.Write(Frame(193, []));
                }
                output.Write(Frame(cell ? 168 : 166, []));
                break;
            }
            case 3: // Line (170 .. 171)
            case 4: // Box (172 .. 173)
            {
                bool isBox = obj.Kind == 4;
                int tag = isBox ? 172 : 170;
                int right = verticalLine ? p.Left : p.Left + p.Width;
                int bottom = endSec == sectionIndex ? p.Top + p.Height : p.Height;
                var drawing = Frame(169, [
                    .. header158, .. UInt16(endSec),
                    .. NativeShapeGeometry.Coordinate(right),
                    .. NativeShapeGeometry.Coordinate(bottom),
                    0, 0
                ]);
                output.Write(Frame(tag, [.. drawing, .. UInt16(NativeShapeGeometry.Kind(isBox, verticalLine))]));
                output.Write(pos190);
                output.Write(fmt253);
                output.Write(border237);
                output.Write(Frame(tag + 1, []));
                break;
            }
            case 7: // Chart (180 .. 181)
                LegacyChartWriter.Write(output, chart!, header158, pos190, fmt253, border237);
                break;
            default:
                throw new InvalidDataException($"Unsupported Crystal 8.5 object kind {obj.Kind}.");
        }
    }

    private static byte[] BuildObjectHeader158(int width, int height, string name)
    {
        // Matches BlankText / SP40 schema-7 tag-158 header layout.
        return Frame(158, [
            .. Int32(width), .. Int32(height),
            .. new byte[8],
            .. String(name),
            .. Int32(-1),
            .. Xml,
            .. Int32(0),
            .. new byte[4],
            0x01, 0x00, 0x00, 0x00,
            .. new byte[8],
            0x01, 0x00,
            .. Int32(-1), .. Int32(-1)
        ]);
    }

    private static byte[] BuildBandFormat255(int kind, bool header, bool section, LegacyBandFormat format)
    {
        // Options[2..10] map directly onto cells 3..11 of tag-254.
        using var inner = new MemoryStream(53);
        inner.WriteByte(checked((byte)kind));
        inner.Write(UInt16(header ? 1 : 0));
        inner.Write(UInt16(section ? 1 : 0));
        for (int i = 2; i <= 10; i++)
            inner.Write(UInt16(i < format.Options.Length ? format.Options[i] : 0));
        inner.Write(EncodeColorRef(format.Background));
        inner.Write(UInt16(1));
        inner.Write(UInt16(0));
        inner.Write(Int32(0));
        inner.Write(String(""));
        inner.Write(new byte[13]);

        byte[] f254 = Frame(254, inner.ToArray());
        return Frame(255, [.. f254, .. RepeatNoField(14)]);
    }

    private static byte[] BuildObjectFormat253(LegacyObjectFormat format)
    {
        // Tag-252 (66 bytes): schema "weewwwsswswwse" + Display Method trailer (21 bytes).
        using var inner = new MemoryStream(66);
        inner.Write(UInt16(format.Suppressed ? 0 : 1));
        inner.WriteByte(checked((byte)format.Alignment));
        inner.WriteByte(checked((byte)format.VerticalAlignment));
        inner.Write(UInt16(format.KeepTogether ? 1 : 0));
        inner.Write(UInt16(format.CloseAtPageBreak ? 0 : 1));
        inner.Write(UInt16(format.Grow ? 1 : 0));
        inner.Write(String("")); // CssClass / link target
        inner.Write(String(""));
        inner.Write(UInt16(0)); // Rotation
        inner.Write(String("")); // CssClass
        inner.Write(UInt16(0));
        inner.Write(UInt16(0));
        inner.Write(String("")); // ToolTip
        inner.WriteByte(6);      // HyperlinkType = 6 (No Hyperlink)
        // Trailer matching SP40 / BlankText (21 bytes)
        inner.Write([0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1]);
        inner.Write(String("Fit to box"));

        byte[] f252 = Frame(252, inner.ToArray());
        return Frame(253, [.. f252, .. RepeatNoField(14)]);
    }

    private static byte[] BuildBorder237(LegacyObject obj, bool verticalLine)
    {
        var b = obj.Border;
        bool isBox = obj.Kind == 4;
        bool isLine = obj.Kind == 3;

        byte left = (byte)b.Left;
        byte right = (byte)b.Right;
        byte top = (byte)b.Top;
        byte bottom = (byte)b.Bottom;
        if (isBox && left == 0 && right == 0 && top == 0 && bottom == 0)
            left = right = top = bottom = 1;
        else if (isLine && left == 0 && right == 0 && top == 0 && bottom == 0)
        {
            if (verticalLine) left = 1;
            else top = 1;
        }

        int thickness = b.Thickness > 0 ? b.Thickness : 20;
        byte fieldFlag = (byte)(obj.Kind is 1 or 8 ? 1 : 0);
        byte shapeFlag = (byte)(isBox ? 1 : isLine ? 2 : 0);

        byte[] data236 = [
            left, right, top, bottom,
            .. UInt16(b.Tight ? 1 : 0),
            .. UInt16(0),
            .. UInt16(b.Shadow ? 1 : 0),
            0, 0, 0, 0, // ForeColor = black
            .. EncodeColorRef(b.Background),
            .. Int32(thickness),
            0x01, 0x00,
            fieldFlag, shapeFlag,
            .. new byte[8]
        ];

        byte[] f236 = Frame(236, data236);
        return Frame(237, [.. f236, .. RepeatNoField(11)]);
    }

    private static void WriteFontTriple(
        Stream output,
        LegacyFont font,
        bool scaleForText,
        string objectName,
        LegacyConvertMode mode,
        List<LegacyConversionNotice> notices,
        List<LegacyConversionLoss> losses)
    {
        int scaledTwips = font.Twips;
        if (scaleForText)
        {
            int numerator = font.Twips * 9;
            if (numerator % 10 != 0)
            {
                string msg = $"Text object '{objectName}' font size {font.Twips} twips is not divisible by 10 after 0.9x scaling and was rounded.";
                if (mode == LegacyConvertMode.Upgrade) losses.Add(new("FontSize", msg));
                else notices.Add(new("FontSize", msg));
                scaledTwips = (numerator + 5) / 10;
            }
            else
            {
                scaledTwips = numerator / 10;
            }
        }

        // Whole-point size is strictly floor(twips / 20), never rounded.
        int wholePoint = Math.Max(0, scaledTwips / 20);
        byte family = (byte)(font.Pitch & 0xf0);
        byte pitch = (byte)(font.Pitch & 0x0f);

        byte[] f256 = Frame(256, EncodeColorRef(font.Color));
        output.Write(Frame(257, [.. f256, .. RepeatNoField(6)]));
        output.Write(Frame(8, [
            .. String(font.Face),
            family, pitch, 1,
            .. UInt16(wholePoint),
            .. UInt16(font.Italic ? 1 : 0),
            .. UInt16(font.Underline ? 1 : 0),
            .. UInt16(font.Strikeout ? 1 : 0),
            .. UInt16(font.Weight),
            .. Int32(scaledTwips)
        ]));
        output.Write(Frame(258, []));
    }

    private static void WriteFieldFormatBlock(Stream output, LegacyFieldFormat? format, LegacyFieldManagerWriter fm,
        LegacyConvertMode mode, List<LegacyConversionNotice> notices, List<LegacyConversionLoss> losses)
    {
        byte[] EncodeHook(int id)
        {
            if (id == 0) return NoField;
            // A summary that the copy leaves out is still a known field that is not a formula.
            if (fm.FieldsByLegacyId.TryGetValue(id, out var field) || fm.OmittedSummaries.ContainsKey(id))
            {
                if (field is { Pool: 1, Field.Operation: 6 }) return field.Encode();
                if (mode == LegacyConvertMode.Upgrade)
                {
                    if (!losses.Any(l => l.Kind == "UnresolvedFormat"))
                        losses.Add(new("UnresolvedFormat", "A format reference points to a field that is not a conditional formula."));
                    return NoField;
                }
            }
            // A nonzero word alone does not prove a formatting formula was present.
            if (!notices.Any(n => n.Kind == "UnresolvedFormat"))
                notices.Add(new("UnresolvedFormat", "Some format settings could not be matched to a conditional formula. Check the converted formatting."));
            return NoField;
        }

        output.Write(Frame(234, []));

        bool systemDefaults = format?.SystemDefaults ?? true;
        var d = format?.Detail;

        // 241 / 240: SuppressIfDuplicated, SystemDefaults
        byte[] f240 = Frame(240, [.. UInt16(d is { SuppressIfDuplicated: true } ? 1 : 0), .. UInt16(systemDefaults ? 1 : 0)]);
        output.Write(Frame(241, [.. f240, .. RepeatNoField(1)]));

        // 249 / 248 #1 (default number format) & #2 (custom number / currency format)
        output.Write(BuildNumeric249(d?.Number, EncodeHook));
        output.Write(BuildNumeric249(d?.Currency, EncodeHook));

        // 239 / 238: BooleanOutput
        byte[] f238 = Frame(238, [checked((byte)(d?.BooleanOutput ?? 0))]);
        output.Write(Frame(239, [.. f238, .. RepeatNoField(1)]));

        // 243 / 242: Date
        output.Write(BuildDate243(d?.Date, EncodeHook));

        // 247 / 246: Time
        output.Write(BuildTime247(d?.Time, EncodeHook));

        // 245 / 244: DateTime
        output.Write(BuildDateTime245(d));

        // 251 / 250: Misc / Paragraph / String
        byte[] f250 = Frame(250, [
            0x01,
            .. new byte[17],
            0x01,
            .. new byte[7]
        ]);
        output.Write(Frame(251, [.. f250, .. RepeatNoField(7)]));

        output.Write(Frame(235, []));
    }

    private static byte[] BuildNumeric249(LegacyNumericFormat? n, Func<int, byte[]> encodeHook)
    {
        int[] w = n is { Words.Length: >= 9 } ? n.Words : [0, 1, 1, 1, 2, 9, 0, 0, 0];
        string thousands = n?.ThousandsSeparator ?? ",";
        string dec = n?.DecimalSeparator ?? ".";
        string currency = n?.CurrencySymbol ?? "$";
        int enable = n?.EnableWord ?? 1;

        // Schema "wewwweewessswwws" + 13 trailing bytes matching SP40 (71 bytes with 1-char symbols).
        using var inner = new MemoryStream(76);
        inner.Write(UInt16(w[0]));        // SuppressIfZero
        inner.WriteByte((byte)w[1]);      // NegativeType
        inner.Write(UInt16(w[2]));        // Thousands
        inner.Write(UInt16(w[3]));        // LeadingZero
        inner.Write(UInt16(w[4]));        // DecimalPlaces
        inner.WriteByte((byte)w[5]);      // Rounding
        inner.WriteByte((byte)w[6]);      // CurrencySymbolType
        inner.Write(UInt16(w[7]));        // OneCurrencySymbolPerPage
        inner.WriteByte((byte)w[8]);      // CurrencyPosition
        inner.Write(String(thousands));
        inner.Write(String(dec));
        inner.Write(String(currency));
        inner.Write(UInt16(enable));
        inner.Write(UInt16(0));
        inner.Write(UInt16(0));           // DisplayReverseSign
        inner.Write(String("<Default Format>"));
        inner.Write([0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0]);

        byte[] f248 = Frame(248, inner.ToArray());
        using var hooks = new MemoryStream();
        hooks.Write(f248);
        for (int i = 0; i < 14; i++)
        {
            int hookId = n != null && i < n.FormulaHooks.Length ? n.FormulaHooks[i] : 0;
            hooks.Write(encodeHook(hookId));
        }
        return Frame(249, hooks.ToArray());
    }

    private static byte[] BuildDate243(LegacyDateFormat? d, Func<int, byte[]> encodeHook)
    {
        int[] w = d is { Words.Length: >= 6 } ? d.Words : [0, 0, 1, 1, 2, 1];
        string prefix = d?.Prefix ?? "";
        string sep1 = d?.FirstSeparator ?? "-";
        string sep2 = d?.SecondSeparator ?? "-";
        string suffix = d?.Suffix ?? "";

        // Schema "eeeeeeeesssssee" (37 bytes with 1-char separators).
        byte[] inner = [
            (byte)w[0], (byte)w[1], (byte)w[2], (byte)w[3], (byte)w[4], (byte)w[5],
            0x02, 0x01,
            .. String(prefix),
            .. String(sep1),
            .. String(sep2),
            .. String(suffix),
            .. String(""),
            0x00, 0x00
        ];
        byte[] f242 = Frame(242, inner);
        using var hooks = new MemoryStream();
        hooks.Write(f242);
        for (int i = 0; i < 15; i++)
        {
            int hookId = d != null && i < d.FormulaHooks.Length ? d.FormulaHooks[i] : 0;
            hooks.Write(encodeHook(hookId));
        }
        return Frame(243, hooks.ToArray());
    }

    private static byte[] BuildTime247(LegacyTimeFormat? t, Func<int, byte[]> encodeHook)
    {
        int[] w = t is { Words.Length: >= 5 } ? t.Words : [0, 1, 0, 0, 0];
        string am = t?.AmString ?? " AM";
        string pm = t?.PmString ?? " PM";
        string hm = t?.HourMinuteSeparator ?? ":";
        string ms = t?.MinuteSecondSeparator ?? ":";

        // Schema "eeeeessss" (31..33 bytes).
        byte[] inner = [
            (byte)w[0], (byte)w[1], (byte)w[2], (byte)w[3], (byte)w[4],
            .. String(am), .. String(pm), .. String(hm), .. String(ms)
        ];
        byte[] f246 = Frame(246, inner);
        using var hooks = new MemoryStream();
        hooks.Write(f246);
        for (int i = 0; i < 9; i++)
        {
            int hookId = t != null && i < t.FormulaHooks.Length ? t.FormulaHooks[i] : 0;
            hooks.Write(encodeHook(hookId));
        }
        return Frame(247, hooks.ToArray());
    }

    private static byte[] BuildDateTime245(LegacyFieldFormatDetail? d)
    {
        byte order = (byte)(d?.DateTimeOrder ?? 0);
        string sep = d?.DateTimeSeparator ?? "  ";
        byte[] f244 = Frame(244, [order, .. String(sep)]);
        return Frame(245, [.. f244, .. RepeatNoField(2)]);
    }

    private static Dictionary<int, string> AssignSectionNames(
        LegacyModel model,
        Dictionary<int, LegacyArea> areasById,
        Dictionary<int, LegacySection> sectionsById,
        int groupCount)
    {
        var result = new Dictionary<int, string>();
        foreach (var area in model.Areas)
        {
            for (int i = 0; i < area.Sections.Length; i++)
            {
                int secId = area.Sections[i];
                string name = (area.Kind, area.Header) switch
                {
                    (1, true) => $"PageHeaderSection{i + 1}",
                    (1, false) => $"PageFooterSection{i + 1}",
                    (2, true) => $"ReportHeaderSection{i + 1}",
                    (2, false) => $"ReportFooterSection{i + 1}",
                    (4, true) => $"DetailSection{i + 1}",
                    (3, true) => area.Sections.Length == 1
                        ? $"GroupHeaderSection{area.Group + 1}"
                        : $"GroupHeaderSection{area.Group + 1}_{i + 1}",
                    (3, false) => area.Sections.Length == 1
                        ? $"GroupFooterSection{groupCount - area.Group}"
                        : $"GroupFooterSection{groupCount - area.Group}_{i + 1}",
                    _ => $"Section{i + 1}"
                };
                result[secId] = name;
            }
        }
        return result;
    }

    private static Dictionary<int, string> AssignObjectNames(
        LegacyModel model,
        Dictionary<int, LegacySection> sectionsById,
        Dictionary<int, LegacyObject> objectsById,
        LegacyFieldManagerWriter fm,
        Dictionary<int, LegacyGroup> groupByIndex,
        Dictionary<int, LegacyChartPlan> charts)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<int, string>();
        foreach (int sectionId in model.SectionOrder)
        {
            var section = sectionsById[sectionId];
            foreach (int objId in section.Objects)
            {
                var obj = objectsById[objId];
                if (obj.Kind == 8 || obj.Kind == 7 && !charts[objId].Retained ||
                    obj.Kind == 1 && fm.OmittedSummaries.ContainsKey(obj.Field)) continue;
                string stem = ObjectStem(obj, fm, groupByIndex);
                int n = counts.GetValueOrDefault(stem) + 1;
                counts[stem] = n;
                names[objId] = stem + n.ToString(CultureInfo.InvariantCulture);
            }
        }
        return names;
    }

    private static string ObjectStem(
        LegacyObject obj,
        LegacyFieldManagerWriter fm,
        Dictionary<int, LegacyGroup> groupByIndex)
    {
        switch (obj.Kind)
        {
            case 2: return "Text";
            case 3: return "Line";
            case 4: return "Box";
            case 7: return "Graph";
            case 1:
            {
                var fref = fm.FieldsByLegacyId[obj.Field];
                return fref.Pool switch
                {
                    0 => StripNonAlnum(ColumnPart(fref.Name)),
                    1 => StripNonAlnum(fref.Name.TrimStart('@')),
                    2 => SummaryStem(fref, fm),
                    3 => StripNonAlnum(fref.Name),
                    4 => GroupNameStem(fref, fm, groupByIndex),
                    5 => StripNonAlnum(fref.Name.TrimStart('?')),
                    _ => "Field"
                };
            }
            default: return "Object";
        }
    }

    private static string SummaryStem(LegacyFieldManagerWriter.FieldRef summaryRef, LegacyFieldManagerWriter fm)
    {
        string prefix = StripNonAlnum(LegacyFieldManagerWriter.SummaryPrefix(summaryRef.Field.Operation));
        int targetId = summaryRef.Field.References![2];
        var target = fm.FieldsByLegacyId[targetId];
        string baseName = target.Pool == 0 ? ColumnPart(target.Name) : target.Name.TrimStart('@');
        return prefix + StripNonAlnum(baseName);
    }

    private static string GroupNameStem(
        LegacyFieldManagerWriter.FieldRef groupNameRef,
        LegacyFieldManagerWriter fm,
        Dictionary<int, LegacyGroup> groupByIndex)
    {
        var group = groupByIndex[groupNameRef.Slot];
        var target = fm.FieldsByLegacyId[group.Field];
        string baseName = target.Pool == 0 ? ColumnPart(target.Name) : target.Name.TrimStart('@');
        bool isDate = target.Field.Type is 9 or 15;
        string intervalSuffix = isDate ? CalendarStem(group.Order) : "";
        return "GroupName" + StripNonAlnum(baseName) + intervalSuffix;
    }

    private static string CalendarStem(int condition) => condition switch
    {
        0 => "daily",
        1 => "weekly",
        2 => "biweekly",
        3 => "semimonthly",
        4 => "monthly",
        5 => "quarterly",
        6 => "semiannually",
        7 => "annually",
        _ => ""
    };

    private static string ColumnPart(string qualified)
    {
        int dot = qualified.LastIndexOf('.');
        return dot >= 0 ? qualified[(dot + 1)..] : qualified;
    }

    private static string StripNonAlnum(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char ch in text)
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
        }
        return sb.Length > 0 ? sb.ToString() : "Field";
    }

    private static byte[] EncodeColorRef(uint color)
    {
        if (color == 0xffffffff) return [0xff, 0xff, 0xff, 0xff];
        byte r = (byte)(color & 0xff);
        byte g = (byte)((color >> 8) & 0xff);
        byte b = (byte)((color >> 16) & 0xff);
        return [0x00, b, g, r];
    }

    private static byte[] RepeatNoField(int count)
    {
        var bytes = new byte[count * NoField.Length];
        for (int i = 0; i < count; i++)
            NoField.CopyTo(bytes, i * NoField.Length);
        return bytes;
    }

    private static (int Day, int Seconds) CrystalClock(DateTime savedAt)
    {
        var date = DateOnly.FromDateTime(savedAt);
        int day = date.DayNumber + JulianDayOffset;
        int seconds = savedAt.Hour * 3600 + savedAt.Minute * 60 + savedAt.Second;
        return (day, seconds);
    }
}
