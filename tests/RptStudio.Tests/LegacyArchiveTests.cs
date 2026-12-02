using System.Text;
using OpenMcdf;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public class LegacyArchiveTests
{
    public static byte[] CreateArchive()
    {
        using var file = new MemoryStream();
        using (var root = RootStorage.Create(file, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
        {
            using (var opaque = root.CreateStream("Opaque")) opaque.Write("FWS"u8);
            using var stream = root.CreateStream("Contents");
            stream.Write([1,5,5,0,0,0,0,0,0]);
            foreach (string name in new[] { "RDReportDefinition", "RDTextObject", "ignored", "RDCrossTabObject", "RDTextObject" })
            {
                stream.Write([255,255,0,0,(byte)name.Length,0]);
                stream.Write(Encoding.ASCII.GetBytes(name));
            }
            stream.Write("RDLineObject"u8); // ordinary text is not a class declaration
            stream.Write([255,255,0,0,32,0,82,68]); // incomplete declaration
        }
        return file.ToArray();
    }

    [Fact]
    public void DeclaredClassesCanBeInspectedAndCopiedWithoutUpgrading()
    {
        var bytes = CreateArchive();
        var report = ReportDocument.Open(bytes);
        Assert.Equal(new[] {"RDCrossTabObject","RDTextObject"}, report.Layout.LegacyArchive!.DeclaredControls);
        Assert.Empty(report.Layout.Sections);
        Assert.Throws<ArgumentException>(() => report.PreviewRow("", "{}"));
        Assert.Throws<ArgumentException>(() => report.SaveDesign(new() { Labels = { [":0"] = "Change" } }));
        Assert.Equal(bytes, report.SaveDesign(new()));
    }
}
