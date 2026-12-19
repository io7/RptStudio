using System.Security.Cryptography;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.OleStorage;
using OpenMcdf;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public class ReportDocumentTests
{
    private static byte[] Sample() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt"));
    private static LayoutObject[] Objects(ReportDocument doc) => doc.Layout.Sections.SelectMany(s => s.Objects).ToArray();

    [Fact]
    public void OpensTheOriginalCrystalReportAndPreservesAnUnchangedFileExactly()
    {
        var original = Sample();
        Assert.Equal("E7AC34D0901E98A8CC68BC790B9D96538F3B4A7A07D9892227748482B52E17BC",
            Convert.ToHexString(SHA256.HashData(original)));
        var doc = ReportDocument.Open(original);
        Assert.Equal(5, doc.Layout.Sections.Count);
        var objects = Objects(doc);
        Assert.Equal(6, objects.Count(o => o.Editable));
        Assert.Equal(5, objects.Count(o => o.Kind == "Field" && !o.Editable));
        Assert.Equal("Customers List", objects.Single(o => o.Name == "Text1").Text);
        Assert.Equal(original, doc.SaveCopy(new Dictionary<string, string>()));
        Assert.Equal(original, doc.SaveCopy(new Dictionary<string, string> { ["Text1"] = "Customers List" }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AParentFontAndChildLabelSurviveEitherSaveOrder(bool parentFirst)
    {
        const string childStream = "Subdocument 7/Contents";
        const string caption = "Delivery lines";
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ComponentGallery.rpt"));
        var document = ReportDocument.Open(original);
        var parent = Heading(document.Layout);
        var child = Heading(Assert.Single(document.Layout.Subreports).Layout);
        Assert.NotEqual(parent.Id, child.Id);
        var font = new ReportFont("Courier New", 12.35, true, true, true, true);
        var changeFont = new DesignChanges { Fonts = { [parent.Id] = font } };
        var changeLabel = new DesignChanges { Labels = { [child.Id] = caption } };
        var first = document.SaveDesign(parentFirst ? changeFont : changeLabel);
        AssertChangedStreams(original, first, parentFirst ? "Contents" : childStream);
        var second = ReportDocument.Open(first).SaveDesign(parentFirst ? changeLabel : changeFont);
        AssertChangedStreams(first, second, parentFirst ? childStream : "Contents");
        var combined = document.SaveDesign(new()
        {
            Fonts = { [parent.Id] = font }, Labels = { [child.Id] = caption }
        });
        AssertChangedStreams(original, combined, "Contents", childStream);
        foreach (var bytes in new[] { second, combined })
        {
            var reopened = ReportDocument.Open(bytes);
            var savedParent = Heading(reopened.Layout);
            var savedChild = Heading(Assert.Single(reopened.Layout.Subreports).Layout);
            Assert.Equal((parent.Text, font), (savedParent.Text, savedParent.Font));
            Assert.Equal((caption, child.Font), (savedChild.Text, savedChild.Font));
            Assert.Equal(bytes, reopened.SaveDesign(new()));
        }

        static LayoutObject Heading(ReportLayout layout) =>
            layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Text1");
    }

    [Fact]
    public void ChangingTwoLabelsKeepsEveryOtherRecordAndStream()
    {
        byte[] original = Sample();
        var document = ReportDocument.Open(original);
        var edits = new Dictionary<string, string> { ["Text1"] = "Kundeliste – Øst", ["Text7"] = "By" };
        byte[] saved = document.SaveCopy(edits);
        var reopened = ReportDocument.Open(saved);
        var after = Objects(reopened);
        foreach (var item in Objects(document))
        {
            var expected = edits.TryGetValue(item.Name, out var value) ? item with { Text = value } : item;
            Assert.Equal(expected, after.Single(o => o.Name == item.Name));
        }
        Assert.Equal(original, Sample());
        Assert.Equal(original, document.SaveCopy(new Dictionary<string, string>()));
        AssertChangedStreams(original, saved, "Contents");

        var beforeRecords = RptParser.Parse(new MemoryStream(original)).RawChunks;
        var afterRecords = RptParser.Parse(new MemoryStream(saved)).RawChunks;
        Assert.Equal(beforeRecords.Count, afterRecords.Count);
        var changed = new List<string>();
        foreach (var (a, b) in beforeRecords.Zip(afterRecords))
        {
            Assert.Equal((a.Tag, a.Schema), (b.Tag, b.Schema));
            if (a.Data.SequenceEqual(b.Data)) continue;
            Assert.Equal(194, b.Tag);
            string? oldText = a.ReadMutf8String(0, out int oldLength);
            string? newText = b.ReadMutf8String(0, out int newLength);
            Assert.Equal(a.Data[oldLength..], b.Data[newLength..]);
            changed.Add(oldText + " → " + newText);
        }
        Assert.Equal(new[] { "City → By", "Customers List → Kundeliste – Øst" }, changed.Order());
    }

    [Fact]
    public void SupportsEmptyTextAndSavingAnAlreadyEditedCopy()
    {
        var original = ReportDocument.Open(Sample());
        var first = original.SaveCopy(new Dictionary<string, string> { ["Text1"] = "" });
        var second = ReportDocument.Open(first);
        Assert.Equal("", Objects(second).Single(o => o.Name == "Text1" && o.Editable).Text);
        var saved = second.SaveCopy(new Dictionary<string, string> { ["Text1"] = "Årsoversikt 2026" });
        Assert.Equal("Årsoversikt 2026", Objects(ReportDocument.Open(saved)).Single(o => o.Name == "Text1").Text);
    }

    [Fact]
    public void CompoundStreamCanGrowAcrossTheMiniStreamBoundaryAndShrinkAgain()
    {
        byte[] original = Sample();
        var doc = ReportDocument.Open(original);
        var random = new Random(901);
        var edits = Objects(doc).Where(o => o.Editable).ToDictionary(o => o.Name, _ =>
            new string(Enumerable.Range(0, 1800).Select(i => (char)random.Next(33, 126)).ToArray()));
        byte[] bigger = doc.SaveCopy(edits);
        Assert.True(ContentsLength(original) < 4096 && ContentsLength(bigger) > 4096);
        var reopened = ReportDocument.Open(bigger);
        Assert.All(Objects(reopened).Where(o => o.Editable), o => Assert.Equal(edits[o.Name], o.Text));
        AssertChangedStreams(original, bigger, "Contents");
        var restore = Objects(doc).Where(o => o.Editable).ToDictionary(o => o.Name, o => o.Text);
        byte[] smaller = reopened.SaveCopy(restore);
        Assert.True(ContentsLength(smaller) < 4096);
        Assert.Equal(Objects(doc), Objects(ReportDocument.Open(smaller)));
        AssertChangedStreams(original, smaller, "Contents");
    }

    [Theory]
    [InlineData("CustomerID1", "Change a field")]
    [InlineData("MissingObject", "Missing")]
    [InlineData("Text1", "Two\u000blines")]
    [InlineData("Text1", "A\0B")]
    [InlineData("Text1", "A\u2029B")]
    public void RejectsUnsupportedEditsWithoutChangingDocument(string name, string text)
    {
        var original = Sample();
        var doc = ReportDocument.Open(original);
        Assert.Throws<ArgumentException>(() => doc.SaveCopy(new Dictionary<string, string> { [name] = text }));
        Assert.Equal(original, doc.SaveCopy(new Dictionary<string, string>()));
    }

    [Fact]
    public void RejectsUnsupportedInput()
    {
        Assert.Throws<InvalidDataException>(() => ReportDocument.Open("not a Crystal report"u8));
        Assert.Throws<InvalidDataException>(() => ReportDocument.Open(Sample().AsSpan(0, 100)));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void RejectsAnIncompleteOrExtendedCompressedMember(int delta)
    {
        using var file = new MemoryStream();
        file.Write(Sample());
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        using (var stream = root.OpenStream("Contents"))
            stream.SetLength(stream.Length + delta);
        Assert.Throws<InvalidDataException>(() => ReportDocument.Open(file.ToArray()));
    }

    private static int ContentsLength(byte[] file)
    {
        using var reader = OleReader.Open(new MemoryStream(file));
        return reader.ReadStream("Contents").Length;
    }

    private static void AssertChangedStreams(byte[] original, byte[] saved, params string[] expected)
    {
        using var before = OleReader.Open(new MemoryStream(original));
        using var after = OleReader.Open(new MemoryStream(saved));
        var names = before.EnumerateEntries(recursive: true).Where(e => !e.IsStorage).Select(e => e.Path).Order().ToArray();
        Assert.Equal(names, after.EnumerateEntries(true).Where(e => !e.IsStorage).Select(e => e.Path).Order());
        var changed = names.Where(path => !before.ReadStreamAt(path).SequenceEqual(after.ReadStreamAt(path)));
        Assert.Equal(expected.Order(), changed);
    }
}
