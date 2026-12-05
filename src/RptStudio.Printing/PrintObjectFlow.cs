using System.Globalization;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// Crystal can split a growing field at a page boundary while keeping another field on
// the same record together. Measure the formatted values, then paginate the original
// dataset using additional detail rows for the parts of a record that may separate.
internal sealed partial class PrintObjectFlow : IDisposable
{
    internal const string GrowWhen = "RptStudioGrowWhen", KeepWhen = "RptStudioKeepWhen", NeighborKeep = "RptStudioNeighborKeep";
    private const string RdlType = "RptStudio.Printing.PrintObjectFlow";
    private readonly record struct Position(int Band, int Instance, int Row);
    private sealed record Cell(string Source, string Text, string[] Lines, double Pitch, double Padding, double Top, bool Keep, int Limit, bool Suppressed)
    {
        internal double Height => Lines.Length * Pitch + Padding;
    }
    private readonly record struct Slice(double Top, double Bottom, int Height);
    private sealed class Detail
    {
        internal Dictionary<int, Cell> Cells { get; } = [];
        internal List<Slice> Slices { get; } = [];
    }

    private sealed class Band(int id, double room, double minimum)
    {
        internal int Id { get; } = id;
        internal double Room { get; } = room;
        internal double Minimum { get; } = minimum;
        internal SortedDictionary<int, SortedSet<int>> Heights { get; } = [];
    }

    private static readonly AsyncLocal<PrintObjectFlow?> Active = new();
    private readonly PrintObjectFlow? previous;
    private readonly string prefix = "RptStudioFlow" + Guid.NewGuid().ToString("N") + "|";
    private readonly List<Band> bands = [];
    private readonly Dictionary<(string Scope, string Name), Band> byName = [];
    private readonly Dictionary<Position, Detail> details = [];

    static PrintObjectFlow() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintObjectFlow));

    internal PrintObjectFlow() { previous = Active.Value; Active.Value = this; }
    public void Dispose() => Active.Value = previous;
    internal bool NeedsMeasurement => bands.Count > 0;

    private static Detail? At(int band, int instance, int row) =>
        Active.Value?.details.GetValueOrDefault(new(band, instance, row));

    public static bool Show(int band, int instance, int row, int part, int height)
    {
        var slices = At(band, instance, row)?.Slices;
        if (part < 0) return slices == null || slices.Count == 0;
        return slices != null && part < slices.Count && slices[part].Height == height;
    }

    public static object? Whole(int band, int instance, int row, int field, object? original) =>
        At(band, instance, row)?.Cells.GetValueOrDefault(field) is { } cell ? (cell.Suppressed ? "" : cell.Text) : original;

    public static string Part(int band, int instance, int row, int field, int part)
    {
        var detail = At(band, instance, row);
        if (detail == null || part >= detail.Slices.Count || !detail.Cells.TryGetValue(field, out var cell) || cell.Suppressed) return "";
        var slice = detail.Slices[part];
        int first = FirstLine(cell, slice.Top), end = FirstLine(cell, slice.Bottom);
        return string.Join("\n", cell.Lines, first, end - first);
    }

    public static string PaddingTop(int band, int instance, int row, int field, int part)
    {
        var detail = At(band, instance, row);
        if (detail == null || part >= detail.Slices.Count || !detail.Cells.TryGetValue(field, out var cell)) return "0pt";
        double start = detail.Slices[part].Top;
        return (cell.Top + FirstLine(cell, start) * cell.Pitch - start).ToString("0.###", CultureInfo.InvariantCulture) + "pt";
    }

    private static int FirstLine(Cell cell, double top) =>
        Math.Clamp((int)Math.Ceiling(top / cell.Pitch - 0.0001), 0, cell.Lines.Length);

    internal void Measure(Pages pages, PrintLineLimits metrics)
    {
        for (int p = 0; p < pages.Count; p++)
            foreach (var text in pages[p].OfType<PageText>())
            {
                if (text.Bookmark?.StartsWith(prefix, StringComparison.Ordinal) != true) continue;
                var tag = text.Bookmark[prefix.Length..].Split('|');
                int Number(int i) => int.Parse(tag[i], CultureInfo.InvariantCulture);
                var key = new Position(Number(0), Number(2), Number(3));
                if (!details.TryGetValue(key, out var detail)) details.Add(key, detail = new());
                var lines = metrics.Lines(text);
                double pitch = Math.Max(1, text.SI.LineHeight > 0 ? text.SI.LineHeight : text.SI.FontSize * 1.2);
                double padding = text.SI.PaddingTop + text.SI.PaddingBottom;
                var rule = measuredLayout.GetValueOrDefault(text);
                bool grow = rule.Grow ?? (tag[4] == "1");
                bool keep = rule.Keep ?? (tag[5] == "1");
                double frame = rule.Grow.HasValue ? bands[key.Band].Minimum : text.H;
                int limit = grow ? int.MaxValue : Math.Max(1, (int)Math.Floor((frame - padding) / pitch + 0.1));
                if (lines.Length > limit) lines = lines[..limit];
                detail.Cells[Number(1)] = new(text.Text, grow ? text.Text : string.Join("\n", lines),
                    lines, pitch, padding, text.SI.PaddingTop, grow && keep, limit, rule.Suppressed);
            }

        measuredLayout.Clear();
        foreach (var (key, detail) in details) Plan(bands[key.Band], detail);
    }

    private static void Plan(Band band, Detail detail)
    {
        var visible = detail.Cells.Values.Where(c => !c.Suppressed).ToArray();
        var longest = visible.MaxBy(c => c.Height);
        if (longest == null || visible.All(c => c.Lines.Length <= 1)) return;
        double keep = visible.Where(c => c.Keep).Select(c => c.Height).DefaultIfEmpty().Max();
        if (keep >= longest.Height && longest.Height <= band.Room) return;

        // A kept object taller than a fresh page starts there, then continues below
        // the repeated header on the following page. A shorter kept neighbour sets
        // the first point where this record may split.
        int firstLines = keep <= 0 ? 1 : keep > band.Room
            ? Math.Max(1, (int)Math.Floor((band.Room - Math.Max(0, longest.Padding)) / longest.Pitch))
            : Math.Max(1, (int)Math.Ceiling((keep - longest.Padding) / longest.Pitch - 0.0001));
        double top = 0;
        for (int line = Math.Min(firstLines, longest.Lines.Length); line <= longest.Lines.Length; line++)
        {
            bool last = line == longest.Lines.Length;
            double end = line * longest.Pitch;
            double physicalEnd = last ? Math.Max(band.Minimum, longest.Height) : end;
            int height = (int)Math.Round((physicalEnd - top) * 1000);
            int part = detail.Slices.Count;
            if (!band.Heights.TryGetValue(part, out var sizes)) band.Heights[part] = sizes = [];
            sizes.Add(height);
            detail.Slices.Add(new(top, last ? Math.Max(end, visible.Max(c => c.Lines.Length * c.Pitch)) : end, height));
            top = end;
        }
    }
}
