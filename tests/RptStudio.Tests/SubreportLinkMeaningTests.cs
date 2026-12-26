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
        { "{" + IdField + "}=1Or {" + IdField + "}=2", false },
        { "{" + IdField + "} < 3 // or\r\n// and", false },
        { "// nothing yet", true },
        { "", true }
    };

    [Theory]
    [MemberData(nameof(OwnSelections))]
    public void EveryOrderOfLinkEditsKeepsTheRowsOfEachParent(string selection, bool all)
    {
        Func<int, bool> own = id => all || id < 3;
        var start = LinkPlayground(selection);
        foreach (var order in Orders)
        {
            var doc = start;
            var fields = new Dictionary<string, string>();
            var linked = new HashSet<string>();
            void Do(string action, string parameter, string? field)
            {
                doc = Link(doc, parameter, field, action);
                if (field == null) fields.Remove(parameter); else fields[parameter] = field;
                if (action == "Remove") linked.Remove(parameter); else linked.Add(parameter);
                string formula = SharedRule(doc);
                if (formula.Trim().Length > 0 && !formula.Trim().StartsWith("// nothing", StringComparison.Ordinal) || fields.Count > 0)
                    AssertKeeps(formula, fields, own);
                var links = Assert.Single(Subreports(doc)).SubreportLinks ?? [];
                Assert.Equal(linked.Order(), links.Select(l => l.Parameter).Order());
                foreach (var link in links)
                {
                    Assert.True(link.CanSetSelection, "Not editable after reopening: " + link.Parameter + " in\n" + formula);
                    Assert.Equal(fields.GetValueOrDefault(link.Parameter), link.SelectionField);
                }
            }
            string a = order[0], b = order[1], c = order[2];
            Do("Add", a, LinkParents[a]);
            Do("Add", b, LinkParents[b]);
            Do("Add", c, LinkParents[c]);
            Do("Change", a, LinkParents[b]);
            Do("Change", b, null);
            Do("Remove", a, null);
            Do("Change", b, LinkParents[c]);
            Do("Remove", c, null);
            Do("Add", a, LinkParents[a]);
            Do("Change", a, null);
            Do("Remove", b, null);
        }
    }

    // Formulas that earlier writers left, where a looser operator takes the comparison out of the And chain.
    public static TheoryData<string> DefeatedSelections => new()
    {
        EitherId + "\r\nand\r\n{" + CitySource + "}={?P1}",
        EitherId + " // keep\r\nand\r\n{" + CitySource + "}={?P1}",
        "True; " + EitherId + "\r\nand\r\n{" + CitySource + "}={?P1}",
        "If {" + IdField + "} = 1 Then True Else {" + IdField + "} = 2\r\nand\r\n{" + CitySource + "}={?P1}",
        "(" + EitherId + " // keep\r\nand\r\n{" + CitySource + "}={?P1})",
        "{" + CitySource + "}={?P1}\r\nand\r\n" + EitherId
    };

    [Theory]
    [MemberData(nameof(DefeatedSelections))]
    public void AnEditOfADefeatedComparisonWritesTheSelectionThatFilters(string defeated)
    {
        Func<int, bool> own = id => id < 3;
        var older = Rewritten(Link(LinkPlayground(""), "P1", CitySource, "Add"), defeated);
        Assert.True(Assert.Single(Assert.Single(Subreports(older)).SubreportLinks!).CanSetSelection);

        var moved = Link(older, "P1", NameSource, "Change");
        AssertKeeps(SharedRule(moved), new Dictionary<string, string> { ["P1"] = NameSource }, own);

        var second = Link(older, "P2", NameSource, "Add");
        AssertKeeps(SharedRule(second), new Dictionary<string, string> { ["P1"] = CitySource, ["P2"] = NameSource }, own);
        // Both stay editable after reopening, in either order.
        var onlySecond = Link(second, "P1", null, "Change");
        AssertKeeps(SharedRule(onlySecond), new Dictionary<string, string> { ["P2"] = NameSource }, own);
        AssertKeeps(SharedRule(Link(onlySecond, "P2", null, "Remove")), new Dictionary<string, string>(), own);
        var onlyFirst = Link(second, "P2", null, "Remove");
        AssertKeeps(SharedRule(Link(onlyFirst, "P1", CountrySource, "Change")), new Dictionary<string, string> { ["P1"] = CountrySource }, own);

        AssertKeeps(SharedRule(Link(older, "P1", null, "Change")), new Dictionary<string, string>(), own);
        AssertKeeps(SharedRule(Link(older, "P1", null, "Remove")), new Dictionary<string, string>(), own);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void SeveralOlderComparisonsBehindAnOrAreAllPutRight(int count)
    {
        var doc = LinkPlayground("");
        var fields = new Dictionary<string, string>();
        foreach (string parameter in LinkParents.Keys.Take(count))
        {
            doc = Link(doc, parameter, LinkParents[parameter], "Add");
            fields[parameter] = LinkParents[parameter];
        }
        var older = Rewritten(doc, EitherId + string.Concat(fields.Select(f => "\r\nand\r\n{" + f.Value + "}={?" + f.Key + "}")));
        foreach (string edited in fields.Keys)
        {
            var cleared = fields.Where(f => f.Key != edited).ToDictionary();
            AssertKeeps(SharedRule(Link(older, edited, null, "Change")), cleared, id => id < 3);
            AssertKeeps(SharedRule(Link(older, edited, null, "Remove")), cleared, id => id < 3);
            var moved = new Dictionary<string, string>(fields) { [edited] = CountrySource == fields[edited] ? CitySource : CountrySource };
            AssertKeeps(SharedRule(Link(older, edited, moved[edited], "Change")), moved, id => id < 3);
        }
    }

    [Fact]
    public void AnEditThatLeavesTheSelectionAloneDoesNotRewriteIt()
    {
        string defeated = EitherId + "\r\nand\r\n{" + CitySource + "}={?P1}";
        var older = Rewritten(Link(LinkPlayground(""), "P1", CitySource, "Add"), defeated);
        var placement = Subreports(older)[0];
        var source = ReportDocument.Open(older.SetSubreportLink(new(placement.Id, "P1", NameSource)));
        Assert.Equal(defeated, SharedRule(source));
        var unfiltered = ReportDocument.Open(older.SetSubreportLink(new(placement.Id, "P2", NameSource, "Add")));
        Assert.Equal(defeated, SharedRule(unfiltered));
    }

    // A comment before a parenthesis would swallow it, however the terms after it are edited.
    [Theory]
    [InlineData("(" + EitherId + " // keep\r\n)")]
    [InlineData(EitherId + " // keep")]
    [InlineData("{" + IdField + "} < 3 // keep")]
    public void NoLinkEditJoinsTextToALineComment(string own)
    {
        var doc = Link(Link(LinkPlayground(own), "P1", CitySource, "Add"), "P2", NameSource, "Add");
        doc = Link(doc, "P1", null, "Change");
        AssertKeeps(SharedRule(doc), new Dictionary<string, string> { ["P2"] = NameSource }, id => id < 3);
        Assert.Contains("// keep\r\n", SharedRule(doc));
        doc = Link(doc, "P2", null, "Change");
        AssertKeeps(SharedRule(doc), new Dictionary<string, string>(), id => id < 3);
    }

    // What earlier versions wrote for a link to a child parameter that takes a range: an ordinary direct link record.
    internal static ReportDocument LinkAsEarlier(ReportDocument doc, string placement, string parameter, string source)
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

    [Fact]
    public void ASourceChangeSettlesPlacementsThatAnEarlierVersionStoredDifferently()
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        var source = Assert.Single(Placement(doc, "ByName").SubreportLinks!).Source;
        doc = ReportDocument.Open(doc.SetSubreportLink(
            new(Placement(doc, "ByName").Id, ChildKey, source) { SelectData = true, SelectionField = CitySource }));
        doc = ReportDocument.Open(doc.SetSubreportLink(new(Placement(doc, "ByName").Id, ChildKey, null, "Remove")));
        // An earlier version added this link as direct, although the shared formula filters it.
        var apply = typeof(ReportDocument).GetMethod("ApplySubreportLink", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var mixed = ReportDocument.Open((byte[])apply.Invoke(doc, [new SubreportLinkChange(Placement(doc, "ByName").Id, ChildKey, source, "Add")])!);
        bool?[] States(ReportDocument report) => new[] { "ByName", "ByCity" }
            .Select(name => Assert.Single(Placement(report, name).SubreportLinks!).SelectData).ToArray();
        Assert.Equal(new bool?[] { false, true }, States(mixed));

        var unchanged = mixed.SetSubreportLink(new(Placement(mixed, "ByName").Id, ChildKey, source));
        Assert.Equal(mixed.SaveDesign(new()), unchanged);
        foreach (string placement in new[] { "ByName", "ByCity" })
        {
            var changed = ReportDocument.Open(mixed.SetSubreportLink(new(Placement(mixed, placement).Id, ChildKey, CountrySource)));
            Assert.Equal(new bool?[] { true, true }, States(changed));
            Assert.Equal(CountrySource, Assert.Single(Placement(changed, placement).SubreportLinks!).Source);
        }
    }

    // The scanner has to split a formula where the engine's lexer does: each of these reads differently by letters and digits.
    [Theory]
    [InlineData("{T.a}=1Or {T.a}=2", true)]
    [InlineData("{T.a}=1.Or {T.a}=2", true)]
    [InlineData("{T.a}=2Or {T.a}=.5", true)]
    [InlineData("{T.a}=1 // and\n Or {T.a}=2", true)]
    [InlineData("{T.s}=\"a\"\"b\"Or {T.a}=2", true)]
    [InlineData("{T.a}>=1And{T.a}<=2", false)]
    [InlineData("{T.s}='it''s or' And {T.a}=1", false)]
    [InlineData("{T.s}=\"x\"\" or \" And {T.a}=1", false)]
    [InlineData("{T.s} <> 'or' And {T.a}=1 // or", false)]
    [InlineData("Date(2026,1,1) <> #2026-01-02# And {T.a}=1", false)]
    public void TheSelectionIsSplitWhereTheEngineSplitsIt(string own, bool wraps)
    {
        var rows = new List<Dictionary<string, object>>();
        foreach (var number in new[] { 0.5, 1, 2, 3 })
            foreach (string text in new[] { "it's or", "a\"b", "x\" or ", "z" })
                foreach (string parent in new[] { "a", "b" })
                    rows.Add(new() { ["T.a"] = number, ["T.s"] = text, ["T.city"] = "a", ["?p"] = parent });
        string appended = NativeSubreportSelection.Append(own, "T.city", "p");
        Assert.Equal(wraps, appended.StartsWith('('));
        var expected = Selected(own, rows).Select((keep, i) => keep && (string)rows[i]["?p"] == "a").ToArray();
        Assert.Contains(true, expected);
        Assert.Equal(expected, Selected(appended, rows));
    }

    // A stored link can select on a parameter field of the child, which RptStudio does not offer for a new selection.
    [Fact]
    public void ALinkThatJoinsASelectionOnAChildParameterTakesItsStoredField()
    {
        const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        doc = ReportDocument.Open(doc.SetParameter(new("/7", "Create", Definition: new ParameterDefinition { Name = "Other", Type = "String" })));
        var source = Assert.Single(Placement(doc, "ByName").SubreportLinks!).Source;
        doc = ReportDocument.Open(doc.SetSubreportLink(
            new(Placement(doc, "ByName").Id, ChildKey, source) { SelectData = true, SelectionField = CitySource }));

        // Point both stored links and the comparison at the child's parameter field.
        (ReportDefinitionPart Part, ReportLayout Layout) Scope(ReportDocument report, string scope) =>
            ((ReportDefinitionPart, ReportLayout))typeof(ReportDocument).GetMethod("WritableScope", Private)!.Invoke(report, [scope])!;
        var other = Scope(doc, "/7").Part.ReportFields.LinkSources.Single(f => f.Source == "?Other");
        var rule = doc.Layout.Subreports.Single().Layout.Scripts.Single(s => s.Kind == "Record selection");
        doc = ReportDocument.Open(doc.SetScript(new("/7", rule.Name, "Crystal", "Boolean",
            rule.Text.Replace("{" + CitySource + "}", "{?Other}")) { Kind = rule.Kind, Ordinal = rule.Ordinal }));
        var part = Scope(doc, "").Part;
        var links = new[] { "ByName", "ByCity" }.SelectMany(name => Placement(doc, name).SubreportLinks!).ToArray();
        byte[] contents = NativeSubreportLink.SetSelection(part, links, other);
        doc = ReportDocument.Open((byte[])typeof(ReportDocument)
            .GetMethod("WriteContents", Private, [typeof(ReportDefinitionPart), typeof(byte[])])!.Invoke(doc, [part, contents])!);
        var stored = Assert.Single(Placement(doc, "ByName").SubreportLinks!);
        Assert.Equal(("?Other", true), (stored.SelectionField, stored.CanSetSelection));

        var removed = ReportDocument.Open(doc.SetSubreportLink(new(Placement(doc, "ByName").Id, ChildKey, null, "Remove")));
        var add = new SubreportLinkChange(Placement(removed, "ByName").Id, ChildKey, source, "Add");
        // Without data selection, and with the selection an editor sends after it shows the other placement's field.
        foreach (var change in new[] { add, add with { SelectData = true, SelectionField = "?Other" } })
        {
            var added = ReportDocument.Open(removed.SetSubreportLink(change));
            var link = Assert.Single(Placement(added, "ByName").SubreportLinks!);
            Assert.Equal(((bool?)true, "?Other", true), (link.SelectData, link.SelectionField, link.CanSetSelection));
        }
        Assert.Throws<ArgumentException>(() => removed.SetSubreportLink(add with { SelectData = true, SelectionField = "?" + ChildKey }));
    }

    // Saving normalizes line breaks, so a lone carriage return ends a comment in what is written.
    [Fact]
    public void ALoneCarriageReturnEndsACommentAsItWillWhenSaved()
    {
        string written = NativeSubreportSelection.Append("{T.a}=1 // note\rOr {T.a}=2", "T.city", "p");
        Assert.Equal("({T.a}=1 // note\r\nOr {T.a}=2)\r\nand\r\n{T.city}={?p}", written);
    }

    [Fact]
    public void AComparisonThatMovesKeepsItsComment()
    {
        string first = "{" + CitySource + "}={?P1} // keep this explanation";
        var older = Rewritten(Link(LinkPlayground(""), "P1", CitySource, "Add"), EitherId + "\r\nand\r\n" + first);
        var doc = Link(older, "P2", NameSource, "Add");
        Assert.Equal("(" + EitherId + ")\r\nand\r\n" + first + "\r\nand\r\n{" + NameSource + "}={?P2}", SharedRule(doc));
        AssertKeeps(SharedRule(doc), new Dictionary<string, string> { ["P1"] = CitySource, ["P2"] = NameSource }, id => id < 3);

        // Comments above and below a comparison move with it, and nothing lands inside them.
        const string commented = "// about city\r\n{Orders.City}={?first} // trailing";
        string moved = NativeSubreportSelection.Change("{T.a}=1 Or {T.a}=2\r\nand\r\n" + commented + "\r\nand\r\n{Orders.Line}={?second} // line",
            [("Orders.City", "first"), ("Orders.Line", "second")], "third", "Orders.Id");
        Assert.Equal("({T.a}=1 Or {T.a}=2)\r\nand\r\n" + commented + "\r\nand\r\n{Orders.Line}={?second} // line\r\nand\r\n{Orders.Id}={?third}", moved);
        // A comparison that stood first moves behind the user's selection. A comment above it stays at the top.
        Assert.Equal("// about city\r\n({T.a}=1 Or {T.a}=2)\r\nand\r\n{Orders.City}={?first} // trailing",
            NativeSubreportSelection.Change(commented + "\r\nand\r\n{T.a}=1 Or {T.a}=2", [("Orders.City", "first")], "first", "Orders.City"));
    }
}
