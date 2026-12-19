using System.Security.Cryptography;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed class SaveClockTests
{
    private static readonly DateTime FirstSave = new(2026, 12, 6, 3, 18, 38, DateTimeKind.Unspecified);
    private static readonly byte[] FileBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.rpt"));

    private static byte[] Edit(byte[] bytes, string scope, string literal)
    {
        var doc = ReportDocument.Open(bytes);
        var layout = scope == "" ? doc.Layout : doc.Layout.Subreports.Single(r => r.Id == scope).Layout;
        var field = layout.Scripts.Single(s => s.Name == (scope == "" ? "LblTitle" : "SharedAccumulate"));
        return doc.SetScript(new(scope, field.Name, "Crystal", "String", "\"" + literal + "\"") { Ordinal = field.Ordinal });
    }

    private static SavedReportClock Clock(byte[] file, string storage)
    {
        var payload = ContentsCodec.Decode(NativeReportFixture.StreamBytes(file, storage));
        return NativeSubreportDirectory.Read(TslvReader.ReadAll(payload)[0])!.Modification;
    }

    [Theory]
    [InlineData("")]
    [InlineData("/1")]
    public void SavingAChangedScopeMatchesTheNativeInnerHeader(string scope)
    {
        var candidate = Edit(FileBytes, scope, "Edited design");
        Assert.Equal(candidate, Edit(FileBytes, scope, "Edited design"));
        var before = Clock(candidate, "Subdocument 1");
        var saved = ReportDocument.Open(candidate).WithModificationClocks(FileBytes, FirstSave);
        // Actual SP40 serial and local seconds for 6 December 2026, 03:18:38.
        var expected = new SavedReportClock(2_461_380, 11_918);
        Assert.Equal(expected, Clock(saved, ""));
        Assert.Equal(scope == "" ? before : expected, Clock(saved, "Subdocument 1"));
        foreach (var storage in new[] { "", "Subdocument 1" })
        {
            var data = ContentsCodec.Decode(NativeReportFixture.StreamBytes(candidate, storage));
            var after = ContentsCodec.Decode(NativeReportFixture.StreamBytes(saved, storage));
            var record = TslvReader.ReadAll(data)[0];
            int inner = record.Data.AsSpan().IndexOf(new byte[] { 0xf8, 0, 7, 0 });
            Assert.True(inner >= 0);
            int at = 8 + inner + 8;
            Assert.True(data.AsSpan(0, at).SequenceEqual(after.AsSpan(0, at)));
            Assert.True(data.AsSpan(at + 8).SequenceEqual(after.AsSpan(at + 8)));
        }
        Assert.Equal(saved, ReportDocument.Open(saved).WithModificationClocks(saved, FirstSave.AddHours(1)));
        // A deterministic history snapshot of the saved design can still carry the older native clocks.
        Assert.Equal(saved, ReportDocument.Open(candidate).WithModificationClocks(saved, FirstSave.AddHours(1)));
    }

    [Fact]
    public void DirtyHistoryUsesPreviousClocksAndLaterMainSaveKeepsTheChildClock()
    {
        var child = Edit(FileBytes, "/1", "First child value");
        var saved = ReportDocument.Open(child).WithModificationClocks(FileBytes, FirstSave);
        var main = Edit(child, "", "Second main value");
        var preview = ReportDocument.Open(main).WithModificationClocks(saved, null);
        Assert.Equal(Clock(saved, ""), Clock(preview, ""));
        Assert.Equal(Clock(saved, "Subdocument 1"), Clock(preview, "Subdocument 1"));
        var next = ReportDocument.Open(main).WithModificationClocks(saved, FirstSave.AddSeconds(17));
        Assert.Equal(new SavedReportClock(2_461_380, 11_935), Clock(next, ""));
        Assert.Equal(Clock(saved, "Subdocument 1"), Clock(next, "Subdocument 1"));
        var undo = ReportDocument.Open(FileBytes).WithModificationClocks(next, FirstSave.AddSeconds(30));
        Assert.Equal(new SavedReportClock(2_461_380, 11_948), Clock(undo, "Subdocument 1"));
        Assert.Equal(Clock(undo, "Subdocument 1"), Clock(undo, ""));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RestoredChildFromEarlierEditorKeepsItsCreationClock(bool addPrompt)
    {
        var main = ReportDocument.CreateBlank();
        var file = ReportDocument.Open(main).InsertControl(new("", 0, "Subreport", "Child", new(0, 0, 3600, 600))
        {
            CreateSubreport = true, ReportName = "Recovered child"
        });
        if (addPrompt)
            file = ReportDocument.Open(file).SetParameter(new("/1", "Create", Definition: new() { Name = "Code", Type = "String" }));
        // Older editor backups omit the eight clock bytes and do not include a prompt stream.
        var payload = ContentsCodec.Decode(NativeReportFixture.StreamBytes(file, "Subdocument 1"));
        var header = NativeSubreportDirectory.Read(TslvReader.ReadAll(payload)[0])!;
        var zero = header.SetModification(payload, new(0, 0));
        var ones = header.SetModification(payload, new(-1, -1));
        var design = Convert.ToHexString(SHA256.HashData(payload.Where((_, i) => zero[i] == ones[i]).ToArray()));
        var origin = new NewSubreportClock("/1", design, 2_461_380, 11_918);
        var doc = ReportDocument.Open(file);
        var restored = doc.WithModificationClocks(main, FirstSave.AddSeconds(3), [origin]);
        Assert.Equal(new SavedReportClock(origin.Day, origin.Seconds), Clock(restored, "Subdocument 1"));
        var edited = doc.InsertControl(new("/1", 0, "Text", "Caption", new(0, 0, 3600, 240), "New"));
        var saved = ReportDocument.Open(edited).WithModificationClocks(main, FirstSave.AddSeconds(3), [origin]);
        Assert.Equal(new SavedReportClock(2_461_380, 11_921), Clock(saved, "Subdocument 1"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void FirstChildSaveKeepsItsOriginUntilItsOwnDesignIsEdited(bool create, bool addPrompt)
    {
        var main = ReportDocument.CreateBlank();
        var baseDoc = ReportDocument.Open(main);
        var request = new NewControl("", 0, "Subreport", "Child", new(0, 0, 3600, 600))
        {
            CreateSubreport = create, ReportName = "Saved clock child",
            Report = create ? null : File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt"))
        };
        var inserted = baseDoc.InsertControl(request);
        Assert.Equal(inserted, baseDoc.InsertControl(request));
        if (addPrompt)
            inserted = ReportDocument.Open(inserted).SetParameter(new("/1", "Create", Definition: new() { Name = "Code", Type = "String" }));
        var doc = ReportDocument.Open(inserted);
        var origin = doc.CaptureNewSubreportClock("/1", create ? FirstSave : null)!;
        var initial = create ? new SavedReportClock(2_461_380, 11_918) : Clock(inserted, "Subdocument 1");
        var later = FirstSave.AddSeconds(3);
        var saveClock = new SavedReportClock(2_461_380, 11_921);
        var first = doc.WithModificationClocks(main, later, [origin]);
        Assert.Equal(initial, Clock(first, "Subdocument 1"));
        Assert.Equal(saveClock, Clock(first, ""));

        var edited = ReportDocument.Open(doc.InsertControl(new("/1", 0, "Text", "ChildCaption", new(0, 0, 3600, 240), "Edited child")));
        var dirty = edited.WithModificationClocks(main, null, [origin]);
        Assert.Equal(initial, Clock(dirty, "Subdocument 1"));
        Assert.Equal(Clock(main, ""), Clock(dirty, ""));
        var saved = ReportDocument.Open(dirty).WithModificationClocks(main, later, [origin]);
        Assert.Equal(saveClock, Clock(saved, "Subdocument 1"));
        Assert.Equal(saveClock, Clock(saved, ""));
    }
}
