using System.Text.Json;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// A summary names its group by a field, and by an interval for a date. The converter knows only a group on each value of
// a field. For every other one the formula printed the total of the whole report as that of the group.
public sealed class SummaryGroupTests
{
    // Amounts 30 and 20 in January, 40 in February and 5 in July of the next year, on two days in January.
    private static readonly (int Amount, string Day)[] Sales = [(30, "2026-01-05T10:15:20"), (40, "2026-02-05T10:15:40"), (20, "2026-01-20T10:45:20"), (5, "2027-07-30T22:15:20")];

    private static ReportDocument Dated(string interval = "Monthly", string order = "Ascending") =>
        Open(Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TemporalStamps.rpt"))).InsertGroup(new("", "customer.since_date", order) { Interval = interval }));

    private static ReportDocument Formula(ReportDocument doc, string name, string text, string section = "Details", int left = 6000, string syntax = "Crystal")
    {
        int at = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith(section, StringComparison.OrdinalIgnoreCase));
        doc = Open(doc.SetScript(new("", name, syntax, "String", text)));
        return Open(doc.InsertControl(new("", at, "Field", name, new(left, 0, 4000, 240)) { Binding = "@" + name, BindingKind = "Formula" }));
    }

    private static object Rows => Sales.Select(s => new Dictionary<string, object> { ["customer.customer_id"] = s.Amount, ["customer.since_date"] = s.Day }).ToArray();

