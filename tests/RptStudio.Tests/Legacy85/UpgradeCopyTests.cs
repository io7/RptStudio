using System.Buffers.Binary;
using System.Text.Json;
using RptStudio.Core;
using RptStudio.EditorHost;
using Xunit;

namespace RptStudio.Tests.Legacy85;

public sealed class UpgradeCopyTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("rpt-upgrade-").FullName;
    private string Source => Path.Combine(folder, "Orders.rpt");
    private string Target => Path.Combine(folder, "Orders-upgraded.rpt");

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private static async Task<(int Exit, byte[] Output, string Error)> Run(string command, object request, bool web = true)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(request, web ? JsonSerializerOptions.Web : JsonSerializerOptions.Default);
        var input = new byte[4 + json.Length];
        BinaryPrimitives.WriteInt32LittleEndian(input, json.Length);
        json.CopyTo(input, 4);
        using var output = new MemoryStream();
        using var error = new StringWriter();
        using var stream = new MemoryStream(input);
        int exit = await EditorWorker.Run(web ? [command, "--web"] : [command], stream, output, error);
        return (exit, output.ToArray(), error.ToString());
    }

    private async Task<JsonElement> Review(bool web = true)
    {
        var result = await Run("review-upgrade", Source, web);
        Assert.True(result.Exit == 0, result.Error);
        Assert.False(File.Exists(Target));
        return JsonSerializer.Deserialize<JsonElement>(result.Output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewThenCreateAnEditableCopyAndPreserveTheArchive(bool web)
    {
        byte[] original = new LegacyArchiveWriter(grouped: true, groupOrder: true).Report();
        File.WriteAllBytes(Source, original);
        var review = await Review(web);
        var revision = review.GetProperty(web ? "revision" : "Revision").GetString();
        var detail = review.GetProperty(web ? "detail" : "Detail").GetString();
        Assert.Contains("Schema-7", detail);
        Assert.Contains("7 sections", detail);
        Assert.Equal(original, File.ReadAllBytes(Source));
        Assert.False(review.GetProperty(web ? "hasLosses" : "HasLosses").GetBoolean());
        var created = await Run("upgrade-copy", new { Source, Target, Revision = revision, AcceptLosses = false }, web);
        Assert.True(created.Exit == 0, created.Error);
        Assert.True(JsonSerializer.Deserialize<bool>(created.Output));
        var doc = ReportDocument.Open(File.ReadAllBytes(Target));
        Assert.Null(doc.Layout.LegacyArchive);
        Assert.Equal(7, doc.Layout.Sections.Count);
        var title = doc.Layout.Sections.SelectMany(s => s.Objects).First(o => o.Kind == "Text" && o.Editable);
        var updated = doc.SaveDesign(new() { Labels = { [title.Id] = "New orders" } });
        var reopened = ReportDocument.Open(updated);
        Assert.Contains(reopened.Layout.Sections.SelectMany(s => s.Objects), o => o.Text == "New orders");
        Assert.Equal(original, File.ReadAllBytes(Source));
    }

    [Fact]
    public async Task LossesAreShownBeforeWritingAndRequireExplicitAcceptance()
    {
        byte[] original = new LegacyArchiveWriter(grouped: true, groupOrder: true, recordSearch: "True", groupSearch: "False").Report();
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Legacy85Upgrade.rpt")));
        File.WriteAllBytes(Source, original);
        var review = await Review();
        Assert.True(review.GetProperty("hasLosses").GetBoolean());
        var detail = review.GetProperty("detail").GetString()!;
        Assert.Equal(2, detail.Split("omits the search formula").Length - 1);
        var revision = review.GetProperty("revision").GetString();
        var refused = await Run("upgrade-copy", new { Source, Target, Revision = revision });
        Assert.Equal(1, refused.Exit);
        Assert.Contains("loss", refused.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Target));
        var ok = await Run("upgrade-copy", new { Source, Target, Revision = revision, AcceptLosses = true });
        Assert.True(ok.Exit == 0, ok.Error);
        Assert.Equal(original, File.ReadAllBytes(Source));
    }

    [Fact]
    public async Task SourceChangesInvalidateReviewAndAnExistingDestinationIsNeverReplaced()
    {
        var original = new LegacyArchiveWriter().Report();
        File.WriteAllBytes(Source, original);
        var revision = (await Review()).GetProperty("revision").GetString();
        var other = new byte[] { 10, 20 };
        File.WriteAllBytes(Target, other);
        foreach (var target in new[] { Source, Target, Target + ".txt", "relative.rpt" })
        {
            var result = await Run("upgrade-copy", new { Source, Target = target, Revision = revision, AcceptLosses = true });
            Assert.Equal(1, result.Exit);
            Assert.Empty(result.Output);
        }
        Assert.Equal(original, File.ReadAllBytes(Source));
        Assert.Equal(other, File.ReadAllBytes(Target));
        Assert.Equal(2, Directory.GetFiles(folder).Length);
        File.Delete(Target);
        var newer = new LegacyArchiveWriter(grouped: true).Report();
        File.WriteAllBytes(Source, newer);
        var changed = await Run("upgrade-copy", new { Source, Target, Revision = revision, AcceptLosses = true });
        Assert.Equal(1, changed.Exit);
        Assert.Contains("changed", changed.Error);
        Assert.False(File.Exists(Target));
        Assert.Equal(newer, File.ReadAllBytes(Source));
    }

    [Fact]
    public async Task AGroupWithoutAReadableOrderFormulaCannotBeSilentlyUpgraded()
    {
        var original = new LegacyArchiveWriter(grouped: true).Report();
        File.WriteAllBytes(Source, original);
        var result = await Run("review-upgrade", Source);
        Assert.Equal(1, result.Exit);
        Assert.Contains("order formula", result.Error);
        Assert.Empty(result.Output);
        Assert.Equal(original, File.ReadAllBytes(Source));
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public async Task ReviewFlagsOmittedChartAndGridAndInferredLinks()
    {
        foreach (var (id, expected) in new[] { ("GR01", "chart"), ("NF04", "cross-tab"), ("IN01", "column position") })
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "legacy85", id + ".rpt"), Source, overwrite: true);
            var review = await Review();
            Assert.True(review.GetProperty("hasLosses").GetBoolean());
            var detail = review.GetProperty("detail").GetString()!;
            Assert.Contains(expected, detail, StringComparison.OrdinalIgnoreCase);
            if (id is "GR01" or "NF04") Assert.Contains("twips", detail);
        }
    }

    [Fact]
    public async Task CurrentAndPartialReportsCannotBeUpgraded()
    {
        foreach (var bytes in new[] { ReportDocument.CreateBlank(), File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LegacyFields.rpt")) })
        {
            File.WriteAllBytes(Source, bytes);
            var review = await Run("review-upgrade", Source);
            Assert.Equal(1, review.Exit);
            Assert.Empty(review.Output);
            Assert.Equal(bytes, File.ReadAllBytes(Source));
            Assert.False(File.Exists(Target));
        }
    }
}
