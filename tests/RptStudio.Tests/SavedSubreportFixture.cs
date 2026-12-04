using OpenMcdf;
using RptStudio.Core;

namespace RptStudio.Tests;

public sealed partial class ControlTests
{
    // Combine two independently authored reports without synthesizing either saved cache.
    public static byte[] CreateSavedSubreport(byte[] parent, byte[] child, int slot = 7, bool repeat = false)
    {
        var section = ReportDocument.Open(parent).Layout.Sections.First(s => s.Name == "Report footer");
        const int width = 8400, height = 1200;
        byte[] Placement(int top, string name) => [
            ..Frame(163, [..Frame(158, [..I32(width), ..I32(height), ..new byte[8], ..Str(name)]),
                ..I32(slot), ..U16(1), ..new byte[14]]),
            ..Frame(190, [..U16(0), ..U16(top)]), ..Frame(164)];
        var placement = Placement(section.HeightTwips, "SavedLines");
        if (repeat) placement = [..placement, ..Placement(section.HeightTwips + height, "MoreLines")];
        int count = repeat ? 2 : 1;
        byte[] design = NativeReportFixture.ReplaceContents(parent, "", envelope =>
            ContentsCodec.Encode(AddObjects(ContentsCodec.Decode(envelope), section.FileIndex,
                section.HeightTwips + count * height, count, placement), envelope));

        using var file = new MemoryStream();
        file.Write(design);
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        using (var source = RootStorage.Open(new MemoryStream(child)))
        {
            var storage = root.CreateStorage($"Subdocument {slot}");
            source.CopyTo(storage);
            storage.CreationTime = storage.ModifiedTime = DateTime.FromFileTimeUtc(0);
        }
        return file.ToArray();
    }
}
