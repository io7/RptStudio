using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser.Chunks;

namespace Majorsilence.Crystal.Parser;

public sealed partial class RptParser
{
    // The section reader skips lines with no local extent. Read the original pen
    // for a line whose placement and later endpoint have been checked by Core.
    public static LineObject? ReadSpanningLine(IReadOnlyList<TslvRecord> records, int start, ObjectBounds bounds)
    {
        var wrapper = records[start];
        if (wrapper.Tag != TagLineObjectStart || ExtractShapeExtends(wrapper)) return null;
        var drawing = wrapper.ParseChildren().FirstOrDefault(r => r.Tag == 169);
        if (drawing == null) return null;
        var line = new LineObject { Name = ExtractObjectName(drawing), Bounds = bounds };
        for (int i = start + 1; i < records.Count; i++)
        {
            var record = records[i];
            if (record.Tag == TagLineObjectStart + 1) return line;
            if (TslvRecord.IsSectionEnd(record.Tag) || record.Tag is TagLineObjectStart or TagBoxObjectStart) break;
            if (record.Tag == TagObjectProps && (IsSuppressedObject(record) ||
                ExtractFormulaHookEntries(record, TagObjectPropsInner).ContainsKey(0))) return null;
            if (record.Tag == TagObjectBorder && ExtractBorders(record) is { } pen)
                line.Format = new ObjectFormat { BorderLeft = pen.L, BorderTop = pen.T,
                    BorderColor = pen.Color, BorderWidthTwips = pen.WidthTwips };
        }
        return null;
    }
}
