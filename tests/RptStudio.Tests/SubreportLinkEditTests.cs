using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ControlTests
{
    [Fact]
    public async Task ChangingOnePlacementLinkPreservesTheSharedChildAndPrintsItsNewParentValue()
    {
        byte[] original = CreateLinkedSubreportSample();
        var doc = ReportDocument.Open(original);
        var byName = Placement(doc, "ByName");
        var oldLink = Assert.Single(byName.SubreportLinks!);
        Assert.Equal((ChildKey, CustomerTable + ".CustomerName", (byte)11), (oldLink.Parameter, oldLink.Source, oldLink.Type));
        // A number can create its own link parameter, but it cannot feed the existing String parameter.
        Assert.DoesNotContain(doc.Layout.SubreportLinkFields!, field => field.ParameterType == oldLink.Type && field.Source.EndsWith(".CustomerID"));
        Assert.Throws<ArgumentException>(() => doc.SetSubreportLink(new(byName.Id, ChildKey, CustomerTable + ".CustomerID")));
        var change = new SubreportLinkChange(byName.Id, ChildKey, CustomerTable + ".CustomerCity");
        Assert.Equal(original, doc.SetSubreportLink(change with { Source = oldLink.Source }));
        var heading = Placement(doc, "Text1");
        var edit = new NativeEdit(doc.Layout.Revision!, new DesignChanges { Labels = { [heading.Id] = "Parent orders" } },
            SetSubreportLink: change);
        var saved = edit.Apply(doc);
        var reopened = ReportDocument.Open(saved);
        Assert.Equal("Parent orders", Placement(reopened, "Text1").Text);
        Assert.Equal(change.Source, Assert.Single(Placement(reopened, "ByName").SubreportLinks!).Source);
        Assert.Equal(Placement(doc, "ByCity").SubreportLinks, Placement(reopened, "ByCity").SubreportLinks);
        Assert.Throws<InvalidDataException>(() => edit.Apply(reopened));
        foreach (var name in new[] { "Contents", "PromptManager" })
            Assert.Equal(NativeReportFixture.StreamBytes(original, "Subdocument 7", name), NativeReportFixture.StreamBytes(saved, "Subdocument 7", name));
        var rows = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json")));
        var printed = await PrintedReport.RenderAsync(saved, rows);
        var page = PrintedReport.ReadPage(printed.Pdf, 1);
        Assert.Equal(1, page.Count);
        Assert.Contains("Parent orders", page.Text);
        Assert.Equal(2, Regex.Matches(page.Text, "LineAlt").Count);
        Assert.DoesNotMatch("LineOne|LineTwo|Orphan", page.Text);
        Assert.Equal(new[] { "1", "1", "0", "0" }, Regex.Matches(page.Text, @"(?m)^[ \t]*(\d+)[ \t]*\r?$").Select(m => m.Groups[1].Value));
    }

    [Theory]
    [InlineData("ByName", "Child key", "CustomerID")]
    [InlineData("ByName", "Child key", "MissingField")]
    [InlineData("ByName", "Another parameter", "CustomerCity")]
    [InlineData("Text1", "Child key", "CustomerCity")]
    public void ChangingALinkRequiresAMatchingPlacementParameterAndCompatibleField(string name, string parameter, string field)
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        Assert.Throws<ArgumentException>(() => doc.SetSubreportLink(new(Placement(doc, name).Id, parameter, CustomerTable + "." + field)));
    }

    [Fact]
    public void AShortLinkOrASlotWhichDisagreesWithItsNameRemainsReadOnly()
    {
        var legacy = ReportDocument.Open(CreateLinkedSubreportSample("ByName", "ByCity", 6500));
        Assert.Null(Placement(legacy, "ByName").SubreportLinks);
        Assert.Null(legacy.Layout.SubreportLinkFields);
        var damaged = NativeReportFixture.ReplaceContents(CreateLinkedSubreportSample(), "", envelope =>
        {
            byte[] payload = ContentsCodec.Decode(envelope);
            var link = TslvReader.ReadAll(payload).First(r => r.Tag == 262);
            link.ReadMutf8String(2, out int used);
            payload[link.StreamOffset + 8 + 2 + used + 2] ^= 1;
            return ContentsCodec.Encode(payload, envelope);
        });
        var reopened = ReportDocument.Open(damaged);
        Assert.Null(Placement(reopened, "ByName").SubreportLinks);
        Assert.Single(Placement(reopened, "ByCity").SubreportLinks!);
        Assert.Throws<ArgumentException>(() => reopened.SetSubreportLink(new(Placement(reopened, "ByName").Id, ChildKey, CustomerTable + ".CustomerCity")));
    }

    [Fact]
    public void RebindingAFilteredLinkPreservesItsChildFieldHandleAndEveryOtherRecordByte()
    {
        var source = NativeReportFixture.ReplaceContents(CreateLinkedSubreportSample(), "", envelope =>
        {
            byte[] payload = ContentsCodec.Decode(envelope);
            var link = TslvReader.ReadAll(payload).First(r => r.Tag == 262);
            var withHandle = Frame(262, [..link.Data.AsSpan(0, link.Data.Length - 2), 0, 0, 0, 0, 4]);
            return ContentsCodec.Encode([..payload.AsSpan(0, link.StreamOffset), ..withHandle, ..payload.AsSpan(link.StreamOffset + 8 + link.Data.Length)], envelope);
        });
        var doc = ReportDocument.Open(source);
        Assert.False(Assert.Single(Placement(doc, "ByName").SubreportLinks!).CanRemove);
        Assert.Throws<ArgumentException>(() => doc.SetSubreportLink(new(Placement(doc, "ByName").Id, ChildKey, null, "Remove")));
        var saved = doc.SetSubreportLink(new(Placement(doc, "ByName").Id, ChildKey, CustomerTable + ".CustomerCountry"));
        var before = TslvReader.ReadAll(NativeReportFixture.Payload(source));
        var after = TslvReader.ReadAll(NativeReportFixture.Payload(saved));
        int edited = before.FindIndex(r => r.Tag == 262);
        Assert.Equal(before.Count, after.Count);
        for (int i = 0; i < before.Count; i++)
        {
            Assert.Equal((before[i].Tag, before[i].Schema), (after[i].Tag, after[i].Schema));
            if (i != edited) Assert.Equal(before[i].Data, after[i].Data);
        }
        Assert.Equal(before[edited].Data[..2], after[edited].Data[..2]);
        Assert.Equal(before[edited].Data[^5..], after[edited].Data[^5..]);
        Assert.Equal(CustomerTable + ".CustomerCountry", Assert.Single(Placement(ReportDocument.Open(saved), "ByName").SubreportLinks!).Source);
    }

    private static LayoutObject Placement(ReportDocument doc, string name) =>
        doc.Layout.Sections.SelectMany(section => section.Objects).Single(obj => obj.Name == name);
}
