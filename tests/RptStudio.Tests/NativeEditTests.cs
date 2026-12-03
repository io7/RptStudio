using System.Security.Cryptography;
using System.Text.Json;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed class NativeEditTests
{
    private static byte[] Sample => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothEditorPayloadsAddressTheInspectedRevision(bool web)
    {
        var bytes = Sample;
        var report = ReportDocument.Open(bytes);
        var revision = Convert.ToHexString(SHA256.HashData(bytes));
        var label = report.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Text1");
        var payload = web
            ? """{"revision":"REV","changes":{"labels":{"ID":"Revised heading"}}}"""
            : """{"Revision":"REV","Changes":{"Labels":{"ID":"Revised heading"}}}""";
        var json = payload.Replace("REV", revision).Replace("ID", label.Id);
        Assert.Equal(revision, report.Layout.Revision);
        Assert.Equal(1, report.Layout.WriteVersion);
        var edit = JsonSerializer.Deserialize<NativeEdit>(json, NativeEdit.JsonOptions(versioned: true))!;
        var changed = ReportDocument.Open(edit.Apply(report));
        Assert.Equal("Revised heading", changed.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Id == label.Id).Text);
        Assert.Throws<InvalidDataException>(() => edit.Apply(changed));
        Assert.Equal(bytes, new NativeEdit(revision, new()).Apply(report));
    }

    [Theory]
    [InlineData("""{"Revision":"a","Changes":{"Captions":{}}}""")]
    [InlineData("""{"revision":"a","changes":{"labels":{},"Labels":{}}}""")]
    [InlineData("""{"revision":"a","changes":{"bounds":{"id":{"left":1,"rotation":90}}}}""")]
    [InlineData("""{"revision":"a","insert":{"kind":"Text","outlineColor":"Red"}}""")]
    [InlineData("""{"revision":"a","changes":{"bounds":{"id":{"width":200,"height":100}}}}""")]
    [InlineData("""{"revision":"a","changes":{"bounds":{"id":{"left":0,"top":0,"width":20,"height":10,"widthInches":2}}}}""")]
    [InlineData("""{"Revision":"a","Mode":"FutureEdit"}""")]
    public void UnknownDuplicateOrMissingRequiredMembersRejectTheWholeRequest(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<NativeEdit>(json, NativeEdit.JsonOptions(versioned: true)));

    [Fact]
    public void StalePlacementAndPartiallyValidBatchesLeaveThePreviousRevisionIntact()
    {
        var bytes = Sample;
        var report = ReportDocument.Open(bytes);
        string revision = report.Layout.Revision!;
        var label = report.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Text1");
        var changes = new DesignChanges { Labels = { [label.Id] = "Before placement" } };
        var insert = new NewControl("", 0, "Text", "Placed", new(0, 0, 300, 180), "New label");
        var edit = new NativeEdit(revision, changes, insert);
        var placed = ReportDocument.Open(edit.Apply(report));
        var objects = placed.Layout.Sections.SelectMany(s => s.Objects);
        Assert.Contains(objects, o => o.Name == "Text1" && o.Text == "Before placement");
        Assert.Contains(objects, o => o.Name == "Placed" && o.Text == "New label");
        Assert.Throws<InvalidDataException>(() => new NativeEdit(revision, Insert: insert).Apply(placed));
        Assert.Throws<ArgumentException>(() => (edit with { Insert = insert with { Section = -1 } }).Apply(report));
        Assert.Throws<InvalidDataException>(() => new NativeEdit(revision).Apply(report));
        Assert.Equal(bytes, report.SaveDesign(new()));
    }
}
