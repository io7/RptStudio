using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ControlTests
{
    private const string CountrySource = CustomerTable + ".CustomerCountry";

    private static object LinkRow(int id, string name, string city, string country) =>
        new { CustomerID = id, CustomerName = name, CustomerCity = city, CustomerCountry = country, CustomerBalance = 1 };

    // A parent with one subreport whose own selection is the given formula.
    private static ReportDocument ParentWithSelection(string selection)
    {
        byte[] source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt"));
        var child = ReportDocument.Open(source);
        var rule = child.Layout.Scripts.Single(s => s.Kind == "Record selection");
        byte[] filtered = child.SetScript(new("", rule.Name, "Crystal", "Boolean", selection) { Kind = rule.Kind, Ordinal = rule.Ordinal });
        var parent = ReportDocument.Open(source);
        int details = Enumerable.Range(0, parent.Layout.Sections.Count).Single(i => parent.Layout.Sections[i].Name == "Details");
        return ReportDocument.Open(parent.InsertControl(new("", details, "Subreport", "Lines", new(0, 500, 9000, 600))
            { Report = filtered, ReportName = "Lines" }));
    }

    private static string SharedRule(ReportDocument doc) =>
        doc.Layout.Subreports.Single().Layout.Scripts.Single(s => s.Kind == "Record selection").Text;

    private static async Task<string> PrintedText(byte[] report, object data)
    {
        var printed = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data));
        var first = PrintedReport.ReadPage(printed.Pdf, 1);
        return string.Join("\n", Enumerable.Range(1, first.Count).Select(n => n == 1 ? first.Text : PrintedReport.ReadPage(printed.Pdf, n).Text));
    }

    [Theory]
    [InlineData("""{CReport_Models_Customer.CustomerCountry} = "Open" Or {CReport_Models_Customer.CustomerCountry} = "Pending" """)]
    [InlineData("{CReport_Models_Customer.CustomerCountry} = \"Open\" Or {CReport_Models_Customer.CustomerCountry} = \"Pending\" // open lines")]
    [InlineData("""If {CReport_Models_Customer.CustomerCountry} = "Open" Then True Else {CReport_Models_Customer.CustomerCountry} = "Pending" """)]
    public async Task ALinkFiltersTheWholeExistingSelectionForEachParent(string selection)
    {
        var doc = ParentWithSelection(selection);
        var placement = Assert.Single(Subreports(doc));
        byte[] linked = doc.SetSubreportLink(NewLink(placement.Id, CitySource, CitySource));
        string text = await PrintedText(linked, new
        {
            rows = new[] { LinkRow(1, "ParentA", "CityA", ""), LinkRow(2, "ParentB", "CityB", "") },
            subreports = new Dictionary<string, object>
            {
                ["Lines"] = new[]
                {
                    LinkRow(11, "OpenA", "CityA", "Open"), LinkRow(12, "PendA", "CityA", "Pending"), LinkRow(13, "ShutA", "CityA", "Closed"),
                    LinkRow(21, "OpenB", "CityB", "Open"), LinkRow(22, "PendB", "CityB", "Pending")
                }
            }
        });
        Assert.Equal(new[] { "OpenA", "PendA", "OpenB", "PendB" }, Regex.Matches(text, "OpenA|PendA|ShutA|OpenB|PendB").Select(m => m.Value));
    }

    [Theory]
    // These need parentheses: a lower-precedence operator or an open branch would take the comparison.
    [InlineData("{T.a} = 1 Or {T.a} = 2", "({T.a} = 1 Or {T.a} = 2)")]
    [InlineData("{T.a} = 1 xor {T.b}", "({T.a} = 1 xor {T.b})")]
    [InlineData("{T.a} = 1 Eqv {T.b}", "({T.a} = 1 Eqv {T.b})")]
    [InlineData("{T.a} = 1 Imp {T.b}", "({T.a} = 1 Imp {T.b})")]
    [InlineData("If {?p} Then {T.a} = 1 Else {T.a} = 2", "(If {?p} Then {T.a} = 1 Else {T.a} = 2)")]
    [InlineData("Select {T.a} Case 1: True Default: False", "(Select {T.a} Case 1: True Default: False)")]
    [InlineData("// either state\r\n{T.a} = 1 Or {T.a} = 2 // or (more)", "// either state\r\n({T.a} = 1 Or {T.a} = 2) // or (more)")]
    [InlineData("{T.a} = 1 /* x */ Or {T.a} = 2 /* y */", "({T.a} = 1 /* x */ Or {T.a} = 2) /* y */")]
    [InlineData("NumberVar n := 1;\r\n{T.a} = n Or {T.a} = 2;", "NumberVar n := 1;\r\n({T.a} = n Or {T.a} = 2)")]
    [InlineData("{T.a} = 1;", "{T.a} = 1")]
    // These need none and stay byte for byte.
    [InlineData("{T.a} = 1", null)]
    [InlineData("  {T.a} = 1 And Not {T.b}  ", null)]
    [InlineData("({T.a} = 1 Or {T.a} = 2)", null)]
    [InlineData("{T.or} = \"a or b\" and {T.a} = 'if' // or", null)]
    [InlineData("({T.a} = 1 or {T.b}) and {T.c} /* or */", null)]
    [InlineData("NumberVar n := 1; {T.a} = n", null)]
    public void TheLinkComparisonIsAddedToTheWholeSelectionAndCanBeChangedAndCleared(string selection, string? wrapped)
    {
        const string field = "Orders.Id", parameter = "Pm-orders.id", comparison = "{Orders.Id}={?Pm-orders.id}";
        string head = wrapped ?? selection;
        string appended = NativeSubreportSelection.Append(selection, field, parameter);
        Assert.Equal(head + "\r\nand\r\n" + comparison, appended);

        var found = Assert.IsType<NativeSubreportSelection.Clause>(NativeSubreportSelection.Find(appended, field, parameter));
        Assert.Equal("{" + field + "}", appended.Substring(found.FieldAt, found.FieldLength));
        Assert.Equal(head, appended.Remove(found.RemoveAt, found.RemoveLength));

        // A second link adds no parentheses, and the first one is still found.
        string two = NativeSubreportSelection.Append(appended, "Orders.Line", "Pm-orders.line");
        Assert.Equal(appended + "\r\nand\r\n{Orders.Line}={?Pm-orders.line}", two);
        Assert.NotNull(NativeSubreportSelection.Find(two, field, parameter));
    }

    [Fact]
    public void ACommentOnlySelectionTakesTheComparisonAndGivesItBack()
    {
        const string comment = "// nothing yet";
        string appended = NativeSubreportSelection.Append(comment, "Orders.Id", "p");
        Assert.Equal(comment + "\r\n (  {Orders.Id} = {?p}  )  ", appended);
        var found = Assert.IsType<NativeSubreportSelection.Clause>(NativeSubreportSelection.Find(appended, "Orders.Id", "p"));
        Assert.StartsWith(comment, appended.Remove(found.RemoveAt, found.RemoveLength));
        Assert.DoesNotContain("{", appended.Remove(found.RemoveAt, found.RemoveLength));
    }

    // Selections written before the parentheses were added can have one comparison behind an Or. A further link puts the
    // user's own part in parentheses, and both comparisons stay at the end.
    [Fact]
    public void AnEarlierLinkComparisonLeavesTheParenthesesWhenAnotherIsAdded()
    {
        const string earlier = "{T.a} = 1 Or {T.a} = 2\r\nand\r\n{Orders.Id}={?first}";
        string appended = NativeSubreportSelection.Change(earlier, [("Orders.Id", "first")], "second", "Orders.Line");
        Assert.Equal("({T.a} = 1 Or {T.a} = 2)\r\nand\r\n{Orders.Id}={?first}\r\nand\r\n{Orders.Line}={?second}", appended);
        var found = Assert.IsType<NativeSubreportSelection.Clause>(NativeSubreportSelection.Find(appended, "Orders.Id", "first"));
        Assert.Equal("({T.a} = 1 Or {T.a} = 2)\r\nand\r\n{Orders.Line}={?second}", appended.Remove(found.RemoveAt, found.RemoveLength));
    }

    [Fact]
    public void ALinkOnASelectionWithOrCanBeChangedAndCleared()
    {
        const string manual = """{CReport_Models_Customer.CustomerCountry} = "Open" Or {CReport_Models_Customer.CustomerCountry} = "Pending" """;
        var doc = ParentWithSelection(manual);
        var placement = Assert.Single(Subreports(doc));
        var linked = ReportDocument.Open(doc.SetSubreportLink(NewLink(placement.Id, CitySource, CitySource)));
        var link = Assert.Single(Assert.Single(Subreports(linked)).SubreportLinks!);
        Assert.True(link.CanSetSelection);

        var changed = ReportDocument.Open(linked.SetSubreportLink(new(Subreports(linked)[0].Id, link.Parameter, link.Source)
            { SelectData = true, SelectionField = NameSource }));
        Assert.Contains("{" + NameSource + "}={?" + link.Parameter + "}", SharedRule(changed));
        var cleared = ReportDocument.Open(changed.SetSubreportLink(new(Subreports(changed)[0].Id, link.Parameter, link.Source)
            { SelectData = false }));
        Assert.DoesNotContain("{?", SharedRule(cleared));
        Assert.Contains("\"Pending\"", SharedRule(cleared));
        Assert.False(Assert.Single(Assert.Single(Subreports(cleared)).SubreportLinks!).SelectData);
    }

    // Without data selection a link leaves the shared child alone. Turning selection on later filters every placement.
    [Fact]
    public void SelectionTurnedOnInASecondEditNeedsEveryPlacementLinked()
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        var one = ReportDocument.Open(doc.SetSubreportLink(NewLink(Placement(doc, "ByName").Id, CitySource)));
        var link = Placement(one, "ByName").SubreportLinks!.Single(l => l.Parameter == "Pm-" + CitySource);
        SubreportLinkChange Select(ReportDocument source, string placement) =>
            new(Placement(source, placement).Id, link.Parameter, CitySource) { SelectData = true, SelectionField = CitySource };

        var error = Assert.Throws<ArgumentException>(() => one.SetSubreportLink(Select(one, "ByName")));
        Assert.Contains("Another placement uses this subreport", error.Message);
        Assert.Throws<ArgumentException>(() => new NativeEdit(one.Layout.Revision!, SetSubreportLinks: [Select(one, "ByName")]).Apply(one));

        // Linking the other placement in the same edit, or before, lets the selection on.
        var add = new SubreportLinkChange(Placement(one, "ByCity").Id, link.Parameter, NameSource, "Add");
        var together = ReportDocument.Open(one.SetSubreportLinks([add, Select(one, "ByName")]));
        Assert.All(new[] { "ByName", "ByCity" }, name =>
            Assert.True(Placement(together, name).SubreportLinks!.Single(l => l.Parameter == link.Parameter).SelectData));
    }

    [Fact]
    public void AnOrdinaryParameterAlsoNeedsEveryPlacementBeforeItSelectsData()
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        var unlinked = ReportDocument.Open(doc.SetSubreportLink(new(Placement(doc, "ByCity").Id, ChildKey, null, "Remove")));
        var source = Assert.Single(Placement(unlinked, "ByName").SubreportLinks!).Source;
        Assert.Throws<ArgumentException>(() => unlinked.SetSubreportLink(
            new(Placement(unlinked, "ByName").Id, ChildKey, source) { SelectData = true, SelectionField = CitySource }));

        var none = ReportDocument.Open(unlinked.SetSubreportLink(new(Placement(unlinked, "ByName").Id, ChildKey, null, "Remove")));
        Assert.Throws<ArgumentException>(() => none.SetSubreportLink(
            new(Placement(none, "ByName").Id, ChildKey, source, "Add") { SelectData = true, SelectionField = CitySource }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedPlacementsStoreOneLinkStateWhicheverOfThemAskedForIt(bool reverse)
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        // One dialog OK: Select data is set on one placement's new parameter and left clear on the other's.
        SubreportLinkChange[] changes = [NewLink(Placement(doc, "ByName").Id, CitySource, reverse ? null : CitySource),
            NewLink(Placement(doc, "ByCity").Id, CitySource, reverse ? CitySource : null)];
        byte[] written = doc.SetSubreportLinks(changes);
        var result = ReportDocument.Open(written);
        foreach (string placement in new[] { "ByName", "ByCity" })
        {
            var link = Placement(result, placement).SubreportLinks!.Single(l => l.Parameter == "Pm-" + CitySource);
            Assert.Equal(((bool?)true, CitySource), (link.SelectData, link.SelectionField));
            Assert.True(link.CanSetSelection);
        }
        Assert.Equal(written, result.SaveDesign(new()));
        var mismatch = Assert.Throws<ArgumentException>(() => doc.SetSubreportLinks(
            [changes[0] with { SelectData = true, SelectionField = CitySource }, changes[1] with { SelectData = false, SelectionField = null }]));
        Assert.Contains("one selection field", mismatch.Message);
    }

    [Fact]
    public void ALinkAddedToAFilteredSharedParameterIsStoredFiltered()
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        var source = Assert.Single(Placement(doc, "ByName").SubreportLinks!).Source;
        var filtered = ReportDocument.Open(doc.SetSubreportLink(
            new(Placement(doc, "ByName").Id, ChildKey, source) { SelectData = true, SelectionField = CitySource }));
        var removed = ReportDocument.Open(filtered.SetSubreportLink(new(Placement(filtered, "ByName").Id, ChildKey, null, "Remove")));
        var added = ReportDocument.Open(removed.SetSubreportLink(new(Placement(removed, "ByName").Id, ChildKey, source, "Add")));
        var link = Assert.Single(Placement(added, "ByName").SubreportLinks!);
        Assert.Equal(((bool?)true, CitySource), (link.SelectData, link.SelectionField));
    }

    [Theory]
    [InlineData("Pm-CReport_Models_Customer.CustomerCity")]
    [InlineData("Chosen city")]
    public void ARangeParameterIsNotALinkTarget(string name)
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        var declared = ReportDocument.Open(doc.SetParameter(new("/7", "Create",
            Definition: new ParameterDefinition { Name = name, Type = "String", ValueKind = "Range" })));
        var placement = Placement(declared, "ByName");
        Assert.DoesNotContain(placement.SubreportLinkParameters ?? [], p => p.Parameter == name);
        var refused = Assert.Throws<ArgumentException>(() => declared.SetSubreportLink(new(placement.Id, name, CitySource, "Add")));
        Assert.Contains("one discrete value", refused.Message);
        if (!name.StartsWith("Pm-", StringComparison.Ordinal)) return;
        var error = Assert.Throws<ArgumentException>(() => declared.SetSubreportLink(NewLink(placement.Id, CitySource)));
        Assert.Contains("or a range", error.Message);
    }

    [Fact]
    public void ARangeParameterOfTheParentIsNotALinkSource()
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        var declared = ReportDocument.Open(doc.SetParameter(new("", "Create",
            Definition: new ParameterDefinition { Name = "Cities", Type = "String", ValueKind = "Range" })));
        Assert.DoesNotContain(declared.Layout.SubreportLinkFields!, f => f.Source == "?Cities");
        var error = Assert.Throws<ArgumentException>(() => declared.SetSubreportLink(NewLink(Placement(declared, "ByName").Id, "?Cities")));
        Assert.Contains("single-value parameter", error.Message);
    }

    // Crystal parameter names ignore case, and a link to a new parameter already accepts any casing.
    [Fact]
    public void AParameterNameInAnotherCaseSelectsDataLikeTheStoredOne()
    {
        var doc = ParentWithSelection("");
        var placement = Assert.Single(Subreports(doc));
        string stored = "Pm-" + CitySource;
        var created = ReportDocument.Open(doc.SetSubreportLink(
            NewLink(placement.Id, CitySource, CitySource) with { Parameter = stored.ToLowerInvariant() }));
        Assert.Contains("{?" + stored + "}", SharedRule(created));

        var changed = ReportDocument.Open(created.SetSubreportLink(new(Subreports(created)[0].Id, stored.ToUpperInvariant(), CitySource)
            { SelectData = true, SelectionField = NameSource }));
        Assert.Contains("{" + NameSource + "}={?" + stored + "}", SharedRule(changed).Replace(" ", ""));
        var moved = ReportDocument.Open(changed.SetSubreportLink(new(Subreports(changed)[0].Id, stored.ToUpperInvariant(), NameSource)));
        var removed = ReportDocument.Open(moved.SetSubreportLink(
            new(Subreports(moved)[0].Id, stored.ToLowerInvariant(), NameSource) { SelectData = false }));
        var added = Assert.Single(Assert.Single(Subreports(removed)).SubreportLinks!);
        Assert.Equal((stored, NameSource, (bool?)false), (added.Parameter, added.Source, added.SelectData));
    }

    [Fact]
    public void ALinkIsNamedOnceInOneEditWhateverItsCase()
    {
        var doc = ParentWithSelection("");
        var link = NewLink(Assert.Single(Subreports(doc)).Id, CitySource);
        var error = Assert.Throws<ArgumentException>(() => doc.SetSubreportLinks([link, link with { Parameter = link.Parameter.ToUpperInvariant() }]));
        Assert.Contains("once", error.Message);
    }
}
