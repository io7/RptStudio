using System.Buffers.Binary;
using System.Text.Json;
using OpenMcdf;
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

    [Theory]
    [InlineData("GR01", "Chart", 135, 0, 15960, 7800)]
    [InlineData("GR02", "Chart", 135, 0, 15960, 7800)]
    [InlineData("GR03", "Chart", 60, 40, 15780, 5480)]
    [InlineData("NF04", "Cross-tab", 136, 120, 4214, 1285)]
    public async Task UpgradedFooterObjectKeepsItsPositionAndCanBeEdited(string id, string kind,
        int left, int top, int width, int height)
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "legacy85", id + ".rpt"));
        File.WriteAllBytes(Source, original);
        var review = await Review();
        var created = await Run("upgrade-copy", new
        {
            Source, Target, Revision = review.GetProperty("revision").GetString(),
            AcceptLosses = review.GetProperty("hasLosses").GetBoolean()
        });
        Assert.True(created.Exit == 0, created.Error);
        LayoutObject FooterObject(ReportDocument report)
        {
            var footer = Assert.Single(report.Layout.Sections, s => s.Name == "Report footer");
            var item = Assert.Single(footer.Objects, o => o.Kind == kind);
            Assert.Equal((left, top, width, height), (item.Bounds.Left, item.Bounds.Top, item.Bounds.Width, item.Bounds.Height));
            return item;
        }
        var copy = ReportDocument.Open(File.ReadAllBytes(Target));
        var item = FooterObject(copy);
        if (kind == "Chart")
        {
            Assert.True(item.Editable);
            Assert.False(string.IsNullOrWhiteSpace(item.Chart?.Title));
            var edited = copy.SaveDesign(new() { Labels = { [item.Id] = "Updated sales" } });
            Assert.Equal("Updated sales", FooterObject(ReportDocument.Open(edited)).Chart?.Title);
        }
        else
        {
            var grid = Assert.IsType<CrossTabDefinition>(item.CrossTab);
            Assert.True(grid.CanEditOptions);
            Assert.Equal("Sum", Assert.Single(grid.Measures).Function);
            var options = grid.Options with { ShowGrid = !grid.Options.ShowGrid };
            var edited = copy.SaveDesign(new() { Grids = { [item.Id] = options } });
            var saved = Assert.IsType<CrossTabDefinition>(FooterObject(ReportDocument.Open(edited)).CrossTab);
            Assert.Equal(options, saved.Options);
            Assert.Equal(Assert.Single(grid.Rows), Assert.Single(saved.Rows));
            Assert.Equal(Assert.Single(grid.Columns), Assert.Single(saved.Columns));
            Assert.Equal(Assert.Single(grid.Measures), Assert.Single(saved.Measures));
        }
        Assert.Equal(original, File.ReadAllBytes(Source));
    }

    [Fact]
    public async Task MissingChartTemplateRequiresApprovalToOmitTheChart()
    {
        File.Copy(Path.Combine(AppContext.BaseDirectory, "legacy85", "GR01.rpt"), Source);
        using (var stream = File.Open(Source, FileMode.Open, FileAccess.ReadWrite))
        using (var root = RootStorage.Open(stream))
        {
            var template = Assert.Single(root.EnumerateEntries(), e => e.Name.StartsWith("CHART ", StringComparison.Ordinal));
            root.Delete(template.Name);
        }
        var original = File.ReadAllBytes(Source);
        var review = await Review();
        Assert.True(review.GetProperty("hasLosses").GetBoolean());
        var detail = review.GetProperty("detail").GetString()!;
        Assert.Contains("omits the chart", detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("twips", detail);
        var refused = await Run("upgrade-copy", new { Source, Target, Revision = review.GetProperty("revision").GetString() });
        Assert.Equal(1, refused.Exit);
        Assert.Contains("loss", refused.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Target));
        Assert.Equal(original, File.ReadAllBytes(Source));
    }

    [Fact]
    public async Task ReviewFlagsInferredLinks()
    {
        File.Copy(Path.Combine(AppContext.BaseDirectory, "legacy85", "IN01.rpt"), Source);
        var review = await Review();
        Assert.True(review.GetProperty("hasLosses").GetBoolean());
        Assert.Contains("column position", review.GetProperty("detail").GetString(), StringComparison.OrdinalIgnoreCase);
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
