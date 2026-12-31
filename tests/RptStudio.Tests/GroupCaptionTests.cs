using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;
using static RptStudio.Core.NativeControlWriter;
using static RptStudio.Tests.TopNPrintTests;

namespace RptStudio.Tests;

public sealed class GroupCaptionTests
{
    // One description is shared by two IDs. Ranking, totals and details must still use the ID.
    private static readonly System.Text.Json.JsonElement Data = Rows([("Blue", 2, 10m), ("Blue", 1, 20m), ("Red", 3, 5m)]);

    private static byte[] Described(bool enabled = true, bool wrongSlot = false, byte purpose = 9)
    {
        const string name = "GroupNameFormula";
        byte[] report = Script(Report(true, "ledger.id"), name, "{ledger.region}");
        var doc = ReportDocument.Open(report);
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
        report = doc.InsertControl(new("", footer, "Field", "Label", new(5000, 0, 2000, 240))
            { BindingKind = "Group name", Binding = "Group #1 Name" });
        return NativeReportFixture.ReplaceContents(report, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            var formula = NativeFormula.Read(payload, records).OfType<NativeFormula>().Single(f => f.Name == name);
            var definition = Frame(113, [..String(name), 11, ..UInt16(40), ..String(""), ..Int32(80)]);
            var body = Frame(118, [..definition, ..UInt16(1), ..formula.Dependencies.Single().Entry,
                ..String("ToText ({ledger.region})"), purpose, 0, ..UInt16(1), ..new byte[16]]);
            var condition = records.Single(r => r.Tag == 229);
            var data = condition.Data;
            int at = data.AsSpan().IndexOf(String("@Group #1 Order")) + String("@Group #1 Order").Length + 3 + 12;
            data[at + 8 + 2 + 8 + 8] = enabled ? (byte)1 : (byte)0;
            var named = Frame(229, [..data[..at], ..String("@" + name), 1, ..UInt16(formula.Ordinal + (wrongSlot ? 1 : 0)), ..data[(at + 8)..]]);
            return ContentsCodec.Encode(NativeFieldPool.Splice(payload, [
                (formula.Wrapper.StreamOffset, formula.End, Frame(119, [..body, ..Int32(0)])),
                (condition.StreamOffset, condition.StreamOffset + 8 + data.Length, named)]), envelope);
        });
    }

    [Fact]
    public async Task GroupByIdAndPrintItsDescriptionInBothBands()
    {
        var bytes = Rank(Described(), 2);
        var group = Assert.Single(ReportDocument.Open(bytes).Layout.Groups);
        Assert.Equal("ledger.id", group.Field);
        Assert.Equal("ledger.region", group.CaptionField);
        Assert.Equal("Blue 1.00 20.00 Blue Blue 2.00 10.00 Blue", string.Join(" ", await Lines(bytes, Data)));
    }

    [Fact]
    public async Task AGroupThatGathersOthersKeepsTheGatheredName()
    {
        var lines = await Lines(Rank(Described(), 1, others: "Remaining"), Data);
        Assert.Contains("Remaining", lines);
        Assert.DoesNotContain("Red", lines);
    }

    [Theory]
    [InlineData(false, false, 9)]
    [InlineData(true, true, 9)]
    [InlineData(true, false, 0)]
    public async Task IgnoreAnInactiveOrUnverifiedCaption(bool enabled, bool wrongSlot, byte purpose)
    {
        var bytes = Described(enabled, wrongSlot, purpose);
        Assert.Null(Assert.Single(ReportDocument.Open(bytes).Layout.Groups).CaptionField);
        Assert.Equal("1 1.00 20.00 1 2 2.00 10.00 2 3 3.00 5.00 3", string.Join(" ", await Lines(bytes, Data)));
    }
}
