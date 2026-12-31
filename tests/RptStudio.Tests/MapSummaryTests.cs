using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using System.Text.Json;
using Xunit;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Tests;

public sealed class MapSummaryTests
{
    private static byte[] Report(int regionSummary = 1)
    {
        var file = ReportDocument.CreateFromTable("Area", [new("Country", TableColumnType.Text),
            new("Region", TableColumnType.Text), new("Units", TableColumnType.Number), new("Spend", TableColumnType.Number)]);
        file = ReportDocument.Open(file).InsertGroup(new("", "Area.Country", "Ascending", "Area.Units"));
        file = ReportDocument.Open(file).InsertGroup(new("", "Area.Region", "Ascending", "Area.Spend"));
        file = ReportDocument.Open(file).InsertControl(new("", 0, "Text", "Panel", new(0, 0, 4000, 740), "Maps"));
        return NativeReportFixture.ReplaceContents(file, "", encoded =>
        {
            byte[] payload = ContentsCodec.Decode(encoded);
            var records = TslvReader.ReadAll(payload);
            var target = ControlRecord.Read(payload, records, "").Single(c => c.Name == "Panel");
            byte[] Map(string name, int group, string measure, int summary)
            {
                var axis = NativeGroupCondition.Read(records.Where(r => r.Tag == 229).ElementAt(group), group)!;
                byte[] label = Frame(158, [..Int32(1600), ..Int32(700), ..new byte[8], ..String(name)]);
                return [..Frame(182, Frame(179, Frame(174, [..label, ..Int32(0)]))), ..Frame(190, [..UInt16(1700 * group), ..UInt16(0)]),
                    ..Frame(281, [..String(axis.Field), 0, ..UInt16(axis.Slot)]),
                    ..Frame(284, [..UInt16(group), 1, ..UInt16(2 - group)]),
                    ..Frame(287, [..UInt16(group), ..Int32(1), ..String("Sum of " + measure), 2, ..UInt16(summary), ..Int32(1)]),
                    ..Frame(288, []), ..Frame(285, []), ..Frame(283, [0, 0, ..String(name), ..new byte[17]]),
                    ..Frame(282, []), ..Frame(183, [])];
            }
            return ContentsCodec.Encode([..payload[..records[target.Start].StreamOffset],
                ..Map("Overview", 0, "Area.Units", 0), ..Map("Breakdown", 1, "Area.Spend", regionSummary),
                ..payload[records[target.End + 1].StreamOffset..]], encoded);
        });
    }

    [Fact]
    public async Task WarnAboutEachMapMissingFromThePrintedReport()
    {
        var data = JsonSerializer.SerializeToElement(new[] { new { Country = "East", Region = "Harbor", Units = 2, Spend = 20 } });
        var result = await PrintedReport.RenderAsync(Report(), data);
        Assert.Contains(result.Warnings, w => w.Contains("map") && w.Contains("Overview"));
        Assert.Contains(result.Warnings, w => w.Contains("map") && w.Contains("Breakdown"));
        Assert.Contains("Harbor", PrintedReport.ReadPage(result.Pdf, 1).Text);
    }

    [Fact]
    public void EachMapShowsTheSummaryForItsOwnGeographicFieldAfterEditing()
    {
        var doc = ReportDocument.Open(Report());
        var region = doc.Layout.Sections[0].Objects.Single(o => o.Name == "Breakdown");
        var moved = region.Bounds with { Left = 1800, Width = 1800 };
        var edited = ReportDocument.Open(doc.SaveDesign(new() { Labels = { [region.Id] = "Detail" }, Bounds = { [region.Id] = moved } }));
        var maps = edited.Layout.Sections[0].Objects.Where(o => o.Kind == "Map").ToArray();
        Assert.Equal(2, maps.Length);
        Assert.Equal("Detail", maps[1].Text);
        Assert.Equal(moved, maps[1].Bounds);
        foreach (var (map, field, value) in new[] { (maps[0], "Area.Country", "Sum of Area.Units"),
            (maps[1], "Area.Region", "Sum of Area.Spend") })
        {
            Assert.Contains(field, map.Detail);
            Assert.Contains(value, map.Detail);
            var sheet = edited.InspectFormat(new("", map.FormatIndex!.Value));
            var property = Assert.Single(sheet.Properties, p => p.Key == "MapValue");
            Assert.Equal("readonly", property.Input);
            Assert.Equal(value, property.Value);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    public void ACaptionAloneDoesNotIdentifyTheMapValue(int slot)
    {
        var doc = ReportDocument.Open(Report(slot));
        var region = doc.Layout.Sections[0].Objects.Single(o => o.Name == "Breakdown");
        Assert.DoesNotContain("Spend", region.Detail);
        Assert.DoesNotContain(doc.InspectFormat(new("", region.FormatIndex!.Value)).Properties, p => p.Key == "MapValue");
    }
}
