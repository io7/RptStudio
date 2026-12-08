using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

// SAP SP40 printed these synthetic reports on an en-US machine (TemporalFormats.json holds its
// text, every space kept). Each detail line holds a Date, Time or DateTime database field, a
// Crystal formula and a Basic formula of that type, all with one format variant, and each of the
// six records prints every variant. A variant on the machine's formats prints the printing
// machine's own date and time parts, so those lines are checked for SP40's shape in the test
// machine's formats; every other line must print exactly what SP40 printed.
public sealed class TemporalPrintFormatTests
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

    [Theory]
    [InlineData("TemporalDates", 10, new[] { 0, 6 })]
    [InlineData("TemporalTimes", 8, new[] { 0, 6 })]
    [InlineData("TemporalStamps", 9, new[] { 0, 7 })]
    public async Task DetailFieldsPrintTheirStoredFormatsAsSp40(string report, int variants, int[] machineFormats)
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TemporalFormats.json")));
        var spec = fixture.RootElement.GetProperty(report);
        var expected = spec.GetProperty("sp40").EnumerateArray()
            .Select(line => line.EnumerateArray().Select(v => v.GetString()!).ToArray()).ToArray();
        var input = JsonSerializer.SerializeToElement(new { rows = spec.GetProperty("rows") });
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            var result = await PrintedReport.RenderAsync(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, report + ".rpt")), input);
            Assert.Empty(result.Warnings);
            var printed = Fields(result.Pdf);
            Assert.Equal(expected.Length, printed.Length);
            for (int i = 0; i < expected.Length; i++)
                for (int c = 0; c < 3; c++)
                {
                    string want = machineFormats.Contains(i % variants) ? OnThisMachine(report, i % variants, expected[i][c]) : expected[i][c];
                    Assert.True(want == printed[i][c], $"{report} line {i + 1} field {c + 1}: SP40 '{expected[i][c]}', expected '{want}', printed '{printed[i][c]}'");
                }
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void TheDateTimeRecordJoinsTheMachineFormatsToo()
    {
        // TemporalStamps' variants S7 and S0: the machine's formats, joined as the record says.
        var stamp = new DateTime(2019, 3, 4, 0, 5, 7);
        var display = new TemporalDisplay(15, true, null, null, new(1, " on "), []);
        Assert.Equal("12:05:07AM on 3/4/2019", display.Format(stamp, new(), null));
        Assert.Equal("3/4/2019  12:05:07AM", (display with { Join = new(0, "  ") }).Format(stamp, new(), null));
        Assert.Equal("11/23/2021   9:41:30AM", (display with { Join = new(0, "  ") }).Format(new(2021, 11, 23, 9, 41, 30), new(), null));
    }

    [Theory]
    [InlineData("TemporalDates")]
    [InlineData("TemporalTimes")]
    public void DataSetReportsKeepTheirColumnTypes(string report)
    {
        // TemporalTimes was saved on an ADO.NET DataSet, TemporalDates through ODBC.
        var parsed = RptParser.Parse(new MemoryStream(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, report + ".rpt")))).Report!;
        var columns = parsed.DataSources.SelectMany(s => s.Tables).SelectMany(t => t.Columns).ToDictionary(c => c.Name, c => c.DataType);
        Assert.Equal("DateTime", columns["since_date"]);
        Assert.Equal("Int32", columns["customer_id"]);
        Assert.Equal("String", columns["name"]);
    }

    // On the machine's formats SP40 printed the en-US short date, and the time as Crystal composes
    // the en-US time settings. The shape stays: a Time prints its time alone, a DateTime its date
    // and time in its record's order with its record's separator.
    private static string OnThisMachine(string report, int variant, string sp40)
    {
        var machine = CultureInfo.CurrentCulture.DateTimeFormat;
        string Date(string text) => DateTime.ParseExact(text, "M/d/yyyy", English).ToString(machine.ShortDatePattern, CultureInfo.CurrentCulture);
        string Time(string text) => DateTime.ParseExact(text.TrimStart(), "h:mm:sstt", English).ToString(machine.LongTimePattern, CultureInfo.CurrentCulture);
        if (report == "TemporalDates") return Date(sp40);
        if (report == "TemporalTimes") return Time(sp40);
        if (variant == 0)
        {
            var parts = sp40.Split("  ", 2);
            return Date(parts[0]) + "  " + Time(parts[1]);
        }
        var swapped = sp40.Split(" on ", 2);
        return Time(swapped[0]) + " on " + Date(swapped[1]);
    }

    // The three fields of a line start 3,500 twips apart from the 720-twip margin. A field's text
    // is its letters in order, spaces included.
    private static string[][] Fields(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        var lines = new List<string[]>();
        foreach (var page in document.GetPages())
            foreach (var line in page.Letters.GroupBy(l => Math.Round(l.StartBaseLine.Y, 1)).OrderByDescending(g => g.Key))
            {
                var fields = new string[3];
                foreach (var column in line.GroupBy(l => (int)((l.StartBaseLine.X - 36) / 175 + 0.05)))
                    if (column.Key is >= 0 and < 3)
                        fields[column.Key] = string.Concat(column.OrderBy(l => l.StartBaseLine.X).Select(l => l.Value));
                if (fields.Any(f => f?.Any(char.IsDigit) == true))
                    lines.Add(fields.Select(f => f ?? "").ToArray());
            }
        return [.. lines];
    }
}
