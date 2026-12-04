using System.Buffers.Binary;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    private const string CustomerTable = "CReport_Models_Customer";
    private const string ChildKey = "Child key";

    // Both detail placements refer to the same embedded document. Their native
    // link records feed its parameter from different columns of the parent row.
    public static byte[] CreateLinkedSubreportSample() => CreateLinkedSubreportSample("ByName", "ByCity", 6500, fullLinks: true);

    internal static byte[] CreateLinkedSubreportSample(string namePlacement, string cityPlacement, int cityWidth, bool fullLinks = false)
    {
        byte[] source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt"));
        using var file = new MemoryStream();
        file.Write(source);
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        {
            using var contents = root.OpenStream("Contents");
            byte[] envelope = new byte[(int)contents.Length];
            contents.ReadExactly(envelope);
            byte[] original = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(original);
            var sections = ReportDocument.Open(source).Layout.Sections;
            int details = sections.Single(s => s.Name == "Details").FileIndex;
            int footer = sections.Single(s => s.Name == "Report footer").FileIndex;
            byte[] ObjectHeader(string name, int width, int height) =>
                Frame(158, [..I32(width), ..I32(height), ..new byte[8], ..Str(name)]);
            byte[] Placement(string name, string field, int top, int width) => [
                ..Frame(163, [..ObjectHeader(name, width, 500), ..I32(7), ..U16(1), ..new byte[14]]),
                ..Frame(190, [..U16(0), ..U16(top)]),
                ..Link(field),
                ..Frame(164)];
            byte[] Link(string field)
            {
                byte[] reference = [..U16(7), ..Str(CustomerTable + "." + field)];
                if (!fullLinks) return Frame(262, reference);
                var declarations = records.Where(r => r.Tag == 115).ToList();
                int slot = declarations.FindIndex(r => r.ParseChildren()[0].ParseChildren()[0].ReadMutf8String(0, out _) == field);
                if (slot < 0) throw new InvalidDataException("The source field has no native slot.");
                return [..Frame(260, Frame(259, U16(1))),
                    ..Frame(262, [..reference, 0, ..U16(slot), ..U16(1)]), ..Frame(261)];
            }
            var parent = AddObjects(original, details, 2400, 2,
                [..Placement(namePlacement, "CustomerName", 500, 6500), ..Placement(cityPlacement, "CustomerCity", 1400, cityWidth)]);
            var edited = ContentsCodec.Encode(parent, envelope);
            contents.SetLength(0);
            contents.Position = 0;
            contents.Write(edited);

            var first = records[0];
            first.ReadMutf8String(7, out int oldNameLength);
            byte[] title = Frame(100, [..first.Data.AsSpan(0, 7), ..Str("OrderLines.rpt"), ..first.Data.AsSpan(7 + oldNameLength)]);
            int fieldEnd = records.First(r => r.Tag == 112).StreamOffset;
            int area = records.First(r => r.Tag is 130 or 132 or 134).StreamOffset;
            byte[] FieldHeader(string name, byte type) => Frame(113, [..Str(name), type, ..new byte[11]]);
            const string promptId = "crobj://{46832ef1-dfe5-453a-944d-1180533ef44a}";
            byte[] parameter = fullLinks ? StringParameterDefinition(FieldHeader(ChildKey, 11), ChildKey, "Parent key", promptId, false)
                : Frame(122, [..FieldHeader(ChildKey, 11), ..U16(7), ..Str("Parent key"), ..new byte[72]]);
            string sourceField = CustomerTable + ".CustomerCity";
            byte[] expression = Frame(118, [..FieldHeader("Record Selection", 8), ..U16(2),
                ..Str(sourceField), 0, 0, 0, ..Str("?" + ChildKey), 0, 0, 0,
                ..Str("{" + sourceField + "} = {?" + ChildKey + "}"), ..new byte[20]]);
            byte[] selection = Frame(119, [..expression, ..new byte[4]]);
            var child = root.CreateStorage("Subdocument 7");
            child.CreationTime = child.ModifiedTime = DateTime.FromFileTimeUtc(0);
            int next = records[1].StreamOffset;
            byte[] childDesign = [..title, ..original.AsSpan(next, fieldEnd - next), ..parameter,
                ..original.AsSpan(fieldEnd, area - fieldEnd), ..selection, ..original.AsSpan(area)];
            if (fullLinks)
            {
                int manager = records.Single(r => r.Tag == 111).StreamOffset + title.Length - next;
                // Parameter count in the field manager's nested census (111/110).
                BinaryPrimitives.WriteUInt16BigEndian(childDesign.AsSpan(manager + 16 + 12), 1 ^ 0x0101);
            }
            byte[] summary = [..Frame(159, [..ObjectHeader("LineCount", 2600, 300),
                ..Str("Count of " + CustomerTable + ".CustomerID"), ..new byte[15]]),
                ..Frame(190, [..U16(0), ..U16(0)]), ..Frame(160)];
            using (var childContents = child.CreateStream("Contents"))
                childContents.Write(ContentsCodec.Encode(AddObjects(childDesign, footer, 350, 1, summary), envelope));
            if (fullLinks) WriteStringPrompt(child, envelope, ChildKey, promptId);
        }
        return file.ToArray();
    }

    private static byte[] AddObjects(byte[] design, int index, int minimumHeight, int count, byte[] objects)
    {
        var section = NativeSection.Read(design, TslvReader.ReadAll(design))[index];
        byte[] output = [..design.AsSpan(0, section.End), ..objects, ..design.AsSpan(section.End)];
        var header = output.AsSpan(section.Header, 8);
        for (int i = 0; i < header.Length; i++) header[i] ^= section.Mask;
        int height = BinaryPrimitives.ReadInt32BigEndian(header);
        if (Math.Abs((long)height) < minimumHeight)
            BinaryPrimitives.WriteInt32BigEndian(header, height < 0 ? -minimumHeight : minimumHeight);
        BinaryPrimitives.WriteUInt16BigEndian(header[6..], checked((ushort)(BinaryPrimitives.ReadUInt16BigEndian(header[6..]) + count)));
        for (int i = 0; i < header.Length; i++) header[i] ^= section.Mask;
        return output;
    }

    [Fact]
    public void PublicFixtureReproducesBothNativeLinksToTheSharedChild()
    {
        var sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.rpt"));
        Assert.Equal(CreateLinkedSubreportSample(), sample);
        using var stream = new MemoryStream(sample);
        var model = RptParser.Parse(stream).Report!;
        var placements = model.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().ToArray();
        Assert.Equal(new[] { "ByName", "ByCity" }, placements.Select(p => p.Name));
        Assert.All(placements, p => Assert.Equal("OrderLines.rpt", p.ReportName));
        Assert.Equal(new[] { CustomerTable + ".CustomerName", CustomerTable + ".CustomerCity" },
            placements.Select(p => p.Links[ChildKey]));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TwoPlacementsFilterTheSameNamedChildSeparatelyForEachParent(bool reverse, bool useStorageScope)
    {
        var sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.rpt"));
        var native = ReportDocument.Open(sample);
        var child = Assert.Single(native.Layout.Subreports);
        var heading = Assert.Single(child.Layout.Sections.SelectMany(s => s.Objects), o => o.Editable && o.Text == "Customers List");
        var template = native.SaveDesign(new DesignChanges { Labels = { [heading.Id] = "Order lines" } });
        var reopened = ReportDocument.Open(template);
        var savedChild = Assert.Single(reopened.Layout.Subreports);
        Assert.Equal("Order lines", savedChild.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Id == heading.Id).Text);
        var input = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json")));
        var rows = input.GetProperty("rows").EnumerateArray();
        var children = input.GetProperty("subreports");
        if (useStorageScope) children = JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { ["/7"] = children.GetProperty("OrderLines") });
        var data = JsonSerializer.SerializeToElement(new { rows = reverse ? rows.Reverse() : rows.AsEnumerable(), subreports = children });
        var printed = await PrintedReport.RenderAsync(template, data);
        var first = PrintedReport.ReadPage(printed.Pdf, 1);
        var pages = Enumerable.Range(1, first.Count).Select(n => n == 1 ? first.Text : PrintedReport.ReadPage(printed.Pdf, n).Text);
        string text = string.Join("\n", pages);
        var sections = text.Split("Order lines", StringSplitOptions.None);
        Assert.Equal(5, sections.Length); // Two placements for each of two parents, including both empty headings.
        int firstMatch = reverse ? 3 : 1;
        Assert.Contains(reverse ? "ParentB" : "ParentA", sections[0]);
        Assert.Contains(reverse ? "ParentA" : "ParentB", sections[2]);
        Assert.Contains("LineOne", sections[firstMatch]);
        Assert.Contains("LineTwo", sections[firstMatch]);
        Assert.Contains("LineAlt", sections[firstMatch + 1]);
        var counts = Regex.Matches(text, @"(?m)^[ \t]*(\d+)[ \t]*\r?$").Select(m => m.Groups[1].Value);
        Assert.Equal(reverse ? new[] { "0", "0", "2", "1" } : new[] { "2", "1", "0", "0" }, counts);
        foreach (var marker in new[] { "LineOne", "LineTwo", "LineAlt" })
            Assert.Equal(2, text.Split(marker, StringSplitOptions.None).Length);
        Assert.DoesNotContain("Orphan", text);
    }
}
