using System.Buffers.Binary;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class GroupedVisibleRecordTests
{
    private static byte[] SetPaging(byte[] source, short limit, int? repeatHeader) => NativeReportFixture.ReplaceContents(source, "", envelope =>
    {
        var payload = ContentsCodec.Decode(envelope);
        var records = TslvReader.ReadAll(payload);
        var area = records.TakeWhile(r => r.Tag != 149).Last(r => r.Tag == 255);
        var flags = area.ParseChildren().Single(r => r.Tag == 254);
        // The details area's VisibleRecordNumberPerPage is a big-endian Int16 in
        // its nested format record. Both eight-byte TSLV headers precede the data.
        int offset = area.StreamOffset + 8 + flags.StreamOffset + 8 + 49;
        BinaryPrimitives.WriteInt16BigEndian(payload.AsSpan(offset), (short)(limit ^ 0x0101));
        if (repeatHeader is int level)
        {
            var group = records.Where(r => r.Tag == 136).ElementAt(level);
            Assert.Equal(0, group.ReadInt16BE(0));
            payload[group.StreamOffset + 9] ^= 1; // the group area's first Int16 enables Repeat Group Header
        }
        return ContentsCodec.Encode(payload, envelope);
    });

    private static ReportDocument Label(ReportDocument doc, string sectionName, string caption, int top = 0)
    {
        int section = doc.Layout.Sections.ToList().FindIndex(s => s.Name == sectionName);
        return ReportDocument.Open(doc.InsertControl(new("", section, "Text", caption, new(2200, top, 1800, 220), caption)));
    }

    private static async Task<string> Pages(short limit, string tiers, string variant)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.tier", "Ascending")));
        doc = Label(Label(doc, "Group header 0", "GroupHead"), "Group footer 0", "GroupEnd");
        if (variant is "nested" or "nestedInnerRepeat")
        {
            doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.account_code", "Ascending")));
            doc = Label(Label(doc, "Group header 1", "InnerHead"), "Group footer 1", "InnerEnd");
        }
        if (variant == "tall") doc = Label(doc, "Details", "Spacer", 3400);
        if (variant == "reset")
        {
            doc = Label(doc, "Report footer", "LastBand");
            int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: footer),
                [new("NewPageAfter", "true"), new("ResetPageNumberAfter", "true")])));
        }
        if (variant is "hide" or "hiddenOpening" or "hiddenGroup" or "before" or "after")
        {
            int detail = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
            string property = variant switch { "before" => "NewPageBefore", "after" => "NewPageAfter", _ => "SectionSuppress" };
            string formula = variant switch
            {
                "hiddenGroup" => "{customer.tier} = \"TierB\"",
                "before" or "hiddenOpening" => "{customer.name} = \"LineC\"",
                _ => "{customer.name} = \"LineB\""
            };
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: detail),
                [new(property, Formula: formula, Syntax: "Crystal")])));
        }
        var input = JsonSerializer.SerializeToElement(new { rows = tiers.Select((tier, index) =>
            new Dictionary<string, object> { ["customer.name"] = "Line" + (char)('A' + index),
                ["customer.tier"] = "Tier" + tier, ["customer.account_code"] = "Sub" + (char)('A' + index / 2 % 2) }) });
        var report = SetPaging(doc.SaveDesign(new()), limit, variant switch { "repeat" => 0, "nestedInnerRepeat" => 1, _ => null });
        var result = await PrintedReport.RenderAsync(report, input);
        Assert.Empty(result.Warnings);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        return string.Join("|", Enumerable.Range(1, first.Count).Select(i => string.Join(" ",
            Regex.Matches((i == 1 ? first : PrintedReport.ReadPage(result.Pdf, i)).Text, "GroupHead|GroupEnd|InnerHead|InnerEnd|LastBand|Line[A-Z]")
                .Select(m => m.Value))));
    }

    [Theory]
    [InlineData(2, "CBABCA", "", "GroupHead LineC LineF GroupEnd|GroupHead LineB LineD GroupEnd|GroupHead LineA LineE GroupEnd")]
    [InlineData(2, "AAABBBB", "", "GroupHead LineA LineB|LineC GroupEnd GroupHead LineD|LineE LineF|LineG GroupEnd")]
    [InlineData(1, "AAABB", "", "GroupHead LineA|LineB|LineC GroupEnd|GroupHead LineD|LineE GroupEnd")]
    [InlineData(2, "", "", "GroupHead GroupEnd")]
    [InlineData(2, "AA", "", "GroupHead LineA LineB GroupEnd")]
    [InlineData(2, "AAAABBBB", "nested", "GroupHead InnerHead LineA LineB InnerEnd|InnerHead LineC LineD InnerEnd GroupEnd|GroupHead InnerHead LineE LineF InnerEnd|InnerHead LineG LineH InnerEnd GroupEnd")]
    [InlineData(2, "AAAABBBB", "nestedInnerRepeat", "GroupHead InnerHead LineA LineB InnerEnd|InnerHead LineC LineD InnerEnd GroupEnd|GroupHead InnerHead LineE LineF InnerEnd|InnerHead LineG LineH InnerEnd GroupEnd")]
    [InlineData(2, "AAABBBC", "hide", "GroupHead LineA LineC GroupEnd|GroupHead LineD LineE|LineF GroupEnd GroupHead LineG GroupEnd")]
    [InlineData(2, "AABB", "hiddenOpening", "GroupHead LineA LineB GroupEnd|GroupHead LineD GroupEnd")]
    [InlineData(2, "AAA", "hiddenOpening", "GroupHead LineA LineB GroupEnd")]
    [InlineData(2, "AABBCC", "hiddenGroup", "GroupHead LineA LineB GroupEnd|GroupHead GroupEnd GroupHead LineE LineF GroupEnd")]
    [InlineData(2, "AABBCC", "repeat", "GroupHead LineA LineB GroupEnd|GroupHead LineC LineD GroupEnd|GroupHead LineE LineF GroupEnd")]
    [InlineData(1, "AAABB", "repeat", "GroupHead LineA|GroupHead LineB|GroupHead LineC GroupEnd|GroupHead LineD|GroupHead LineE GroupEnd")]
    [InlineData(3, "AAABBBBCCC", "before", "GroupHead LineA LineB|LineC GroupEnd GroupHead LineD LineE|LineF LineG GroupEnd GroupHead LineH|LineI LineJ GroupEnd")]
    [InlineData(3, "AAABBBBCCC", "after", "GroupHead LineA LineB|LineC GroupEnd GroupHead LineD LineE|LineF LineG GroupEnd GroupHead LineH|LineI LineJ GroupEnd")]
    [InlineData(5, "AAAABBBCCCC", "tall", "GroupHead LineA LineB LineC|LineD GroupEnd GroupHead LineE LineF|LineG GroupEnd GroupHead LineH LineI|LineJ LineK GroupEnd")]
    [InlineData(3, "ABBBBCCCCC", "reset", "GroupHead LineA GroupEnd|GroupHead LineB LineC LineD|LineE GroupEnd|GroupHead LineF LineG LineH|LineI LineJ GroupEnd|LastBand")]
    public async Task VisibleRecordLimitKeepsEachHeadingAndFooterWithItsRecords(short limit, string tiers, string variant, string expected)
    {
        Assert.Equal(expected, await Pages(limit, tiers, variant));
    }
}
