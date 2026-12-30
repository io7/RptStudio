using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed class SubreportLinkParameterTypeTests
{
    private static ReportDocument Open(byte[] bytes) => ReportDocument.Open(bytes);

    private static LayoutObject Placement(ReportDocument doc) =>
        Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "Lines");

    private static ReportDocument Parent()
    {
        byte[] fields = ReportDocument.CreateFromTable("orders", [
            new("id", TableColumnType.Integer), new("amount", TableColumnType.Number), new("city", TableColumnType.Text)]);
        return Open(Open(fields).InsertControl(new("", 0, "Subreport", "Lines", new(0, 0, 6000, 600))
            { Report = fields, ReportName = "Lines.rpt" }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANumberParameterTakesTheSameSourcesOnChangeAsOnAdd(bool createdByLink)
    {
        var doc = Parent();
        doc = Open(doc.SetScript(new("", "Double", "Crystal", "Number", "{orders.amount} * 2")));
        string name = createdByLink ? "Pm-orders.id" : "Key";
        if (!createdByLink)
            doc = Open(doc.SetParameter(new("/1", "Create", Definition: new() { Name = name, Type = "Number" })));
        doc = Open(doc.SetSubreportLink(new(Placement(doc).Id, name, "orders.id", createdByLink ? "Create" : "Add")
            { SelectData = true, SelectionField = "orders.id" }));
        foreach (string source in new[] { "orders.amount", "orders.id", "@Double", "orders.id" })
        {
            doc = Open(doc.SetSubreportLink(new(Placement(doc).Id, name, source)));
            var link = Assert.Single(Placement(doc).SubreportLinks!);
            Assert.Equal((source, name, "orders.id", true), (link.Source, link.Parameter, link.SelectionField, link.SelectData));
            Assert.Equal(!createdByLink, link.CanRemove);
        }
        Assert.Throws<ArgumentException>(() => doc.SetSubreportLink(new(Placement(doc).Id, name, "orders.city")));
    }

    [Theory]
    [InlineData("Currency")]
    [InlineData("Time")]
    public void ExistingTypedParametersCanBeLinkedAndReboundBesideAnotherLink(string type)
    {
        var doc = Parent();
        foreach (string name in new[] { "Start", "End" })
            doc = Open(doc.SetParameter(new("", "Create", Definition: new() { Name = name, Type = type })));
        doc = Open(doc.SetParameter(new("/1", "Create", Definition: new() { Name = "Cutoff", Type = type })));
        doc = Open(doc.SetSubreportLink(new(Placement(doc).Id, "Pm-orders.id", "orders.id", "Create")));
        doc = Open(doc.SetSubreportLink(new(Placement(doc).Id, "Cutoff", "?Start", "Add")));
        Assert.Equal("?Start", Assert.Single(Placement(doc).SubreportLinks!, l => l.Parameter == "Cutoff").Source);
        doc = Open(doc.SetSubreportLink(new(Placement(doc).Id, "Cutoff", "?End")));
        Assert.Equal("?End", Assert.Single(Placement(doc).SubreportLinks!, l => l.Parameter == "Cutoff").Source);
        Assert.Throws<ArgumentException>(() => doc.SetSubreportLink(new(Placement(doc).Id, "Cutoff", "orders.amount")));
        doc = Open(doc.SetSubreportLink(new(Placement(doc).Id, "Cutoff", null, "Remove")));
        Assert.Equal("orders.id", Assert.Single(Placement(doc).SubreportLinks!).Source);
        Assert.Contains(Placement(doc).SubreportLinkParameters!, p => p.Parameter == "Cutoff");
    }
}
