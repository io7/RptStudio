using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Core.NativeControlWriter;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class GroupPercentageTests
{
    // Region and city are the two group levels. The footers print in this order: Alpha, Beta, North, Delta, Gamma,
    // South, then the report. Every expected value is worked out from these rows with exact fractions:
    //   North 17 (Alpha 12, Beta 5), South 10 (Delta nothing, Gamma 10), report 27.
    private static readonly (string Region, string City, decimal? Amount, decimal? Weight, string? Item)[] Sales =
    [
        ("North", "Alpha", 2, 1, "pear"), ("North", "Alpha", 2, 2, "apple"), ("North", "Alpha", 8, 5, "fig"), ("North", "Alpha", null, 4, null),
        ("North", "Beta", 5, 3, "kiwi"),
        ("South", "Delta", null, 2, null),
        ("South", "Gamma", 10, 4, "plum"), ("South", "Gamma", null, 1, "lime")
    ];
    private const int AmountSlot = 2, WeightSlot = 3, ItemSlot = 4;
    private const string Share = "Percentage of Sum of sales.amount";

    private static byte[] TwoLevels()
    {
        byte[] bytes = ReportDocument.CreateFromTable("sales", [new("region", TableColumnType.Text), new("city", TableColumnType.Text),
            new("amount", TableColumnType.Number), new("weight", TableColumnType.Number), new("item", TableColumnType.Text)]);
        bytes = ReportDocument.Open(bytes).InsertGroup(new("", "sales.region", "Ascending"));
        return ReportDocument.Open(bytes).InsertGroup(new("", "sales.city", "Ascending"));
    }

    private static Dictionary<string, object?>[] Rows(IEnumerable<(string Region, string City, decimal? Amount, decimal? Weight, string? Item)> sales) =>
        sales.Select(s => new Dictionary<string, object?>
        {
            ["sales.region"] = s.Region, ["sales.city"] = s.City, ["sales.amount"] = s.Amount, ["sales.weight"] = s.Weight, ["sales.item"] = s.Item
        }).ToArray();

    private static byte[] Add(byte[] bytes, NewGroupSummary summary) => ReportDocument.Open(bytes).InsertGroupSummary(summary);

    // A summary as Crystal would store it, for those that RptStudio reads but does not write.
    internal static byte[] Stored(byte[] bytes, int level, bool whole, string caption, byte operation, string field = "sales.amount",
        int? shareOf = null, (string Name, int Slot)? second = null, NativeDatabaseFields.StorageType? result = null,
        NativeSummaryDefinition.Reference? summarized = null, int? owner = null, int parameter = 0, bool hierarchical = false)
    {
        bytes = Add(bytes, new(":g" + level, field, "DistinctCount", WholeReport: whole));
        return ReplaceContents(bytes, "", envelope =>
        {
            byte[] payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            var stored = records.Last(r => r.Tag == 127);
            Assert.True(NativeDatabaseFields.Nested(stored.Data, 126, out var body));
            var definition = NativeSummaryDefinition.Read(body)! with { Operation = operation, ShareOf = shareOf, Parameter = parameter };
            if (second is var (name, slot)) definition = definition with { Secondary = new(name, 0, slot) };
            if (summarized != null) definition = definition with { Summarized = summarized };
            byte[] tail = owner is int number ? [0, 1, ..UInt16(number)] : stored.Data[^4..];
            byte[] encoded = definition.Encode(result ?? new(6, 8, 8));
            if (hierarchical) encoded[^2] = 1;
            byte[] summary = Frame(127, [..encoded, ..tail]);
            var placed = records.Single(r => r.Tag == 159 && Caption(r) == "DistinctCount of " + field);
            int at = 8 + placed.ParseChildren()[0].Data.Length;
            placed.ReadMutf8String(at, out int size);
            byte[] control = Frame(159, [..placed.Data.AsSpan(0, at), ..String(caption), ..placed.Data.AsSpan(at + size)]);
            int next = stored.StreamOffset + 8 + stored.Data.Length;
            return ContentsCodec.Encode([..payload.AsSpan(0, stored.StreamOffset), ..summary, ..payload.AsSpan(next, placed.StreamOffset - next),
                ..control, ..payload.AsSpan(placed.StreamOffset + 8 + placed.Data.Length)], envelope);
        });
    }

    private static string? Caption(TslvRecord placed) => placed.ReadMutf8String(8 + placed.ParseChildren()[0].Data.Length, out _);

    // Each footer gets the calculation and, below it, the record count, which shows where a blank result belongs.
    private static byte[] InEveryFooter(Func<byte[], int, bool, byte[]> add)
    {
        byte[] bytes = TwoLevels();
        foreach (var (level, whole) in new[] { (1, false), (0, false), (0, true) })
            bytes = Add(add(bytes, level, whole), new(":g" + level, "sales.city", "Count", WholeReport: whole));
        return bytes;
    }

    private static string[] WithCounts(params string?[] values)
    {
        string[] counts = ["4", "1", "5", "1", "2", "3", "8"];
        return values.SelectMany((value, i) => value == null ? new[] { counts[i] } : [value, counts[i]]).ToArray();
    }

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    private static string[] Numbers(string text) => Lines(text).Where(line => char.IsAsciiDigit(line[0])).ToArray();

    private static async Task<PrintedReport> Print(byte[] report, object rows) =>
        await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(rows));

    private static (byte Operation, int? ShareOf, int Group)[] Definitions(byte[] report, string scope = "") =>
        TslvReader.ReadAll(ContentsCodec.Decode(StreamBytes(report, scope))).Where(r => r.Tag == 127).Select(r =>
        {
            Assert.True(NativeDatabaseFields.Nested(r.Data, 126, out var body));
            var definition = NativeSummaryDefinition.Read(body)!;
            return (definition.Operation, definition.ShareOf, r.Data[^1] | r.Data[^2] << 8);
        }).ToArray();

    [Fact, InvariantCulture]
    public async Task APercentageDividesByTheTotalThatItsSettingNames()
    {
        byte[] saved = Add(TwoLevels(), new(":g1", "sales.amount", "Sum", PercentageOf: NewGroupSummary.Report));
        saved = Add(saved, new(":g1", "sales.amount", "Sum", PercentageOf: ":g0"));
        saved = Add(saved, new(":g0", "sales.amount", "Sum", PercentageOf: NewGroupSummary.Report));

        var print = await Print(saved, Rows(Sales));
        Assert.Empty(print.Warnings);
        // City of the report, city of its region; and for each region its share of the report.
        Assert.Equal(["44.44%", "70.59%", "18.52%", "29.41%", "62.96%", "0.00%", "0.00%", "37.04%", "100.00%", "37.04%"],
            Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));

        // The description names the denominator, which the stored caption leaves out.
        Assert.Equal([Share + " · Share of the report total", Share + " · Share of the total for each sales.region", Share + " · Share of the report total"],
            ReportDocument.Open(saved).Layout.Sections.SelectMany(s => s.Objects).Where(o => o.Binding == Share)
                .OrderBy(o => o.Name, StringComparer.Ordinal).Select(o => o.Detail));
    }

    [Fact]
    public void APercentageIsStoredAsInTheReportsThatCrystalSaved()
    {
        // The plain total comes first, then the percentage with its flag and the number of the group it divides by.
        byte[] saved = Add(TwoLevels(), new(":g1", "sales.amount", "Sum", PercentageOf: ":g0"));
        Assert.Equal([((byte)0, null, 1), ((byte)0, 1, 2)], Definitions(saved));
        // The report total already has a definition, so only the percentage is added.
        saved = Add(Add(TwoLevels(), new(":g0", "sales.amount", "Sum", WholeReport: true)), new(":g0", "sales.amount", "Sum", PercentageOf: "Report"));
        Assert.Equal([((byte)0, null, 0), ((byte)0, 0, 1)], Definitions(saved));
        byte[] again = Add(saved, new(":g0", "sales.amount", "Sum", PercentageOf: "Report"));
        Assert.Equal(Definitions(saved), Definitions(again));

        // pct_base_innergroup.rpt (rpt-rs 3f5beb51): the tail of the definition, the field's own binding and its
        // number format, with two decimals and a floating percent sign after the number.
        var records = TslvReader.ReadAll(Payload(saved));
        Assert.True(NativeDatabaseFields.Nested(records.Last(r => r.Tag == 127).Data, 126, out var body));
        Assert.Equal("FFFF000100000000", Convert.ToHexString(body.AsSpan(body.Length - 8)));
        int placed = records.FindIndex(r => r.Tag == 159 && Caption(r) == Share);
        Assert.Equal("0002000100000000000000010200", Convert.ToHexString([..records[placed].Data.AsSpan(records[placed].Data.Length - 13), 0]));
        var format = records.Skip(placed).TakeWhile(r => r.Tag != 160).ToArray();
        Assert.Equal("00000000", Convert.ToHexString(format.Single(r => r.Tag == 241).ParseChildren()[0].Data));
        Assert.All(format.Where(r => r.Tag == 249), number => Assert.Equal(
            "0000010001000100020902000003000000022C00000000022E00000000022500000000000000000000113C44656661756C7420466F726D61743E00000000000001000000000100",
            Convert.ToHexString(number.ParseChildren()[0].Data)));
    }

    [Fact, InvariantCulture]
    public async Task AZeroTotalAZeroValueAndNoValueAreThreeResults()
    {
        byte[] saved = TwoLevels();
        foreach (string total in new[] { "Report", ":g0" }) saved = Add(saved, new(":g1", "sales.amount", "Sum", PercentageOf: total));
        saved = Stored(saved, 1, false, "Percentage of Average of sales.amount", 1, shareOf: 0);
        saved = Add(saved, new(":g1", "sales.city", "Count"));

        // North totals 0 and the report 4, so only the shares of North have nothing to divide by. Gamma is 0 of 4, and Zeta has no amount.
        var print = await Print(saved, Rows([("North", "Alpha", 5, 1, null), ("North", "Beta", -5, 1, null),
            ("South", "Gamma", 0, 1, null), ("South", "Omega", 4, 1, null), ("South", "Zeta", null, 1, null)]));
        // The average of the report is 4 / 4 = 1.
        Assert.Equal(["North", "Alpha", "125.00%", "500.00", "1", "Beta", "-125.00%", "-500.00", "1",
            "South", "Gamma", "0.00%", "0.00%", "0.00", "1", "Omega", "100.00%", "100.00%", "400.00", "1", "Zeta", "0.00%", "0.00%", "1"],
            Lines(PrintedReport.ReadPage(print.Pdf, 1).Text));

        print = await Print(saved, Rows(Sales.Take(1)));
        Assert.Equal(["North", "Alpha", "100.00%", "100.00%", "100.00", "1"], Lines(PrintedReport.ReadPage(print.Pdf, 1).Text));
        print = await Print(saved, Array.Empty<object>());
        Assert.Empty(Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    public static TheoryData<string, int, string?[]> StoredPercentages => new()
    {
        { "Average", 1, ["74.07", "92.59", "78.70", null, "185.19", "185.19", "100.00"] },
        { "Maximum", 4, ["80.00", "50.00", "80.00", null, "100.00", "100.00", "100.00"] },
        { "Minimum", 5, ["100.00", "250.00", "100.00", null, "500.00", "500.00", "100.00"] },
        { "Count", 6, ["60.00", "20.00", "80.00", "0.00", "20.00", "20.00", "100.00"] },
        { "DistinctCount", 9, ["50.00", "25.00", "75.00", "0.00", "25.00", "25.00", "100.00"] },
        // The report's median is 5.
        { "Median", 13, ["40.00", "100.00", "70.00", null, "200.00", "200.00", "100.00"] }
    };

    // The converter reads only the caption and printed the share of the sum for all of these.
    [Theory, InvariantCulture]
    [MemberData(nameof(StoredPercentages))]
    public async Task AStoredPercentageUsesItsOwnCalculation(string function, int operation, string?[] expected)
    {
        byte[] saved = InEveryFooter((bytes, level, whole) =>
            Stored(bytes, level, whole, $"Percentage of {function} of sales.amount", (byte)operation, shareOf: 0));
        var print = await Print(saved, Rows(Sales));
        Assert.Empty(print.Warnings);
        Assert.Equal(WithCounts(expected), Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    [Fact, InvariantCulture]
    public async Task AStoredPercentageOfATextCountUsesTheItemsWithAValue()
    {
        byte[] saved = InEveryFooter((bytes, level, whole) =>
            Stored(bytes, level, whole, "Percentage of Count of sales.item", 6, "sales.item", shareOf: 0, result: new(4, 4, 4)));
        var print = await Print(saved, Rows(Sales));
        Assert.Equal(WithCounts("50.00%", "16.67%", "66.67%", "0.00%", "33.33%", "33.33%", "100.00%"), Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    public static TheoryData<string, int, string?[]> TwoFieldSummaries => new()
    {
        { "Weighted average", 12, ["5.75", "5.00", "5.55", null, "10.00", "10.00", "6.73"] },
        // As running totals do: the covariance divides by the number of pairs, and values that do not vary correlate as 1.
        { "Covariance", 11, ["4.67", "0.00", "3.56", null, "0.00", "0.00", "4.00"] },
        { "Correlation", 10, ["0.97", "1.00", "0.97", null, "1.00", "1.00", "0.88"] }
    };

    [Theory, InvariantCulture]
    [MemberData(nameof(TwoFieldSummaries))]
    public async Task AStoredSummaryOfTwoFieldsPrintsItsValue(string name, int operation, string?[] expected)
    {
        // No stored example shows the caption, so the value must not depend on it.
        foreach (string caption in new[] { $"{name} of sales.amount", $"{name} of sales.amount with sales.weight" })
        {
            byte[] saved = InEveryFooter((bytes, level, whole) =>
                Stored(bytes, level, whole, caption, (byte)operation, second: ("sales.weight", WeightSlot)));
            var print = await Print(saved, Rows(Sales));
            Assert.Empty(print.Warnings);
            Assert.Equal(WithCounts(expected), Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
            Assert.Contains(ReportDocument.Open(saved).Layout.Sections.SelectMany(s => s.Objects), o => o.Detail == caption + " · Second field sales.weight");
        }
    }

    [Fact, InvariantCulture]
    public async Task AFooterShowsAWeightedAverage()
    {
        byte[] saved = InEveryFooter((bytes, level, whole) =>
            Add(bytes, new(whole ? ":g0" : ":g" + level, "sales.amount", "WeightedAverage", WholeReport: whole, SecondaryField: "sales.weight")));
        var print = await Print(saved, Rows(Sales));
        Assert.Empty(print.Warnings);
        Assert.Equal(WithCounts("5.75", "5.00", "5.55", null, "10.00", "10.00", "6.73"), Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));

        // As a report saved by Crystal stores it: the caption with both fields, a Number result, operation 12 and the weight
        // as the second field, for group 1, group 2 and the whole report.
        var records = TslvReader.ReadAll(Payload(saved));
        Assert.Equal(3, records.Count(r => r.Tag == 159 && Caption(r) == "Weighted avg of sales.amount with sales.weight"));
        var stored = records.Where(r => r.Tag == 127).Select(record =>
        {
            Assert.True(NativeDatabaseFields.Nested(record.Data, 126, out var body));
            Assert.True(NativeDatabaseFields.Nested(body, 113, out var type));
            return (Definition: NativeSummaryDefinition.Read(body)!, Result: Convert.ToHexString(type.AsSpan(type.Length - 12)),
                Tail: Convert.ToHexString(body.AsSpan(body.Length - 4)), Group: Convert.ToHexString(record.Data.AsSpan(record.Data.Length - 4)));
        }).Where(d => d.Definition.Operation == 12).ToArray();
        Assert.Equal(["00010000", "00010001", "00010002"], stored.Select(d => d.Group).Order());
        Assert.All(stored, d =>
        {
            Assert.Equal(("sales.amount", "sales.weight", 0, WeightSlot),
                (d.Definition.Summarized.Name, d.Definition.Secondary.Name, d.Definition.Secondary.Pool, d.Definition.Secondary.Slot));
            Assert.Equal(("060008000000010000000008", "00000000"), (d.Result, d.Tail));
        });
    }

    [Theory]
    [InlineData("WeightedAverage", null, "Choose a number field for the weight.")]
    [InlineData("WeightedAverage", "sales.item", "Choose a number field for the weight.")]
    [InlineData("WeightedAverage", "sales.missing", "Choose a number field for the weight.")]
    [InlineData("Average", "sales.weight", "Only a weighted average takes a second field.")]
    public void OnlyAWeightedAverageTakesAWeight(string function, string? weight, string message)
    {
        var doc = ReportDocument.Open(TwoLevels());
        Assert.Equal(message, Assert.Throws<ArgumentException>(() =>
            doc.InsertGroupSummary(new(":g1", "sales.amount", function, SecondaryField: weight))).Message);
    }

    [Fact, InvariantCulture]
    public async Task ARecordWithoutAWeightDoesNotCount()
    {
        byte[] saved = Stored(TwoLevels(), 1, false, "Weighted average of sales.amount", 12, second: ("sales.weight", WeightSlot));
        // Alpha is (4 × 1 + 10 × 3) / 4, and the weights of Beta add up to zero.
        var print = await Print(saved, Rows([("North", "Alpha", 4, 1, null), ("North", "Alpha", 10, 3, null), ("North", "Alpha", 100, null, null),
            ("North", "Beta", 7, 2, null), ("North", "Beta", 9, -2, null)]));
        Assert.Equal(["North", "Alpha", "8.50", "Beta"], Lines(PrintedReport.ReadPage(print.Pdf, 1).Text));
        // 0.1 + 0.2 - 0.3 is zero, although binary fractions leave a remainder.
        print = await Print(saved, Rows([("North", "Alpha", 1, 0.1m, null), ("North", "Alpha", 2, 0.2m, null), ("North", "Alpha", 3, -0.3m, null)]));
        Assert.Equal(["North", "Alpha"], Lines(PrintedReport.ReadPage(print.Pdf, 1).Text));
        // The same with a product that no decimal holds.
        print = await Print(saved, Rows([("North", "Alpha", 1e15m, 1e14m, null), ("North", "Alpha", 1e15m, -1e14m, null),
            ("North", "Alpha", 1, 0.1m, null), ("North", "Alpha", 2, 0.2m, null), ("North", "Alpha", 3, -0.3m, null)]));
        Assert.Equal(["North", "Alpha"], Lines(PrintedReport.ReadPage(print.Pdf, 1).Text));
        // A small part is left of large weights, and a small weight still counts.
        foreach (var (weights, value) in new (decimal[], string)[]
        {
            ([100000000000000.25m, -100000000000000m], "3.00"), ([0.0000000000000000000000000001m], "0.25"),
            // Binary numbers do not hold the first weight. Rounded to an even number, it cancels the second.
            ([9007199254740993m, -9007199254740992m], "3.00")
        })
        {
            print = await Print(saved, Rows(weights.Select(w => ("North", "Alpha", (decimal?)decimal.Parse(value, CultureInfo.InvariantCulture), (decimal?)w, (string?)null))));
            Assert.Equal(["North", "Alpha", value], Lines(PrintedReport.ReadPage(print.Pdf, 1).Text));
        }
    }

    [Fact]
    public async Task ASummaryThatCannotBeCalculatedIsNamedAndLeftBlank()
    {
        byte[] text = Stored(TwoLevels(), 1, false, "Weighted average of sales.amount", 12, second: ("sales.item", ItemSlot));
        var print = await Print(text, Rows(Sales));
        Assert.Equal("Not printed: Weighted average of sales.amount in Group footer 1. RptStudio calculates it only from two number fields of the database.",
            Assert.Single(print.Warnings));
        Assert.Empty(Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));

        // The first group cannot be a share of the group inside it.
        byte[] inner = Stored(TwoLevels(), 0, false, Share, 0, shareOf: 2);
        print = await Print(inner, Rows(Sales));
        Assert.Contains("divides by the total of a group that does not enclose it", Assert.Single(print.Warnings));
        Assert.Empty(Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));

        // Every stored example is placed in the group that it is stored for.
        byte[] moved = Stored(TwoLevels(), 1, false, Share, 0, shareOf: 0, owner: 1);
        print = await Print(moved, Rows(Sales));
        Assert.Contains("stored as the summary of another group", Assert.Single(print.Warnings));
        Assert.Empty(Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));

        byte[] weighted = Stored(TwoLevels(), 1, false, "Weighted average of sales.amount", 12, second: ("sales.weight", WeightSlot));
        var rows = Rows(Sales);
        foreach (var row in rows) row.Remove("sales.weight");
        print = await Print(weighted, rows);
        Assert.Contains("no column for sales.weight", Assert.Single(print.Warnings));
    }

    // With only the city in Details, the converter reaches the footer's cell without its group and divides by the report.
    // The converter ignores a hidden field in a footer cell under a column of Details.
    [Theory, InvariantCulture]
    [InlineData(2, null)]
    [InlineData(1, null)]
    [InlineData(0, 1)]
    public async Task ASummaryThatIsNotCalculatedStaysBlankUnderItsColumn(int shareOf, int? owner)
    {
        var doc = ReportDocument.Open(TwoLevels());
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        byte[] saved = doc.InsertControl(new("", details, "Field", "Detail", new(0, 0, 3600, 240)) { Binding = "sales.amount" });
        int level = owner == null ? shareOf - 1 : 1;
        saved = Stored(saved, level, false, Share, 0, shareOf: shareOf, owner: owner);
        var print = await Print(saved, Rows(Sales));
        Assert.StartsWith("Not printed: ", Assert.Single(print.Warnings));
        Assert.Equal(["2.00", "2.00", "8.00", "5.00", "10.00"], Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));

        // Nor does a summary of a field that is gone print the sum of the column above it.
        foreach (byte operation in new byte[] { 0, 12 })
        {
            saved = Stored(doc.InsertControl(new("", details, "Field", "Detail", new(0, 0, 3600, 240)) { Binding = "sales.amount" }), 1, false,
                operation == 0 ? "Percentage of Sum of sales.missing" : "Weighted avg of sales.missing with sales.weight", operation,
                shareOf: operation == 0 ? 0 : null, second: operation == 0 ? null : ("sales.weight", WeightSlot), summarized: new("sales.missing", 0, 9));
            print = await Print(saved, Rows(Sales));
            Assert.Contains("cannot find the field", Assert.Single(print.Warnings));
            Assert.Equal(["2.00", "2.00", "8.00", "5.00", "10.00"], Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
        }
    }

    // Print does not find a column such as "@Rate", neither as the field of the summary nor as a name to put in its place.
    [Fact, InvariantCulture]
    public async Task AStoredSummaryOfAColumnThatPrintDoesNotReadStaysBlankUnderAnotherColumn()
    {
        byte[] saved = ReportDocument.CreateFromTable("sales", [new("@Rate", TableColumnType.Number), new("city", TableColumnType.Text), new("amount", TableColumnType.Number)]);
        saved = ReportDocument.Open(saved).InsertGroup(new("", "sales.city", "Ascending"));
        var doc = ReportDocument.Open(saved);
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        saved = doc.InsertControl(new("", details, "Field", "Detail", new(0, 0, 3600, 240)) { Binding = "sales.amount" });
        var rows = new[] { 3m, 4m }.Select(a => new Dictionary<string, object?> { ["sales.@Rate"] = 9m, ["sales.city"] = "Alpha", ["sales.amount"] = a });
        foreach (var (summarized, reason) in new (NativeSummaryDefinition.Reference?, string)[]
            { (null, "does not read a field name such as sales.@Rate"), (new("sales.missing", 0, 9), "cannot find the field") })
        {
            var print = await Print(Stored(saved, 0, false, "Percentage of Sum of sales.@Rate", 0, "sales.@Rate", shareOf: 0, summarized: summarized), rows);
            Assert.Contains(print.Warnings, w => w.StartsWith("Not printed: Percentage", StringComparison.Ordinal) && w.Contains(reason, StringComparison.Ordinal));
            Assert.Equal(["Alpha", "3.00", "4.00"], Lines(PrintedReport.ReadPage(print.Pdf, 1).Text));
        }
    }

    [Fact, InvariantCulture]
    public async Task ADisplayRuleOfASummaryThatIsNotCalculatedPrintsNothing()
    {
        var doc = ReportDocument.Open(TwoLevels());
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        byte[] saved = Stored(doc.InsertControl(new("", details, "Field", "Detail", new(0, 0, 3600, 240)) { Binding = "sales.amount" }), 1, false, Share, 0, shareOf: 0, owner: 1);
        doc = ReportDocument.Open(saved);
        var share = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Detail?.StartsWith("Percentage", StringComparison.Ordinal) == true);
        saved = doc.SetObjectFormat(new(new("", share.FormatIndex!.Value), [new("DisplayString", Formula: "\"shown\"", Syntax: "Crystal")]));
        var print = await Print(saved, Rows(Sales));
        Assert.Contains("stored as the summary of another group", Assert.Single(print.Warnings));
        Assert.DoesNotContain("shown", PrintedReport.ReadPage(print.Pdf, 1).Text);
    }

    // The converted report can lack what a summary needs. Its borders and display rule go with it.
    [Fact]
    public void ASummaryThatTheConvertedReportCannotCalculateLosesItsStyle()
    {
        byte[] saved = Stored(TwoLevels(), 1, false, "Weighted average of sales.amount", 12, second: ("sales.weight", WeightSlot));
        var report = Majorsilence.Crystal.Parser.RptParser.Parse(new MemoryStream(saved)).Report!;
        PrintConditionalFormats.Plan? formats = null;
        var warnings = new List<string>();
        using var scope = new PrintGroupStatistics.Scope();
        scope.Mark(report, ReportDocument.Open(saved).Layout, ref formats, warnings);
        string marker = report.Sections.SelectMany(s => s.Objects).OfType<Majorsilence.Crystal.Model.Objects.FieldObject>()
            .Single(f => f.SummaryFunction == Majorsilence.Crystal.Model.Fields.AggregateFunction.Variance).Format.ForeColor!;
        string rdl = $"<Report><Textbox><Value>=Var(Fields!amount.Value)</Value><Style><Color>{marker}</Color><BorderStyle>Solid</BorderStyle></Style></Textbox></Report>";
        Assert.Equal("<Report><Textbox><Value>=Nothing</Value></Textbox></Report>", PrintGroupStatistics.Rewrite(rdl, formats));
        Assert.Contains("no column for its second field sales.weight", Assert.Single(warnings));
    }

    // A report footer without a field is laid out in another way: its texts would join in one line.
    [Theory, InvariantCulture]
    [InlineData("sales.missing", 9)]
    [InlineData("sales.amount", AmountSlot)]
    public async Task ASummaryThatIsNotCalculatedLeavesTheReportFooterAsItIs(string field, int slot)
    {
        var doc = ReportDocument.Open(TwoLevels());
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        byte[] saved = doc.InsertControl(new("", details, "Field", "Detail", new(0, 0, 3600, 240)) { Binding = "sales.amount" });
        saved = Stored(saved, 0, true, Share, 0, shareOf: 0, summarized: new(field, 0, slot));
        foreach (var (name, top) in new[] { ("Grand", 600), ("Total", 1200) })
            saved = ReportDocument.Open(saved).InsertControl(new("", footer, "Text", name, new(4000, top, 1400, 240)) { Text = name });
        var print = await Print(saved, Rows(Sales));
        string[] lines = Lines(PrintedReport.ReadPage(print.Pdf, 1).Text);
        Assert.Equal(field == "sales.missing" ? ["Grand", "Total"] : ["100.00", "Grand", "Total"], lines[^(field == "sales.missing" ? 2 : 3)..]);
        Assert.Equal(field == "sales.missing" ? 1 : 0, print.Warnings.Count);
    }

    [Fact, InvariantCulture]
    public async Task AShareWhoseStoredFieldIsMissingIsNotTakenFromTheCaption()
    {
        byte[] saved = Stored(TwoLevels(), 1, false, "Percentage of Sum of sales.weight", 0, shareOf: 0, summarized: new("sales.amount", 0, 1));
        var print = await Print(saved, Rows(Sales));
        Assert.Contains("cannot find the field", Assert.Single(print.Warnings));
        Assert.Empty(Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    [Theory, InvariantCulture]
    [InlineData("sales.city")]
    [InlineData("sales.amount")]
    public async Task TheShareOfAnOuterGroupDoesNotDependOnTheDetails(string source)
    {
        var doc = ReportDocument.Open(TwoLevels());
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        byte[] saved = doc.InsertControl(new("", details, "Field", "Detail", new(0, 0, 2000, 240)) { Binding = source });
        saved = Add(saved, new(":g1", "sales.amount", "Sum", PercentageOf: ":g0"));
        var print = await Print(saved, Rows(Sales));
        Assert.Empty(print.Warnings);
        Assert.Equal(["70.59%", "29.41%", "0.00%", "100.00%"], Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text).Where(n => n.EndsWith('%')));
    }

    [Fact, InvariantCulture]
    public async Task TheDefinitionDecidesWhenTheCaptionNamesAnotherCalculationOrField()
    {
        string[] shares = ["44.44", "18.52", "0.00", "37.04"];
        foreach (var (caption, shareOf, second, expected) in new (string, int?, (string, int)?, string[])[]
        {
            ("Count of sales.amount", null, ("sales.weight", WeightSlot), ["5.75", "5.00", "10.00"]),
            ("Sum of sales.amount", 0, null, shares),
            ("Percentage of Sum of sales.weight", 0, null, shares)
        })
        {
            byte[] saved = Stored(TwoLevels(), 1, false, caption, second == null ? (byte)0 : (byte)12, shareOf: shareOf, second: second);
            var print = await Print(saved, Rows(Sales));
            Assert.Empty(print.Warnings);
            Assert.Equal(expected, Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text).Select(n => n.TrimEnd('%')));
        }
    }

    [Theory, InvariantCulture]
    [InlineData("Median", 13, false, "5.00 11.00 21.00")]
    [InlineData("Mode", 17, false, "5.00 11.00 21.00")]
    [InlineData("Median", 13, true, "11.00")]
    [InlineData("Mode", 17, true, "5.00")]
    public async Task AStoredStatisticUsesTheNumericFormulaOfEachSelectedRow(string name, byte operation, bool whole, string expected)
    {
        byte[] formula = ReportDocument.Open(TwoLevels()).SetScript(new("", "Double", "Crystal", "Number", "{sales.amount} * 2 + 1"));
        var reference = LastFormula(formula, "@Double");
        byte[] saved = Stored(formula, 1, whole, name + " of @Double", operation, summarized: reference);
        var print = await Print(saved, Rows(Sales.Where(s => s.Amount != null)));
        Assert.Empty(print.Warnings);
        string text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.DoesNotContain("@Double", text);
        Assert.Equal(expected.Split(' '), Numbers(text));
        // No matching field may be guessed from the caption alone.
        var broken = Stored(formula, 1, whole, name + " of @Double", operation, summarized: reference with { Slot = 99 });
        print = await Print(broken, Rows(Sales.Where(s => s.Amount != null)));
        Assert.Contains("cannot find the formula", Assert.Single(print.Warnings));
        Assert.Empty(Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    [Theory, InvariantCulture]
    [InlineData("PopVar", 7, 0, 9)]
    [InlineData("PopStdDev", 8, 0, 3)]
    [InlineData("Pth percentile", 14, 50, 8)]
    [InlineData("Nth largest", 15, 2, 11)]
    [InlineData("Nth smallest", 16, 2, 5)]
    [InlineData("Nth most frequent", 18, 2, 11)]
    public async Task AStatisticUsesTheStoredOperationAndRankOnFormulaValues(string caption, byte operation, int parameter, int expected)
    {
        byte[] formula = ReportDocument.Open(TwoLevels()).SetScript(new("", "Double", "Crystal", "Number", "{sales.amount} * 2 + 1"));
        var reference = LastFormula(formula, "@Double");
        byte[] saved = Stored(formula, 1, true, caption + " of @Double", operation, summarized: reference, parameter: parameter);
        // Three 5s and three 11s. For frequencies replace one 11 with 17 to avoid a tie.
        var rows = Rows(new[] { 0, 0, 0, 4, 4, operation == 18 ? 2 : 4 }.Select(i => Sales[i]));
        var print = await Print(saved, rows);
        Assert.Empty(print.Warnings);
        var number = Assert.Single(Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
        Assert.Equal(expected, decimal.Parse(number, CultureInfo.InvariantCulture));
    }

    internal static NativeSummaryDefinition.Reference LastFormula(byte[] report, string name)
    {
        var payload = Payload(report);
        return new(name, 1, NativeFieldPool.Locate(payload, TslvReader.ReadAll(payload))!.Count(NativeFieldPool.Formula) - 1);
    }

    [Theory, InvariantCulture]
    [InlineData("Nth largest", 15, 0)]
    [InlineData("Pth percentile", 14, 101)]
    public async Task AnInvalidRankOnAFormulaLeavesTheSummaryBlank(string caption, byte operation, int parameter)
    {
        byte[] bytes = ReportDocument.Open(TwoLevels()).SetScript(new("", "Value", "Crystal", "Number", "{sales.amount}"));
        byte[] report = Stored(bytes, 1, true, caption + " of @Value", operation, summarized: LastFormula(bytes, "@Value"), parameter: parameter);
        var print = await Print(report, Rows(Sales));
        Assert.Contains("rank or percentile is invalid", Assert.Single(print.Warnings));
        Assert.Empty(Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    [Fact, InvariantCulture]
    public async Task AFormulaMedianUsesTheStoredDecimalPlaces()
    {
        byte[] bytes = ReportDocument.Open(TwoLevels()).SetScript(new("", "Value", "Crystal", "Number", "{sales.amount} / 8"));
        byte[] report = Stored(bytes, 1, true, "Median of @Value", 13, summarized: LastFormula(bytes, "@Value"));
        byte[] saved = ReplaceContents(report, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            var summary = ControlRecord.Read(payload, records, "").Single(c => c.Reference == "Median of @Value");
            var formats = summary.FormatRecords(records).ToLookup(r => r.Tag);
            Set(formats[241].Single(), 240, 2, [0, 0]); // Use the stored number format.
            Set(NumberDisplay.Select(formats[249], 6)!, 248, 8, [3, 8]); // Three places, rounded at the third.
            return ContentsCodec.Encode(payload, envelope);

            void Set(TslvRecord block, int tag, int offset, byte[] value)
            {
                var inner = block.ParseChildren().Single(r => r.Tag == tag);
                value.CopyTo(inner.Data, offset);
                Frame(tag, inner.Data).CopyTo(block.Data, inner.StreamOffset);
                Frame(block.Tag, block.Data).CopyTo(payload, block.StreamOffset);
            }
        });
        var print = await Print(saved, Rows(Sales.Where(s => s.Amount != null)));
        Assert.Empty(print.Warnings);
        Assert.Equal("0.625", Assert.Single(Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text)));
    }

    [Theory, InvariantCulture]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHierarchicalMedianCannotPrintAsAnOrdinaryGroupMedian(bool formula)
    {
        byte[] bytes = ReportDocument.Open(TwoLevels()).SetScript(new("", "Value", "Crystal", "Number", "{sales.amount}"));
        byte[] saved = Stored(bytes, 1, false, formula ? "Median of @Value" : "Median of sales.amount", 13,
            summarized: formula ? LastFormula(bytes, "@Value") : null, hierarchical: true);
        var print = await Print(saved, Rows(Sales));
        Assert.Contains("hierarchical", Assert.Single(print.Warnings));
        Assert.Empty(Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    [Theory, InvariantCulture]
    [InlineData("String", "{sales.city}", "needs a numeric formula")]
    [InlineData("Number", "{sales.amount}", "stored as the summary of another group")]
    public async Task AnInvalidFormulaMedianNamesTheProblem(string type, string text, string reason)
    {
        byte[] formula = ReportDocument.Open(TwoLevels()).SetScript(new("", "Value", "Crystal", type, text));
        var reference = LastFormula(formula, "@Value");
        byte[] saved = Stored(formula, 1, false, "Median of @Value", 13, summarized: reference, owner: 1);
        var print = await Print(saved, Rows(Sales));
        Assert.Contains(reason, Assert.Single(print.Warnings));
        Assert.Empty(Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    [Fact, InvariantCulture]
    public async Task ASummaryOfAFormulaPrintsItsValueOrNothing()
    {
        // The formula gives 5, 5, 17; 11; 21 where there is an amount: 59 together.
        byte[] formula = ReportDocument.Open(TwoLevels()).SetScript(new("", "Double", "Crystal", "Number", "{sales.amount} * 2 + 1"));
        var reference = LastFormula(formula, "@Double");
        var rows = Rows(Sales.Where(s => s.Amount != null));
        async Task<PrintedReport> Stores(string caption, byte operation, int? shareOf, (string, int)? second = null) =>
            await Print(Stored(formula, 1, false, caption, operation, shareOf: shareOf, second: second, summarized: reference), rows);

        var print = await Stores("Percentage of Sum of @Double", 0, 0);
        Assert.Equal(["45.76", "18.64", "35.59"], Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
        // The parser does not know these calculations of a formula. Their captions must not print in their place.
        foreach (var (caption, operation, share, second, reason) in new (string, byte, int?, (string, int)?, string)[]
        {
            ("Weighted average of @Double", 12, null, ("sales.weight", WeightSlot), "only from two number fields"),
            ("Percentage of Median of @Double", 13, 0, null, "only from a number field"),
            ("Percentage of Population Standard Deviation of @Double", 8, 0, null, "only from a number field")
        })
        {
            print = await Stores(caption, operation, share, second);
            Assert.Contains(reason, Assert.Single(print.Warnings));
            Assert.Equal(["North", "Alpha", "Beta", "South", "Gamma"], Lines(PrintedReport.ReadPage(print.Pdf, 1).Text));
        }

        // Print splits a name at its period, and gives two formulas one name when they differ only in such characters.
        foreach (var (name, twin, reason) in new[] { ("Double.Used", null, "does not read a field name such as @Double.Used"),
            ("Double-Used", "Double_Used", "prints under the same name as @Double-Used") })
        {
            byte[] other = TwoLevels();
            if (twin != null) other = ReportDocument.Open(other).SetScript(new("", twin, "Crystal", "Number", "{sales.amount}"));
            other = ReportDocument.Open(other).SetScript(new("", name, "Crystal", "Number", "{sales.amount} * 2 + 1"));
            var named = reference with { Name = "@" + name, Slot = reference.Slot + (twin == null ? 0 : 1) };
            print = await Print(Stored(other, 1, false, "Percentage of Sum of @" + name, 0, shareOf: 0, summarized: named), rows);
            Assert.Contains(reason, Assert.Single(print.Warnings));
            Assert.Empty(Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
        }

        // Neither the name nor the slot alone finds a formula.
        foreach (var broken in new[] { reference with { Slot = 99 }, reference with { Slot = 0 }, reference with { Name = "@Missing" } })
        {
            print = await Print(Stored(formula, 1, false, "Percentage of Sum of @Double", 0, shareOf: 0, summarized: broken), rows);
            Assert.Contains("cannot find the field", Assert.Single(print.Warnings));
            Assert.Equal(["North", "Alpha", "Beta", "South", "Gamma"], Lines(PrintedReport.ReadPage(print.Pdf, 1).Text));
        }
    }

    // Both tables have the weight's column, and nothing else in the report reads it.
    [Theory, InvariantCulture]
    [InlineData("cat_group.parent_id", "1.25")]
    [InlineData("cat_class.parent_id", "1.75")]
    public async Task TheWeightComesFromItsOwnTable(string weight, string expected)
    {
        byte[] saved = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt"));
        int details = ReportDocument.Open(saved).Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        // Placing a field declares it. The declaration stays when the placement goes.
        saved = ReportDocument.Open(saved).InsertControl(new("", details, "Field", "Weight", new(0, 500, 1400, 240)) { Binding = weight });
        var doc = ReportDocument.Open(saved);
        saved = doc.DeleteControl(doc.Layout.Sections[details].Objects.Single(o => o.Name == "Weight").Id);
        doc = ReportDocument.Open(saved);
        var group = doc.Layout.Groups.Single(g => g.Field == "cat_class.name");
        var payload = Payload(saved);
        var declared = NativeFieldPool.Locate(payload, TslvReader.ReadAll(payload))!.Count(NativeFieldPool.Database) - 1;
        saved = Stored(saved, group.Level, false, "Weighted average of product.product_id", 12, "product.product_id", second: (weight, declared));

        // Products 1 and 2 weigh 3 and 1 in one table, and 1 and 3 in the other.
        Dictionary<string, object> Row(int product, int inGroup, int inClass) => doc.Layout.DatabaseFields.ToDictionary(f => f, f => (object)(f switch
        {
            "product.product_id" => product, "cat_group.parent_id" => inGroup, "cat_class.parent_id" => inClass,
            _ => f.EndsWith("_id", StringComparison.Ordinal) || f.EndsWith("price", StringComparison.Ordinal) ? 1 : "x"
        }));
        var print = await Print(saved, new[] { Row(1, 3, 1), Row(2, 1, 3) });
        Assert.DoesNotContain(print.Warnings, w => w.StartsWith("Not printed", StringComparison.Ordinal));
        Assert.Contains(expected, Lines(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    // The later summary restores its table's name. The first weight must not take that name for the other table's column.
    [Fact, InvariantCulture]
    public async Task EachWeightKeepsItsTableWhenALaterSummaryNamesIt()
    {
        byte[] saved = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt"));
        int details = ReportDocument.Open(saved).Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        foreach (string weight in new[] { "cat_group.parent_id", "cat_class.parent_id" })
        {
            saved = ReportDocument.Open(saved).InsertControl(new("", details, "Field", "Weight", new(0, 500, 1400, 240)) { Binding = weight });
            var placed = ReportDocument.Open(saved);
            saved = placed.DeleteControl(placed.Layout.Sections[details].Objects.Single(o => o.Name == "Weight").Id);
        }
        string group = ReportDocument.Open(saved).Layout.Groups.Single(g => g.Field == "cat_class.name").Id;
        saved = Add(saved, new(group, "product.product_id", "WeightedAverage", SecondaryField: "cat_class.parent_id"));
        saved = Add(saved, new(group, "cat_class.parent_id", "PopulationVariance"));
        saved = Add(saved, new(group, "product.product_id", "WeightedAverage", SecondaryField: "cat_group.parent_id"));
        Dictionary<string, object> Row(int product, int inGroup, int inClass) => ReportDocument.Open(saved).Layout.DatabaseFields.ToDictionary(f => f, f => (object)(f switch
        {
            "product.product_id" => product, "cat_group.parent_id" => inGroup, "cat_class.parent_id" => inClass,
            _ => f.EndsWith("_id", StringComparison.Ordinal) || f.EndsWith("price", StringComparison.Ordinal) ? 1 : "x"
        }));
        var print = await Print(saved, new[] { Row(1, 3, 1), Row(2, 1, 3) });
        Assert.DoesNotContain(print.Warnings, w => w.StartsWith("Not printed", StringComparison.Ordinal));
        string[] lines = Lines(PrintedReport.ReadPage(print.Pdf, 1).Text);
        Assert.Contains("1.75", lines);
        Assert.Contains("1.25", lines);
    }

    [Fact]
    public void AShareOfAFieldThatPrintsUnderAnotherFieldsNameIsRefused()
    {
        byte[] report = ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("Net-Amount", TableColumnType.Number),
            new("Net_Amount", TableColumnType.Number)]);
        report = ReportDocument.Open(report).InsertGroup(new("", "sales.city", "Ascending"));
        var weighted = Assert.Throws<ArgumentException>(() => Add(report, new(":g0", "sales.Net_Amount", "WeightedAverage", SecondaryField: "sales.Net-Amount")));
        Assert.Contains("cannot calculate this weighted average", weighted.Message);
        var error = Assert.Throws<ArgumentException>(() => Add(report, new(":g0", "sales.Net_Amount", "Sum", PercentageOf: "Report")));
        Assert.Contains("sales.Net_Amount and the column Net-Amount print under the same name", error.Message, StringComparison.Ordinal);

        report = ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("Item-Code", TableColumnType.Text),
            new("Item_Code", TableColumnType.Text), new("@Rate", TableColumnType.Number), new("_Rate", TableColumnType.Number), new("weight", TableColumnType.Number)]);
        report = ReportDocument.Open(report).InsertGroup(new("", "sales.city", "Ascending"));
        error = Assert.Throws<ArgumentException>(() => Add(report, new(":g0", "sales.Item-Code", "Maximum")));
        Assert.Contains("cannot calculate this maximum: sales.Item-Code and the column Item_Code print under the same name", error.Message, StringComparison.Ordinal);
        foreach (var (field, weight, reason) in new[] { ("sales.@Rate", "sales.weight", "does not print a field name such as sales.@Rate"),
            ("sales.weight", "sales.@Rate", "does not print a field name such as sales.@Rate"),
            ("sales._Rate", "sales.weight", "sales._Rate and the column @Rate print under the same name") })
            Assert.Contains(reason, Assert.Throws<ArgumentException>(() =>
                Add(report, new(":g0", field, "WeightedAverage", SecondaryField: weight))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EachTotalHasItsOwnNameWhenGroupsShareAField()
    {
        const string Month = "carrier_scorecard.period_month";
        byte[] report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CarrierScorecard.rpt"));
        foreach (string interval in new[] { "Annually", "Monthly" })
            report = ReportDocument.Open(report).InsertGroup(new("", Month, "Ascending") { Interval = interval });
        report = ReportDocument.Open(report).InsertGroup(new("", "service_level.code", "Ascending"));
        var groups = ReportDocument.Open(report).Layout.Groups;
        Assert.Equal(["carrier.name", Month + " (annually)", Month + " (monthly)", "service_level.code"], groups.Select(g => g.Label));
        foreach (string total in new[] { ":g1", ":g2" }) report = Add(report, new(":g3", "carrier_scorecard.claims_count", "Sum", PercentageOf: total));
        var details = ReportDocument.Open(report).Layout.Sections.SelectMany(s => s.Objects).Select(o => o.Detail).OfType<string>().ToArray();
        foreach (string interval in new[] { "annually", "monthly" })
            Assert.Single(details, $"Percentage of Sum of carrier_scorecard.claims_count · Share of the total for each {Month} ({interval})");
    }

    // Alpha, North and the report; Delta has no item.
    [Theory, InvariantCulture]
    [InlineData("Minimum", "Min", 5, "apple", "kiwi", "apple", "lime", "lime", "apple")]
    [InlineData("Maximum", "Max", 4, "pear", "kiwi", "pear", "plum", "plum", "plum")]
    public async Task AFooterShowsTheFirstOrLastText(string function, string prefix, int operation, params string[] expected)
    {
        byte[] saved = TwoLevels();
        foreach (var (level, whole) in new[] { (1, false), (0, false), (0, true) })
            saved = Add(saved, new(":g" + level, "sales.item", function, WholeReport: whole));
        var records = TslvReader.ReadAll(Payload(saved));
        // The value has the field's own type, width and byte length, as in the reports saved by Crystal.
        var item = records.Where(r => r.Tag == 115).ElementAt(ItemSlot);
        Assert.True(NativeDatabaseFields.Nested(item.ParseChildren()[0].Data, 113, out var field) || NativeDatabaseFields.Nested(item.Data, 113, out field));
        foreach (var record in records.Where(r => r.Tag == 127))
        {
            Assert.True(NativeDatabaseFields.Nested(record.Data, 126, out var body));
            Assert.True(NativeDatabaseFields.Nested(body, 113, out var value));
            Assert.Equal(field[^12..], value[^12..]);
            Assert.Equal((byte)operation, NativeSummaryDefinition.Read(body)!.Operation);
        }
        Assert.Equal(3, records.Count(r => r.Tag == 159 && Caption(r) == prefix + " of sales.item"));
        var print = await Print(saved, Rows(Sales));
        Assert.Empty(print.Warnings);
        Assert.Equal(expected, Lines(PrintedReport.ReadPage(print.Pdf, 1).Text).Where(l => char.IsLower(l[0])));
        // One row, and no row at all.
        print = await Print(saved, Rows(Sales.Where(s => s.City == "Beta")));
        Assert.Equal(["kiwi", "kiwi", "kiwi"], Lines(PrintedReport.ReadPage(print.Pdf, 1).Text).Where(l => char.IsLower(l[0])));
        print = await Print(saved, Rows([]));
        Assert.Empty(Lines(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    [Theory, InvariantCulture]
    [InlineData("CarrierScorecard.rpt", "carrier_scorecard.period_month", 9, "2026-03-05", "2026-01-20", "2026-02-11", "01/20/2026", "03/05/2026")]
    [InlineData("OperationalManifest.rpt", "tracking_event.event_time", 15, "2023-01-08T21:45:00", "2023-01-07T23:59:00", "2023-01-08T00:01:00", "01/07/2023 23:59:00", "01/08/2023 21:45:00")]
    public async Task AFooterShowsTheFirstAndLastDate(string report, string date, int type, string a, string b, string c, string first, string last)
    {
        byte[] saved = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, report));
        var layout = ReportDocument.Open(saved).Layout;
        var group = layout.Groups[^1];
        Assert.True(Assert.Single(layout.SummarySources, s => s.Source == date).TextOrDate);
        int before = Definitions(saved).Length;
        foreach (string function in new[] { "Minimum", "Maximum" }) saved = Add(saved, new(group.Id, date, function));
        var added = TslvReader.ReadAll(Payload(saved)).Where(r => r.Tag == 127).Skip(before).ToArray();
        Assert.Equal(2, added.Length);
        foreach (var record in added)
        {
            Assert.True(NativeDatabaseFields.Nested(record.Data, 126, out var body));
            Assert.True(NativeDatabaseFields.Nested(body, 113, out var value));
            Assert.Equal((byte)type, value[^12]);
        }

        // The fields that the two reports print or select by. The manifest leaves out a carrier with one shipment.
        int shipment = 0;
        Dictionary<string, object?> Row(string? day)
        {
            var row = new Dictionary<string, object?>
            {
                ["service_level.code"] = "STD", ["shipment_status.code"] = "OPEN", ["shipment.booked_date"] = "2023-01-05",
                ["shipment.shipment_id"] = ++shipment
            };
            foreach (string field in layout.DatabaseFields.Where(f => type == 9 || f.EndsWith(".name", StringComparison.Ordinal)))
                row.TryAdd(field, field.EndsWith(".name", StringComparison.Ordinal) ? "x" : 1);
            row[date] = day;
            return row;
        }

        var print = await Print(saved, new[] { Row(a), Row(b), Row(null), Row(c) });
        int pages = PrintedReport.ReadPage(print.Pdf, 1).Count;
        string text = string.Join("\n", Enumerable.Range(1, pages).Select(page => PrintedReport.ReadPage(print.Pdf, page).Text));
        // The system's date format, as for a date field that is placed without a format of its own.
        int at = text.IndexOf(first, StringComparison.Ordinal);
        Assert.True(at >= 0 && text.IndexOf(last, at, StringComparison.Ordinal) > at, text);
    }

    [Fact, InvariantCulture]
    public async Task PercentagesWorkInASubreport()
    {
        byte[] parent = ReportDocument.CreateBlank();
        int footer = ReportDocument.Open(parent).Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        parent = ReportDocument.Open(parent).InsertControl(new("", footer, "Subreport", "Sales", new(0, 0, 8000, 600))
        {
            Report = TwoLevels(), ReportName = "Sales.rpt"
        });
        string child = Assert.Single(ReportDocument.Open(parent).Layout.Subreports).Id;
        parent = Add(parent, new(child + ":g1", "sales.amount", "Sum", PercentageOf: child + ":g0"));
        parent = Add(parent, new(child + ":g0", "sales.amount", "Sum", PercentageOf: "Report"));
        Assert.Throws<ArgumentException>(() => Add(parent, new(child + ":g1", "sales.amount", "Sum", PercentageOf: ":g0")));

        var print = await Print(parent, new { rows = Array.Empty<object>(), subreports = new Dictionary<string, object> { [child] = Rows(Sales) } });
        Assert.Empty(print.Warnings);
        Assert.Equal(["70.59%", "29.41%", "62.96%", "0.00%", "100.00%", "37.04%"], Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    // The cross-tab tests' sales report with a weight for each record: groups for region and city, and the grid of
    // region and city by year and quarter in the same file. The grid's totals are the sums that the shares divide.
    [Fact, InvariantCulture]
    public async Task SharesWeightsAndTheCrossTabAgreeInOneReport()
    {
        object[][] records = [
            ["East", "Ashby", 2025, "Q1", 100, 1], ["East", "Ashby", 2025, "Q2", 50, 2], ["East", "Ashby", 2026, "Q1", 70, 3], ["East", "Ashby", 2026, "Q1", 30, 1],
            ["East", "Brook", 2025, "Q2", 20, 4], ["East", "Brook", 2026, "Q2", 0, 5],
            ["West", "Cliff", 2025, "Q1", 200, 2], ["West", "Cliff", 2026, "Q2", 40, 8], ["West", "Dale", 2026, "Q1", 60, 3], ["West", "Dale", 2026, "Q2", -10, 1],
            ["West", "Cliff", 2025, "Q4", 5, 5]];
        var rows = records.Select(r => new Dictionary<string, object>
        {
            ["Sales.Region"] = r[0], ["Sales.City"] = r[1], ["Sales.Year"] = r[2], ["Sales.Quarter"] = r[3], ["Sales.Amount"] = r[4], ["Sales.Units"] = r[5]
        }).ToArray();
        byte[] report = ReportDocument.CreateFromTable("Sales", [new("Region", TableColumnType.Text), new("City", TableColumnType.Text),
            new("Year", TableColumnType.Integer), new("Quarter", TableColumnType.Text), new("Amount", TableColumnType.Number), new("Units", TableColumnType.Number)]);
        report = ReportDocument.Open(report).InsertGroup(new("", "Sales.Region", "Ascending"));
        report = ReportDocument.Open(report).InsertGroup(new("", "Sales.City", "Ascending"));
        report = Add(report, new(":g1", "Sales.Amount", "Sum", PercentageOf: "Report"));
        report = Add(report, new(":g1", "Sales.Amount", "Sum", PercentageOf: ":g0"));
        report = Add(report, new(":g0", "Sales.Amount", "Sum", PercentageOf: "Report"));
        foreach (var (level, whole) in new[] { (1, false), (0, false), (0, true) })
            report = Stored(report, level, whole, "Weighted average of Sales.Amount", 12, "Sales.Amount", second: ("Sales.Units", 5));
        var doc = ReportDocument.Open(report);
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        report = doc.InsertCrossTab(new("", footer, "Grid", 0, 1000, ["Sales.Region", "Sales.City"], ["Sales.Year", "Sales.Quarter"], "Sales.Amount"));
        report = ReportDocument.Open(report).SaveDesign(new());

        string[] expected = ["44.25%", "92.59%", "62.86", "3.54%", "7.41%", "8.89", "47.79%", "32.50",
            "43.36%", "83.05%", "49.67", "8.85%", "16.95%", "42.50", "52.21%", "48.16", "41.00"];
        async Task<string[]> Groups(byte[] saved)
        {
            var print = await Print(saved, rows);
            Assert.Empty(print.Warnings);
            // The report footer, with the grid or without it, starts the last page or ends the only one.
            int pages = PrintedReport.ReadPage(print.Pdf, 1).Count;
            return Enumerable.Range(1, pages).SelectMany(p => Numbers(PrintedReport.ReadPage(print.Pdf, p).Text)).Take(expected.Length).ToArray();
        }
        Assert.Equal(expected, await Groups(report));
        doc = ReportDocument.Open(report);
        var grid = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        Assert.Equal(["250.00", "20.00", "270.00", "245.00", "50.00", "295.00", "565.00"],
            doc.PreviewCrossTab(grid.Id, JsonSerializer.Serialize(rows)).Rows.Select(r => r[^1]));
        // The group's names and order formulas come before the grid's, and stay when the grid goes.
        Assert.Equal(expected, await Groups(doc.DeleteControl(grid.Id)));
    }

    // VS Code sends camel case and Visual Studio Pascal case.
    [Theory]
    [InlineData("insertSummary", "groupId", "field", "function", "percentageOf")]
    [InlineData("InsertSummary", "GroupId", "Field", "Function", "PercentageOf")]
    public void BothEditorsSendTheTotal(string edit, string groupId, string field, string function, string percentageOf)
    {
        var doc = ReportDocument.Open(TwoLevels());
        Assert.Equal([0, 1], doc.Layout.Groups.Select(g => g.Level));
        Assert.Equal("Sum", Assert.Single(doc.Layout.SummaryFunctions, f => f.CanBePercentage).Name);
        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["revision"] = doc.Layout.Revision,
            [edit] = new Dictionary<string, object> { [groupId] = ":g1", [field] = "sales.amount", [function] = "Sum", [percentageOf] = ":g0" }
        });
        byte[] saved = JsonSerializer.Deserialize<NativeEdit>(json, NativeEdit.JsonOptions(versioned: false))!.Apply(doc);
        Assert.Equal([((byte)0, null, 1), ((byte)0, 1, 2)], Definitions(saved));
    }

    [Theory]
    [InlineData("insertSummary", "secondaryField")]
    [InlineData("InsertSummary", "SecondaryField")]
    public void BothEditorsSendTheWeight(string edit, string secondaryField)
    {
        var doc = ReportDocument.Open(TwoLevels());
        Assert.Equal("Weight", Assert.Single(doc.Layout.SummaryFunctions, f => f.Name == "WeightedAverage").Argument);
        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["revision"] = doc.Layout.Revision,
            [edit] = new Dictionary<string, object> { ["groupId"] = ":g1", ["field"] = "sales.amount", ["function"] = "WeightedAverage", [secondaryField] = "sales.weight" }
        });
        byte[] saved = JsonSerializer.Deserialize<NativeEdit>(json, NativeEdit.JsonOptions(versioned: false))!.Apply(doc);
        Assert.Equal([((byte)12, null, 2)], Definitions(saved));
    }

    [Theory]
    [InlineData("sales.amount", "Correlation", null, "a correlation")]
    [InlineData("sales.amount", "Covariance", null, "a covariance")]
    [InlineData("sales.amount", "Average", "Report", "a percentage of the average")]
    [InlineData("sales.city", "Count", "Report", "a percentage of the count")]
    public void ASummaryWithoutAStoredExampleIsRefusedByName(string field, string function, string? percentageOf, string name)
    {
        var doc = ReportDocument.Open(TwoLevels());
        var error = Assert.Throws<ArgumentException>(() => doc.InsertGroupSummary(new(":g1", field, function, PercentageOf: percentageOf)));
        Assert.Contains(name, error.Message);
        Assert.Contains("no report saved by Crystal", error.Message);
    }

    [Theory]
    [InlineData(":g0", ":g0", false)]
    [InlineData(":g0", ":g1", false)]
    [InlineData(":g1", ":g2", false)]
    [InlineData(":g1", "", false)]
    [InlineData(":g0", "Report", true)]
    public void APercentageNeedsALargerTotal(string group, string percentageOf, bool wholeReport)
    {
        var doc = ReportDocument.Open(TwoLevels());
        Assert.Throws<ArgumentException>(() => doc.InsertGroupSummary(new(group, "sales.amount", "Sum", WholeReport: wholeReport, PercentageOf: percentageOf)));
    }

    // The vendor's notes record what Crystal printed for the first country's cities in this report: 27.33%, 32.46% and
    // 40.22% of their country. The rows are the ones saved in the file.
    [PublicPercentageTest, InvariantCulture]
    public async Task ACrystalReportPrintsTheSharesThatCrystalPrinted()
    {
        byte[] report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, PublicPercentageTestAttribute.File));
        Assert.Equal([((byte)0, null, 2), ((byte)0, 2, 3)], Definitions(report));
        var print = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(Array.Empty<object>()), useSavedRows: true);
        Assert.Equal(["27.33%", "32.46%", "40.22%"], Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text).Take(3));
    }
}

public sealed class PublicPercentageTestAttribute : FactAttribute
{
    internal const string File = "PercentageOfCountry.rpt";
    public PublicPercentageTestAttribute()
    {
        if (!System.IO.File.Exists(Path.Combine(AppContext.BaseDirectory, File)))
            Skip = "Run node tools/get-saved-rows-fixture.cjs --inputs once, then rebuild the tests.";
    }
}
