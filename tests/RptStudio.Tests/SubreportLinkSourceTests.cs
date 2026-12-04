using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ControlTests
{
    private const string PlacementCity = "Placement city", ReportKey = "Report key";

    public static byte[] CreateLinkSourcesSample() => LinkSourcesSample(PlacementCity);

    [Fact]
    public void ThePublicLinkSourcesSampleMatchesItsGenerator() =>
        Assert.Equal(CreateLinkSourcesSample(), File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkSources.rpt")));

    private static byte[] LinkSourcesSample(string formulaName)
    {
        byte[] original = CreateLinkedSubreportSample();
        byte[] envelope = NativeReportFixture.StreamBytes(original);
        byte[] payload = ContentsCodec.Decode(envelope);
        var records = TslvReader.ReadAll(payload);
        var manager = records.Single(r => r.Tag == 111);
        var counts = manager.ParseChildren()[0].Data;
        void AddField(int offset)
        {
            int before = BinaryPrimitives.ReadUInt16BigEndian(counts.AsSpan(offset));
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(manager.StreamOffset + 16 + offset), (ushort)((before + 1) ^ 0x0101));
        }
        AddField(4);
        AddField(12);
        var declarations = records.Where(r => r.Tag == 115).ToArray();
        int city = Array.FindIndex(declarations, r => r.ParseChildren()[0].ParseChildren()[0].ReadMutf8String(0, out _) == "CustomerCity");
        if (city < 0) throw new InvalidDataException("The base sample needs a declared CustomerCity field.");
        byte[] Header(string name) => Frame(113, [..Str(name), 11, ..new byte[11]]);
        string source = CustomerTable + ".CustomerCity";
        byte[] formula = Frame(119, [..Frame(118, [..Header(formulaName), ..U16(1), ..Str(source), 0, ..U16(city),
            ..Str("{" + source + "}"), ..new byte[20]]), ..new byte[4]]);
        byte[] parameter = StringParameterDefinition(Header(ReportKey), ReportKey, "Customer key", CustomerPromptId, false, engineId: 8);
        int firstSpecial = records.First(r => r.Tag == 120).StreamOffset;
        int end = records.First(r => r.Tag == 112).StreamOffset;
        byte[] revised = [..payload.AsSpan(0, firstSpecial), ..formula, ..payload.AsSpan(firstSpecial, end - firstSpecial), ..parameter, ..payload.AsSpan(end)];
        byte[] design = NativeReportFixture.ReplaceContents(original, "", _ => ContentsCodec.Encode(revised, envelope));
        using var file = new MemoryStream();
        file.Write(design);
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
            WriteStringPrompt(root, envelope, ReportKey, CustomerPromptId);
        return file.ToArray();
    }

    [Theory]
    [InlineData("CustomerName")]
    [InlineData("Placement.City")]
    public async Task PrintingAFormulaLinkUsesItsSavedExpressionWhenTheNameLooksLikeADatabaseField(string formulaName)
    {
        var doc = ReportDocument.Open(LinkSourcesSample(formulaName));
        byte[] bytes = doc.SetSubreportLink(new(Placement(doc, "ByName").Id, ChildKey, "@" + formulaName));
        var data = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json")));
        var pdf = await PrintedReport.RenderAsync(bytes, data);
        string text = PrintedReport.ReadPage(pdf.Pdf, 1).Text;
        Assert.Equal("1,1,0,0", string.Join(",", Regex.Matches(text, @"(?m)^[ \t]*(\d+)[ \t]*\r?$").Select(m => m.Groups[1].Value)));
        Assert.DoesNotMatch("LineOne|LineTwo|Orphan", text);
    }

    [Theory]
    [InlineData("@Placement city", 1, "1,1,0,0")]
    [InlineData("?Report key", 5, "2,1,2,0")]
    public async Task FormulaAndParameterSourcesWriteTheirOwnPoolAndPrintItsValue(string source, int pool, string counts)
    {
        byte[] file = CreateLinkSourcesSample();
        var doc = ReportDocument.Open(file);
        var original = Placement(doc, "ByName");
        var offered = Assert.Single(doc.Layout.SubreportLinkFields!, f => f.Source == source);
        Assert.Equal((pool, 0, 11), ((int)offered.Pool, offered.Slot, (int)offered.Type));
        var change = new SubreportLinkChange(original.Id, ChildKey, source);
        byte[] bytes = doc.SetSubreportLink(change);
        var reopened = ReportDocument.Open(bytes);
        Assert.Equal(source, Assert.Single(Placement(reopened, "ByName").SubreportLinks!).Source);
        Assert.Equal(Placement(doc, "ByCity").SubreportLinks, Placement(reopened, "ByCity").SubreportLinks);
        foreach (string stream in new[] { "Contents", "PromptManager" })
            Assert.Equal(NativeReportFixture.StreamBytes(file, "Subdocument 7", stream), NativeReportFixture.StreamBytes(bytes, "Subdocument 7", stream));
        Assert.Equal(NativeReportFixture.StreamBytes(file, "", "PromptManager"), NativeReportFixture.StreamBytes(bytes, "", "PromptManager"));
        var row = TslvReader.ReadAll(NativeReportFixture.Payload(bytes)).First(r => r.Tag == 262);
        Assert.Equal(source, row.ReadMutf8String(2, out int used));
        Assert.Equal(new byte[] { (byte)pool, 0, 0, 0, 1 }, row.Data[(2 + used)..]);
        byte[] removed = reopened.SetSubreportLink(change with { Source = null, Action = "Remove" });
        Assert.Equal(NativeReportFixture.Payload(bytes), NativeReportFixture.Payload(ReportDocument.Open(removed).SetSubreportLink(change with { Action = "Add" })));
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json")))!.AsObject();
        data["parameters"] = new JsonObject { [ReportKey] = "ParentA" };
        var pdf = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(data));
        string text = PrintedReport.ReadPage(pdf.Pdf, 1).Text;
        Assert.DoesNotContain("Orphan", text);
        Assert.Equal(counts, string.Join(",", Regex.Matches(text, @"(?m)^[ \t]*(\d+)[ \t]*\r?$").Select(m => m.Groups[1].Value)));
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(2, 1)]
    public void AFormulaOrParameterNameCannotSubstituteForItsNativePoolOrSlot(int handleOffset, byte mask)
    {
        var doc = ReportDocument.Open(CreateLinkSourcesSample());
        var byName = Placement(doc, "ByName");
        byte[] linked = doc.SetSubreportLink(new(byName.Id, ChildKey, "@" + PlacementCity));
        byte[] invalid = NativeReportFixture.ReplaceContents(linked, "", envelope =>
        {
            var bytes = ContentsCodec.Decode(envelope);
            var row = TslvReader.ReadAll(bytes).First(r => r.Tag == 262);
            row.ReadMutf8String(2, out int used);
            int handle = row.StreamOffset + 8 + 2 + used;
            bytes[handle + handleOffset] ^= mask;
            return ContentsCodec.Encode(bytes, envelope);
        });
        var reopened = ReportDocument.Open(invalid);
        Assert.Null(Placement(reopened, "ByName").SubreportLinks);
        Assert.Single(Placement(reopened, "ByCity").SubreportLinks!);
        Assert.Throws<ArgumentException>(() => reopened.SetSubreportLink(new(byName.Id, ChildKey, "?" + ReportKey)));
    }

    [Fact]
    public async Task AnUnansweredParentParameterCannotBypassTheChildRowFilter()
    {
        var doc = ReportDocument.Open(CreateLinkSourcesSample());
        byte[] linked = doc.SetSubreportLink(new(Placement(doc, "ByName").Id, ChildKey, "?" + ReportKey));
        var data = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json")));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(linked, data));
        Assert.Contains("ByName", error.Message);
        Assert.Contains(ReportKey, error.Message);
        Assert.Contains("parameters", error.Message, StringComparison.Ordinal);
        Assert.NotEmpty((await PrintedReport.RenderAsync(linked, JsonSerializer.SerializeToElement(new { }))).Pdf);
    }

    [Theory]
    [InlineData(false, "3,1,3,0")]
    [InlineData(true, "2,1,2,0")]
    public async Task AnOptionalChildLinkUsesTheActualParentValueAndKeepsTheOtherPredicate(bool savedDefault, string counts)
    {
        var doc = ReportDocument.Open(CreateLinkSourcesSample());
        byte[] linked = doc.SetSubreportLink(new(Placement(doc, "ByName").Id, ChildKey, "?" + ReportKey));
        using var file = new MemoryStream(linked);
        var report = RptParser.Parse(file).Report!;
        if (savedDefault)
        {
            int index = report.Fields.FindIndex(p => p is ParameterField && p.Name == ReportKey);
            report.Fields[index] = new ParameterField { Name = ReportKey, DataType = "String", DefaultValue = "ParentA" };
        }
        var child = report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Single(s => s.Name == "ByName").Report!;
        child.RecordSelectionFormula = $"{{{CustomerTable}.CustomerID}} < 14 And (Not HasValue({{?{ChildKey}}}) Or {{{CustomerTable}.CustomerCity}} = {{?{ChildKey}}})";
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json")))!.AsObject();
        Assert.Equal(counts, await ChildPrintCounts(report, data));
    }

    [Fact]
    public async Task AnUnresolvableStoredLinkCannotBypassTheChildRowFilter()
    {
        var doc = ReportDocument.Open(CreateLinkSourcesSample());
        byte[] linked = doc.SetSubreportLink(new(Placement(doc, "ByName").Id, ChildKey, "@" + PlacementCity));
        byte[] invalid = NativeReportFixture.ReplaceContents(linked, "", envelope =>
        {
            var bytes = ContentsCodec.Decode(envelope);
            var row = TslvReader.ReadAll(bytes).First(r => r.Tag == 262);
            row.ReadMutf8String(2, out int used);
            byte[] replacement = Frame(262, [..row.Data[..2], ..Str("@Missing"), ..row.Data[(2 + used)..]]);
            return ContentsCodec.Encode([..bytes.AsSpan(0, row.StreamOffset), ..replacement, ..bytes.AsSpan(row.StreamOffset + 8 + row.Data.Length)], envelope);
        });
        var data = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json")));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(invalid, data));
        Assert.Contains("@Missing", error.Message);
        Assert.Contains("ByName", error.Message);
    }
}
