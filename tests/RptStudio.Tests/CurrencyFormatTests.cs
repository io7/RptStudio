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
        bool machine = false, byte symbolType = 2, byte decimals = 0)
    {
        var records = TslvReader.ReadAll(payload);
        var field = ControlRecord.Read(payload, records, "").Single(c => c.Name == "CustomerID1");
        byte[] numeric = Frame(249, Frame(248, [
            0, 0, negative, 0, 1, 0, 1, 0, decimals, (byte)(11 - decimals), symbolType, 0, 0, position,
            ..Str(","), ..Str("."), ..Str(symbol), ..new byte[6], ..Str("<Default Format>")]));
        byte[] common = Frame(241, Frame(240, [0, 0, 0, (byte)(machine ? 1 : 0)]));
        using var output = new MemoryStream();
        int cursor = 0;
        for (int i = field.Start + 1; i < field.End; i++)
        {
            var record = records[i];
            if (record.Tag is not (249 or 241)) continue;
            output.Write(payload, cursor, record.StreamOffset - cursor);
            output.Write(record.Tag == 249 ? numeric : common);
            cursor = records[i + 1].StreamOffset;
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
        using var file = new MemoryStream();
        file.Write(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt")));
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        using (var contents = root.OpenStream("Contents"))
        {
            var envelope = new byte[(int)contents.Length];
            contents.ReadExactly(envelope);
            var payload = WithCurrencyFormat(ContentsCodec.Decode(envelope), "$", position, negative, machine, symbolType, decimals);
            var encoded = ContentsCodec.Encode(payload, envelope);
            contents.SetLength(encoded.Length);
            contents.Position = 0;
            contents.Write(encoded);
        }
        file.Position = 0;
        var report = RptParser.Parse(file).Report!;
        return Assert.IsType<string>(report.Sections.SelectMany(s => s.Objects).OfType<FieldObject>()
            .Single(f => f.Name == "CustomerID1").Format.FormatString);
    }
}
