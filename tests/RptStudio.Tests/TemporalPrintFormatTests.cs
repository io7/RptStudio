using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

// SAP SP40 printed these synthetic reports on an en-US machine, and again with the printing
// thread's locale set to nb-NO, de-DE and en-GB (TemporalFormats.json holds its text, every space
// kept: "sp40" for en-US, "locales" for the others). Each detail line holds a Date, Time or
// DateTime database field, a Crystal formula and a Basic formula of that type, all with one
// format variant, and each of the six records prints every variant. A variant on "use system
// default" prints the locale's own date and time, and explicit month and day names follow the
// locale too. Each test pins a culture that holds the Windows regional settings SP40 printed
// with: on Windows RptStudio reads those settings itself, elsewhere it takes them from .NET's
// culture, whose data differs for some of them. An invariant culture prints en-US's formats.
public sealed class TemporalPrintFormatTests
{
    private static readonly string[] Reports = ["TemporalDates", "TemporalTimes", "TemporalStamps"];
    private static readonly string[] Locales = ["", "en-US", "nb-NO", "de-DE", "en-GB"];

    // GetLocaleInfoEx on the reference machine: short date, long date, long time, AM, PM.
    private static readonly Dictionary<string, (string ShortDate, string LongDate, string Time, string AM, string PM)> Settings = new()
    {
        ["en-US"] = ("M/d/yyyy", "dddd, MMMM d, yyyy", "h:mm:ss tt", "AM", "PM"),
        ["nb-NO"] = ("dd.MM.yyyy", "dddd d. MMMM yyyy", "HH:mm:ss", "a.m.", "p.m."),
        ["de-DE"] = ("dd.MM.yyyy", "dddd, d. MMMM yyyy", "HH:mm:ss", "", ""),
        ["en-GB"] = ("dd/MM/yyyy", "dd MMMM yyyy", "HH:mm:ss", "AM", "PM"),
    };

    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

