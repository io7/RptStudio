using System.Buffers.Binary;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class NativeGroupInsertionTests
{
    private static byte[] Sample(string name = "BasicSyntax.rpt") => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static readonly NewGroup Group = new("", "customer.tier", "Ascending", "customer.credit_limit");

    [Theory]
    [InlineData("Ascending", "Key", "50.00", "Strategic", "75.00")]
    [InlineData("Descending", "Strategic", "75.00", "Key", "50.00")]
    public async Task LiveNameAndScopedSumPrintInTheRequestedOrder(string order, string first, string subtotal, string second, string other)
    {
        var original = Sample();
        var doc = ReportDocument.Open(original);
        Assert.Equal(new[] { "customer.account_code", "customer.credit_limit", "customer.name", "customer.tier" }, doc.Layout.GroupFields);
        Assert.Equal(new[] { Group.SumField! }, doc.Layout.GroupSumFields);
        var grouped = doc.InsertGroup(Group with { Order = order });
        var layout = ReportDocument.Open(grouped).Layout;
        var group = Assert.Single(layout.Groups);
        Assert.Equal((Group.Field, order, true), (group.Field, group.Order, group.CanEditOrder));
        Assert.Contains("customer.name", layout.GroupFields);
        Assert.Equal("GroupName1", Assert.Single(layout.Sections[group.HeaderSection].Objects).Name);
        Assert.Equal("GroupSum1", Assert.Single(layout.Sections.Single(s => s.Name.StartsWith("Group footer")).Objects).Name);

        var rows = JsonSerializer.Deserialize<JsonElement>(Sample("CustomerGroups.json"));
        var result = await PrintedReport.RenderAsync(grouped, rows);
        var text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Matches($@"(?s){first}.*{Regex.Escape(subtotal)}\s+{second}.*{Regex.Escape(other)}\s*$", text);
        Assert.True(text.IndexOf("Alpha", StringComparison.Ordinal) < text.IndexOf("Cedar", StringComparison.Ordinal));
        Assert.Contains("Birch", text);

        // Ignore only the inserted records and the two updated counts. Every other
        // pre-existing record, including the wrapped Basic syntax formulas, must be byte-identical.
        var before = TslvReader.ReadAll(Payload(original));
        var after = TslvReader.ReadAll(Payload(grouped));
        int start = after.FindIndex(r => r.Tag == 136), end = after.FindIndex(start, r => r.Tag == 137);
        after.RemoveRange(start, end - start + 1);
        int managerEnd = after.FindIndex(r => r.Tag == 112);
        after.RemoveRange(managerEnd - 2, 2); // scoped summary and live group-name declaration
        int formulaIndex = after.FindIndex(r => r.Tag == 120) - 1;
        var formula = after[formulaIndex].ParseChildren()[0];
        var resultType = formula.ParseChildren()[0];
        int dependency = 8 + resultType.Data.Length + 2;
        Assert.Equal("Group #1 Order", resultType.ReadMutf8String(0, out _));
        Assert.Equal("customer.tier", formula.ReadMutf8String(dependency, out int nameSize));
        Assert.Equal(2, formula.ReadInt16BE(dependency + nameSize + 1)); // tier's database-pool slot
        after.RemoveAt(formulaIndex);
        var expected = before.Single(r => r.Tag == 111).ParseChildren()[0].Data;
        var actual = after.Single(r => r.Tag == 111).ParseChildren()[0].Data;
        Assert.Equal(expected[5] + 1, actual[5]);
        Assert.Equal(1, actual[9]); Assert.Equal(1, actual[11]);
        Assert.Equal(before.Select(r => (r.Tag, r.Schema)), after.Select(r => (r.Tag, r.Schema)));
        var oldSetup = before.Single(r => r.Tag == 102);
        var newSetup = after.Single(r => r.Tag == 102);
        Assert.Equal(3, oldSetup.ReadInt16BE(41)); Assert.Equal(4, newSetup.ReadInt16BE(41));
        Assert.Equal(1, oldSetup.Data.Zip(newSetup.Data).Count(b => b.First != b.Second));
        Assert.Equal(before.Where(r => r.Tag is not (111 or 102)).Select(r => Convert.ToHexString(r.Data)),
            after.Where(r => r.Tag is not (111 or 102)).Select(r => Convert.ToHexString(r.Data)));
        Assert.Equal(StreamBytes(original, name: "QESession"), StreamBytes(grouped, name: "QESession"));
    }

    [Fact]
    public void ADatabaseSchemaFieldCanGroupOnlyAfterAPlacementCreatesItsNativeDeclaration()
    {
        const string source = "customer.currency_code";
        var doc = ReportDocument.Open(Sample());
        Assert.Contains(source, doc.Layout.DatabaseFields);
        Assert.DoesNotContain(source, doc.Layout.GroupFields);
        Assert.Throws<ArgumentException>(() => doc.InsertGroup(Group with { Field = source }));
        var field = new NewControl("", 0, "Field", "Currency", new(0, 0, 720, 240)) { Binding = source };
        var declared = ReportDocument.Open(doc.InsertControl(field));
        Assert.Contains(source, declared.Layout.GroupFields);
        var saved = declared.InsertGroup(Group with { Field = source });
        Assert.Equal(source, Assert.Single(ReportDocument.Open(saved).Layout.Groups).Field);
    }

    [Fact]
    public void EmptyFooterContainsNoSummaryAndDoesNotAllocateASummarySlot()
    {
        var doc = ReportDocument.Open(Sample());
        var saved = doc.InsertGroup(Group with { SumField = null });
        var layout = ReportDocument.Open(saved).Layout;
        var footer = layout.Sections.Single(s => s.Name.StartsWith("Group footer"));
        Assert.Empty(footer.Objects);
        Assert.True(footer.CanInsert);
        int index = layout.Sections.ToList().IndexOf(footer);
        var filled = ReportDocument.Open(saved).InsertControl(new("", index, "Text", "FooterText", new(0, 0, 500, 200), "Subtotal"));
        Assert.Equal("Subtotal", Assert.Single(ReportDocument.Open(filled).Layout.Sections[index].Objects).Text);
        var records = TslvReader.ReadAll(Payload(saved));
        Assert.DoesNotContain(records, r => r.Tag == 127);
        Assert.Equal(0, records.Single(r => r.Tag == 111).ParseChildren()[0].ReadInt16BE(8));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditingAnOlderGroupRestoresOnlyTheKnownIncompleteCondition(bool differentCondition)
    {
        var grouped = ReportDocument.Open(Sample()).InsertGroup(Group);
        byte[] ReadCondition(byte[] file) => TslvReader.ReadAll(Payload(file)).Single(r => r.Tag == 229).Data;
        var complete = ReadCondition(grouped);
        Assert.Equal(new byte[13], complete[^13..]);
        var old = complete[..^13];
        if (differentCondition)
        {
            // A different specified-order label has the same length and the same final empty reference.
            int others = old.AsSpan().IndexOf("Others"u8);
            Assert.InRange(others, 1, old.Length - 6);
            old[others] = (byte)'A';
        }
        byte[] legacy = ReplaceContents(grouped, "", encoded =>
        {
            var body = ContentsCodec.Decode(encoded);
            var record = TslvReader.ReadAll(body).Single(r => r.Tag == 229);
            byte[] frame = NativeControlWriter.Frame(229, old);
            return ContentsCodec.Encode([.. body.AsSpan(0, record.StreamOffset), .. frame,
                .. body.AsSpan(record.StreamOffset + 8 + complete.Length)], encoded);
        });
        var report = ReportDocument.Open(legacy);
        Assert.Equal(legacy, report.SaveDesign(new()));
        int footer = report.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith("Group footer"));
        var saved = report.InsertControl(new("", footer, "Text", "FooterNote", new(0, 0, 500, 200), "Total"));
        Assert.Equal(differentCondition ? old : complete, ReadCondition(saved));
        Assert.Equal(Group.Field, Assert.Single(ReportDocument.Open(saved).Layout.Groups).Field);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingBoxReachesItsOriginalFooterWithBothCoordinateWidths(bool wide)
    {
        byte[] point = wide ? [0x80, 0, 0xc3, 0x50, 1, 44] : [0x12, 0x34, 1, 44];
        var original = WithBoxEndpoint(3, point);
        var doc = ReportDocument.Open(original);
        int oldTarget = Array.FindIndex(doc.Layout.Sections.ToArray(), s => s.Name == "Report footer");
        Assert.Equal(3, oldTarget);
        var saved = doc.InsertGroup(Group);
        var opened = ReportDocument.Open(saved);
        int newTarget = Array.FindIndex(opened.Layout.Sections.ToArray(), s => s.Name == "Report footer");
        Assert.Equal(5, newTarget);
        var before = DrawingTail(original);
        var after = DrawingTail(saved);
        Assert.Equal(oldTarget, BinaryPrimitives.ReadUInt16BigEndian(before));
        Assert.Equal(newTarget, BinaryPrimitives.ReadUInt16BigEndian(after));
        Assert.Equal(before[2..], after[2..]);
        Assert.Equal(point, after[2..^2]);
    }

    [Fact]
    public void UnboundEndpointOrInvalidCensusDisablesInsertionWithoutChangingSource()
    {
        var invalidPool = ReplaceContents(Sample(), "", stored =>
        {
            var bytes = ContentsCodec.Decode(stored);
            var manager = TslvReader.ReadAll(bytes).Single(r => r.Tag == 111);
            bytes[manager.StreamOffset + 16 + 7] ^= 1;
            return ContentsCodec.Encode(bytes, stored);
        });
        var invalidAreas = ReplaceContents(Sample(), "", stored =>
        {
            var bytes = ContentsCodec.Decode(stored);
            var setup = TslvReader.ReadAll(bytes).Single(r => r.Tag == 102);
            bytes[setup.StreamOffset + 8 + 42] ^= 1;
            return ContentsCodec.Encode(bytes, stored);
        });
        foreach (var source in new[] { WithBoxEndpoint(500, [0, 35, 0, 60]), invalidPool, invalidAreas })
        {
            var doc = ReportDocument.Open(source);
            Assert.Empty(doc.Layout.GroupFields);
            Assert.Empty(doc.Layout.GroupSumFields);
            Assert.Throws<ArgumentException>(() => doc.InsertGroup(Group));
            Assert.Equal(source, doc.SaveDesign(new()));
        }
    }

    [Fact]
    public void ChildGroupAddressesOnlyTheEmbeddedNativeDefinition()
    {
        var original = ControlTests.Fixture();
        var doc = ReportDocument.Open(original);
        var sub = Assert.Single(doc.Layout.Subreports);
        string field = Assert.Single(sub.Layout.GroupFields, s => s.EndsWith(".CustomerCity"));
        var saved = doc.InsertGroup(new(sub.Id, field, "Descending"));
        var child = Assert.Single(ReportDocument.Open(saved).Layout.Subreports);
        var group = Assert.Single(child.Layout.Groups);
        Assert.Equal((sub.Id + ":g0", field, "Descending"), (group.Id, group.Field, group.Order));
        Assert.Equal(StreamBytes(original), StreamBytes(saved));
        Assert.Equal(StreamBytes(original, "Subdocument 7", "Opaque"), StreamBytes(saved, "Subdocument 7", "Opaque"));
        Assert.Throws<ArgumentException>(() => doc.InsertGroup(Group with { Scope = sub.Id }));
    }

    [Fact]
    public void PendingEditsAreAtomicAndInvalidFieldsDuplicateInsertionsAndStaleRevisionsAreRejected()
    {
        var source = Sample();
        var doc = ReportDocument.Open(source);
        var moved = doc.Layout.Sections.SelectMany(s => s.Objects).First(o => o.Kind == "Field" && o.CanSetBounds);
        var bounds = moved.Bounds with { Left = moved.Bounds.Left + 12 };
        var edit = new NativeEdit(doc.Layout.Revision!, new() { Bounds = { [moved.Id] = bounds } }, InsertGroup: Group);
        var saved = ReportDocument.Open(edit.Apply(doc));
        Assert.Equal(bounds, saved.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == moved.Name).Bounds);
        Assert.Throws<InvalidDataException>(() => edit.Apply(saved));
        var nested = saved.InsertGroup(Group);
        Assert.Equal(2, ReportDocument.Open(nested).Layout.Groups.Count);
        foreach (var invalid in new[] { Group with { Field = "tier" }, Group with { SumField = "customer.name" },
            Group with { Field = "{customer.tier}" }, Group with { Scope = "/1" }, Group with { Order = "Specified" } })
            Assert.Throws<ArgumentException>(() => (edit with { InsertGroup = invalid }).Apply(doc));
        Assert.Throws<ArgumentException>(() => (edit with { Insert = new("", 0, "Text", "A", new(0, 0, 300, 100)) }).Apply(doc));
        Assert.Equal(source, doc.SaveDesign(new()));
    }

    private static byte[] WithBoxEndpoint(int section, byte[] coords) => ReplaceContents(Sample(), "", stored =>
    {
        byte[] payload = ContentsCodec.Decode(stored);
        var wrapper = TslvReader.ReadAll(payload).Single(r => r.Tag == 172);
        var drawing = wrapper.ParseChildren()[0];
        int endpoint = 8 + drawing.ParseChildren()[0].Data.Length;
        byte[] body = NativeControlWriter.Frame(169, [..drawing.Data[..endpoint], ..NativeControlWriter.UInt16(section), ..coords, ..drawing.Data[^2..]]);
        byte[] frame = NativeControlWriter.Frame(172, [..body, ..wrapper.Data[(8 + drawing.Data.Length)..]]);
        return ContentsCodec.Encode([..payload[..wrapper.StreamOffset], ..frame, ..payload[(wrapper.StreamOffset + 8 + wrapper.Data.Length)..]], stored);
    });

    private static byte[] DrawingTail(byte[] file)
    {
        var drawing = TslvReader.ReadAll(Payload(file)).Single(r => r.Tag == 172).ParseChildren()[0];
        return drawing.Data[(8 + drawing.ParseChildren()[0].Data.Length)..];
    }
}
