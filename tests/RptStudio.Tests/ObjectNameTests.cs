using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;
using static RptStudio.Core.NativeControlWriter;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class ObjectNameTests
{
    private static byte[] FileBytes(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name + ".rpt"));
    private static LayoutObject Find(ReportLayout layout, string name) => layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);

    [Theory]
    [InlineData("Text1")]
    [InlineData("CustomerCity1")]
    [InlineData("Rule")]
    [InlineData("Frame")]
    [InlineData("HoursHeading")]
    [InlineData("Pivot")]
    [InlineData("Chart0")]
    [InlineData("RegionMap")]
    [InlineData("CustomerPhoto")]
    [InlineData("Logo")]
    [InlineData("EmbeddedSheet")]
    [InlineData("Subreport1")]
    public void RenamingOnlyChangesThePlacementName(string name)
    {
        byte[] file = FileBytes("ComponentGallery");
        var doc = ReportDocument.Open(file);
        var obj = Find(doc.Layout, name);
        var target = new FormatTarget("", obj.FormatIndex!.Value);
        Assert.Equal("text", doc.InspectFormat(target).Properties.Single(p => p.Key == "ObjectName").Input);
        var renamed = doc.SetObjectFormat(new(target, [new("ObjectName", "Résumé de ventes")]));
        var after = ReportDocument.Open(renamed);
        var placed = Find(after.Layout, "Résumé de ventes");
        Assert.Equal(obj.Id, placed.Id);
        Assert.Equal(obj.Bounds, placed.Bounds);
        Assert.Equal(obj.Binding, placed.Binding);
        if (obj.Kind == "Subreport")
            Assert.Equal("Not stored", after.InspectFormat(target).Properties.Single(p => p.Key == "ReportName").Value);
        Assert.Equal("Résumé de ventes", after.InspectFormat(target).Name);
        Assert.Equal(renamed, after.SetObjectFormat(new(target, [new("ObjectName", placed.Name)])));
        Assert.Equal(StreamBytes(file, "Subdocument 7"), StreamBytes(renamed, "Subdocument 7"));
        Assert.Equal(Payload(file), Payload(after.SetObjectFormat(new(target, [new("ObjectName", name)]))));
    }

    [Fact]
    public void RenamingThePlacementPreservesTheEmbeddedReportName()
    {
        var blank = ReportDocument.Open(ReportDocument.CreateBlank());
        var file = blank.InsertControl(new("", 0, "Subreport", "Lines", new(0, 0, 1800, 300))
            { Report = FileBytes("ReportCustomer"), ReportName = "Customer list.rpt" });
        var doc = ReportDocument.Open(file);
        var target = new FormatTarget("", Find(doc.Layout, "Lines").FormatIndex!.Value);
        var next = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("ObjectName", "Customer placement")])));
        Assert.Equal("Customer list.rpt", Assert.Single(next.Layout.Subreports).Name);
        Assert.Equal("Customer list.rpt", next.InspectFormat(target).Properties.Single(p => p.Key == "ReportName").Value);
        Assert.Equal(Find(doc.Layout, "Lines").SubreportId, Find(next.Layout, "Customer placement").SubreportId);
    }

    [Fact]
    public void FieldHeadingFollowsThePlacementAndRetainsItsCaptionAndDataField()
    {
        var doc = ReportDocument.Open(FileBytes("ComponentGallery"));
        string source = Find(doc.Layout, "CustomerCity1").Binding!;
        var input = doc.InsertControl(new("", 1, "Field", "HoursField", new(240, 240, 1200, 200)) { Binding = source });
        doc = ReportDocument.Open(input);
        var target = new FormatTarget("", Find(doc.Layout, "HoursField").FormatIndex!.Value);
        var renamed = doc.SetObjectFormat(new(target, [new("ObjectName", "City"), new("Suppress", Formula:"False", Syntax:"Crystal")]));
        var after = ReportDocument.Open(renamed);
        var heading = Find(after.Layout, "HoursHeading");
        Assert.Equal("Hours", heading.Text);
        Assert.Equal("City", heading.Binding);
        Assert.Equal(source, Find(after.Layout, "City").Binding);
        Assert.Equal("False", Find(after.Layout, "City").SuppressFormula);
        Assert.Contains(TslvReader.ReadAll(Payload(renamed)), r => r.Tag == 358 && r.ReadMutf8String(0, out _) == "City");
    }

    [Fact]
    public void NamesAreUniqueWithinEachReportAndValidationIsAtomic()
    {
        var file = FileBytes("ComponentGallery");
        var doc = ReportDocument.Open(file);
        var child = Assert.Single(doc.Layout.Subreports);
        var target = new FormatTarget(child.Id, Find(child.Layout, "Text1").FormatIndex!.Value);
        foreach (var value in new[] { "", "  ", "text3", "new\nline", new string('a', 129) })
            Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target,[new("Caption","draft"), new("ObjectName",value)])));
        Assert.Equal(file, doc.SaveDesign(new()));
        var lower = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("ObjectName", "text1")])));
        Assert.Equal("text1", lower.InspectFormat(target).Name);
        var renamed = lower.SetObjectFormat(new(target, [new("ObjectName", "CustomerPhoto")]));
        Assert.Equal(StreamBytes(file), StreamBytes(renamed));
        Assert.Equal("CustomerPhoto", ReportDocument.Open(renamed).InspectFormat(target).Name);
    }

    [Fact]
    public void UnnamedGridCellsAndAnOlapPlacementHaveIndependentNames()
    {
        var doc = ReportDocument.Open(FileBytes("ComponentGallery"));
        foreach (var cell in doc.Layout.Sections.SelectMany(s => s.Objects).Where(o => o.GridId != null))
        {
            var target = new FormatTarget("", cell.FormatIndex!.Value);
            var updated = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("ObjectName", "Sales cell")])));
            Assert.Equal(cell.GridId, Find(updated.Layout, "Sales cell").GridId);
            Assert.Equal(cell.Binding, Find(updated.Layout, "Sales cell").Binding);
        }
        byte[] file = FileBytes("OlapGrid");
        doc = ReportDocument.Open(file);
        var cube = new FormatTarget("", Section:0, Placement:1);
        var renamed = doc.SetObjectFormat(new(cube, [new("ObjectName", "Budget cube")]));
        var after = ReportDocument.Open(renamed);
        Assert.Equal("Budget cube", after.InspectFormat(cube).Name);
        Assert.Equal(Find(doc.Layout,"SalesCube").OlapGrid!.Columns, Find(after.Layout,"Budget cube").OlapGrid!.Columns);
        Assert.Equal(Payload(file), Payload(after.SetObjectFormat(new(cube, [new("ObjectName", "SalesCube")]))));
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(cube, [new("ObjectName","Budget cube"),new("Width","200")])));
    }

    [Fact]
    public void WideTwipCoordinatesPrecedeTheObjectName()
    {
        byte[] bounds = [..Int32(300), ..Int32(200), ..NativeShapeGeometry.Coordinate(60000), ..UInt16(3),
            ..NativeShapeGeometry.Coordinate(150000), ..UInt16(0)];
        var header = new TslvRecord { Tag = 158, Data = [..bounds, ..String("Wide"), 0xff, 0xff, 0xff, 0xff] };
        Assert.Equal("Wide", NativeObjectName.Read(header)?.Value);
        header.Data[bounds.Length + 4] = 0xff;
        Assert.Null(NativeObjectName.Read(header));
    }
}
