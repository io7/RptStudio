using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.EditorHost;
using RptStudio.VisualStudio;
using Xunit;
using static RptStudio.Tests.GroupOrderPrintTests;

namespace RptStudio.Tests;

/// <summary>
/// The records follow stored reports of Crystal 8.5 to 14 with named groups for texts, numbers and currencies, and one with
/// a formula for the group order. No stored report was found that discards the other records or that names groups of dates.
/// </summary>
public sealed class GroupOrderAuthoringTests
{
    // Tag 231 starts with the choice for the records of no named group.
    internal static byte[] WithOthers(byte[] report, byte choice)
    {
        var payload = ParameterAuthoringTests.Payload(report);
        var record = TslvReader.ReadAll(payload).Single(r => r.Tag == 231);
        payload[record.StreamOffset + 8] = (byte)(choice ^ 231);
        return NativeReportFixture.ReplaceContents(report, "", envelope => ContentsCodec.Encode(payload, envelope));
    }

    private static LayoutGroup Only(byte[] report) => Assert.Single(ReportDocument.Open(report).Layout.Groups);

    private static void AssertDetails(GroupOrderDetails expected, GroupOrderDetails? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.Named, actual.Named);
        // Only the choice with a group for the others uses its name. The report keeps one either way.
        string? othersName = actual.Others == "Together" ? actual.OthersName : null;
        Assert.Equal((expected.Others, expected.OthersName, expected.Formula, expected.Syntax), (actual.Others, othersName, actual.Formula, actual.Syntax));
    }

    // The same design. The file around it can keep the space of a longer one.
    private static void AssertSame(byte[] expected, byte[] actual) => Assert.Equal(ParameterAuthoringTests.Payload(expected), ParameterAuthoringTests.Payload(actual));

    private static string Refused(byte[] report, string order, GroupOrderDetails? details = null) =>
        Assert.Throws<ArgumentException>(() => SetOrder(report, order, details)).Message;

    private static byte[] WithParameter(byte[] report) =>
        ReportDocument.Open(report).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Sort", Type = "Number" }));

    // Every comparison that the editors offer, for each kind of field that has a stored example.
    public static TheoryData<string, NamedGroup[]> Conditions => new()
    {
        { "ledger.region", [Group("One", "Equal", "North"), Group("Not", "NotEqual", "He said \"no\""), Group("List", "OneOf", "East; West"), Group("Less", "Less", "B"),
            Group("Most", "LessOrEqual", "C"), Group("More", "Greater", "X"), Group("Least", "GreaterOrEqual", "Y"), Group("Range", "Between", "D", "F"),
            Group("Start", "StartsWith", "So"), Group("Mask", "Like", "?est*"), Group("Own", "Formula", "Length ({ledger.region}) > 4")] },
        { "ledger.id", [Group("One", "Equal", "1"), Group("Not", "NotEqual", "-2"), Group("List", "OneOf", "3; 4"), Group("Range", "Between", "5", "6"),
            Group("Own", "Formula", "{ledger.id} mod 2 = 0")] },
        { "ledger.amount", [Group("One", "Equal", "10.00"), Group("More", "Greater", "20.50"), Group("Range", "Between", "-3.00", "4.125")] }
    };

    [Theory, MemberData(nameof(Conditions))]
    public void EveryComparisonComesBackAsItWasEntered(string field, NamedGroup[] groups)
    {
        foreach (string others in new[] { "Together", "Separate" })
        {
            var wanted = Named(others, groups);
            var saved = SetOrder(Report(field), "Specified", wanted);
            var group = Only(saved);
            Assert.Equal(("Specified", false, true), (group.Order, group.CanEditOrder, group.CanSetOrder));
            AssertDetails(wanted, group.OrderDetails);
            // The editors send what they show, and nothing in the report changes.
            Assert.Equal(saved, SetOrder(saved, "Specified", wanted));
            Assert.Equal(saved, ReportDocument.Open(saved).SaveDesign(new()));
        }
    }

    [Theory]
    [InlineData("Ascending")]
    [InlineData("Descending")]
    public void AnOrdinaryOrderRestoresTheReportItCameFrom(string order)
    {
        var report = SetOrder(WithParameter(Report()), order);
        var named = SetOrder(report, "Specified", Named("Separate", Group("North", "Equal", "North")));
        AssertSame(report, SetOrder(named, order));
        var formula = SetOrder(report, "Formula", new() { Formula = "{?Sort}", Syntax = "Crystal" });
        AssertSame(report, SetOrder(formula, order));
        AssertSame(report, SetOrder(SetOrder(named, "Formula", new() { Formula = "{?Sort}" }), order));
        AssertSame(named, SetOrder(formula, "Specified", Named("Separate", Group("North", "Equal", "North"))));
        Assert.Equal(report, SetOrder(report, order));
    }

    [Fact]
    public void NamedGroupsCanBeRenamedMovedAddedAndRemoved()
    {
        var report = Report();
        var saved = SetOrder(report, "Specified", Named("Together", Group("A", "Equal", "North"), Group("B", "Equal", "South")));
        var changed = Named("Together", Group("South", "Equal", "South"), Group("North", "Equal", "North"), Group("East", "StartsWith", "Ea")) with { OthersName = "Elsewhere" };
        saved = SetOrder(saved, "Specified", changed);
        AssertDetails(changed, Only(saved).OrderDetails);
        // The same groups entered at once give the same report.
        AssertSame(SetOrder(report, "Specified", changed), saved);
        AssertDetails(Named("Separate", changed.Named![2]), Only(SetOrder(saved, "Specified", Named("Separate", changed.Named![2]))).OrderDetails);
    }

    [Fact]
    public void AGroupWithoutANameTakesItsValue()
    {
        var details = Only(SetOrder(Report(), "Specified", Named("Together", Group("", "Equal", "North"), Group(" South ", "Equal", "South")))).OrderDetails!;
        Assert.Equal(["North", "South"], details.Named!.Select(g => g.Name));
    }

    [Fact]
    public void AConditionOnSeveralLinesKeepsItsText()
    {
        const string condition = "{ledger.region} = \"North\" // north\r\nOr {ledger.region} = \"South\"";
        var report = SetOrder(Report(), "Specified", Named("Together", Group("Near", "Formula", condition)));
        // A web page sends a line feed for each line break.
        var stored = Assert.Single(Only(report).OrderDetails!.Named!);
        Assert.Equal(condition, stored.Value);
        AssertSame(report, SetOrder(report, "Specified", Named("Together", stored with { Value = condition.ReplaceLineEndings("\n") })));
        var renamed = Only(SetOrder(report, "Specified", Named("Together", stored with { Name = "Close", Value = condition.ReplaceLineEndings("\n") })));
        Assert.Equal(condition, Assert.Single(renamed.OrderDetails!.Named!).Value);

        // A value with a line break fits no text box, so the editors show the formula.
        const string value = "{ledger.region} = \"North\r\nSouth\"";
        report = SetOrder(Report(), "Specified", Named("Together", Group("Near", "Formula", value)));
        Assert.Equal(Group("Near", "Formula", value), Assert.Single(Only(report).OrderDetails!.Named!));
    }

    [Fact]
    public void AFormulaAfterTheOrderFormulaKeepsItsReferences()
    {
        var report = SetOrder(Report(), "Formula", new() { Formula = "crDescendingOrder" });
        report = ReportDocument.Open(report).SetScript(new("", "\u00c5r", "Crystal", "Auto", "{ledger.id}"));
        var doc = ReportDocument.Open(report);
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        report = doc.InsertControl(new("", details, "Field", "Year", new(6000, 0, 1500, 240)) { Binding = "@\u00e5r", BindingKind = "Formula" });
        report = SetOrder(report, "Ascending");
        doc = ReportDocument.Open(report);
        var placed = Assert.Single(doc.Layout.Scripts, s => s.Kind == "Formula field");
        Assert.Equal(("\u00c5r", placed.Ordinal), (placed.Name, doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Year").FormulaOrdinal));
    }

    [Fact]
    public void TheRecordSortOnTheGroupsFieldFollowsAnOrdinaryOrder()
    {
        // Tag 41 with a database field, its name and a descending direction.
        byte[] name = "ledger.region\0"u8.ToArray(), body = [0, 0, 0, (byte)name.Length, ..name, 0, 0, 0, 1];
        var report = NativeReportFixture.ReplaceContents(Report(order: "Descending"), "", envelope => ContentsCodec.Encode(
            [..ContentsCodec.Decode(envelope), 0xf8, 41, 7, 1, 0, 0, 0, (byte)body.Length, ..body.Select(b => (byte)(b ^ 41))], envelope));
        report = SetOrder(SetOrder(report, "Ascending"), "Descending");
        static (string, bool) Order(byte[] file) => (Only(file).Order, Only(file).CanEditOrder);
        Assert.Equal(("Descending", true), Order(report));
        var ascending = SetOrder(report, "Ascending");
        Assert.Equal(("Ascending", true), Order(ascending));
        AssertSame(report, SetOrder(ascending, "Descending"));

        // The sort still orders the records inside a named group.
        var named = SetOrder(report, "Specified", Named("Separate", Group("Late", "Greater", "M")));
        Assert.Equal(1, TslvReader.ReadAll(ParameterAuthoringTests.Payload(named)).Single(r => r.Tag == 41).Data[^1]);
        AssertSame(ascending, SetOrder(named, "Ascending"));
        AssertSame(report, SetOrder(named, "Descending"));
    }

    [Fact]
    public void ANameCanHoldTheNameOfTheOrderFormula()
    {
        var details = Named("Together", Group("@Group Sort Order Formula", "Equal", "North")) with { OthersName = "Not @Group Sort Order Formula" };
        var report = SetOrder(Report(), "Specified", details);
        Assert.Equal("Specified", Only(report).Order);
        AssertDetails(details, Only(report).OrderDetails);
        Assert.Equal("Formula", Only(SetOrder(report, "Formula", new() { Formula = "1" })).Order);
    }

    [Fact]
    public void AReportThatDiscardsTheOthersKeepsThatChoice()
    {
        var report = Report();
        var wanted = Named("Discard", Group("North", "Equal", "North"));
        Assert.Equal("RptStudio prints a report that discards all other records, but cannot store this choice yet.", Refused(report, "Specified", wanted));
        var stored = WithOthers(SetOrder(report, "Specified", Named("Separate", Group("North", "Equal", "North"))), 1);
        AssertDetails(wanted, Only(stored).OrderDetails);
        Assert.Equal(stored, SetOrder(stored, "Specified", wanted));
        AssertSame(report, SetOrder(stored, "Ascending"));
    }

    [Theory]
    [InlineData("Crystal", "// First\r\nIf {?Sort} > 0 Then crDescendingOrder Else crAscendingOrder")]
    [InlineData("Basic", "If {?Sort} > 0 Then\r\n  formula = crDescendingOrder\r\nElse\r\n  formula = crAscendingOrder\r\nEnd If")]
    public void AFormulaForTheOrderCanBeAddedChangedAndRemoved(string syntax, string text)
    {
        var report = SetOrder(WithParameter(Report()), "Descending");
        var wanted = new GroupOrderDetails { Formula = text, Syntax = syntax };
        var saved = SetOrder(report, "Formula", wanted);
        var group = Only(saved);
        Assert.Equal(("Formula", false, true), (group.Order, group.CanEditOrder, group.CanSetOrder));
        AssertDetails(wanted, group.OrderDetails);
        Assert.Equal(saved, SetOrder(saved, "Formula", wanted));
        // It is no formula field of the report.
        Assert.DoesNotContain(ReportDocument.Open(saved).Layout.Scripts, s => s.Name.Contains("Sort Order"));
        // The parameter it reads is in use.
        Assert.Throws<ArgumentException>(() => ReportDocument.Open(saved).SetParameter(new("", "Delete", "Sort")));
        var other = new GroupOrderDetails { Formula = "crOriginalOrder", Syntax = "Crystal" };
        var replaced = SetOrder(saved, "Formula", other);
        AssertDetails(other, Only(replaced).OrderDetails);
        AssertSame(SetOrder(report, "Formula", other), replaced);
        AssertSame(report, SetOrder(replaced, "Descending"));
    }

    [Fact]
    public void TheFormulasOfTwoGroupsAndOfAFieldKeepTheirPlaces()
    {
        var doc = ReportDocument.Open(WithParameter(Report()));
        var report = doc.InsertGroup(new("", "ledger.id", "Descending"));
        var first = new GroupOrderDetails { Formula = "{?Sort}", Syntax = "Crystal" };
        var second = new GroupOrderDetails { Formula = "1 - {?Sort}", Syntax = "Crystal" };
        report = SetOrder(SetOrder(report, "Formula", first), "Formula", second, level: 1);
        report = ReportDocument.Open(report).SetScript(new("", "Later", "Crystal", "Auto", "{ledger.id} + 1"));
        void Check(byte[] bytes, GroupOrderDetails? outer, GroupOrderDetails? inner)
        {
            var layout = ReportDocument.Open(bytes).Layout;
            Assert.Equal((outer?.Formula, inner?.Formula), (layout.Groups[0].OrderDetails?.Formula, layout.Groups[1].OrderDetails?.Formula));
            Assert.Equal("{ledger.id} + 1", layout.Scripts.Single(s => s.Name == "Later").Text);
        }
        Check(report, first, second);
        // The formulas after a removed one move up.
        Check(SetOrder(report, "Ascending"), null, second);
        Check(SetOrder(report, "Descending", level: 1), first, null);
        Check(SetOrder(SetOrder(report, "Ascending"), "Specified", Named("Together", Group("Few", "Less", "3")), level: 1), null, null);
    }

    [Fact]
    public void ARefusedOrderSaysWhatToChange()
    {
        var report = ReportDocument.Open(WithParameter(Report())).SetScript(new("", "Double", "Crystal", "Auto", "{ledger.id} * 2"));
        string Specified(params NamedGroup[] groups) => Refused(report, "Specified", Named("Together", groups));
        var north = Group("North", "Equal", "North");
        Assert.Equal("Add at least one named group.", Specified());
        Assert.Equal("Enter a name for group 2.", Specified(north, Group(" ", "StartsWith", "S")));
        Assert.Equal("Two groups have the name \"north\". Give each group its own name.", Specified(north, Group("north", "Equal", "South")));
        Assert.Equal("Two groups have the name \"The rest\". Give each group its own name.", Specified(Group("The rest", "Equal", "North")));
        Assert.Equal("Enter a value for the group \"North\".", Specified(Group("North", "Equal", "")));
        Assert.Equal("Enter the values of the group \"Two\", with a semicolon between them.", Specified(Group("Two", "OneOf", " ; ")));
        Assert.Equal("Enter the formula of the group \"Own\".", Specified(Group("Own", "Formula", " ")));
        Assert.StartsWith("The condition of the group \"Own\" is not valid: ", Specified(Group("Own", "Formula", "{ledger.region} = ")));
        Assert.Equal("The condition of the group \"Own\" must give True or False.", Specified(Group("Own", "Formula", "Length({ledger.region})")));
        foreach (string text in new[] { "{ledger.id} = 1", "{@Double} = 1", "{?Sort} = 1", "PageNumber = 1", "RecordNumber = 1", "Shared NumberVar n; n = 1" })
            Assert.Equal("The condition of the group \"Own\" can use only {ledger.region}.", Specified(Group("Own", "Formula", text)));
        Assert.Equal("Enter a name for the group with all other records.", Refused(report, "Specified", Named("Together", north) with { OthersName = " " }));
        Assert.Equal("Choose what happens to the records of no named group.", Refused(report, "Specified", new() { Named = [north] }));
        Assert.Equal("A specified order has named groups, not a formula.", Refused(report, "Specified", Named("Together", north) with { Formula = "0" }));

        var numbers = Report("ledger.amount");
        Assert.Equal("Enter a number for the group \"Low\", for example 1250.50.", Refused(numbers, "Specified", Named("Separate", Group("Low", "Less", "ten"))));
        Assert.Equal("The first value of the group \"Low\" is larger than its last value.", Refused(numbers, "Specified", Named("Separate", Group("Low", "Between", "5", "1"))));
        Assert.Equal("Choose how the group \"Low\" compares its field.", Refused(numbers, "Specified", Named("Separate", Group("Low", "StartsWith", "1"))));

        string Formula(string text) => Refused(report, "Formula", new() { Formula = text });
        Assert.Equal("Enter the group order formula.", Formula("// Later"));
        Assert.StartsWith("The group order formula is not valid: ", Formula("If {?Sort} Then"));
        Assert.Equal("The group order formula must give crAscendingOrder, crDescendingOrder or crOriginalOrder.", Formula("\"down\""));
        Assert.Equal("The group order formula cannot use {ledger.id}. The order is decided once, before the groups print. Use parameters and constants.", Formula("{ledger.id}"));
        Assert.Contains("{@Double}, which reads {ledger.id}", Formula("{@Double}"));
        Assert.StartsWith("The group order formula cannot use RecordNumber", Formula("RecordNumber"), StringComparison.OrdinalIgnoreCase);

        Assert.Equal("An ascending or descending order has no named groups and no formula.", Refused(report, "Descending", Named("Together", north)));
        Assert.Equal("Choose ascending, descending or specified order, or a formula.", Refused(report, "OriginalOrder"));
        Assert.Throws<ArgumentException>(() => ReportDocument.Open(report).SetGroupOrder(new("", "nothing", "Ascending")));
    }

    [Theory]
    [InlineData("TemporalStamps.rpt", "Monthly")]
    [InlineData("TemporalStamps.rpt", "ByHour")]
    [InlineData("TemporalTimes.rpt", "ByMinute")]
    public void ADateOrTimeGroupTakesAFormulaButNoNamedGroups(string file, string interval)
    {
        const string field = "customer.since_date";
        var report = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, file))).InsertGroup(new("", field, "Ascending") { Interval = interval });
        report = SetOrder(report, "Descending");
        Assert.Null(Only(report).NamedGroupOperators);
        Assert.Equal($"RptStudio cannot store a specified order for {{{field}}} yet. Choose a group on a text or number field.",
            Refused(report, "Specified", Named("Together", Group("One", "Equal", "1"))));
        // A formula says nothing about the field, and the interval stays.
        var formula = SetOrder(report, "Formula", new() { Formula = "crAscendingOrder" });
        Assert.Equal(("Formula", interval), (Only(formula).Order, Only(formula).Interval));
        AssertSame(report, SetOrder(formula, "Descending"));
    }

    [Fact]
    public async Task BothEditorsSendOneEditTogetherWithTheirPendingChanges()
    {
        var report = Report();
        var doc = ReportDocument.Open(report);
        string group = doc.Layout.Groups[0].Id;
        var id = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Id");
        var bounds = id.Bounds with { Left = 4500 };
        // Visual Studio writes its own contract types.
        var visualStudio = EngineJson.Serialize(new TemplateWrite
        {
            Revision = doc.Layout.Revision!, Changes = null,
            SetGroupOrder = new() { Group = group, Order = "Specified", Details = new() { Others = "Together", OthersName = "The rest", Named = [new() { Name = "Few", Operator = "Between", Value = "A", To = "F" }] } }
        });
        // VS Code sends the dialog's object, which leaves out what a condition does not use.
        var code = JsonSerializer.SerializeToUtf8Bytes(new { revision = doc.Layout.Revision, setGroupOrder = new { scope = "", group, order = "Specified",
            details = new { named = new[] { new { name = "Few", @operator = "Between", value = "A", to = "F" } }, others = "Together", othersName = "The rest" } } });
        var expected = SetOrder(report, "Specified", Named("Together", Group("Few", "Between", "A", "F")));
        Assert.All(new[] { visualStudio, code }, json => Assert.Equal(expected, JsonSerializer.Deserialize<NativeEdit>(json, NativeEdit.JsonOptions(true))!.Apply(doc)));

        var both = ReportDocument.Open(new NativeEdit(doc.Layout.Revision!, new() { Bounds = { [id.Id] = bounds }, GroupOrders = { [group] = "Descending" } },
            SetGroupOrder: new("", group, "Formula", new() { Formula = "crOriginalOrder" })).Apply(doc));
        Assert.Equal("Formula", both.Layout.Groups[0].Order);
        Assert.Equal(bounds, both.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Id").Bounds);

        // Visual Studio reads the same values back.
        using var input = new MemoryStream();
        await EngineTransport.WriteInputAsync(input, expected, null, null);
        input.Position = 0;
        using var output = new MemoryStream();
        using var error = new StringWriter();
        Assert.True(await EditorWorker.Run(["inspect"], input, output, error) == 0, error.ToString());
        var layout = EngineJson.Deserialize<TemplateLayout>(output.ToArray());
        var read = Assert.Single(layout.Groups);
        Assert.True(read.CanSetOrder);
        Assert.Equal(NamedGroupConditions.TextOperators, read.NamedGroupOperators);
        Assert.Equal(("Few", "Between", "A", "F"), (read.OrderDetails!.Named![0].Name, read.OrderDetails.Named[0].Operator, read.OrderDetails.Named[0].Value, read.OrderDetails.Named[0].To));
    }

    [Fact]
    public void AGroupInASubreportChangesOnlyThatSubreport()
    {
        var parent = ReportDocument.Open(Report());
        int header = parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Report header");
        var whole = parent.InsertControl(new("", header, "Subreport", "Sub", new(0, 0, 9000, 300)) { Report = Report(), ReportName = "Sub.rpt" });
        var doc = ReportDocument.Open(whole);
        var sub = Assert.Single(doc.Layout.Subreports);
        var details = Named("Separate", Group("North", "Equal", "North"));
        var saved = doc.SetGroupOrder(new(sub.Id, sub.Layout.Groups[0].Id, "Specified", details));
        var after = ReportDocument.Open(saved).Layout;
        Assert.Equal("Ascending", after.Groups[0].Order);
        AssertDetails(details, after.Subreports[0].Layout.Groups[0].OrderDetails);
        AssertSame(whole, saved);
        var back = ReportDocument.Open(saved).SetGroupOrder(new(sub.Id, sub.Layout.Groups[0].Id, "Ascending"));
        Assert.Equal(ParameterAuthoringTests.Payload(whole, "Subdocument 1"), ParameterAuthoringTests.Payload(back, "Subdocument 1"));
    }
}
