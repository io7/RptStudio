using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ControlTests
{
    private const string NameSource = CustomerTable + ".CustomerName", CitySource = CustomerTable + ".CustomerCity";

    private static SubreportLinkChange NewLink(string placement, string source, string? selectBy = null) =>
        new(placement, "Pm-" + source, source, "Create") { SelectData = selectBy == null ? null : true, SelectionField = selectBy };

    // Two imports of one report: each placement has its own child design, as in a report that Crystal saved.
    private static byte[] TwoSeparateSubreports()
    {
        byte[] source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt"));
        byte[] bytes = source;
        foreach (string name in new[] { "ByName", "ByCity" })
        {
            var doc = ReportDocument.Open(bytes);
            int footer = Enumerable.Range(0, doc.Layout.Sections.Count).Single(i => doc.Layout.Sections[i].Name == "Details");
            bytes = doc.InsertControl(new("", footer, "Subreport", name, new(0, name == "ByName" ? 500 : 1500, 9000, 600))
                { Report = source, ReportName = name });
        }
        return bytes;
    }

    private static LayoutObject[] Subreports(ReportDocument doc) =>
        doc.Layout.Sections.SelectMany(s => s.Objects).Where(o => o.SubreportId != null).ToArray();

    private static ReportLayout Child(ReportDocument doc, LayoutObject placement) =>
        doc.Layout.Subreports.Single(s => s.Id == placement.SubreportId).Layout;

    private static List<TslvRecord> ParameterRecords(byte[] file, string scope) =>
        TslvReader.ReadAll(ContentsCodec.Decode(NativeReportFixture.StreamBytes(file, scope))).Where(r => r.Tag == 122).ToList();

    private static string[] PromptSlots(byte[] file, string scope)
    {
        var table = TslvReader.ReadAll(ContentsCodec.Decode(NativeReportFixture.StreamBytes(file, scope))).Single(r => r.Tag == 365);
        byte[] stream = NativeReportFixture.StreamBytes(file, scope, "PromptManager");
        int budget = ContentsCodec.MaxPayloadSize;
        var result = new List<string>();
        for (int slot = 0; slot < 4; slot++)
        {
            int offset = table.ReadInt32BE(slot * 8), length = table.ReadInt32BE(slot * 8 + 4);
            if (length > 0) result.Add(Encoding.UTF8.GetString(ContentsCodec.DecodeSegment(stream.AsSpan(offset, length), ref budget)));
        }
        return result.ToArray();
    }

    // The Meridian statement was saved by SP40 with a link parameter. Writing the same name, type and identifiers gives the
    // same definition and prompt documents.
    [Fact]
    public void ANewLinkParameterHasSp40sStoredForm()
    {
        byte[] sap = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt"));
        var record = Assert.Single(ParameterRecords(sap, "Subdocument 1"));
        var stored = NativeParameterRecord.Read(record)!;
        Assert.Equal("Pm-customer.customer_id", stored.Name);

        var created = NativeParameterRecord.CreateLink(stored.Name, "Number", stored.Id, stored.Link);
        Assert.Equal(record.Data, created.Data());

        string[] expected = PromptSlots(sap, "Subdocument 1");
        string group = Regex.Match(expected[0], "<PromptGroupRef>(.*?)</PromptGroupRef>").Groups[1].Value;
        var payload = ContentsCodec.Decode(NativeReportFixture.StreamBytes(sap, "Subdocument 1"));
        var records = TslvReader.ReadAll(payload);
        var empty = records.Single(r => r.Tag == 365);
        for (int i = 0; i < 32; i++) payload[empty.StreamOffset + 8 + i] = (byte)(NativePromptManager.TableTag & 0xff);
        var manager = NativePromptManager.Read(payload, TslvReader.ReadAll(payload), null, out _)!;
        manager.Add(created.Definition, stored.Link, group, link: true);
        byte[] stream = manager.Write(out byte[] table)!;
        int budget = ContentsCodec.MaxPayloadSize, slot = 0;
        foreach (int index in new[] { 0, 1, 3 })
        {
            int offset = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(table.AsSpan(index * 8));
            int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(table.AsSpan(index * 8 + 4));
            Assert.Equal(expected[slot++], Encoding.UTF8.GetString(ContentsCodec.DecodeSegment(stream.AsSpan(offset, length), ref budget)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachPlacementCreatesItsOwnLinkAndPrintsItsOwnRows(bool reverse)
    {
        byte[] original = TwoSeparateSubreports();
        var doc = ReportDocument.Open(original);
        var placements = Subreports(doc);
        Assert.All(placements, p => Assert.True(p.CanLinkNewParameter));
        var edit = new NativeEdit(doc.Layout.Revision!, SetSubreportLinks:
            [NewLink(placements[0].Id, NameSource, CitySource), NewLink(placements[1].Id, CitySource, CitySource)]);

        // One returned revision holds both parameters, both links and both selections, so one undo removes them all.
        byte[] linked = edit.Apply(doc);
        Assert.Equal(original, doc.SaveDesign(new()));
        var result = ReportDocument.Open(linked);
        var saved = Subreports(result);
        var ids = new List<int>();
        foreach (var (placement, source) in saved.Zip(new[] { NameSource, CitySource }))
        {
            var link = Assert.Single(placement.SubreportLinks!);
            Assert.Equal(("Pm-" + source, source, (bool?)true, CitySource), (link.Parameter, link.Source, link.SelectData, link.SelectionField));
            var child = Child(result, placement);
            var parameter = Assert.Single(child.ParameterDefinitions!);
            Assert.False(parameter.CanEdit);
            Assert.Equal("This parameter receives its value from a subreport link.", parameter.ReadOnlyReason);
            Assert.Contains("{" + CitySource + "}={?Pm-" + source + "}",
                Regex.Replace(child.Scripts.Single(s => s.Kind == "Record selection").Text, @"\s", ""), StringComparison.Ordinal);
            ids.Add(NativeParameterRecord.Read(Assert.Single(ParameterRecords(linked, "Subdocument " + placement.SubreportId![1..])))!.Id);
        }
        Assert.Equal(2, ids.Distinct().Count());

        // ParentC has a name with no child rows and a null city. The child row with a null city must not meet that null.
        object Row(int id, string? name, string? city) => new { CustomerID = id, CustomerName = name, CustomerCity = city, CustomerBalance = 1 };
        var parents = new[] { Row(1, "ParentA", "CityA"), Row(2, "ParentB", "CityB"), Row(3, "ParentC", null) };
        if (reverse) Array.Reverse(parents);
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = parents,
            subreports = new Dictionary<string, object>
            {
                ["ByName"] = new[] { Row(11, "NameA1", "ParentA"), Row(12, "NameA2", "ParentA"), Row(13, "NameB1", "ParentB"),
                    Row(14, "Orphan1", "Absent"), Row(15, "Orphan2", null) },
                ["ByCity"] = new[] { Row(21, "TownA1", "CityA"), Row(22, "TownB1", "CityB"), Row(23, "Orphan3", "Absent"),
                    Row(24, "Orphan4", null) }
            }
        });
        var printed = await PrintedReport.RenderAsync(linked, data);
        var first = PrintedReport.ReadPage(printed.Pdf, 1);
        string text = string.Join("\n", Enumerable.Range(1, first.Count).Select(n => n == 1 ? first.Text : PrintedReport.ReadPage(printed.Pdf, n).Text));

        Assert.DoesNotContain("Orphan", text);
        string[] markers = ["NameA1", "NameA2", "NameB1", "TownA1", "TownB1"];
        Assert.All(markers, marker => Assert.Single(Regex.Matches(text, marker)));
        // A parent's rows follow its own name and end where the next parent starts.
        var starts = new[] { "ParentA", "ParentB", "ParentC" }
            .Select(name => (name, at: Regex.Matches(text, name).First().Index)).OrderBy(p => p.at).ToArray();
        Assert.Equal(reverse ? new[] { "ParentC", "ParentB", "ParentA" } : ["ParentA", "ParentB", "ParentC"], starts.Select(p => p.name));
        var owners = markers.ToDictionary(m => m, m => starts.Last(p => p.at < text.IndexOf(m, StringComparison.Ordinal)).name);
        Assert.Equal(new[] { "ParentA", "ParentA", "ParentB", "ParentA", "ParentB" }, markers.Select(m => owners[m]));
    }

    [Fact]
    public void ChangingOnePlacementLeavesTheOtherAsItWas()
    {
        var doc = ReportDocument.Open(TwoSeparateSubreports());
        var placements = Subreports(doc);
        byte[] first = doc.SetSubreportLink(NewLink(placements[0].Id, NameSource));
        var result = ReportDocument.Open(first);
        var second = Subreports(result)[1];
        byte[] both = result.SetSubreportLink(NewLink(second.Id, CitySource));
        Assert.Equal(NativeReportFixture.StreamBytes(first, "Subdocument 1"), NativeReportFixture.StreamBytes(both, "Subdocument 1"));
        Assert.Equal(NativeReportFixture.StreamBytes(first, "Subdocument 1", "PromptManager"),
            NativeReportFixture.StreamBytes(both, "Subdocument 1", "PromptManager"));
        var saved = Subreports(ReportDocument.Open(both));
        Assert.Equal(NameSource, Assert.Single(saved[0].SubreportLinks!).Source);
        Assert.Equal(CitySource, Assert.Single(saved[1].SubreportLinks!).Source);
    }

    [Fact]
    public void AnExistingChildNameIsReusedWhenItFitsAndRefusedWhenItDoesNot()
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        string name = "Pm-" + CitySource;
        byte[] Declare(string type) => doc.SetParameter(new("/7", "Create", Definition: new ParameterDefinition { Name = name, Type = type }));

        var wrong = ReportDocument.Open(Declare("Number"));
        var error = Assert.Throws<ArgumentException>(() => wrong.SetSubreportLink(NewLink(Placement(wrong, "ByName").Id, CitySource)));
        Assert.Contains("cannot take this value", error.Message);

        byte[] declared = Declare("String");
        var fits = ReportDocument.Open(declared);
        byte[] linked = fits.SetSubreportLink(NewLink(Placement(fits, "ByName").Id, CitySource));
        Assert.Equal(NativeReportFixture.StreamBytes(declared, "Subdocument 7"), NativeReportFixture.StreamBytes(linked, "Subdocument 7"));
        var result = ReportDocument.Open(linked);
        Assert.Contains(Placement(result, "ByName").SubreportLinks!, l => l.Parameter == name && l.Source == CitySource);
        var again = Assert.Throws<ArgumentException>(() => result.SetSubreportLink(NewLink(Placement(result, "ByName").Id, CitySource)));
        Assert.Contains("already links", again.Message);
    }

    [Fact]
    public void SharedPlacementsNeedEveryLinkBeforeANewParameterSelectsData()
    {
        byte[] original = CreateLinkedSubreportSample();
        var doc = ReportDocument.Open(original);
        var byName = Placement(doc, "ByName");
        var byCity = Placement(doc, "ByCity");
        var error = Assert.Throws<ArgumentException>(() => doc.SetSubreportLink(NewLink(byName.Id, CitySource, CitySource)));
        Assert.Contains("Another placement uses this subreport", error.Message);

        // Both in one edit: the second placement reuses the parameter that the first creates.
        byte[] both = doc.SetSubreportLinks([NewLink(byName.Id, CitySource, CitySource), NewLink(byCity.Id, CitySource, CitySource)]);
        Assert.Equal(2, ParameterRecords(both, "Subdocument 7").Count);
        var saved = ReportDocument.Open(both);
        foreach (string placement in new[] { "ByName", "ByCity" })
            Assert.Contains(Placement(saved, placement).SubreportLinks!, l => l.Parameter == "Pm-" + CitySource && l.SelectData == true);
        Assert.Single(Regex.Matches(saved.Layout.Subreports.Single().Layout.Scripts.Single(s => s.Kind == "Record selection").Text, "Pm-"));

        // Without a selection the other placement is untouched, and it can feed the same parameter from another source.
        var one = ReportDocument.Open(doc.SetSubreportLink(NewLink(byName.Id, CitySource)));
        Assert.Equal(NativeReportFixture.StreamBytes(original, "Subdocument 7"), NativeReportFixture.StreamBytes(
            doc.SetSubreportLinks([]), "Subdocument 7"));
        var target = Assert.Single(Placement(one, "ByCity").SubreportLinkParameters!);
        Assert.Equal("Pm-" + CitySource, target.Parameter);
        var two = ReportDocument.Open(one.SetSubreportLink(new(Placement(one, "ByCity").Id, target.Parameter, NameSource, "Add")));
        Assert.Contains(Placement(two, "ByName").SubreportLinks!, l => l.Parameter == target.Parameter && l.Source == CitySource);
        Assert.Contains(Placement(two, "ByCity").SubreportLinks!, l => l.Parameter == target.Parameter && l.Source == NameSource && !l.CanRemove);
    }

    [Theory]
    [InlineData("@Parent name", "ParentA,ParentB")]
    [InlineData("?Report key", "ParentB,ParentB")]
    public async Task FormulaAndParameterSourcesNameAndFeedTheNewParameter(string source, string owners)
    {
        byte[] child = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt"));
        var doc = ReportDocument.Open(child);
        doc = ReportDocument.Open(doc.SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Report key", Type = "String" })));
        doc = ReportDocument.Open(doc.SetScript(new("", "Parent name", "Crystal", "String", "{" + NameSource + "}")));
        int details = Enumerable.Range(0, doc.Layout.Sections.Count).Single(i => doc.Layout.Sections[i].Name == "Details");
        doc = ReportDocument.Open(doc.InsertControl(new("", details, "Subreport", "Lines", new(0, 500, 9000, 600)) { Report = child, ReportName = "Lines" }));
        var placement = Assert.Single(Subreports(doc));

        byte[] linked = doc.SetSubreportLink(NewLink(placement.Id, source, CitySource));
        var created = Assert.Single(ParameterRecords(linked, "Subdocument 1").Select(r => NativeParameterRecord.Read(r)!));
        var parents = Assert.Single(ParameterRecords(linked, "").Select(r => NativeParameterRecord.Read(r)!));
        // The new number is free across the report, and the parent's parameter keeps its own.
        Assert.Equal(("Pm-" + source, parents.Id + 1), (created.Name, created.Id));
        Assert.Equal("Report key", parents.Name);

        object Row(int id, string name, string city) => new { CustomerID = id, CustomerName = name, CustomerCity = city, CustomerBalance = 1 };
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { Row(1, "ParentA", "CityA"), Row(2, "ParentB", "CityB") },
            subreports = new Dictionary<string, object> { ["Lines"] = new[] { Row(11, "LineA", "ParentA"), Row(12, "LineB", "ParentB"), Row(13, "Orphan", "Absent") } },
            parameters = new Dictionary<string, object> { ["Report key"] = "ParentB" }
        });
        var printed = await PrintedReport.RenderAsync(linked, data);
        var first = PrintedReport.ReadPage(printed.Pdf, 1);
        string text = string.Join("\n", Enumerable.Range(1, first.Count).Select(n => n == 1 ? first.Text : PrintedReport.ReadPage(printed.Pdf, n).Text));
        Assert.DoesNotContain("Orphan", text);
        Assert.Equal(owners, string.Join(",", Regex.Matches(text, "LineA|LineB").Select(m => "Parent" + m.Value[^1])));
    }

    [Fact]
    public void ASourceWithoutAStoredParameterFormIsRefused()
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        doc = ReportDocument.Open(doc.SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Cutoff", Type = "Currency" })));
        var error = Assert.Throws<ArgumentException>(() => doc.SetSubreportLink(NewLink(Placement(doc, "ByName").Id, "?Cutoff")));
        Assert.Contains("Create the parameter field in the subreport first", error.Message);
        Assert.Throws<ArgumentException>(() => doc.SetSubreportLink(NewLink(Placement(doc, "ByName").Id, CitySource) with { Parameter = "Mine" }));
    }
}
