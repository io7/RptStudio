using System.Text;
using RptStudio.Core;
using RptStudio.EditorHost;
using Xunit;
using Host = RptStudio.VisualStudio;

namespace RptStudio.Tests;

// Both editors draw turned, placed, indented and framed objects from the layout that the worker sends.
public sealed class ObjectLookEditorTests
{
    internal static async Task<byte[]> Inspect(byte[] report)
    {
        using var input = new MemoryStream();
        await Host.EngineTransport.WriteInputAsync(input, report, null, null);
        input.Position = 0;
        using var output = new MemoryStream();
        using var error = new StringWriter();
        Assert.True(await EditorWorker.Run(["inspect"], input, output, error) == 0, error.ToString());
        return output.ToArray();
    }

    [Fact]
    public async Task VisualStudioReadsTheSettingsOfBothReports()
    {
        var layout = Host.EngineJson.Deserialize<Host.TemplateLayout>(await Inspect(ObjectLookReport.Example().Bytes));
        foreach (var report in new[] { layout, layout.Subreports.Single().Layout })
        {
            Host.TemplateLook Look(string name) => report.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).Look!;
            Assert.Equal((90, 120), (Look("LookTurned").Rotation, Look("LookTurned").LeftIndent));
            Assert.Equal(270, Look("LookText").Rotation);
            var field = Look("LookField");
            Assert.Equal((0, "Bottom", 120, 60, 40), (field.Rotation, field.VerticalAlignment, field.FirstIndent, field.LeftIndent, field.RightIndent));
            var frame = Look("LookPicture").Frame!;
            Assert.Equal(("Solid", "Solid", "Solid", "Solid", "#000000", "#FFFF00", true),
                (frame.Left, frame.Right, frame.Top, frame.Bottom, frame.Color, frame.Fill, frame.Shadow));
        }
    }

    [Fact]
    public async Task AReportWithoutTheSettingsSendsNothingNew()
    {
        var report = ObjectLookReport.Create();
        Assert.DoesNotContain("\"look\"", Encoding.UTF8.GetString(await Inspect(report.Bytes)), StringComparison.OrdinalIgnoreCase);
        // A reset leaves nothing behind either.
        report.Set("LookField", new("Rotation", "90"), new("LeftIndent", "100")).Set("LookPicture", new PropertyEdit("TopLine", "2"));
        Assert.Equal("Double", report.Find("", "LookPicture").Look!.Frame!.Top);
        report.Set("LookField", new("Rotation", "0"), new("LeftIndent", "0")).Set("LookPicture", new PropertyEdit("TopLine", "0"));
        Assert.Null(report.Find("", "LookField").Look);
        Assert.Null(report.Find(report.Child, "LookPicture").Look);
    }

    [Fact]
    public void TheRowPreviewGivesEachRowItsOwnResult()
    {
        var doc = ReportDocument.Open(ObjectLookReport.Example().Bytes);
        var band = doc.Layout.Sections.Single(s => s.Name == "Details");
        int details = doc.Layout.Sections.ToList().IndexOf(band), text = band.Objects.ToList().FindIndex(o => o.Name == "LookText"),
            picture = band.Objects.ToList().FindIndex(o => o.Name == "LookPicture");
        foreach (var (name, vertical, color) in new[] { ("North", "Middle", "#FF0000"), ("South", "Bottom", "#0000FF") })
        {
            string row = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { [ObjectLookReport.Name] = name });
            var objects = doc.PreviewRow("", row).Sections[details].Objects;
            Assert.Equal((vertical, color), (objects[text].Styles!["VerticalAlignment"], objects[picture].Styles!["BorderColor"]));
        }
    }
}