    // The texts between the brackets that the formulas print, in the order of the page.
    private static async Task<string> Print(ReportDocument doc, bool child = false)
    {
        var (text, warnings) = child ? await PrintAsync(Inside(doc), JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = Rows } }))
            : await PrintAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = Rows }));
        Assert.Empty(warnings);
        return string.Join(" ", System.Text.RegularExpressions.Regex.Matches(text, "<([^>]*)>").Select(m => m.Groups[1].Value));
    }

    private static byte[] Inside(ReportDocument child)
    {
        var main = Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Number)]));
        return Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 11000, 6000)) { ReportName = "Lines.rpt", Report = child.SaveDesign(new()) })).SaveDesign(new());
    }

    [Theory]
    [InlineData("Sum({customer.customer_id}, {customer.since_date}, \"monthly\")", "50 50 40 5")]
    [InlineData("sum ( {customer.customer_id} , {customer.since_date} , 'Monthly' )", "50 50 40 5")]
    [InlineData("Average({customer.customer_id}, {customer.since_date}, \"monthly\")", "25 25 40 5")]
    [InlineData("Count({customer.customer_id}, {customer.since_date}, \"monthly\")", "2 2 1 1")]
    [InlineData("DistinctCount({customer.customer_id}, {customer.since_date}, \"monthly\")", "2 2 1 1")]
    [InlineData("Maximum({customer.customer_id}, {customer.since_date}, \"monthly\")", "30 30 40 5")]
    [InlineData("Minimum({customer.customer_id}, {customer.since_date}, \"monthly\")", "20 20 40 5")]
    [InlineData("NthLargest(1, {customer.customer_id}, {customer.since_date}, \"monthly\")", "30 30 40 5")]
    [InlineData("Median({customer.customer_id}, {customer.since_date}, \"monthly\")", "25 25 40 5")]
    // Without the interval, the only group on the field is meant.
    [InlineData("Sum({customer.customer_id}, {customer.since_date})", "50 50 40 5")]
    [InlineData("Sum({customer.customer_id})", "95 95 95 95")]
    [InlineData("100 * Sum({customer.customer_id}, {customer.since_date}, \"monthly\") / Sum({customer.customer_id})", "53 53 42 5")]
    public async Task ASummaryOfAMonthReadsThatMonth(string summary, string printed)
    {
        var doc = Formula(Dated(), "F", "\"<\" & ToText(" + summary + ", 0) & \">\" // Sum({customer.customer_id}, {customer.since_date}, \"weekly\")");
        Assert.Equal(printed, await Print(doc));
        Assert.Equal(printed, await Print(doc, child: true));
        Assert.Equal(printed, await Print(Formula(Dated(), "F", "formula = \"<\" & ToText(" + summary.Replace('\'', '"') + ", 0) & \">\"", syntax: "Basic")));
    }

    // In Basic, a space and an underscore at the end of a line join it with the next one.
    [Theory]
    [InlineData("Sum({customer.customer_id}, _\n    {customer.since_date}, \"monthly\")")]
    [InlineData("Sum({customer.customer_id}, _\r\n\t{customer.since_date}, _ \r\n\t\"monthly\")")]
    [InlineData("Sum({customer.customer_id} _\n, {customer.since_date} _\n, \"monthly\" _\n)")]
    [InlineData("Sum( _\n{customer.customer_id}, _\n{customer.since_date}, \"monthly\")")]
    [InlineData("Sum _\n({customer.customer_id}, {customer.since_date}, \"monthly\")")]
    public async Task ABasicSummaryOnSeveralLinesReadsTheSameGroup(string summary)
    {
        const string line = "Sum({customer.customer_id}, {customer.since_date}, \"monthly\")";
        var found = new List<FormulaCalls.Call>();
        Assert.Equal("1 + 0", FormulaCalls.Replace("1 + " + summary, true, call =>
        {
            found.Add(call);
            return "0";
        }));
        Assert.Equal(["{customer.customer_id}", "{customer.since_date}", "\"monthly\""], Assert.Single(found).Arguments);

        // It stopped the print: "this report has no group for Sum(".
        foreach (bool child in new[] { false, true }) Assert.Equal(await Balance(line, child), await Balance(summary, child));

        static async Task<string> Balance(string total, bool child)
        {
            var doc = Formula(Dated(), "F", "WhilePrintingRecords\nGlobal bal As Number\nbal = bal + " + total + "\nformula = ToText(bal, 0)", "Group footer", syntax: "Basic");
            var (text, warnings) = child ? await PrintAsync(Inside(doc), JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = Rows } }))
                : await PrintAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = Rows }));
            return text + "\n" + string.Join("\n", warnings);
        }
    }

    [Fact]
    public async Task ASummaryOnSeveralLinesOfAnotherGroupStopsThePrint()
    {
        var doc = Formula(Dated(), "F", "formula = ToText(Sum({customer.customer_id}, _\n{customer.since_date}, \"weekly\"), 0)", syntax: "Basic");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(doc));
        Assert.StartsWith("@F: this report has no group for Sum(", error.Message);
    }

    // The converter reads past comments and brackets, so the search for the group does too.
    [Theory]
    [InlineData("Sum( // the amount\n {customer.customer_id}, // by (day\n {customer.since_date} // of the sale\n, \"monthly\" // \"weekly\"\n)", "Crystal")]
    [InlineData("Sum // of a month\n(({customer.customer_id}), ({customer.since_date}), \"monthly\")", "Crystal")]
    [InlineData("Sum({customer.customer_id}, {customer.since_date} // by day\n)", "Crystal")]
    [InlineData("Sum(({customer.customer_id}), ({customer.since_date}), (\"monthly\"))", "Crystal")]
    [InlineData("NthLargest((1), {customer.customer_id}, {customer.since_date}, \"monthly\") + 20", "Crystal", "50 50 60 25")]
    [InlineData("NthLargest(1.0, {customer.customer_id}, {customer.since_date}, \"monthly\") + 20", "Crystal", "50 50 60 25")]
    public async Task ACommentHidesNoGroup(string summary, string syntax, string printed = "50 50 40 5") =>
        Assert.Equal(printed, await Print(Formula(Dated(), "F", "\"<\" & ToText(" + summary + ", 0) & \">\"", syntax: syntax)));

    [Theory]
    [InlineData("Daily", "daily", "30 20 40 5")]
    [InlineData("Weekly", "weekly", "30 20 40 5")]
    [InlineData("Monthly", "monthly", "50 50 40 5")]
    [InlineData("Quarterly", "quarterly", "90 90 90 5")]
    [InlineData("Semiannually", "semiannually", "90 90 90 5")]
    [InlineData("Annually", "annually", "90 90 90 5")]
    [InlineData("BySecond", "by second", "30 20 40 5")]
    [InlineData("ByMinute", "by minute", "30 20 40 5")]
    [InlineData("ByHour", "by hour", "30 20 40 5")]
    [InlineData("ByAmPm", "by AM/PM", "30 20 40 5")]
    public async Task EveryIntervalIsItsOwnGroup(string interval, string named, string printed) =>
        Assert.Equal(printed, await Print(Formula(Dated(interval), "F", "\"<\" & ToText(Sum({customer.customer_id}, {customer.since_date}, \"" + named + "\"), 0) & \">\"")));

    [Theory]
    [InlineData("Group header", "50 40 5")]
    [InlineData("Group footer", "50 40 5")]
    [InlineData("Report footer", "5")]
    public async Task EverySectionReadsItsOwnMonth(string section, string printed) =>
        Assert.Equal(printed, await Print(Formula(Dated(), "F", "\"<\" & ToText(Sum({customer.customer_id}, {customer.since_date}, \"monthly\"), 0) & \">\"", section)));

    // The year around the month, each with its own total.
    [Fact]
    public async Task TwoGroupsOnOneDateAreToldApartByTheInterval()
    {
        var doc = Open(Dated("Quarterly").InsertGroup(new("", "customer.since_date", "Ascending") { Interval = "Monthly" }));
        Assert.Equal("90/50 90/50 90/40 5/5", await Print(Formula(doc, "F", "\"<\" & ToText(Sum({customer.customer_id}, {customer.since_date}, \"quarterly\"), 0) & \"/\" & ToText(Sum({customer.customer_id}, {customer.since_date}, \"monthly\"), 0) & \">\"")));
        // Nothing tells which one is meant here.
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(Formula(doc, "F", "\"<\" & ToText(Sum({customer.customer_id}, {customer.since_date}), 0) & \">\"")));
        Assert.StartsWith("@F: this report has no group for Sum({customer.customer_id}, {customer.since_date}).", error.Message);
    }

    // The check reads the same total as the print: 50 in January, and 95 in no group.
    [Fact]
    public async Task ADivisionByTheTotalOfAMonthIsFound()
    {
        static ReportDocument Divided(int by) => Formula(Dated(), "F", $"\"<\" & ToText(100 / (Sum({{customer.customer_id}}, {{customer.since_date}}, \"monthly\") - {by}), 0) & \">\"");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(Divided(50)));
        Assert.Equal("@F: Division by zero.", error.Message);
        Assert.Equal("-2 -2 -2 -1", await Print(Divided(95)));
    }

    // A formula that also reads the neighbor of a record, and a condition of the section.
    [Fact]
    public async Task OtherPlacesReadTheSameTotal()
    {
        Assert.Equal("- 80 60 45", await Print(Formula(Dated(), "F",
            "\"<\" & (if OnFirstRecord then \"-\" else ToText(Previous({customer.customer_id}) + Sum({customer.customer_id}, {customer.since_date}, \"monthly\"), 0)) & \">\"")));
        var doc = Formula(Dated(), "F", "\"<\" & ToText({customer.customer_id}, 0) & \">\"");
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")), [new("SectionSuppress", Formula: "Sum({customer.customer_id}, {customer.since_date}, \"monthly\") = 50", Syntax: "Crystal")])));
        Assert.Equal("40 5", await Print(doc));
    }

    // A stored report can keep a formula for a group that it no longer has.
    [Theory]
    [InlineData("Sum({customer.customer_id}, {customer.since_date}, \"weekly\")")]
    [InlineData("Count({customer.since_date}, {customer.customer_id})")]
    [InlineData("NthLargest(1, {customer.customer_id}, {customer.since_date}, \"annually\")")]
    public async Task ASummaryOfAnotherGroupStopsThePrint(string summary)
    {
        var doc = Open(Dated().SetScript(new("", "Inner", "Crystal", "Number", summary)));
        // Nothing prints it yet. A comment and a text only mention it.
        Assert.Equal("30 20 40 5", await Print(Formula(doc, "F", "(If \"{@Inner}\" = \"\" Then \"\" Else \"<\") & ToText({customer.customer_id}, 0) & \">\" // formerly {@Inner}")));
        var noted = Formula(doc, "F", "\"<\" & ToText({customer.customer_id}, 0) & \">\"");
        noted = Open(noted.SetObjectFormat(new(new("", Section: Section(noted, "Details")), [new("SectionSuppress", Formula: "{customer.customer_id} = 40 // formerly {@Inner} = 0", Syntax: "Crystal")])));
        Assert.Equal("30 20 5", await Print(noted));
        // In Basic, an underscore continues the comment on the next line.
        foreach (string comment in new[] { "'", ": Rem", ": Rem:" })
        {
            noted = Open(noted.SetObjectFormat(new(new("", Section: Section(noted, "Details")), [new("SectionSuppress", Formula: "formula = {customer.customer_id} = 40 " + comment + " formerly _\n {@Inner} = 0", Syntax: "Basic")])));
            Assert.Equal("30 20 5", await Print(noted));
        }
        doc = Formula(doc, "F", "\"<\" & ToText({@Inner}, 0) & \">\"");
        foreach (bool child in new[] { false, true })
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(doc, child));
            Assert.Equal($"@Inner: this report has no group for {summary}. Change the formula or add the group.", error.Message);
        }
    }

    // The names of these fields are other ones in the print, and the group is in a specified order.
    [Theory]
    [InlineData("Ascending")]
    [InlineData("Descending")]
    [InlineData("Specified")]
    public async Task AGroupOnARenamedFieldIsFound(string order)
    {
        var (text, warnings) = await PrintAsync(Areas(order).SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = new[] { ("East", 4), ("West", 20), ("East", 6) }
            .Select(r => new Dictionary<string, object> { ["sale.Net-Area"] = "x", ["sale.Net_Area"] = r.Item1, ["sale.amount"] = r.Item2 }) }));
        Assert.Equal(order == "Ascending" ? "East10/10 East10/10 West20/5" : "West20/5 East10/10 East10/10",
            string.Join(" ", System.Text.RegularExpressions.Regex.Matches(text, "<([^>]*)>").Select(m => m.Groups[1].Value)));
        Assert.Empty(warnings);
    }

    // The print works on two copies of a subreport that is placed twice. They share their groups.
    [Fact]
    public void EachCopyOfASubreportFindsTheGroup()
    {
        using var file = new MemoryStream(Inside(Areas("Specified")));
        var report = RptParser.Parse(file).Report!;
        var section = report.Sections.Single(s => s.Objects.OfType<SubreportObject>().Any());
        var placed = section.Objects.OfType<SubreportObject>().Single();
        section.Objects.Add(new SubreportObject { Name = "Again", SubreportName = placed.SubreportName, SubdocumentIndex = placed.SubdocumentIndex, Report = placed.Report, Bounds = placed.Bounds });
        var copy = SubreportCompanions.Resolve(report)!.Report;
        PrintFieldNames.Choose(copy, report);
        var (_, children) = PrintFieldNames.ConvertReport(copy, () => RenderPrep.ConvertWithSubreports(copy, omitConnections: true));
        Assert.Equal(2, children.Count);
        // The displayed amount, divisor and check for a missing divisor all use the same group.
        Assert.All(children.Values, rdl =>
        {
            var sums = System.Text.RegularExpressions.Regex.Matches(rdl, @"Sum\(Fields!amount\.Value[^)]*\)");
            Assert.Equal(3, sums.Count);
            Assert.All(sums, sum => Assert.Equal("Sum(Fields!amount.Value, \"Group1\")", sum.Value));
        });
        Assert.Equal("Net_Area", placed.Report!.Groups.Single().FieldName);
    }

    private static ReportDocument Areas(string order)
    {
        var doc = Open(ReportDocument.CreateFromTable("sale", [new("Net-Area", TableColumnType.Text), new("Net_Area", TableColumnType.Text), new("amount", TableColumnType.Number)]));
        doc = Open(doc.InsertGroup(new("", "sale.Net_Area", order == "Specified" ? "Ascending" : order)));
        if (order == "Specified")
            doc = Open(GroupOrderPrintTests.SetOrder(doc.SaveDesign(new()), "Specified", GroupOrderPrintTests.Named("Separate", GroupOrderPrintTests.Group("Best", "Equal", "West"))));
        return Formula(doc, "F", "\"<\" & {sale.Net_Area} & ToText(Sum({sale.amount}, {sale.Net_Area}), 0) & \"/\" & ToText(100 / Sum({sale.amount}, {sale.Net_Area}), 0) & \">\"");
    }
}