    public static TheoryData<string, string> Cases()
    {
        var cases = new TheoryData<string, string>();
        foreach (string report in Reports)
            foreach (string locale in Locales)
                cases.Add(report, locale);
        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task DetailFieldsPrintAsSp40InThePrintingMachinesLocale(string report, string locale)
    {
        var (rows, expected, english, variants) = Fixture(report, locale);
        var input = JsonSerializer.SerializeToElement(new { rows });
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = Machine(locale);
        try
        {
            var result = await PrintedReport.RenderAsync(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, report + ".rpt")), input);
            Assert.Empty(result.Warnings);
            var printed = Fields(result.Pdf);
            Assert.Equal(expected.Length, printed.Length);
            var wrong = Mismatches(report, locale, expected, english, variants, printed.Length, i => printed[i]);
            Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // The designer's row preview composes each field as print does. Record 2's 09:41:30 has a
    // one-digit hour, which Crystal pads with a space on an en-US machine.
    [Theory]
    [MemberData(nameof(Cases))]
    public void RowPreviewShowsWhatSp40Printed(string report, string locale)
    {
        var (rows, expected, english, variants) = Fixture(report, locale);
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = Machine(locale);
        try
        {
            var layout = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, report + ".rpt"))).Layout;
            int details = layout.Sections.ToList().FindIndex(s => s.Name == "Details");
            var shown = new List<string[]>();
            for (int record = 0; record < 2; record++)
            {
                var preview = FormulaEngine.Preview(layout, rows[record].GetRawText());
                Assert.Empty(preview.Diagnostics);
                shown.AddRange(preview.Sections[details].Objects.Select(o => o.Text ?? "").Chunk(3));
            }
            var wrong = Mismatches(report, locale, expected, english, variants, shown.Count, i => shown[i]);
            Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // SP40 printed PlacedPrompts' saved Date, Time and DateTime parameters, placed on the machine's
    // formats, as below: a DateTime parameter is joined by its record's two spaces, as a database
    // field is, and a one-digit hour is padded with a space on an en-US machine.
    [Theory]
    [InlineData("", "1/2/2019", " 4:05:06AM", "2/3/2011   4:05:06AM")]
    [InlineData("nb-NO", "02.01.2019", "04:05:06", "03.02.2011  04:05:06")]
    public async Task PlacedParametersPrintAsSp40InThePrintingMachinesLocale(string locale, string date, string time, string stamp)
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PlacedPrompts.rpt"));
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = Machine(locale);
        try
        {
            var preview = ReportDocument.Open(bytes).PreviewRow("", "{}");
            Assert.Empty(preview.Diagnostics);
            var shown = preview.Sections.SelectMany(s => s.Objects).Select(o => o.Text).ToArray();
            var result = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(new { rows = new[] { new { } } }));
            Assert.Empty(result.Warnings);
            var printed = Lines(result.Pdf);
            foreach (string text in new[] { date, time, stamp })
            {
                Assert.Contains(text, shown);
                Assert.Contains(text, printed);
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
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            Assert.Equal("12:05:07AM on 3/4/2019", display.Format(stamp, new(), null));
            Assert.Equal("3/4/2019  12:05:07AM", (display with { Join = new(0, "  ") }).Format(stamp, new(), null));
            Assert.Equal("11/23/2021   9:41:30AM", (display with { Join = new(0, "  ") }).Format(new(2021, 11, 23, 9, 41, 30), new(), null));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // .NET's en-US data on Linux puts a narrow no-break space before AM. Crystal builds the time
    // from the locale's parts, with no space before AM and a one-digit hour padded with a space.
    [Fact]
    public void TheMachinesTimeIsComposedFromItsParts()
    {
        var english = (CultureInfo)CultureInfo.GetCultureInfo("en-US").Clone();
        english.DateTimeFormat.LongTimePattern = "h:mm:ss tt";
        var machine = MachineFormats.For(english);
        Assert.Equal("12:05:07AM", machine.Time(new(2019, 3, 4, 0, 5, 7)));
        Assert.Equal(" 9:41:30AM", machine.Time(new(2021, 11, 23, 9, 41, 30)));
        Assert.Equal("11:13:29PM", machine.Time(new(2021, 11, 23, 23, 13, 29)));
        Assert.Equal("3/4/2019  12:05:07AM", machine.Text(15, new(2019, 3, 4, 0, 5, 7), 0, "  "));
        Assert.Equal("09:41:30", MachineFormats.For(Machine("nb-NO")).Time(new(2021, 11, 23, 9, 41, 30)));
        Assert.Equal("Monday, March 4, 2019", MachineFormats.For(CultureInfo.InvariantCulture).LongDate(new(2019, 3, 4)));
    }

    [Theory]
    [InlineData("h:mm:ss tt", true, false, ":", false)]
    [InlineData("HH:mm:ss", false, true, ":", false)]
    [InlineData("H.mm.ss", false, false, ".", false)]
    [InlineData("tt h:mm:ss", true, false, ":", true)]
    [InlineData("HH' h 'mm' min 'ss' s '", false, true, " h ", false)]
    public void ATimePatternGivesItsClock(string pattern, bool twelve, bool leadingZero, string separator, bool designatorFirst) =>
        Assert.Equal((twelve, leadingZero, separator, designatorFirst), MachineFormats.ReadClock(pattern));

    // Windows prints a date picture's other characters as themselves, where .NET reads "/" as the
    // culture's date separator.
    [Theory]
    [InlineData("dd/MM/yyyy", "dd'/'MM'/'yyyy", "04/03/2019")]
    [InlineData("dddd, d. MMMM yyyy", "dddd', 'd'. 'MMMM' 'yyyy", "Monday, 4. March 2019")]
    [InlineData("d 'de' MMMM", "d' de 'MMMM", "4 de March")]
    [InlineData("yyyy-MM-dd", "yyyy'-'MM'-'dd", "2019-03-04")]
    public void AWindowsDatePictureKeepsItsLiterals(string picture, string pattern, string text)
    {
        Assert.Equal(pattern, MachineFormats.DatePattern(picture));
        var german = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        german.DateTimeFormat.DateSeparator = ".";
        Assert.Equal(text, new DateTime(2019, 3, 4).ToString(pattern, german));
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

    // A culture holding the Windows regional settings of the locale; an invariant culture for "".
    // Its negative sign is Windows' too: .NET's nb-NO data has U+2212, which the report engine's PDF
    // writer also puts into the file's own numbers, where a reader takes it for a broken token.
    private static CultureInfo Machine(string locale)
    {
        if (locale.Length == 0) return CultureInfo.InvariantCulture;
        var culture = (CultureInfo)CultureInfo.GetCultureInfo(locale).Clone();
        var settings = Settings[locale];
        culture.DateTimeFormat.ShortDatePattern = settings.ShortDate;
        culture.DateTimeFormat.LongDatePattern = settings.LongDate;
        culture.DateTimeFormat.LongTimePattern = settings.Time;
        culture.DateTimeFormat.AMDesignator = settings.AM;
        culture.DateTimeFormat.PMDesignator = settings.PM;
        culture.NumberFormat.NegativeSign = "-";
        return culture;
    }

    private static (JsonElement[] Rows, string[][] Expected, string[][] English, int Variants) Fixture(string report, string locale)
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TemporalFormats.json")));
        var spec = fixture.RootElement.GetProperty(report);
        var english = Lines(spec.GetProperty("sp40"));
        var expected = english;
        if (locale is not ("" or "en-US")) expected = Lines(spec.GetProperty("locales").GetProperty(locale));
        var rows = spec.GetProperty("rows").EnumerateArray().Select(row => row.Clone()).ToArray();
        return (rows, expected, english, expected.Length / rows.Length);

        static string[][] Lines(JsonElement lines) =>
            lines.EnumerateArray().Select(line => line.EnumerateArray().Select(v => v.GetString()!).ToArray()).ToArray();
    }

    // Every field printed other than SP40 printed it. Explicit month and day names are .NET's, which
    // the report engine prints them with, so D3's abbreviated month is .NET's: SP40 printed Windows'
    // de-DE "Mrz" and "Jun", nb-NO "mar" and en-GB "Sep", where .NET has "März", "Juni", "mars" and
    // "Sept" beside the day's number.
    private static List<string> Mismatches(string report, string locale, string[][] expected, string[][] english, int variants, int count,
        Func<int, string[]> printed)
    {
        var wrong = new List<string>();
        for (int i = 0; i < count; i++)
        {
            for (int c = 0; c < 3; c++)
            {
                string want = expected[i][c];
                if (report == "TemporalDates" && i % variants == 3 && locale.Length > 0)
                    want = DateTime.ParseExact(english[i][c], "yy-MMM-d", English).ToString("yy'-'MMM'-'d", CultureInfo.GetCultureInfo(locale));
                string got = printed(i)[c];
                if (want != got) wrong.Add($"line {i + 1} field {c + 1}: SP40 '{expected[i][c]}', expected '{want}', printed '{got}'");
            }
        }
        return wrong;
    }

    // Each printed line's letters in order, spaces included.
    private static string[] Lines(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        return document.GetPages().SelectMany(page => page.Letters.GroupBy(l => Math.Round(l.StartBaseLine.Y, 1))
            .Select(line => string.Concat(line.OrderBy(l => l.StartBaseLine.X).Select(l => l.Value)))).ToArray();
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
