using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using RptStudio.VisualStudio;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class SubreportLinkRemovalTests
{
    private const string Key = "Pm-orders.region";
    private const string Rule = "{items.title} <> \"Skip\"";

    private static LayoutObject Placement(ReportDocument doc, string name) =>
        Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == name);

    private static ReportLayout Child(ReportDocument doc) => Assert.Single(doc.Layout.Subreports).Layout;

    private static ReportDocument Parent(bool shared = false)
    {
        var child = Open(ReportDocument.CreateFromTable("items", [new("region", TableColumnType.Text), new("title", TableColumnType.Text)]));
        child = Select(Place(child, "Details", "Title", "items.title", null, 0), Rule);
        var parent = Open(ReportDocument.CreateFromTable("orders", [new("region", TableColumnType.Text), new("other", TableColumnType.Text)]));
        string[] placements = shared ? ["First", "Second"] : ["First"];
        foreach (var name in placements)
            parent = Open(parent.InsertControl(new("", Section(parent, "Details"), "Subreport", name, new(0, name == "First" ? 0 : 900, 9000, 700))
                { Report = child.SaveDesign(new()), ReportName = "Lines" }));
        return shared ? Open(CrossTabFormulaTests.ShareSubreport(parent.SaveDesign(new()))) : parent;
    }

    private static NativeEdit Remove(ReportDocument doc, string placement, bool visualStudio)
    {
        var obj = Placement(doc, placement);
        string revision = doc.Layout.Revision!;
        string json;
        if (visualStudio)
        {
            var inspected = EngineJson.Deserialize<TemplateObject>(JsonSerializer.SerializeToUtf8Bytes(obj));
            var link = Assert.Single(inspected.SubreportLinks!, l => l.Parameter == Key);
            Assert.True(link.CanRemove);
            json = System.Text.Encoding.UTF8.GetString(EngineJson.Serialize(new TemplateWrite
            {
                Revision = revision, SetSubreportLinks = [new() { Id = inspected.Id, Parameter = link.Parameter, Action = "Remove" }]
            }));
        }
        else
        {
            var inspected = JsonSerializer.SerializeToElement(obj, JsonSerializerOptions.Web);
            var link = Assert.Single(inspected.GetProperty("subreportLinks").EnumerateArray(), l => l.GetProperty("parameter").GetString() == Key);
            Assert.True(link.GetProperty("canRemove").GetBoolean());
            json = JsonSerializer.Serialize(new { revision, setSubreportLinks = new[] {
                new { id = obj.Id, parameter = Key, source = (string?)null, action = "Remove" } } });
        }
        return JsonSerializer.Deserialize<NativeEdit>(json, NativeEdit.JsonOptions(true))!;
    }

    private static JsonElement Input(string? first = null, string? region = "North")
    {
        object Item(string area, string title) => new Dictionary<string, string> { ["items.region"] = area, ["items.title"] = title };
        var data = new Dictionary<string, object>
        {
            ["rows"] = new[] { new Dictionary<string, string?> { ["orders.region"] = region, ["orders.other"] = "South" } },
            ["subreports"] = new { Lines = new[] { Item("North", "Pine"), Item("South", "Palm"), Item("North", "Skip") } }
        };
        if (first != null) data["subreportParameters"] = new { First = new Dictionary<string, string> { [Key] = first } };
        return JsonSerializer.SerializeToElement(data);
    }

    private static async Task<string> Printed(ReportDocument doc, string? first = null)
    {
        var (text, warnings) = await PrintAsync(doc.SaveDesign(new()), Input(first));
        Assert.Empty(warnings);
        return text;
    }

    private static ReportDocument Guarded(ReportDocument doc)
    {
        var slot = Child(doc).Scripts.Single(s => s.Kind == "Record selection");
        const string guard = "Not HasValue({?" + Key + "}) Or {items.region} = {?" + Key + "}";
        return Open(doc.SetScript(new("/1", slot.Name, "Crystal", "Boolean", Rule + " And (" + guard + ")")
            { Kind = slot.Kind, Ordinal = slot.Ordinal }));
    }

    private static async Task CheckRows(ReportDocument doc, string[] expected, bool linked, string? region = "North",
        string? answer = null, string placement = "First")
    {
        var data = Input(answer, region);
        var inline = await PrintedReport.RenderAsync(doc.SaveDesign(new()), data);
        Assert.Equal(expected, Words(inline));
        var file = doc.SetObjectFormat(new(new("", Placement(doc, placement).FormatIndex!.Value), [new("OnDemand", "true")]));
        var target = Assert.Single((await PrintedReport.RenderAsync(file, data)).Links).Target;
        if (linked) Assert.Equal(region, target.Parameters[Key]);
        else Assert.Empty(target.Parameters);
        var opened = await SubreportPreview.RenderAsync(file, data, [target]);
        Assert.Equal(expected, Words(opened));

        static string[] Words(PrintedReport print)
        {
            using var pdf = PdfDocument.Open(print.Pdf);
            return pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text).ToArray();
        }
    }

    [Fact]
    public async Task RetainedSelectionUsesOnlyThePlacementAnswerAfterRemoval()
    {
        var doc = Parent();
        var linked = Guarded(Open(doc.SetSubreportLink(new(Placement(doc, "First").Id, Key, "orders.region", "Create"))));
        var reopened = Open(Remove(linked, "First", visualStudio: false).Apply(linked));
        Assert.Equal(Child(linked).Selections.Record, Child(reopened).Selections.Record);
        await CheckRows(reopened, ["Pine", "Palm"], linked: false);
        await CheckRows(reopened, ["Palm"], linked: false, answer: "South");
        await CheckRows(linked, ["Pine"], linked: true);
        await CheckRows(linked, [], linked: true, region: null);
    }

    [Fact]
    public async Task OnlyTheSecondPlacementLostItsLink()
    {
        var doc = Parent(shared: true);
        doc = Guarded(Open(doc.SetSubreportLinks([
            new(Placement(doc, "First").Id, Key, "orders.region", "Create"),
            new(Placement(doc, "Second").Id, Key, "orders.other", "Add")
        ])));
        var reopened = Open(Remove(doc, "Second", visualStudio: false).Apply(doc));
        // The first placement has a null key. Only the second can print rows.
        await CheckRows(reopened, ["Pine", "Palm"], linked: false, region: null, placement: "Second");
    }

    [Fact]
    public async Task AnImplicitLinkStillNeedsItsParentKey()
    {
        var doc = Guarded(Open(Parent().SetParameter(new("/1", "Create", Definition: new() { Name = Key, Type = "String" }))));
        Assert.Null(Placement(doc, "First").SubreportLinks);
        await CheckRows(doc, ["Pine"], linked: true);
        await CheckRows(doc, [], linked: true, region: null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemovingADirectLinkKeepsThePlacedParameterAndFormulaWithoutInferringTheOldSource(bool visualStudio)
    {
        var doc = Parent();
        doc = Open(doc.SetSubreportLink(new(Placement(doc, "First").Id, Key, "orders.region", "Create")));
        doc = Open(doc.SetScript(new("/1", "Echo", "Crystal", "String", "If HasValue({?" + Key + "}) Then \"Given\" Else \"Empty\"")));
        int details = Child(doc).Sections.ToList().FindIndex(s => s.Name == "Details");
        doc = Open(doc.InsertControl(new("/1", details, "Field", "EchoField", new(2100, 0, 1600, 240)) { BindingKind = "Formula", Binding = "@Echo" }));
        doc = Open(doc.InsertControl(new("/1", details, "Field", "Region", new(3900, 0, 1600, 240)) { BindingKind = "Parameter", Binding = "?" + Key }));
        byte[] before = doc.SaveDesign(new());
        var remove = Remove(doc, "First", visualStudio);
        byte[] saved = remove.Apply(doc);
        var reopened = Open(saved);
        Assert.Equal(before, doc.SaveDesign(new()));
        Assert.Equal(saved, reopened.SaveDesign(new()));
        Assert.Throws<InvalidDataException>(() => remove.Apply(reopened));
        foreach (string stream in new[] { "Contents", "PromptManager" })
            Assert.Equal(NativeReportFixture.StreamBytes(before, "Subdocument 1", stream), NativeReportFixture.StreamBytes(saved, "Subdocument 1", stream));
        var first = Placement(reopened, "First");
        Assert.Null(first.SubreportLinks);
        Assert.Equal(Key, Assert.Single(first.SubreportLinkParameters!).Parameter);
        Assert.Equal("Pine Given North\nPalm Given North", await Printed(doc));
        Assert.Equal("Pine Empty\nPalm Empty", await Printed(reopened));
        Assert.Equal("Pine Given West\nPalm Given West", await Printed(reopened, "West"));
        var restored = reopened.SetSubreportLink(new(first.Id, Key, "orders.region", "Add"));
        Assert.Equal(NativeReportFixture.Payload(before), NativeReportFixture.Payload(restored));
    }

    [Fact]
    public async Task SharedSelectionStaysUntilTheLastLinkAndThenOnlyTheAuthorsRuleRemains()
    {
        var doc = Parent(shared: true);
        doc = Open(doc.SetSubreportLinks([
            new(Placement(doc, "First").Id, Key, "orders.region", "Create") { SelectData = true, SelectionField = "items.region" },
            new(Placement(doc, "Second").Id, Key, "orders.other", "Add")
        ]));
        Assert.Equal("Pine\nPalm", await Printed(doc));
        var one = Open(Remove(doc, "First", visualStudio: true).Apply(doc));
        Assert.Equal(Child(doc).Selections.Record, Child(one).Selections.Record);
        Assert.Equal("orders.other", Assert.Single(Placement(one, "Second").SubreportLinks!).Source);
        Assert.Equal("Palm\nPalm", await Printed(one, "South"));
        var none = Open(Remove(one, "Second", visualStudio: false).Apply(one));
        Assert.Equal(Rule, Child(none).Selections.Record);
        Assert.Equal(Key, Assert.Single(Child(none).ParameterDefinitions!).Definition.Name);
        Assert.Equal("Pine\nPalm\nPine\nPalm", await Printed(none));
    }

    [Fact]
    public async Task RemovingOneOfTwoFiltersKeepsTheOtherLinkAndBothDeclarations()
    {
        var doc = Parent();
        var id = Placement(doc, "First").Id;
        const string other = "Pm-orders.other";
        doc = Open(doc.SetSubreportLinks([
            new(id, Key, "orders.region", "Create") { SelectData = true, SelectionField = "items.region" },
            new(id, other, "orders.other", "Create") { SelectData = true, SelectionField = "items.region" }
        ]));
        var reopened = Open(Remove(doc, "First", visualStudio: false).Apply(doc));
        var remaining = Assert.Single(Placement(reopened, "First").SubreportLinks!);
        Assert.Equal((other, "orders.other", "items.region"), (remaining.Parameter, remaining.Source, remaining.SelectionField));
        Assert.Equal([Key, other], Child(reopened).ParameterDefinitions!.Select(p => p.Definition.Name));
        Assert.Equal("Palm", await Printed(reopened));
    }

    [Fact]
    public void ANameAloneDoesNotProveThatRemovingTheLinkWouldStopAnImplicitBinding()
    {
        var doc = Parent();
        doc = Open(doc.SetParameter(new("/1", "Create", Definition: new() { Name = Key, Type = "String" })));
        doc = Open(doc.SetSubreportLink(new(Placement(doc, "First").Id, Key, "orders.other", "Add")));
        var first = Placement(doc, "First");
        Assert.False(Assert.Single(first.SubreportLinks!).CanRemove);
        Assert.Throws<ArgumentException>(() => doc.SetSubreportLink(new(first.Id, Key, null, "Remove")));
    }
}
