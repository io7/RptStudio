using OpenMcdf;
using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

[InvariantCulture]
public sealed class StatisticCurrencyTests
{
    // The offline table editor offers Number and Decimal. Use a native Currency
    // declaration and query type to exercise a report supplied with a money column.
    private static readonly Lazy<ReportDocument> Prices = new(() =>
    {
        TableColumn[] fields = [new("price", TableColumnType.Number)];
        var report = Open(AsCurrency(ReportDocument.CreateFromTable("sales", fields), "sales", fields, 0));
        Assert.Equal(2, report.Layout.Inputs!.Types["sales.price"]);
        return report;
    });

    internal static byte[] AsCurrency(byte[] initial, string name, TableColumn[] fields, int index)
    {
        var table = new NativeTableSession(name, fields);
        var number = table.Declarations();
        table.Columns[index] = table.Columns[index] with { Type = 7 };
        byte[] design = NativeReportFixture.ReplaceContents(initial, "", envelope =>
        {
            byte[] contents = ContentsCodec.Decode(envelope);
            int offset = contents.AsSpan().IndexOf(number);
            Assert.True(offset >= 0);
            table.Declarations().CopyTo(contents, offset);
            return ContentsCodec.Encode(contents, envelope);
        });
        using var file = new MemoryStream();
        file.Write(design);
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        using (var query = root.OpenStream("QESession"))
        {
            byte[] header = new byte[38];
            query.ReadExactly(header);
            query.SetLength(0);
            query.Position = 0;
            query.Write(ContentsCodec.EncodeQuerySession(table.Encode(), header));
        }
        return file.ToArray();
    }

    [Theory]
    [InlineData("Maximum({sales.price})", "$60.00")]
    [InlineData("Median({sales.price})", "$25.00")]
    [InlineData("NthLargest(2, {sales.price})", "$40.00")]
    [InlineData("NthSmallest(2, {sales.price})", "$10.00")]
    [InlineData("Mode({sales.price})", "$10.00")]
    [InlineData("NthMostFrequent(2, {sales.price})", "$40.00")]
    public async Task ARankedCurrencyKeepsTheUnitOfItsColumn(string statistic, string expected)
    {
        var report = Formula(Prices.Value, "String", $"ToText({statistic}, 2)", section: "Report footer");
        var rows = new[] { 10, 10, 40, 60 }.Select(price => new Dictionary<string, object?> { ["sales.price"] = price });
        var (text, warnings) = await PrintAsync(report, parameters: new { }, rows: rows);
        Assert.Empty(warnings);
        Assert.Equal(expected, text);
    }
}
