using System.Globalization;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public class ControlPropertySheetTests
{
    private static ReportDocument Open(string name) => ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name + ".rpt")));
    private static LayoutObject Find(ReportLayout layout, string name) => layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);

    [Theory]
    [InlineData("ComponentGallery")]
    [InlineData("OlapGrid")]
    [InlineData("EmbeddedGroupDrawings")]
    public void EveryPlacementHasItsOwnPropertySheet(string fixture)
    {
        var doc = Open(fixture);
        void Inspect(ReportLayout layout, string scope)
        {
            foreach (var (section, i) in layout.Sections.Select((s, i) => (s, i)))
            {
                Assert.Equal(section.Name, doc.InspectFormat(new(scope, Section:i)).Name);
                foreach (var (obj, j) in section.Objects.Select((o, j) => (o, j)))
                {
                    var target = obj.FormatIndex is int index ? new FormatTarget(scope, index) : new(scope, Section:i, Placement:j);
                    var sheet = doc.InspectFormat(target);
                    Assert.Equal(string.IsNullOrEmpty(obj.Name) ? obj.Kind : obj.Name, sheet.Name);
                    var fields = sheet.Properties.ToDictionary(p => p.Key);
                    Assert.Equal(obj.Kind, fields["ObjectType"].Value);
                    Assert.Equal(section.Name, fields["SectionName"].Value);
                    Assert.Equal(obj.Bounds.Left.ToString(CultureInfo.InvariantCulture), fields["Left"].Value);
                    if (obj.Chart != null) Assert.Equal(obj.Chart.Family, fields["ChartFamily"].Value);
                    if (obj.CrossTab != null) Assert.Contains(obj.CrossTab.Measures[0].Label, fields["Measures"].Value);
                    if (obj.OlapGrid != null)
                    {
                        Assert.Contains("Fiscal year", fields["ColumnLevels"].Value);
                        Assert.Equal("text", fields["ObjectName"].Input);
                        Assert.All(fields.Values.Where(p => p.Key != "ObjectName"), f => Assert.Equal("readonly", f.Input));
                        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("Left", "15")])));
                    }
                    if (obj.GridId != null) Assert.Equal("Pivot", fields["ParentGrid"].Value);
                }
            }
            foreach (var child in layout.Subreports) Inspect(child.Layout, child.Id);
        }
        Inspect(doc.Layout, "");
    }

    [Fact]
    public void ShapeAndPicturePropertiesUseTheirNativeWriters()
    {
        var doc = Open("GroupDrawings");
        var line = Find(doc.Layout, "GroupGuide");
        var target = new FormatTarget("", line.FormatIndex!.Value);
        var changed = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("StrokePattern","3"), new("StrokeWidth","40"), new("Left","1020")])));
        var moved = Find(changed.Layout, line.Name);
        Assert.Equal(1020, moved.Bounds.Left);
        Assert.Equal(line.DrawingStyle! with { Pattern = 3, WidthTwips = 40 }, moved.DrawingStyle);
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("Left","1020"), new("Top","15")])));
        Assert.Equal(720, Find(doc.Layout, line.Name).Bounds.Left);

        doc = Open("ProductCatalog");
        var picture = Find(doc.Layout, "image1");
        target = new("", picture.FormatIndex!.Value);
        changed = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("Left","400"), new("SourceField","supplier.logo")])));
        var bound = Find(changed.Layout, picture.Name);
        Assert.Equal("supplier.logo", bound.Binding);
        Assert.Equal(400, bound.Bounds.Left);
        Assert.Equal(picture.Bounds.Height, bound.Bounds.Height);
    }

    [Fact]
    public void GroupPropertiesUseTheSelectedReportGroup()
    {
        var doc = Open("GroupDrawings");
        var group = doc.Layout.Groups.First(g => g.CanEditOrder);
        var target = new FormatTarget("", Group:group.Id);
        var next = group.Order == "Ascending" ? "Descending" : "Ascending";
        Assert.Equal(group.Field, doc.InspectFormat(target).Properties.Single(p => p.Key == "GroupField").Value);
        var changed = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("Order", next)])));
        Assert.Equal(next, changed.Layout.Groups.Single(g => g.Id == group.Id).Order);
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("Order", next), new("Order", next)])));
    }

    [Fact]
    public void DeclaredClassesRevealOnlyWhatTheArchiveStores()
    {
        var doc = Open("LegacyFields");
        string name = doc.Layout.LegacyArchive!.DeclaredControls.First();
        var target = new FormatTarget("", Declaration:name);
        var sheet = doc.InspectFormat(target);
        Assert.Equal(name, sheet.Properties.Single(p => p.Key == "ClassName").Value);
        Assert.All(sheet.Properties, p => Assert.Equal("readonly", p.Input));
        Assert.Throws<ArgumentException>(() => doc.InspectFormat(new("", Declaration:"NoSuchClass")));
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("Caption","replacement")])));
    }
}
