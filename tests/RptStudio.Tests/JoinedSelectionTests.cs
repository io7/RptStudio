using System.Text.Json;
using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class JoinedSelectionTests
{
    [Fact, Culture("nb-NO")]
    public async Task ASelectionMatchesThePrintedDecimalPlaces()
    {
        var doc = Select(New, "({Crew.Units} & \"\") = \"2,00\"");
        var (text, warnings) = await PrintAsync(doc);
        Assert.Empty(warnings);
        Assert.Equal("K1", text);
    }

    [Theory, Culture("nb-NO")]
    [InlineData("({Crew.Units} & \"\") = \"2,00\"")]
    [InlineData("IsDate({Crew.Name}) And ({Crew.Units} & \"\") = \"2,00\"")]
    [InlineData("IsDate(Trim({Crew.Name})) And ({Crew.Units} & \"\") = \"2,00\"")]
    public async Task ASelectionOnJoinedTextKeepsTheReadTimeValue(string condition)
    {
        var doc = Select(New, condition);
        doc = Formula(doc, "String", "WhileReadingRecords; ToText(CDate({Crew.Name}))");
        var (text, warnings) = await PrintAsync(doc, rows: Rows(["04.03.2026", "05.03.2026", "06.03.2026"]));
        Assert.Empty(warnings);
        Assert.Equal("05.03.2026 K1", text);
    }

    [Theory, Culture("en-US")]
    [InlineData("({line.amount} & \"\") = {?Word}")]
    [InlineData("{?Word} = {@Key}")]
    public async Task ALinkedSelectionUsesTheSameNumberTextAsItsParent(string selection)
    {
        static ReportDocument Table(string name)
        {
            var doc = Open(ReportDocument.CreateFromTable(name, [new("label", TableColumnType.Text), new("amount", TableColumnType.Number)]));
            return Place(doc, "Details", "Label", name + ".label", null, 0);
        }
        static object Row(string table, string label, int amount) =>
            new Dictionary<string, object> { [table + ".label"] = label, [table + ".amount"] = amount };

        var child = Parameter(Table("line"), new() { Name = "Word", Type = "String" });
        if (selection.Contains("{@Key}")) child = Open(child.SetScript(new("", "Key", "Crystal", "String", "{line.amount} & \"\"")));
        child = Select(child, selection);
        child = Formula(child, "String", "WhileReadingRecords; ToText({line.amount}, 0)");
        var parent = Open(Table("orders").SetScript(new("", "Key", "Crystal", "String", "{orders.amount} & \"\"")));
        int details = Section(parent, "Details");
        parent = Open(parent.InsertControl(new("", details, "Subreport", "Items", new(0, 300, 11000, 600))
            { ReportName = "Lines", Report = child.SaveDesign(new()) }));
        string id = parent.Layout.Sections[details].Objects.Single(o => o.Name == "Items").Id;
        var linked = parent.SetSubreportLink(new(id, "Word", "@Key", "Add"));
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { Row("orders", "First", 5), Row("orders", "Second", 10) },
            subreports = new { Lines = new[] { Row("line", "Ten", 10), Row("line", "Other", 1), Row("line", "Five", 5) } }
        });

        var (text, warnings) = await PrintAsync(linked, data);
        Assert.Empty(warnings);
        Assert.Equal("First\nFive 5\nSecond\nTen 10", text);
    }
}
