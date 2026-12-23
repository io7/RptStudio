using System.Text.Json;
using RptStudio.Core;
using RptStudio.Core.Legacy85;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace RptStudio.Tests.Legacy85;

// Where the objects of an upgraded copy print. The expected places are points from the
// top left corner, read from archived SP40 prints of the same four designs after its own
// upgrade: three invented rows per table, with the record selection cleared.
public sealed class UpgradedPlacementTests
{
    // One chart pixel of 1/96 inch, the finest place SP40 gives a chart on the screen.
    private const double ChartPixel = 0.75;

    // Plot and Key are left, top, right and bottom. Columns holds left, right and top of the
    // first and the last column. Each text is given by its first letter and its baseline.
    public sealed record Chart(double[] Plot, double GridlineTop, double[] Columns, double[] Key,
        (string Text, double X, double Baseline)[] Texts, double Rule, double Axis);

    private static readonly Dictionary<string, Chart> Charts = new()
    {
        ["GR01"] = new([61.46, 103.47, 701.39, 382.31], 242.95, [81.67, 254.48, 295.14, 508.37, 681.06, 120.90],
            [712.15, 212.26, 810.70, 273.52],
            [("Faturamento", 324.20, 87.94), ("3.2", 38.98, 107.29), ("0", 47.95, 386.14), ("1/1/2026", 144.34, 400.82),
                ("1/3/2026", 570.89, 400.82), ("1/1/2026", 743.10, 232.20), ("1/3/2026", 743.10, 261.70)], 0.60, 1.19),
        ["GR02"] = new([52.49, 112.97, 711.56, 398.98], 255.91, [115.04, 648.89, 112.97, 115.04, 648.89, 112.97],
            [722.32, 239.67, 810.70, 272.16],
            [("Faturamento", 316.31, 97.44), ("6", 38.98, 116.79), ("0", 38.98, 402.80), ("1/2026", 363.40, 417.49),
                ("1/2026", 753.27, 260.09)], 0.60, 1.19),
        ["GR03"] = new([52.93, 96.36, 723.11, 305.94], 201.21, [74.10, 255.04, 240.50, 520.89, 701.83, 109.50],
            [732.44, 177.21, 798.10, 225.10],
            [("Faturamento", 317.46, 85.14), ("3.2", 34.99, 99.11), ("0", 41.33, 308.57), ("S1", 159.36, 321.11),
                ("S3", 606.13, 321.11), ("S1", 756.45, 193.69), ("S3", 756.45, 214.47)], 0.36, 0.84)
    };

    [Theory, Culture("en-US")]
    [InlineData("GR01")]
    [InlineData("GR02")]
    [InlineData("GR03")]
    public async Task AnUpgradedChartPrintsWhereCrystalPrintsIt(string id)
    {
        var expected = Charts[id];
        using var pdf = PdfDocument.Open(await Print(id));
        var page = pdf.GetPage(1);
        var lines = Lines(page);
        var ((left, top, right, bottom), key) = ((expected.Plot[0], expected.Plot[1], expected.Plot[2], expected.Plot[3]), expected.Key);

        void Line(double x1, double y1, double x2, double y2, double pen) => Assert.True(lines.Any(l =>
            Near(l.Left, x1) && Near(l.Top, y1) && Near(l.Right, x2) && Near(l.Bottom, y2) && Math.Abs(l.Pen - pen) < 0.02),
            $"No {pen} pt line from {x1}, {y1} to {x2}, {y2}. Lines: " + string.Join("; ", lines.Take(40)));
        Line(left, top, right, top, expected.Rule);
        Line(left, expected.GridlineTop, right, expected.GridlineTop, expected.Rule);
        Line(right, top, right, bottom, expected.Rule);
        Line(left, top, left, bottom, expected.Axis);
        Line(left, bottom, right, bottom, expected.Axis);
        // The key's outline is one pixel of Crystal's 600 dpi drawing.
        Line(key[0], key[1], key[2], key[1], 0.12);
        Line(key[0], key[3], key[2], key[3], 0.12);
        Line(key[0], key[1], key[0], key[3], 0.12);
        Line(key[2], key[1], key[2], key[3], 0.12);

        var columns = page.Paths.Where(p => p.IsFilled).Select(p => Box(page, p)).Where(b => b.Right - b.Left is > 100 and < 600)
            .Where(b => Near(b.Bottom, bottom)).OrderBy(b => b.Left).ToArray();
        foreach (var (column, at) in new[] { (columns[0], 0), (columns[^1], 3) })
            Assert.All(new[] { (column.Left, expected.Columns[at]), (column.Right, expected.Columns[at + 1]), (column.Top, expected.Columns[at + 2]) },
                edge => Assert.Equal(edge.Item2, edge.Item1, 0.5));
        Texts(page, expected.Texts, 0.5);

        static bool Near(double a, double b) => Math.Abs(a - b) < 0.5;
    }

