using System.Xml;
using Majorsilence.Crystal.Converter;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core.Legacy85;

// What the converter does with one 8.5 chart: retain it, or omit it for the stated reason.
internal sealed record LegacyChartPlan(string? Problem, LegacyChart? Chart = null, byte[]? Series = null)
{
    internal bool Retained => Problem == null;
    internal string StreamName => $"CHART {Chart!.Definition.Template}l";
}

// Decides which 8.5 charts can stay editable and writes their Schema-7 records.
// Supported: a vertical bar chart in the report header or footer that plots one
// summary of the outermost report group. The group supplies the categories and
// their date interval.
internal static class LegacyChartWriter
{
    private const string Face = "Arial";

    // Options of a chart over a report group that plots one summary.
    private static ReadOnlySpan<byte> GroupChartOptions =>
        [0, 0, 0, 0, 0xff, 0xff, 0xf4, 0x01, 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    // Sum, average, variance, standard deviation, maximum, minimum, count and distinct count.
    private static readonly int[] Operations = [0, 1, 2, 3, 4, 5, 6, 9];

    internal static Dictionary<int, LegacyChartPlan> Plan(
        LegacyModel model,
        LegacyFieldManagerWriter fm,
        IReadOnlyDictionary<int, byte[]> templates)
    {
        var sections = model.Sections.ToDictionary(s => s.Id);
        // The print reader drops the table qualifier from chart bindings.
        // Compare the dataset names of the columns kept in this copy.
        var ambiguous = fm.FieldsByLegacyId.Values.Where(f => f.Pool == 0)
            .GroupBy(f => RdlConverter.SubreportRdlName("", f.Name[(f.Name.IndexOf('.') + 1)..]),
                StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
            .SelectMany(g => g.Select(f => f.LegacyId)).ToHashSet();
        int nextTemplate = 1;
        return model.Objects.Where(o => o.Kind == 7).ToDictionary(o => o.Id, PlanOne);

        LegacyChartPlan PlanOne(LegacyObject obj)
        {
            if ((uint)obj.Placement.Left > short.MaxValue || (uint)obj.Placement.Top > short.MaxValue)
                return new("The chart position is outside the native editor's range of 0 to 32,767 twips.");
            var chart = obj.Chart;
            if (chart == null) return new("The chart definition could not be read.");
            var definition = chart.Definition;
            if (!definition.Options.AsSpan().SequenceEqual(GroupChartOptions) || chart.Size.Length != 2 ||
                chart.Thumbnail.Any(n => n is < 0 or > ushort.MaxValue))
                return new("It uses chart data options that are not supported.");
            if (sections[obj.Placement.Section].Kind != 2)
                return new("Only charts in the report header or report footer are supported.");
            if (!model.Fields.TryGetValue(definition.Summary, out var summary) ||
                summary.References is not [var pair, 0, var target] ||
                !model.Groups.TryGetValue(pair, out var group) || group.Index != 0)
                return new("Only a chart of the outermost report group's summary is supported.");
            if (!Operations.Contains(summary.Operation))
                return new("Its summary operation is not supported in a chart.");
            if (!IsSource(group.Field) || !IsSource(target) ||
                !fm.FieldsByLegacyId.TryGetValue(definition.Summary, out var series))
                return new("Its category or value field is not a database field or formula.");
            if (ambiguous.Contains(group.Field) || ambiguous.Contains(target))
                return new("The chart's category or value field matches columns in more than one table.");
            // The print reader scans tag 287 for a printable ASCII summary reference.
            // Captions are stored separately and can still contain accented letters.
            if (series.Name.Any(c => c is < ' ' or > '~'))
                return new("The print engine cannot read the characters in the chart series name.");
            if (!IsText(definition.Title) || !chart.Captions.All(IsText))
                return new("Its captions contain unsupported characters.");
            if (!templates.TryGetValue(definition.Template, out var template) ||
                !LegacyChartTemplate.IsVerticalBar(template))
                return new("Only vertical bar charts are supported.");
            // The print reader pairs charts and drawing streams by position. Even
            // charts that shared a template need one stream each in the new file.
            var copy = chart with { Definition = definition with { Template = nextTemplate++ } };
            return new(null, copy, series.Encode());
        }

        bool IsSource(int id) => fm.FieldsByLegacyId.TryGetValue(id, out var field) && field.Pool is 0 or 1;

        static bool IsText(string text)
        {
            if (text.Length > ReportDocument.MaxLabelLength || text.Any(char.IsControl)) return false;
            try { XmlConvert.VerifyXmlChars(text); return true; }
            catch (XmlException) { return false; }
        }
    }

    // The records from the chart's wrapper (180) to its end (181). The object's
    // placement, format and border records are the same as every other object's.
    internal static void Write(Stream output, LegacyChartPlan plan, byte[] header158, byte[] pos190,
        byte[] format253, byte[] border237)
    {
        var chart = plan.Chart!;
        byte[] drawing = Frame(174, [.. header158, .. Int32(0)]);
        output.Write(Frame(180, [.. Frame(179, drawing), .. UInt16(chart.Thumbnail[0]), .. UInt16(chart.Thumbnail[1])]));
        output.Write(pos190);
        output.Write(format253);
        output.Write(border237);
        // Width and height in thousandths of an inch.
        output.Write(Frame(9, [.. new byte[8], .. Int32(chart.Size[0]), .. Int32(chart.Size[1]), .. new byte[16]]));
        output.Write(Frame(296, []));
        // Byte 2 = 1 charts a report group and byte 3 is its index. Byte 4 is a sequence number.
        output.Write(Frame(284, [0, 0, 1, 0, 1]));
        // One plotted value: the group's summary field.
        output.Write(Frame(287, [.. Int32(0), .. UInt16(1), .. plan.Series!, .. Int32(1)]));
        output.Write(Frame(288, []));
        output.Write(Frame(285, []));
        output.Write(Frame(289, Definition(chart)));
        output.Write(Frame(297, []));
        output.Write(Frame(181, []));
    }

    // Tag 289: style, subtype, eight captions, their faces and the drawing options.
    private static byte[] Definition(LegacyChart chart)
    {
        using var data = new MemoryStream();
        void Bytes(params byte[] values) => data.Write(values);
        void Text(string value) => data.Write(String(value));

        // Style 50 uses the drawing template. Subtype 1000 is a two-byte ordinal.
        Bytes(50);
        data.Write(UInt16(0x8000 | 1000));
        Text(chart.Definition.Title);
        foreach (string caption in chart.Captions) Text(caption);
        for (int i = 0; i < 8; i++) Text(Face);
        Bytes(0, 1, 0);       // show the legend, at the right
        data.Write(UInt16(1)); // vertical bars
        Bytes(3, 2, 1);       // bar size, marker size and shape
        Bytes(0, 0, 2, 0);    // major gridlines on the value axis only
        data.Write(new byte[48]); // three axis ranges, unused while automatic
        Bytes(0, 0, 0, 1, 1, 1, 0, 0, 0); // number formats, automatic ranges and divisions
        for (int i = 0; i < 3; i++) data.Write(Int32(1)); // division counts
        Bytes(0, 0, 0);       // series colours, data labels and viewing angle
        data.Write(Int32(chart.Definition.Template));
        data.Write(new byte[22]);
        Text(Face);
        Text(Face);
        for (int i = 0; i < 10; i++) data.Write(UInt16(0x0110)); // text sizing flags of a new chart
        data.Write(UInt16(0x0010));
        data.Write(UInt16(0x0051));
        data.Write(UInt16(750));

        // Weight and italic of each text style. The category title's entry is one byte longer.
        var weights = new byte[108];
        foreach (var (at, weight, italic) in new[]
        {
            (0, 700, 0), (5, 400, 0), (10, 700, 1),  // title, subtitle, footnote
            (15, 700, 0), (21, 700, 0), (26, 700, 0), // category, value and series titles
            (31, 400, 0), (36, 400, 0), (41, 400, 0)  // legend, category and value labels
        })
        {
            weights[at] = (byte)(weight >> 8);
            weights[at + 1] = (byte)weight;
            weights[at + (at == 15 ? 3 : 2)] = (byte)italic;
        }
        weights[65] = weights[66] = weights[67] = weights[107] = 1;
        data.Write(weights);
        return data.ToArray();
    }
}
