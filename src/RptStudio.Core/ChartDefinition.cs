using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

public sealed record ChartDefinition(int StyleCode, int Subtype, string Family, string Title,
    string Subtitle, string CategoryAxis, string ValueAxis)
{
    private static readonly string[] Families = ["Bar", "Line", "Area", "Pie", "Doughnut",
        "3D riser", "3D surface", "Scatter", "Radar", "Bubble", "Stock", "Numeric axis",
        "Gauge", "Gantt", "Funnel", "Histogram"];

    internal static ChartDefinition? Read(byte[] payload, TslvRecord record, string id, out TextRecord? title)
    {
        title = null;
        int at = 0;
        int style = record.ReadOrdinal(ref at), subtype = record.ReadOrdinal(ref at);
        if (style < 0 || subtype < 0) return null;
        int titleAt = at;
        var strings = new string[8];
        for (int i = 0; i < strings.Length; i++)
        {
            if (record.Data.Length - at < 4) return null;
            int length = record.ReadInt32BE(at);
            if (length < 0 || length > record.Data.Length - at - 4) return null;
            strings[i] = record.ReadMutf8String(at, out _) ?? "";
            at += length + 4;
        }
        title = TextRecord.AtString(payload, record, titleAt, id);
        return new(style, subtype, style < Families.Length ? Families[style] : $"Chart style {style}",
            strings[0], strings[1], strings[5], strings[6]);
    }

}
