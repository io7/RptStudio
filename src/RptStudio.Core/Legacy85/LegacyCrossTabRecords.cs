using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core.Legacy85;

// The native grid: its header (tag 185), the column levels, the row levels and
// the four cells. Each level and cell holds ordinary field and text objects.
internal static partial class LegacyRecords
{
    private static void WriteCrossTab(
        Stream output,
        LegacyCrossTabPlan plan,
        LegacyFieldManagerWriter fm,
        int sectionIndex,
        Dictionary<int, int> sectionIndexById,
        LegacyConvertMode mode,
        List<LegacyConversionNotice> notices,
        List<LegacyConversionLoss> losses)
    {
        var fields = fm.CrossTabFields ?? throw new InvalidDataException("The cross-tab fields were not declared.");
        var grid = plan.Grid;
        var p = grid.Placement;
        var settings = plan.Stored.Settings;
        int Stored(int at) => LegacyCrossTabPlan.Int(settings, at);

        byte[] definition = Frame(184, [
            .. BuildObjectHeader158(p.Width, p.Height, "CrossTab1"),
            .. UInt16(LegacyCrossTabPlan.Word(settings, 0)), .. UInt16(LegacyCrossTabPlan.Word(settings, 2)),
            .. Int32(Stored(4)), .. Int32(Stored(8)), .. Int32(Stored(12)),
            .. UInt16(Stored(16)), .. UInt16(Stored(20)),
            LegacyCrossTabPlan.GridNumber, 0,
            // Default grid options of an upgraded 8.5 cross-tab.
            0x01, .. new byte[6], .. UInt16(2), .. UInt16(2), .. UInt16(4), .. new byte[8],
            .. UInt16(720), .. Int32(0), .. UInt16(180), .. UInt16(0x7ff8)
        ]);
        // No grand total colors.
        output.Write(Frame(185, [.. definition, .. Int32(0), .. Int32(-1), .. Int32(-1),
            .. new byte[12], .. Int32(1), .. new byte[3]]));
        output.Write(Frame(190, [.. UInt16(p.Left), .. UInt16(p.Top)]));
        output.Write(BuildObjectFormat253(grid.Format));
        output.Write(BuildBorder237(grid, verticalLine: false));

        // The twenty grid lines. The first sixteen are drawn by default.
        output.Write(Frame(323, UInt16(20)));
        for (int i = 0; i < 20; i++)
            output.Write(Frame(325, [.. Int32(0), 1, .. new byte[5], (byte)(i < 16 ? 1 : 0)]));
        output.Write(Frame(324, []));

        WriteAxis(plan.Columns, 206, 204, fields.ColumnName, fields.ColumnOrder);
        WriteAxis(plan.Rows, 210, 205, fields.RowName, fields.RowOrder);

        foreach (var cell in plan.Cells)
        {
            var box = cell.Stored.Box;
            int At(int offset) => LegacyCrossTabPlan.Int(box, offset);
            output.Write(Frame(215, Frame(214, [
                .. Int32(At(0)), .. Int32(At(4)),
                .. UInt16(At(10)), .. UInt16(At(14)), .. UInt16(At(18)), .. UInt16(At(22)),
                .. UInt16(cell.Row), .. UInt16(cell.Column)
            ])));
            output.Write(Frame(219, [.. new byte[8], .. UInt16(1), .. UInt16(1), .. UInt16(1), 0]));
            Content(cell.Value, fields.Summary);
            output.Write(Frame(220, []));
            output.Write(Frame(216, []));
        }

        output.Write(Frame(382, Int32(0)));
        output.Write(Frame(383, []));
        output.Write(Frame(186, []));

        void Content(LegacyObject item, LegacyFieldManagerWriter.FieldRef? binding) =>
            WriteObject(output, item, "", sectionIndex, sectionIndexById, fm, mode, notices, losses,
                cell: true, binding: binding);

        void WriteAxis(LegacyCrossTabPlan.Axis axis, int bandTag, int levelTag,
            LegacyFieldManagerWriter.FieldRef name, LegacyFieldManagerWriter.FieldRef order)
        {
            var source = fm.FieldsByLegacyId[axis.Field];
            for (int i = 0; i < axis.Levels.Length; i++)
            {
                var level = axis.Levels[i];
                bool field = i > 0;
                int At(int offset) => LegacyCrossTabPlan.Int(level.Stored.Area, offset);
                var label = level.Label.Placement;
                byte[] area = Frame(203, [
                    .. Int32(At(0)), .. UInt16(At(4)), .. UInt16(At(8)), .. UInt16(At(12)), .. UInt16(At(16)),
                    .. Int32(label.Width), .. Int32(label.Height),
                    .. UInt16(1), .. UInt16(0), (byte)(field ? 1 : 0), 0, 1,
                    .. String(field ? source.Name : "")
                ]);
                output.Write(Frame(bandTag, [.. Frame(levelTag, area), 0, 0]));
                output.Write(Frame(223, []));
                output.Write(GridCondition(level.Stored,
                    field ? source.Encode() : NoField,
                    field ? name.Encode() : NoField,
                    field ? order.Encode() : NoField));
                output.Write(Frame(230, []));
                output.Write(Frame(224, []));
                if (level.Heading != null) Content(level.Heading, name);
                Content(level.Label, null);
                output.Write(Frame(bandTag + 1, []));
            }
        }
    }

    // A grid level uses the ordinary group condition: ascending, every value.
    // The two words after the first "Others" are those of a native grid; the
    // row and column editors require them.
    private static byte[] GridCondition(LegacyCrossTabLevel level, byte[] field, byte[] name, byte[] order) =>
        Frame(229, [
            .. field, 0, 0, 0,
            .. String(level.Others), .. UInt16(0), .. UInt16(1), .. String(level.OthersName),
            .. name, .. order,
            .. UInt16(ushort.MaxValue), .. new byte[10],
            .. NoField, .. UInt16(0), .. NoField, .. NoField,
            0, .. new byte[8], .. UInt16(0), .. UInt16(0),
            .. NoField, .. UInt16(0), .. NoField,
            .. UnrankedTrailer
        ]);
}
