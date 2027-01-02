using OpenMcdf;
using RptStudio.Core;
using RptStudio.Core.Legacy85;
using Xunit;

namespace RptStudio.Tests.Legacy85;

// Invented streams beside the fictional orders archive. Their names and bytes make no
// claim about what Crystal stores. They only have to be unknown to the converter.
public sealed class LegacyStreamNoticeTests
{
    private const string Kind = "UnreadStream";
    private static readonly DateTime Stamp = new(2026, 6, 15, 12, 30, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("Invented Notes", "'Invented Notes' (5 bytes)")]
    [InlineData("CHART 3l", "'CHART 3l' (5 bytes)")] // No chart in the report uses it.
    [InlineData("Contents SS", "'Contents SS' (5 bytes)")] // Not one of the numbered section streams.
    [InlineData("\u0005DocumentSummaryInformation", "'\\u0005DocumentSummaryInformation' (5 bytes)")]
    public void AStreamTheConverterDoesNotReadIsALossAndNotLossless(string name, string shown)
    {
        byte[] archive = With(root => Store(root, name, [1, 2, 3, 4, 5]));

        var upgrade = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        Assert.False(upgrade.Lossless);
        var loss = Assert.Single(upgrade.Losses);
        Assert.Equal(Kind, loss.Kind);
        Assert.Contains(shown, loss.Message);
        Assert.DoesNotContain(upgrade.Notices, n => n.Kind == Kind);

        var display = LegacyConverter.Convert(archive, LegacyConvertMode.Display, Stamp);
        Assert.Empty(display.Losses);
        Assert.Equal(loss.Message, Assert.Single(display.Notices, n => n.Kind == Kind).Message);

        // The message is true: the copy opens and does not have the stream.
        Assert.Equal(display.Bytes, upgrade.Bytes);
        Assert.NotEmpty(ReportDocument.Open(upgrade.Bytes).Layout.Sections);
        using var copy = RootStorage.Open(new MemoryStream(upgrade.Bytes, writable: false));
        Assert.False(copy.ContainsEntry(name));
    }

    [Fact]
    public void AStorageIsReportedOnceWithItsContents()
    {
        byte[] archive = With(root =>
        {
            var storage = root.CreateStorage("Invented Folder");
            Store(storage, "First", [1]);
            Store(storage, "Second", [2]);
        });
        var upgrade = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        Assert.False(upgrade.Lossless);
        Assert.Contains("storage 'Invented Folder' and its contents", Assert.Single(upgrade.Losses).Message);
    }

    [Fact]
    public void EachUnreadStreamIsNamed()
    {
        byte[] archive = With(root =>
        {
            Store(root, "Notes B", [1]);
            Store(root, "Notes A", [0, 0]); // Zeros in an unknown stream can still have a meaning.
        });
        var losses = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp).Losses;
        Assert.Collection(losses,
            l => Assert.Contains("'Notes A' (2 bytes)", l.Message),
            l => Assert.Contains("'Notes B' (1 bytes)", l.Message));
    }

    [Fact]
    public void ALongListEndsWithTheNumberOfOtherStreams()
    {
        byte[] archive = With(root =>
        {
            for (int i = 0; i < 23; i++) Store(root, $"Notes {i:00}", [1]);
        });
        var losses = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp).Losses;
        Assert.Equal(21, losses.Count);
        Assert.Contains("'Notes 19'", losses[19].Message);
        Assert.Contains("omits 3 more", losses[20].Message);
    }

    // LegacyChartTests covers the template stream of a placed chart: it expects no losses.
    [Theory]
    [InlineData("nothing added")]
    [InlineData("an empty stream")]
    [InlineData("zeros in a section stream")]
    [InlineData("file properties")]
    public void HandledAndEmptyStreamsStayLossless(string variant)
    {
        byte[] archive = With(root =>
        {
            switch (variant)
            {
                case "an empty stream": Store(root, "Invented Notes", []); break;
                case "zeros in a section stream": Store(root, "CONTENTS SS 7l", new byte[40]); break;
                case "file properties": Store(root, "\u0005SummaryInformation", new byte[60]); break;
            }
        });
        var upgrade = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        Assert.Empty(upgrade.Losses);
        Assert.True(upgrade.Lossless);
        Assert.DoesNotContain(LegacyConverter.Convert(archive, LegacyConvertMode.Display, Stamp).Notices, n => n.Kind == Kind);
    }

    private static byte[] With(Action<Storage> add)
    {
        using var file = new MemoryStream();
        file.Write(new LegacyArchiveWriter().Report());
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen)) add(root);
        return file.ToArray();
    }

    private static void Store(Storage storage, string name, byte[] bytes)
    {
        using var stream = storage.CreateStream(name);
        stream.Write(bytes);
    }
}