    [Fact, Culture("en-US")]
    public async Task AnUpgradedCrossTabPrintsWhereCrystalPrintsIt()
    {
        using var pdf = PdfDocument.Open(await Print("NF04"));
        var page = pdf.GetPage(1);
        var lines = Lines(page).Where(l => l.Top > 70 && l.Bottom < 200).ToArray();
        // Crystal stores 21.15 pt for the row of totals and 21.8 for the others. The engine's
        // grid has one height for both, so the last rule is 0.65 pt low.
        foreach (double y in new[] { 77.30, 98.60, 120.40, 142.20, 164.00, 185.15 })
            Assert.Contains(lines, l => l.Bottom - l.Top < 0.1 && Math.Abs(l.Top - y) < ChartPixel);
        foreach (double x in new[] { 24.80, 95.00, 161.00, 227.00, 293.00, 367.50 })
            Assert.Contains(lines, l => l.Right - l.Left < 0.1 && Math.Abs(l.Left - x) < 0.1);
        Texts(page, [("S1", 123.35, 91.30), ("S3", 255.35, 91.30), ("Total", 321.55, 90.60), ("1/1/2026", 44.25, 112.60),
            ("$1,00", 135.75, 112.60), ("$1,00", 342.70, 112.75), ("1/3/2026", 44.25, 156.20), ("$3,00", 267.75, 156.20),
            ("Total", 51.20, 177.30), ("$1,00", 136.20, 178.15), ("$6,00", 342.70, 178.15)], 0.5);
    }

    private static void Texts(Page page, IEnumerable<(string Text, double X, double Baseline)> texts, double tolerance)
    {
        var words = page.GetWords().Select(w => (w.Text, w.Letters[0].StartBaseLine.X, Y: page.Height - w.Letters[0].StartBaseLine.Y)).ToArray();
        foreach (var (text, x, baseline) in texts)
            Assert.True(words.Any(w => w.Text == text && Math.Abs(w.X - x) < tolerance && Math.Abs(w.Y - baseline) < tolerance),
                $"'{text}' is not at {x}, {baseline}: " + string.Join("; ", words.Where(w => w.Text == text)));
    }

    private static (double Left, double Top, double Right, double Bottom) Box(Page page, UglyToad.PdfPig.Graphics.PdfPath path)
    {
        var box = path.GetBoundingRectangle()!.Value;
        return (box.Left, page.Height - box.Top, box.Right, page.Height - box.Bottom);
    }

    private static (double Left, double Top, double Right, double Bottom, double Pen)[] Lines(Page page) => page.Paths
        .Where(p => p.IsStroked && p.GetBoundingRectangle() != null).Select(p => (Box: Box(page, p), p.LineWidth))
        .Select(p => (p.Box.Left, p.Box.Top, p.Box.Right, p.Box.Bottom, (double)p.LineWidth)).ToArray();

    // Upgrades one of the pinned 8.5 designs, clears its record selection and prints it with
    // three rows in every table. The rows are joined by the numbers and texts they share.
    private static async Task<byte[]> Print(string id)
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "legacy85", id + ".rpt"));
        var copy = ReportDocument.Open(LegacyConverter.Convert(original, LegacyConvertMode.Upgrade).Bytes);
        var selection = copy.Layout.Scripts.Single(s => s.Kind == "Record selection");
        var bytes = copy.SetScript(new ScriptChange("", selection.Name, "Crystal", "Boolean", "")
            { Ordinal = selection.Ordinal, Kind = selection.Kind });
        // The design names its columns by type: D for dates, C and L for texts, others for numbers.
        static object Value(string column, int row) => column[..2] switch
        {
            "D_" => $"2026-01-0{row}",
            "C_" or "L_" => "S" + row,
            _ => row
        };
        var tables = copy.Layout.DatabaseFields.Select(f => f.Split('.', 2)).GroupBy(f => f[0], f => f[1]).ToDictionary(t => t.Key,
            t => Enumerable.Range(1, 3).Select(row => t.ToDictionary(column => column, column => Value(column, row))).ToArray());
        var parameters = copy.Layout.Parameters.ToDictionary(p => p.Name, p => p.DataType == "String" ? (object)"A" : 1);
        var print = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(
            new { tables, parameters, reportDate = "2026-12-07", reportTime = "20:10:00" }));
        Assert.Empty(print.Warnings);
        return print.Pdf;
    }
}
