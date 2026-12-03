using System.Text.Json;
using Majorsilence.Crystal.Model;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;

namespace RptStudio.Tests;

public sealed class ControlDeleteTests
{
    private static string FixturePath(string name)
    {
        string local = Path.Combine(AppContext.BaseDirectory, name);
        return File.Exists(local) ? local : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "fixtures", name));
    }

    private static byte[] Load(string name) => File.ReadAllBytes(FixturePath(name));

    private static string PdfText(byte[] pdf)
    {
        using var doc = PdfDocument.Open(pdf);
        return string.Join("\n", doc.GetPages().Select(p => ContentOrderTextExtractor.GetText(p)));
    }

    private static LayoutObject FindByName(ReportLayout layout, string name) =>
        layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);

    [Fact]
    public async Task DeleteControlRemovesTextFieldLineBoxSubreportAndCrossTabCleanly()
    {
        byte[] current = Load("ComponentGallery.rpt");
        foreach (string name in new[] { "HoursHeading", "Rule", "Frame", "Pivot", "Subreport1" })
        {
            var doc = ReportDocument.Open(current);
            var target = FindByName(doc.Layout, name);
            Assert.True(target.CanDelete, $"{name} should be deletable");
            current = new NativeEdit(doc.Layout.Revision!, DeleteControl: target.Id).Apply(doc);
            var reopened = ReportDocument.Open(current);
            Assert.DoesNotContain(reopened.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == name);
        }

        // Cross-tab cells of Pivot were also removed when Pivot was deleted.
        var finalDoc = ReportDocument.Open(current);
        Assert.DoesNotContain(finalDoc.Layout.Sections.SelectMany(s => s.Objects), o => o.GridId != null);
        Assert.Contains(finalDoc.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "Text1");

        // Remaining report rejects stale Subreport1 data and still prints main rows cleanly without the deleted controls.
        var fullData = JsonDocument.Parse(File.ReadAllText(FixturePath("PrintPreview.json"))).RootElement;
        await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(current, fullData));
        var rowsOnly = JsonDocument.Parse("""{"rows":[{"CustomerID":1,"CustomerName":"Ada","CustomerCity":"Oslo","CustomerBalance":10}]}""").RootElement;
        var printed = await PrintedReport.RenderAsync(current, rowsOnly);
        string text = PdfText(printed.Pdf);
        Assert.Contains("Customers List", text);
        Assert.Contains("Ada", text);
        Assert.DoesNotContain("Hours", text);
    }

    [Fact]
    public void DeleteControlPreservesPendingEditsOnOtherControlsAndStripsPendingEditsOnDeletedControl()
    {
        byte[] source = Load("ComponentGallery.rpt");
        var doc = ReportDocument.Open(source);
        var kept = FindByName(doc.Layout, "Text1");
        var removed = FindByName(doc.Layout, "HoursHeading");
        var changes = new DesignChanges
        {
            Labels =
            {
                [kept.Id] = "Updated title",
                [removed.Id] = "Doomed label"
            }
        };

        byte[] saved = new NativeEdit(doc.Layout.Revision!, Changes: changes, DeleteControl: removed.Id).Apply(doc);
        var reopened = ReportDocument.Open(saved);
        Assert.Equal("Updated title", FindByName(reopened.Layout, "Text1").Text);
        Assert.DoesNotContain(reopened.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "HoursHeading");
    }

    [Fact]
    public void DeleteControlInsideEmbeddedSubreportLeavesParentIntact()
    {
        byte[] source = Load("ComponentGallery.rpt");
        var doc = ReportDocument.Open(source);
        var child = Assert.Single(doc.Layout.Subreports);
        var childLabel = FindByName(child.Layout, "Text1");
        Assert.True(childLabel.CanDelete);
        Assert.StartsWith("/", childLabel.Id);

        byte[] saved = new NativeEdit(doc.Layout.Revision!, DeleteControl: childLabel.Id).Apply(doc);
        var reopened = ReportDocument.Open(saved);
        // Parent Text1 still exists; child Text1 is gone.
        Assert.Equal("Customers List", FindByName(reopened.Layout, "Text1").Text);
        var reopenedChild = Assert.Single(reopened.Layout.Subreports);
        Assert.DoesNotContain(reopenedChild.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "Text1");
    }

    [Fact]
    public void InsertThenDeleteReturnsSectionObjectCountToOriginal()
    {
        byte[] source = Load("ReportCustomer.rpt");
        var original = ReportDocument.Open(source);
        int originalCount = original.Layout.Sections[0].Objects.Count;

        byte[] withText = new NativeEdit(original.Layout.Revision!, Insert: new NewControl(
            "", 0, "Text", "TempBadge", new ObjectBounds(200, 100, 1200, 240), "Temporary")).Apply(original);
        var inserted = ReportDocument.Open(withText);
        Assert.Equal(originalCount + 1, inserted.Layout.Sections[0].Objects.Count);
        var badge = FindByName(inserted.Layout, "TempBadge");

        byte[] afterDelete = new NativeEdit(inserted.Layout.Revision!, DeleteControl: badge.Id).Apply(inserted);
        var restored = ReportDocument.Open(afterDelete);
        Assert.Equal(originalCount, restored.Layout.Sections[0].Objects.Count);
        Assert.DoesNotContain(restored.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "TempBadge");
    }

    [Fact]
    public void DeleteControlRejectsCrossTabCellsStaleRevisionsUnknownIdsAndLegacyArchives()
    {
        var gallery = ReportDocument.Open(Load("ComponentGallery.rpt"));
        var cell = gallery.Layout.Sections.SelectMany(s => s.Objects).First(o => o.GridId != null);
        Assert.False(cell.CanDelete);
        Assert.Throws<ArgumentException>(() => gallery.DeleteControl(cell.Id));
        Assert.Throws<ArgumentException>(() => gallery.DeleteControl(":99999"));
        Assert.Throws<InvalidDataException>(() => new NativeEdit("0000", DeleteControl: FindByName(gallery.Layout, "HoursHeading").Id).Apply(gallery));

        // Combining two structural edits in one NativeEdit is rejected.
        Assert.Throws<ArgumentException>(() => new NativeEdit(gallery.Layout.Revision!,
            Insert: new NewControl("", 0, "Text", "Extra1", new ObjectBounds(10, 10, 500, 200), "Hi"),
            DeleteControl: FindByName(gallery.Layout, "HoursHeading").Id).Apply(gallery));

        var legacy = ReportDocument.Open(Load("LegacyArchive.rpt"));
        Assert.All(legacy.Layout.Sections.SelectMany(s => s.Objects), o => Assert.False(o.CanDelete));
        Assert.Throws<ArgumentException>(() => legacy.DeleteControl(":1"));
    }
}
