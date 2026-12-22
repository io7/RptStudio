using System.Reflection;
using System.Text.Json;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

// What the record selection keeps, evaluated by the formula engine for the rows of two parents.
public sealed partial class ControlTests
{
    private const string IdField = CustomerTable + ".CustomerID";
    private const string EitherId = "{" + IdField + "} = 1 Or {" + IdField + "} = 2";

    private static readonly Dictionary<string, string> LinkParents = new()
    {
        ["P1"] = CitySource, ["P2"] = NameSource, ["P3"] = CountrySource
    };

    // Every combination of the three linked columns, for a row that the user's own condition keeps and one it drops.
    private static readonly (int Id, Dictionary<string, string> Columns)[] ChildRows =
        (from id in new[] { 1, 3 }
         from city in new[] { "a", "b" }
         from name in new[] { "a", "b" }
         from country in new[] { "a", "b" }
         select (id, new Dictionary<string, string> { [CitySource] = city, [NameSource] = name, [CountrySource] = country })).ToArray();

    private static ReportDocument LinkPlayground(string selection)
    {
        byte[] source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt"));
        var child = ReportDocument.Open(source);
        var rule = child.Layout.Scripts.Single(s => s.Kind == "Record selection");
        child = ReportDocument.Open(child.SetScript(new("", rule.Name, "Crystal", "Boolean", selection) { Kind = rule.Kind, Ordinal = rule.Ordinal }));
        foreach (string name in LinkParents.Keys)
            child = ReportDocument.Open(child.SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = name, Type = "String" })));
        var parent = ReportDocument.Open(source);
        int details = Enumerable.Range(0, parent.Layout.Sections.Count).Single(i => parent.Layout.Sections[i].Name == "Details");
        return ReportDocument.Open(parent.InsertControl(new("", details, "Subreport", "Lines", new(0, 500, 9000, 600))
            { Report = child.SaveDesign(new()), ReportName = "Lines" }));
    }

    private static ReportDocument Link(ReportDocument doc, string parameter, string? field, string action)
    {
        var change = new SubreportLinkChange(Subreports(doc)[0].Id, parameter, action == "Remove" ? null : LinkParents[parameter], action);
        if (action != "Remove") change = change with { SelectData = field != null, SelectionField = field };
        return ReportDocument.Open(doc.SetSubreportLink(change));
    }

    private static ReportDocument Rewritten(ReportDocument doc, string selection)
    {
        var child = doc.Layout.Subreports.Single();
        var rule = child.Layout.Scripts.Single(s => s.Kind == "Record selection");
        return ReportDocument.Open(doc.SetScript(new(child.Id, rule.Name, "Crystal", "Boolean", selection) { Kind = rule.Kind, Ordinal = rule.Ordinal }));
    }

    private static bool[] Selected(string formula, IReadOnlyList<Dictionary<string, object>> rows)
    {
        var answers = FormulaEngine.EvaluateRows(rows.Select(r => JsonSerializer.SerializeToElement(r)).ToArray(),
            new Dictionary<string, ReportFormula>(), [new("s", new ReportFormula(formula))], new DateOnly(2026, 1, 1), false);
        return answers.Select(a =>
        {
            Assert.True(a["s"].Error == null, a["s"].Error + " in: " + formula);
            return a["s"].Value.GetBoolean();
        }).ToArray();
    }

    // The rows of a parent are those the user's own condition keeps, where each selected field equals that parent's value.
    private static void AssertKeeps(string formula, IReadOnlyDictionary<string, string> fields, Func<int, bool> own)
    {
        var rows = new List<Dictionary<string, object>>();
        var expected = new List<bool>();
        foreach (string parent in new[] { "a", "b" })
            foreach (var (id, columns) in ChildRows)
            {
                var row = columns.ToDictionary(c => c.Key, c => (object)c.Value);
                row[IdField] = id;
                foreach (string parameter in LinkParents.Keys) row["?" + parameter] = parent;
                rows.Add(row);
                expected.Add(own(id) && fields.Values.All(field => columns[field] == parent));
            }
        var actual = Selected(formula, rows);
        Assert.True(expected.SequenceEqual(actual), $"Wrong rows for {string.Join(", ", fields.Select(f => f.Key + "=" + f.Value))} in:\n{formula}");
    }

    private static readonly string[][] Orders =
    [
        ["P1", "P2", "P3"], ["P1", "P3", "P2"], ["P2", "P1", "P3"], ["P2", "P3", "P1"], ["P3", "P1", "P2"], ["P3", "P2", "P1"]
    ];

    public static TheoryData<string, bool> OwnSelections => new()
    {
        { EitherId, false },
        { EitherId + " // keep", false },
        { "True; " + EitherId, false },
        { "If {" + IdField + "} = 1 Then True Else {" + IdField + "} = 2", false },
        { "Local NumberVar n := 2;\r\n{" + IdField + "} = 1 Or {" + IdField + "} = n;", false },
        { "{" + IdField + "} < 3 // or\r\n// and", false },
        { "// nothing yet", true },
        { "", true }
    };

    // What earlier versions wrote for a link to a child parameter that takes a range: an ordinary direct link record.
    private static ReportDocument LinkAsEarlier(ReportDocument doc, string placement, string parameter, string source)
    {
        const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        (ReportDefinitionPart Part, ReportLayout Layout) Scope(string scope) =>
            ((ReportDefinitionPart, ReportLayout))typeof(ReportDocument).GetMethod("WritableScope", Private)!.Invoke(doc, [scope])!;
        var obj = Placement(doc, placement);
        var part = Scope("").Part;
        var target = Scope(obj.SubreportId!).Part.Records.Where(r => r.Tag == 122).Select(NativeLinkParameter.Read)
            .Single(p => p?.Name == parameter)!;
        byte[] contents = NativeSubreportLink.Add(part, obj.LinkTable!, new(parameter, 11) { EngineId = target.Id },
            doc.Layout.SubreportLinkFields!.Single(f => f.Source == source));
        return ReportDocument.Open((byte[])typeof(ReportDocument).GetMethod("WriteContents", Private, [typeof(ReportDefinitionPart), typeof(byte[])])!
            .Invoke(doc, [part, contents])!);
    }

    // A direct link that an earlier version made to a parameter that takes a range stays removable.
    [Fact]
    public void AnExistingLinkToARangeParameterCanStillBeEditedAndRemoved()
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        doc = ReportDocument.Open(doc.SetParameter(new("/7", "Create",
            Definition: new ParameterDefinition { Name = "Cities", Type = "String", ValueKind = "Range" })));
        var earlier = LinkAsEarlier(doc, "ByName", "Cities", CitySource);
        var placement = Placement(earlier, "ByName");
        var link = placement.SubreportLinks!.Single(l => l.Parameter == "Cities");
        Assert.True(link.CanRemove);
        var moved = ReportDocument.Open(earlier.SetSubreportLink(new(placement.Id, "Cities", NameSource)));
        Assert.Equal(NameSource, Placement(moved, "ByName").SubreportLinks!.Single(l => l.Parameter == "Cities").Source);
        var removed = ReportDocument.Open(earlier.SetSubreportLink(new(placement.Id, "Cities", null, "Remove")));
        Assert.DoesNotContain(Placement(removed, "ByName").SubreportLinks!, l => l.Parameter == "Cities");
        Assert.Throws<ArgumentException>(() => removed.SetSubreportLink(new(Placement(removed, "ByName").Id, "Cities", CitySource, "Add")));
    }

    [Fact]
    public void AnExistingLinkFromARangeParameterCanStillBeRemoved()
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        doc = ReportDocument.Open(doc.SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Cities", Type = "String" })));
        doc = ReportDocument.Open(doc.SetSubreportLink(new(Placement(doc, "ByName").Id, ChildKey, "?Cities")));
        var range = ReportDocument.Open(doc.SetParameter(new("", "Edit", "Cities",
            Definition: new ParameterDefinition { Name = "Cities", Type = "String", ValueKind = "Range" })));
        var placement = Placement(range, "ByName");
        var link = Assert.Single(placement.SubreportLinks!);
        Assert.Equal("?Cities", link.Source);
        Assert.True(link.CanRemove);
        Assert.DoesNotContain(range.Layout.SubreportLinkFields!, f => f.Source == "?Cities");
        Assert.Equal(range.SaveDesign(new()), range.SetSubreportLink(new(placement.Id, ChildKey, "?Cities")));
        var removed = ReportDocument.Open(range.SetSubreportLink(new(placement.Id, ChildKey, null, "Remove")));
        Assert.Null(Placement(removed, "ByName").SubreportLinks);
        Assert.Throws<ArgumentException>(() => removed.SetSubreportLink(new(Placement(removed, "ByName").Id, ChildKey, "?Cities", "Add")));
    }

    [Fact]
    public void ARangeSourcedLinkCanTurnItsDataSelectionOnAndOff()
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        doc = ReportDocument.Open(doc.SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Cities", Type = "String" })));
        doc = ReportDocument.Open(doc.SetSubreportLink(new(Placement(doc, "ByName").Id, ChildKey, "?Cities")));
        doc = ReportDocument.Open(doc.SetParameter(new("", "Edit", "Cities",
            Definition: new ParameterDefinition { Name = "Cities", Type = "String", ValueKind = "Range" })));
        var on = ReportDocument.Open(doc.SetSubreportLink(new(Placement(doc, "ByName").Id, ChildKey, "?Cities")
            { SelectData = true, SelectionField = CitySource }));
        Assert.True(Placement(on, "ByName").SubreportLinks!.Single().SelectData);
        var off = ReportDocument.Open(on.SetSubreportLink(new(Placement(on, "ByName").Id, ChildKey, "?Cities") { SelectData = false }));
        Assert.False(Placement(off, "ByName").SubreportLinks!.Single().SelectData);
    }
}
