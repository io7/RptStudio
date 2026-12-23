using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace RptStudio.Tests;

/// <summary>
/// Running totals print as the Crystal runtime (SP40) prints them. Each fixture is a report with
/// invented rows whose running totals the runtime printed; its <c>.sap.txt</c> holds the text
/// lines of that print, each with its page number, read from the PDF as <see cref="Lines"/> reads ours.
/// </summary>
public sealed class RunningTotalPrintTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "runningtotals");

    // A fixture's lines are compared whole, or only those that start with a label where its
    // other lines print a field the runtime typed differently: the Time and DateTime fixtures'
    // details print the formula the totals read.
    [Theory]
    // All 19 operations over each field type, printed in the report footer.
    [InlineData("RtOpsNumber-placed", "Rows16.json", null)]
    [InlineData("RtOpsInt-placed", "Rows16.json", null)]
    [InlineData("RtOpsCurrency-placed", "Rows16.json", null)]
    [InlineData("RtOpsString-placed", "Rows16.json", null)]
    [InlineData("RtOpsBoolean-placed", "Rows16.json", null)]
    [InlineData("RtOpsTime-placed", "Rows16.json", "Time ")]
    [InlineData("RtOpsDateTime-placed2", "Rows16.json", "DateTime ")]
    // A numeric operation over a Date field adds 0 for each record, and the operations that keep the
    // type print dates. The runtime printed it with the column bound as a Date (review of PR #137,
    // SP40 probe verify-testsF13-refute-sap, RtOpsDate-placed-xsd.pdf).
    [InlineData("RtOpsDate-placed", "Rows16.json", null)]
    // N and P, and the second field of a correlation, covariance and weighted average.
    [InlineData("E1C-Number", "Rows16.json", null)]
    [InlineData("E2-Number", "Rows16.json", null)]
    // Evaluate on each record, on change of field, on change of group and by a Crystal or Basic formula.
    [InlineData("RtEval-placed", "Rows16.json", null)]
    // Reset never, on change of field, on change of group and by a Crystal or Basic formula.
    [InlineData("RtReset-placed", "Rows16.json", null)]
    // A total evaluated by a formula that is never true, and a formula that reads a total.
    [InlineData("add", "Rows16.json", null)]
    // The reset totals in both group headers and footers.
    [InlineData("RtGroupBands", "Rows16.json", null)]
    // A page header and a page footer across two pages: the footer stops at the page's last record.
    [InlineData("RtPage-placed", "Rows60.json", null)]
    public async Task RunningTotalsPrintAsTheRuntimePrintsThem(string stem, string rows, string? label)
    {
        var expected = File.ReadAllLines(Path.Combine(Folder, stem + ".sap.txt"));
        var (printed, warnings) = await PrintWithWarnings(File.ReadAllBytes(Path.Combine(Folder, stem + ".rpt")), JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, rows)))!);
        // These three add up a formula of another type. It prints as the runtime prints it, with a warning for each total.
        if (stem is "RtOpsBoolean-placed" or "RtOpsTime-placed" or "RtOpsDateTime-placed2")
        {
            Assert.NotEmpty(warnings);
            Assert.All(warnings, warning => Assert.EndsWith("} gives another type than a number. This running total reads each value that is not a number as 0.", warning));
        }
        else Assert.Empty(warnings);
        if (label != null)
        {
            expected = expected.Where(line => Text(line).StartsWith(label, StringComparison.Ordinal)).ToArray();
            printed = printed.Where(line => Text(line).StartsWith(label, StringComparison.Ordinal)).ToArray();
            Assert.Equal(19, expected.Length);
        }
        Assert.Equal(expected, printed);
    }

    // SP40's percentile and median of N values 100, 200, ..., N·100: the fixture's first N rows with
    // those credit limits (review of PR #137, SP40 probe correctness/sp40/percentile).
    [Theory]
    [InlineData(2, "150.00", "100.00")]
    [InlineData(3, "200.00", "100.00")]
    [InlineData(4, "250.00", "150.00")]
    [InlineData(5, "300.00", "150.00")]
    [InlineData(6, "350.00", "150.00")]
    [InlineData(7, "400.00", "200.00")]
    [InlineData(8, "450.00", "250.00")]
    [InlineData(9, "500.00", "250.00")]
    [InlineData(10, "550.00", "250.00")]
    [InlineData(11, "600.00", "300.00")]
    [InlineData(12, "650.00", "350.00")]
    public async Task MedianAndPercentileFollowTheRuntimesRank(int count, string median, string percentile)
    {
        var rows = (JsonArray)JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "Rows16.json")))!["rows"]!.DeepClone();
        var first = new JsonArray(rows.Take(count).Select((row, i) =>
        {
            var copy = row!.DeepClone();
            copy["customer.credit_limit"] = 100 * (i + 1);
            return copy;
        }).ToArray());
        var printed = await Print(File.ReadAllBytes(Path.Combine(Folder, "E1C-Number.rpt")), new JsonObject { ["rows"] = first });
        Assert.Contains("1 Number Med " + median, printed);
        Assert.Contains("1 Number Pct25 " + percentile, printed);
    }

    // SP40's Pth percentile of the 16 credit limits of Rows16.json, and of 15 of them (review of
    // PR #137, SP40 probes sap-parity/sp40-pct and sap-parity/sp40/N15-P*).
    [Theory]
    [InlineData(16, 0, 300)]
    [InlineData(16, 1, 300)]
    [InlineData(16, 10, 400)]
    [InlineData(16, 20, 500)]
    [InlineData(16, 40, 700)]
    [InlineData(16, 50, 875)]
    [InlineData(16, 60, 1200)]
    [InlineData(16, 70, 1200)]
    [InlineData(16, 75, 1500)]
    [InlineData(16, 80, 2000)]
    [InlineData(16, 95, 4000)]
    [InlineData(16, 99, 4000)]
    [InlineData(16, 100, 4000)]
    [InlineData(15, 25, 500)]
    [InlineData(15, 40, 700)]
    [InlineData(15, 50, 800)]
    [InlineData(15, 75, 1200)]
    [InlineData(15, 90, 3250)]
    public void PercentileUsesTheRuntimesRank(int count, int p, double expected)
    {
        double[] limits = [300, 500, 500, 500, 500, 650, 750, 800, 950, 1200, 1200, 1200, 1800, 2200, 2500, 4000];
        var values = (count == 16 ? limits : limits.Where((_, i) => i != 13)).Select(v => (object)v).ToList();
        Assert.Equal(expected, RunningTotalAccumulator.Percentile(values, p));
    }

    // Numbers that arrive as JSON strings give the runtime's totals of the same numbers, as plain
    // text (review of PR #137, regression-sweep type-mismatch) and with commas between groups of
    // three digits, "1,200.00": SP40 printed Sum 19,550.00 and Average 1,221.88 for the numbers
    // (RtOpsNumber-placed.sap.txt), as main does for the text, where a975b24 left out every value
    // with a comma and printed 5,450.00 and 605.56 (review of PR #137 at a975b24, M1, verdict-repro).
    // The details print the text as it is, so only the totals are compared.
    [Theory]
    [InlineData("0.##", "1200")]
    [InlineData("#,##0.00", "1,200.00")]
    public async Task NumbersInJsonStringsGiveTheRuntimesTotals(string format, string sample)
    {
        bool IsTotal(string line) => Text(line).StartsWith("Number ", StringComparison.Ordinal);
        var expected = File.ReadAllLines(Path.Combine(Folder, "RtOpsNumber-placed.sap.txt")).Where(IsTotal).ToArray();
        Assert.Equal(19, expected.Length);
        Assert.Contains("1 Number Sum 19,550.00", expected);
        Assert.Contains("1 Number Avg 1,221.88", expected);
        var data = TextRows("customer.credit_limit", format);
        Assert.Contains(sample, data["rows"]!.AsArray().Select(row => (string?)row!["customer.credit_limit"]));
        Assert.Equal(expected, (await Print(File.ReadAllBytes(Path.Combine(Folder, "RtOpsNumber-placed.rpt")), data)).Where(IsTotal));
    }

    // One rule reads numbers held as text, whatever the machine's culture: a comma separates groups
    // of three digits before the decimal point and nothing else, so "500,00" is not 50,000 (review of
    // PR #137 at a975b24, M1).
    [Theory]
    [InlineData("1,200.00", "1200.00")]
    [InlineData("1200", "1200")]
    [InlineData("1,234,567.891", "1234567.891")]
    [InlineData(" -0.5 ", "-0.5")]
    [InlineData("+7", "7")]
    [InlineData(".5", "0.5")]
    [InlineData("1200.", "1200")]
    [InlineData("500,00", null)]
    [InlineData("1.200,00", null)]
    [InlineData("1,20", null)]
    [InlineData("12,3456", null)]
    [InlineData(",123", null)]
    [InlineData("1,,234", null)]
    [InlineData("1e3", null)]
    [InlineData("12 345", null)]
    [InlineData("\u0661\u0662", null)]
    [InlineData("", null)]
    [InlineData("-", null)]
    [InlineData("N/A", null)]
    public void NumbersHeldAsTextAreReadByOneRule(string text, string? expected)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            Assert.Equal(expected == null ? null : decimal.Parse(expected, CultureInfo.InvariantCulture), PrintRunningTotals.ReadNumber(text));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // A total over a formula reads the formula on rows that hold its numbers as text: numeric
    // text in a column the report declares numeric reaches the formula as a number.
    // RtOpsCurrency-placed totals @RtAmount = CCur({customer.credit_limit} / 10). SP40 printed Sum
    // $1,955.00 and Count 16 for the numbers (RtOpsCurrency-placed.sap.txt); main prints the same
    // sum and count for the text, and a975b24 printed blank totals and Count 0 without a warning
    // (review of PR #137 at a975b24, M2, verdict-repro F2-currency-plain-text).
    [Theory]
    [InlineData("0.00", "1200.00")]
    [InlineData("#,##0.00", "1,200.00")]
    public async Task NumbersInJsonStringsGiveTheRuntimesTotalsOverAFormula(string format, string sample)
    {
        bool IsTotal(string line) => Text(line).StartsWith("Currency ", StringComparison.Ordinal);
        var expected = File.ReadAllLines(Path.Combine(Folder, "RtOpsCurrency-placed.sap.txt")).Where(IsTotal).ToArray();
        Assert.Equal(19, expected.Length);
        Assert.Contains("1 Currency Sum $1,955.00", expected);
        Assert.Contains("1 Currency Cnt 16", expected);
        var data = TextRows("customer.credit_limit", format);
        Assert.Contains(sample, data["rows"]!.AsArray().Select(row => (string?)row!["customer.credit_limit"]));
        Assert.Equal(expected, (await Print(File.ReadAllBytes(Path.Combine(Folder, "RtOpsCurrency-placed.rpt")), data)).Where(IsTotal));
    }

    // A running total never prints a value it could not compute: a total that meets a value no
    // rule reads, or a formula that fails on it, keeps the converter's expression and warns with
    // its name (review of PR #137 at a975b24, M1, M2 and L-7). The second record's credit limit is
    // "1.200,00". Every total of RtOpsNumber-placed reads the field and every total of
    // RtOpsCurrency-placed reads @RtAmount = CCur({customer.credit_limit} / 10), which fails on the
    // text. Of RtEval-placed's totals, EvEach adds the field at each record, EvFxCr's evaluate
    // formula {customer.credit_limit} > 900 fails on the text, and EvFxBas adds the field when the
    // tier is not Gold; the totals that add only on a change of tier or currency never meet the
    // second record's value and are computed.
    [Theory]
    [InlineData("RtOpsNumber-placed", null)]
    [InlineData("RtOpsCurrency-placed", null)]
    [InlineData("RtEval-placed", "EvEach EvFxCr EvFxBas")]
    public async Task AValueNoRuleReadsMakesTheTotalsThatMeetItWarn(string stem, string? warned)
    {
        byte[] report = File.ReadAllBytes(Path.Combine(Folder, stem + ".rpt"));
        var names = warned?.Split(' ') ?? ReportDocument.Open(report).Layout.RunningTotalDefinitions.Select(t => t.Name).ToArray();
        var data = TextRows("customer.credit_limit", "#,##0.00");
        Assert.Equal("1,200.00", (string?)data["rows"]![1]!["customer.credit_limit"]);
        data["rows"]![1]!["customer.credit_limit"] = "1.200,00";
        var (_, warnings) = await PrintWithWarnings(report, data);
        Assert.Equal(names.Select(name => $"#{name}: print preview cannot compute this running total from a value it cannot read or a formula that fails."), warnings);
    }

    // Evaluate and reset formulas read numbers that the rows hold as text: RtEval-placed's EvFxCr
    // adds a record when {customer.credit_limit} > 900, and RtReset-placed's RsFxBas starts over
    // when {customer.customer_id} mod 4 = 0. At a975b24 the formulas failed on the text and counted
    // as false, without a warning (review of PR #137 at a975b24, L-7). The text prints as SP40
    // printed the numbers, so the whole print is SP40's (RtEval-placed.sap.txt, RtReset-placed.sap.txt).
    [Theory]
    [InlineData("RtEval-placed", "customer.credit_limit", "#,##0.00")]
    [InlineData("RtReset-placed", "customer.customer_id", "0")]
    public async Task ConditionFormulasReadNumbersHeldAsText(string stem, string column, string format)
    {
        var expected = File.ReadAllLines(Path.Combine(Folder, stem + ".sap.txt"));
        Assert.Equal(expected, await Print(File.ReadAllBytes(Path.Combine(Folder, stem + ".rpt")), TextRows(column, format)));
    }

    // Of string values that are equal without case, Maximum and the Nth largest show the first
    // printed spelling, as Minimum and the Nth smallest do. SP40 printed RtOpsString-placed with
    // invented names that differ only in case, in the order Alder, alder, ALDER, ..., Ivy, ivy
    // (V8-case.json): Max Ivy, Lg2 Ivy, Min Alder, Sm3 Alder (review of PR #137, SP40 probe
    // correctness/sp40/case/RtOpsString-placed__V8-case-sap.pdf).
    [Fact]
    public async Task EqualStringsShowTheirFirstPrintedSpelling()
    {
        var expected = File.ReadAllLines(Path.Combine(Folder, "RtOpsString-placed__V8-case.sap.txt"));
        Assert.Contains("1 String Max Ivy", expected);
        Assert.Equal(expected, await Print("RtOpsString-placed", "V8-case.json"));
    }

    // A numeric operation over a DateTime database field counts its records. SP40 printed the
    // committed RtOpsDate-placed.rpt with since_date bound as a DateTime field: each numeric
    // operation prints 16, the count (review of PR #137, SP40 probe verify-testsF13-refute-sap,
    // RtOpsDate-placed-datetime.lines.txt). RptStudio makes the same report with since_date declared
    // as DateTime (type 15) instead of Date (9). The details and the totals that keep the field's
    // type print the field as the report declares it, so only the counted totals are compared.
    [Fact]
    public async Task ANumericOperationOverADateTimeFieldCountsItsRecords()
    {
        string[] counted = ["Sum", "Avg", "SVar", "SStd", "Cnt", "PVar", "PStd", "DCnt", "Corr", "Cov", "WAvg", "Med", "Pct25"];
        byte[] report = Retype(File.ReadAllBytes(Path.Combine(Folder, "RtOpsDate-placed.rpt")), "since_date", 9, 15);
        Assert.Equal(15, Assert.Single(ReportDocument.Open(report).Layout.RunningTotalDefinitions.Select(t => t.SummarizedType).Distinct()));
        var printed = await Print(report, JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "Rows16.json")))!);
        Assert.Equal(counted.Select(label => $"1 Date {label} 16"),
            printed.Where(line => counted.Any(label => line == $"1 Date {label}" || line.StartsWith($"1 Date {label} ", StringComparison.Ordinal))));
    }

    // A copy of the report whose database field declaration (tag 115) stores another value type.
    private static byte[] Retype(byte[] report, string column, byte from, byte to) => NativeReportFixture.ReplaceContents(report, "", encoded =>
    {
        byte[] payload = ContentsCodec.Decode(encoded);
        var record = Assert.Single(TslvReader.ReadAll(payload), r => r.Tag == 115 && NativeDatabaseFields.StoredType(r.Data) == (column, from));
        // The record's 8-byte header, then its 114 frame and that frame's 113 frame, each with an
        // 8-byte header; the record and each frame mask their bytes with their tag. The type follows
        // the column name (Int32 length, then the name and its terminating zero). The assertion
        // below reads the type back.
        const int frames = 8 + 8 + 8;
        int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(
            payload.AsSpan(record.StreamOffset + frames, 4).ToArray().Select(b => (byte)(b ^ 115 ^ 114 ^ 113)).ToArray());
        payload[record.StreamOffset + frames + 4 + length] ^= (byte)(from ^ to);
        Assert.Equal((column, to), NativeDatabaseFields.StoredType(TslvReader.ReadAll(payload).Single(r => r.StreamOffset == record.StreamOffset).Data));
        return ContentsCodec.Encode(payload, encoded);
    });

    // Rows16.json with a numeric column held as invariant text in the given format.
    private static JsonNode TextRows(string column, string format)
    {
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "Rows16.json")))!;
        foreach (var row in data["rows"]!.AsArray())
            if (row![column] is JsonValue value)
                row[column] = ((double)value).ToString(format, CultureInfo.InvariantCulture);
        return data;
    }

    private static string Text(string line) => line[(line.IndexOf(' ') + 1)..];

    private static Task<string[]> Print(string stem, string rows) =>
        Print(File.ReadAllBytes(Path.Combine(Folder, stem + ".rpt")), JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, rows)))!);

    private static async Task<string[]> Print(byte[] report, JsonNode data)
    {
        var (lines, warnings) = await PrintWithWarnings(report, data);
        Assert.Empty(warnings);
        return lines;
    }

    // The runtime printed in en-US; the values the tests assert are that culture's text.
    private static async Task<(string[] Lines, IReadOnlyList<string> Warnings)> PrintWithWarnings(byte[] report, JsonNode data)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data));
            return (Lines(result.Pdf), result.Warnings);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    /// <summary>The text of a PDF as lines, each its page number and its words left to right.
    /// Letters whose baselines lie within two points of each other share a line, and a gap of more
    /// than a tenth of the font size between two letters separates words. Both PDFs set a word's
    /// letters edge to edge, and a space or the room between two objects is wider, so the words do
    /// not depend on the platform's fonts as PdfPig's own word heuristics do.</summary>
    internal static string[] Lines(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        var lines = new List<string>();
        foreach (var page in document.GetPages())
        {
            var letters = page.Letters.Where(l => !string.IsNullOrWhiteSpace(l.Value)).OrderByDescending(l => l.StartBaseLine.Y).ToList();
            for (int start = 0; start < letters.Count;)
            {
                int end = start + 1;
                while (end < letters.Count && letters[end - 1].StartBaseLine.Y - letters[end].StartBaseLine.Y < 2) end++;
                var line = new StringBuilder(page.Number.ToString(CultureInfo.InvariantCulture));
                Letter? previous = null;
                foreach (var letter in letters[start..end].OrderBy(l => l.StartBaseLine.X))
                {
                    if (previous == null || letter.StartBaseLine.X - previous.EndBaseLine.X > letter.PointSize / 10) line.Append(' ');
                    line.Append(letter.Value);
                    previous = letter;
                }
                lines.Add(line.ToString());
                start = end;
            }
        }
        return lines.ToArray();
    }
}
