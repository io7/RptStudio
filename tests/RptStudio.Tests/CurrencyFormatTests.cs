using System.Globalization;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ControlTests
{
    // Set the numeric field's two native formats (Currency and Number) in the MIT sample.
    // A symbol can precede or follow the number; each placement has an inside and an outside sign.
    private static byte[] WithCurrencyFormat(byte[] payload, string symbol, byte position, byte negative,
        bool machine = false, byte symbolType = 2, byte decimals = 0, bool crossTabSummaries = false)
    {
        var records = TslvReader.ReadAll(payload);
        var fields = ControlRecord.Read(payload, records, "").Where(c => crossTabSummaries
            ? c.GridId != null && c.Reference?.StartsWith("Sum of ", StringComparison.OrdinalIgnoreCase) == true
            : c.Name == "CustomerID1").ToArray();
        Assert.NotEmpty(fields);
        byte[] numeric = Frame(249, Frame(248, [
            0, 0, negative, 0, 1, 0, 1, 0, decimals, (byte)(11 - decimals), symbolType, 0, 0, position,
            ..Str(","), ..Str("."), ..Str(symbol), ..new byte[6], ..Str("<Default Format>")]));
        byte[] common = Frame(241, Frame(240, [0, 0, 0, (byte)(machine ? 1 : 0)]));
        using var output = new MemoryStream();
        int cursor = 0;
        foreach (var field in fields)
        {
            for (int i = field.Start + 1; i < field.End; i++)
            {
                var record = records[i];
                if (record.Tag is not (249 or 241)) continue;
                output.Write(payload, cursor, record.StreamOffset - cursor);
                output.Write(record.Tag == 249 ? numeric : common);
                cursor = records[i + 1].StreamOffset;
            }
        }
        output.Write(payload, cursor, payload.Length - cursor);
        return output.ToArray();
    }

    [Theory]
    [InlineData(0, 1, "$-4,258")]
    [InlineData(1, 1, "-$4,258")]
    [InlineData(2, 1, "-4,258$")]
    [InlineData(3, 1, "-4,258$")]
    [InlineData(0, 2, "$4,258-")]
    [InlineData(1, 2, "$4,258-")]
    [InlineData(2, 2, "4,258-$")]
    [InlineData(3, 2, "4,258$-")]
    [InlineData(0, 3, "$(4,258)")]
    [InlineData(1, 3, "($4,258)")]
    [InlineData(2, 3, "(4,258)$")]
    [InlineData(3, 3, "(4,258$)")]
    public void NativeCurrencySignAndSymbolFollowTheChosenPositions(byte position, byte negative, string expected)
    {
        var format = ReadCurrencyFormat(position, negative);
        Assert.Equal(expected, (-4258m).ToString(format, CultureInfo.InvariantCulture));
        Assert.Equal(position < 2 ? "$4,258" : "4,258$", 4258m.ToString(format, CultureInfo.InvariantCulture).TrimEnd());
        Assert.Equal(position < 2 ? "$0" : "0$", 0m.ToString(format, CultureInfo.InvariantCulture).TrimEnd());
    }

    [Fact]
    public void SystemCurrencyAndHiddenSymbolsKeepTheirOwnSignRules()
    {
        Assert.Equal("-$4,258", (-4258m).ToString(ReadCurrencyFormat(3, 3, machine: true), CultureInfo.InvariantCulture));
        Assert.Equal("(4,258)", (-4258m).ToString(ReadCurrencyFormat(1, 3, symbolType: 0), CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void FixedAndFloatingSymbolsHonorDecimalsAndAnExplicitUnsignedDisplay(byte symbolType)
    {
        var culture = CultureInfo.InvariantCulture;
        Assert.Equal("$-4,258.03", (-4258.03m).ToString(ReadCurrencyFormat(0, 1, symbolType: symbolType, decimals: 2), culture));
        Assert.Equal("4,258.03$", (-4258.03m).ToString(ReadCurrencyFormat(2, 0, symbolType: symbolType, decimals: 2), culture));
    }

    private static string ReadCurrencyFormat(byte position, byte negative, bool machine = false, byte symbolType = 2, byte decimals = 0)
    {
        byte[] file = ReformatSample("ReportCustomer.rpt", payload =>
            WithCurrencyFormat(payload, "$", position, negative, machine, symbolType, decimals));
        var report = RptParser.Parse(new MemoryStream(file)).Report!;
        return Assert.IsType<string>(report.Sections.SelectMany(s => s.Objects).OfType<FieldObject>()
            .Single(f => f.Name == "CustomerID1").Format.FormatString);
    }

    [Fact]
    public void AReopenedNativeCrossTabFormatsItsDataAndTotalsWithTheStoredCurrencySign()
    {
        byte[] file = ReformatSample("InvoiceAging.rpt", payload =>
            WithCurrencyFormat(payload, "kr ", 0, 1, decimals: 2, crossTabSummaries: true));
        var document = ReportDocument.Open(file);
        var grid = document.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var options = grid.CrossTab!.Options;
        var saved = document.SaveDesign(new() { Grids = { [grid.Id] = options with { ShowGrid = !options.ShowGrid } } });
        var reopened = ReportDocument.Open(saved);
        string data = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AgingPreview.json"));
        var preview = reopened.PreviewCrossTab(grid.Id, data);
        Assert.Equal(new[] { "Current", "kr -2.25", "kr 0.00", "kr -2.25" }, preview.Rows[0]);
        Assert.Equal(new[] { "Total", "kr -2.25", "kr 1,234.50", "kr 1,232.25" }, preview.Rows[^1]);
    }

    private static byte[] ReformatSample(string filename, Func<byte[], byte[]> change)
    {
        using var file = new MemoryStream();
        file.Write(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, filename)));
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        using (var contents = root.OpenStream("Contents"))
        {
            var envelope = new byte[(int)contents.Length];
            contents.ReadExactly(envelope);
            var payload = change(ContentsCodec.Decode(envelope));
            var encoded = ContentsCodec.Encode(payload, envelope);
            contents.SetLength(encoded.Length);
            contents.Position = 0;
            contents.Write(encoded);
        }
        return file.ToArray();
    }
}
